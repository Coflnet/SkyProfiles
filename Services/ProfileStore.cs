using System;
using System.Threading.Tasks;
using Cassandra;
using Cassandra.Data.Linq;
using Cassandra.Mapping;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Prometheus;
using ProfileEntry = Sky.PlayerInfo.Service.CacheService.ProfileEntry;

namespace Sky.PlayerInfo.Service;

/// <summary>
/// The last known SkyBlock profile parts. The version with the highest LastChange wins, a write removes the versions before it
/// and unused rows expire. Replaces the table that kept every version for ever, which is only read while
/// <c>PROFILE_CACHE:READ_LEGACY_TABLE</c> is on.
/// </summary>
internal class ProfileStore
{
    internal const string TableName = "latest_skyblock_profiles";
    internal const string LegacyTableName = "hypixel_skyblock_profiles";
    private const int DefaultTtlDays = 90;
    private const int MaxTtlDays = 20 * 365; // Cassandra rejects a longer TTL
    private const int GcGraceSeconds = 10 * 24 * 60 * 60;

    private static readonly Counter Reads = Metrics.CreateCounter(
        "sky_profiles_stored_reads_total", "Stored profiles served without a newer answer from Hypixel, by the table that had them", "table");
    private static readonly Counter Writes = Metrics.CreateCounter(
        "sky_profiles_stored_writes_total", "Writes to the latest profile table", "result");

    private readonly ISession session;
    private readonly ILogger logger;
    private readonly Table<ProfileEntry> latest;
    private readonly Table<ProfileEntry>? legacy;
    private readonly TimeSpan ttl;

    internal record StoredProfile(ProfileEntry Entry, bool IsLegacy);

    public ProfileStore(ISession session, IConfiguration config, ILogger logger)
    {
        this.session = session;
        this.logger = logger;
        ttl = ReadTtl(config);
        latest = CreateMapping(session, TableName);
        if (config.GetValue("PROFILE_CACHE:READ_LEGACY_TABLE", true))
            legacy = CreateMapping(session, LegacyTableName);
    }

    /// <summary>An unchanged row that is still read gets rewritten after this time, so it does not expire while in use.</summary>
    private TimeSpan RenewAfter => ttl / 6;

    private int TtlSeconds => (int)ttl.TotalSeconds;

    // LINQ cannot set table options. Leveled: versions are replaced all the time and must go quickly.
    public void CreateTable() => session.Execute($"CREATE TABLE IF NOT EXISTS {TableName} "
        + "(ProfileId uuid, Part uuid, LastChange timestamp, SavedAt timestamp, Data text, PRIMARY KEY (ProfileId, Part, LastChange)) "
        + "WITH CLUSTERING ORDER BY (Part DESC, LastChange DESC) "
        + $"AND default_time_to_live = {TtlSeconds} AND gc_grace_seconds = {GcGraceSeconds} "
        + "AND compaction = {'class': 'LeveledCompactionStrategy'}");

    /// <summary>The newest version. The legacy table only wins with a newer one, which it has before the copy and after a rollback.</summary>
    public async Task<StoredProfile?> Find(Guid profileId, Guid part)
    {
        var entry = await ReadNewest(latest, profileId, part);
        var old = legacy == null ? null : await ReadNewest(legacy, profileId, part);
        if (old != null && (entry == null || old.LastChange > entry.LastChange))
            return new StoredProfile(old, true);
        return entry == null ? null : new StoredProfile(entry, false);
    }

    /// <summary>Stores a version and removes the ones before it. A newer version that is already stored stays the winner.</summary>
    public async Task Save(ProfileEntry entry)
    {
        try
        {
            // one partition, so every replica applies both together and never has the delete without the new version
            var batch = session.CreateBatch(BatchType.Unlogged);
            batch.Append(Insert(entry, entry.SavedAt));
            batch.Append(DeleteVersionsBefore(entry));
            await batch.ExecuteAsync();
            Writes.WithLabels("stored").Inc();
        }
        catch (QueryValidationException e)
        {
            Writes.WithLabels("failed").Inc();
            logger.LogError(e, "{Table} rejected a profile write, serving without storing it", TableName);
        }
    }

    /// <summary>
    /// Call for a stored row that gets served as is: copies it from the legacy table or renews it when it is due.
    /// The shared part is only written by a refresh of its members, so a read of a member keeps it as well.
    /// </summary>
    public async Task KeepAvailable(StoredProfile stored)
    {
        Reads.WithLabels(stored.IsLegacy ? "legacy" : "latest").Inc();
        var profileId = stored.Entry.ProfileId;
        await TryKeep(profileId, () => RewriteWhenDue(stored));
        if (stored.Entry.Part != Guid.Empty)
            await TryKeep(profileId, async () => await RewriteWhenDue(await Find(profileId, Guid.Empty)));
    }

    private async Task TryKeep(Guid profileId, Func<Task> keep)
    {
        try
        {
            await keep();
        }
        catch (Exception e)
        {
            Writes.WithLabels("failed").Inc();
            logger.LogError(e, "Could not keep profile {Profile} in {Table}", profileId, TableName);
        }
    }

    private bool IsWriteDue(StoredProfile stored) => stored.IsLegacy || stored.Entry.SavedAt < DateTimeOffset.UtcNow - RenewAfter;

    private async Task RewriteWhenDue(StoredProfile? stored)
    {
        if (stored == null || !IsWriteDue(stored))
            return;
        var entry = stored.Entry;
        // These write times lose against a refresh of the same version that happens at the same time.
        var writtenAt = stored.IsLegacy ? DateTimeOffset.UnixEpoch : entry.SavedAt.AddMilliseconds(1);
        entry.SavedAt = DateTimeOffset.UtcNow;
        await Insert(entry, writtenAt).ExecuteAsync();
        Writes.WithLabels("stored").Inc();
    }

    private CqlCommand Insert(ProfileEntry entry, DateTimeOffset writtenAt)
    {
        var insert = latest.Insert(entry);
        insert.SetTTL(TtlSeconds);
        insert.SetTimestamp(writtenAt);
        return insert;
    }

    private CqlCommand DeleteVersionsBefore(ProfileEntry entry)
    {
        var (profileId, part, lastChange) = (entry.ProfileId, entry.Part, entry.LastChange);
        var delete = latest.Where(p => p.ProfileId == profileId && p.Part == part && p.LastChange < lastChange).Delete();
        delete.SetTimestamp(entry.SavedAt);
        return delete;
    }

    /// <summary>A missing or unusable table reads as empty, the profile then comes from the next source.</summary>
    private async Task<ProfileEntry?> ReadNewest(Table<ProfileEntry> table, Guid profileId, Guid part)
    {
        // old rows can carry timestamps from the future, which would never count as outdated
        var nowSafe = DateTimeOffset.UtcNow.AddHours(1);
        try
        {
            return await table.Where(p => p.ProfileId == profileId && p.Part == part && p.LastChange < nowSafe).FirstOrDefault().ExecuteAsync();
        }
        catch (QueryValidationException e)
        {
            logger.LogError(e, "Profile read from {Table} rejected", table.Name);
            return null;
        }
    }

    private static Table<ProfileEntry> CreateMapping(ISession session, string name) => new(session, new MappingConfiguration().Define(
        new Map<ProfileEntry>()
            .PartitionKey(p => p.ProfileId)
            .ClusteringKey(p => p.Part, SortOrder.Descending)
            .ClusteringKey(p => p.LastChange, SortOrder.Descending)), name);

    private TimeSpan ReadTtl(IConfiguration config)
    {
        var days = config.GetValue("PROFILE_CACHE:TTL_DAYS", DefaultTtlDays);
        if (days is > 0 and <= MaxTtlDays)
            return TimeSpan.FromDays(days);
        logger.LogError("PROFILE_CACHE:TTL_DAYS {Days} is not between 1 and {Max}, using {Default}", days, MaxTtlDays, DefaultTtlDays);
        return TimeSpan.FromDays(DefaultTtlDays);
    }
}
