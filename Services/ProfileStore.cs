using System;
using System.Linq;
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
/// The last known SkyBlock profile parts: one row per profile and member, overwritten by each refresh and expired when unused.
/// Replaces the table that kept every version for ever, which is only read while <c>PROFILE_CACHE:READ_LEGACY_TABLE</c> is on.
/// </summary>
internal class ProfileStore
{
    internal const string TableName = "latest_skyblock_profiles";
    internal const string LegacyTableName = "hypixel_skyblock_profiles";
    private const int DefaultTtlDays = 90;
    private const int MaxTtlDays = 20 * 365; // Cassandra rejects a longer TTL
    private const int GcGraceSeconds = 10 * 24 * 60 * 60;

    private static readonly Counter LegacyReads = Metrics.CreateCounter(
        "sky_profiles_legacy_reads_total", "Profile reads that only the legacy table could answer");

    private readonly ILogger logger;
    private readonly Table<ProfileEntry> latest;
    private readonly Table<ProfileEntry>? legacy;
    private readonly TimeSpan ttl;

    internal record StoredProfile(ProfileEntry Entry, bool IsLegacy);

    public ProfileStore(ISession session, IConfiguration config, ILogger logger)
    {
        this.logger = logger;
        ttl = ReadTtl(config);
        latest = new Table<ProfileEntry>(session, new MappingConfiguration().Define(
            new Map<ProfileEntry>()
                .PartitionKey(p => p.ProfileId)
                .ClusteringKey(p => p.Part)), TableName);
        if (config.GetValue("PROFILE_CACHE:READ_LEGACY_TABLE", true))
            legacy = new Table<ProfileEntry>(session, new MappingConfiguration().Define(
                new Map<ProfileEntry>()
                    .PartitionKey(p => p.ProfileId)
                    .ClusteringKey(p => p.Part, SortOrder.Descending)
                    .ClusteringKey(p => p.LastChange, SortOrder.Descending)), LegacyTableName);
        CreateTable(session);
    }

    /// <summary>An unchanged row that is still read gets rewritten after this time, so it does not expire while in use.</summary>
    private TimeSpan RenewAfter => ttl / 6;

    public async Task<StoredProfile?> Find(Guid profileId, Guid part)
    {
        var entry = await ReadFirst(latest.Where(p => p.ProfileId == profileId && p.Part == part));
        if (entry != null)
            return new StoredProfile(entry, false);
        if (legacy == null)
            return null;
        // old rows can carry timestamps from the future, which would never count as outdated
        var nowSafe = DateTimeOffset.UtcNow.AddHours(1);
        var old = await ReadFirst(legacy.Where(p => p.ProfileId == profileId && p.Part == part && p.LastChange < nowSafe));
        return old == null ? null : new StoredProfile(old, true);
    }

    public async Task Save(ProfileEntry entry)
    {
        try
        {
            await Insert(entry, entry.SavedAt);
        }
        catch (QueryValidationException e)
        {
            logger.LogError(e, "{Table} rejected a profile write, serving without storing it", TableName);
        }
    }

    /// <summary>Call for a stored row that gets served as is: copies it from the legacy table or renews it when it is due.</summary>
    public async Task KeepAvailable(StoredProfile stored)
    {
        var entry = stored.Entry;
        if (stored.IsLegacy)
            LegacyReads.Inc();
        else if (entry.SavedAt > DateTimeOffset.UtcNow - RenewAfter)
            return;
        // These write times lose against any refresh that happens at the same time.
        var writtenAt = stored.IsLegacy ? DateTimeOffset.UnixEpoch : entry.SavedAt.AddMilliseconds(1);
        entry.SavedAt = DateTimeOffset.UtcNow;
        try
        {
            await Insert(entry, writtenAt);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Could not keep profile {Profile} in {Table}", entry.ProfileId, TableName);
        }
    }

    private Task Insert(ProfileEntry entry, DateTimeOffset writtenAt)
    {
        var insert = latest.Insert(entry);
        insert.SetTTL((int)ttl.TotalSeconds);
        insert.SetTimestamp(writtenAt);
        return insert.ExecuteAsync();
    }

    /// <summary>A missing or unusable table reads as empty, the profile then comes from the next source.</summary>
    private async Task<ProfileEntry?> ReadFirst(CqlQuery<ProfileEntry> query)
    {
        try
        {
            return await query.FirstOrDefault().ExecuteAsync();
        }
        catch (QueryValidationException e)
        {
            logger.LogError(e, "Profile read rejected: {Query}", query);
            return null;
        }
    }

    private void CreateTable(ISession session)
    {
        try
        {
            // LINQ cannot set table options. Leveled: rows are overwritten in place and read by key, so replaced versions must go quickly.
            session.Execute($"CREATE TABLE IF NOT EXISTS {TableName} "
                + "(ProfileId uuid, Part uuid, LastChange timestamp, SavedAt timestamp, Data text, PRIMARY KEY (ProfileId, Part)) "
                + $"WITH default_time_to_live = {(int)ttl.TotalSeconds} AND gc_grace_seconds = {GcGraceSeconds} "
                + "AND compaction = {'class': 'LeveledCompactionStrategy'}");
        }
        catch (QueryValidationException e)
        {
            logger.LogError(e, "Could not create {Table}, profiles are not stored until it exists", TableName);
        }
    }

    private TimeSpan ReadTtl(IConfiguration config)
    {
        var days = config.GetValue("PROFILE_CACHE:TTL_DAYS", DefaultTtlDays);
        if (days is > 0 and <= MaxTtlDays)
            return TimeSpan.FromDays(days);
        logger.LogError("PROFILE_CACHE:TTL_DAYS {Days} is not between 1 and {Max}, using {Default}", days, MaxTtlDays, DefaultTtlDays);
        return TimeSpan.FromDays(DefaultTtlDays);
    }
}
