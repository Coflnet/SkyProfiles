using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Cassandra;
using Cassandra.Data.Linq;
using Cassandra.Mapping;
using Coflnet.Sky.Core;
using Coflnet.Sky.PlayerInfo.Models.Hypixel;
using Coflnet.Sky.Proxy.Client.Api;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Sky.PlayerInfo.Service;
public class CacheService
{
    private IConfiguration config;
    private IProxyApi proxyApi;
    private readonly ProfileStore profiles;
    Table<ActiveProfile> activeProfiles;
    Table<HypixelProfile> hypixelProfiles;
    Table<MuseumProfile> museumProfiles;

    public CacheService(IConfiguration config, IProxyApi proxyApi, ISession session, ILogger<CacheService>? logger = null)
    {
        this.config = config;
        this.proxyApi = proxyApi;

        var activeMapping = new MappingConfiguration().Define(
                new Map<ActiveProfile>()
                .PartitionKey(p => p.PlayerId)
                .ClusteringKey(p => p.LastChange, SortOrder.Descending)
                .Column(p => p.ProfileId));

        activeProfiles = new Table<ActiveProfile>(session, activeMapping, "active_player_profiles");

        var hypixelMapping = new MappingConfiguration().Define(
                new Map<HypixelProfile>()
                .PartitionKey(p => p.PlayerId)
                .ClusteringKey(p => p.LastLogout, SortOrder.Descending)
                .Column(p => p.Content));

        hypixelProfiles = new Table<HypixelProfile>(session, hypixelMapping, "hypixel_player_profiles");

        var museumMapping = new MappingConfiguration().Define(
                new Map<MuseumProfile>()
                .PartitionKey(p => p.ProfileId)
                .ClusteringKey(p => p.PlayerId, SortOrder.Descending)
                .ClusteringKey(p => p.SavedAt, SortOrder.Descending)
                .Column(p => p.Content));

        museumProfiles = new Table<MuseumProfile>(session, museumMapping, "hypixel_museum");

        museumProfiles.CreateIfNotExists();
        hypixelProfiles.CreateIfNotExists();
        activeProfiles.CreateIfNotExists();
        profiles = new ProfileStore(session, config, logger ?? NullLogger<CacheService>.Instance);
    }


    public async Task<string> GetProfileJson(Guid playerId, Guid profileId, DateTimeOffset maxAge = default)
    {
        if (profileId == Guid.Empty)
        {
            var activeProfile = await activeProfiles.Where(p => p.PlayerId == playerId).FirstOrDefault().ExecuteAsync();
            if (activeProfile != null)
            {
                profileId = activeProfile.ProfileId;
                Console.WriteLine($"Using active profile {profileId}");
            }
        }
        var stored = await profiles.Find(profileId, playerId);
        if (stored?.Entry.LastChange > maxAge || playerId == Guid.Empty)
            return await Serve(stored);
        string response;
        try
        {
            response = await GetResponseForPlayer(playerId.ToString());
        }
        catch when (stored != null)
        {
            return await Serve(stored);
        }
        var members = JsonSerializer.Deserialize<ProfileResponse>(response);
        // players without SkyBlock data come back as "profiles": null
        if (members?.profiles == null)
            return await Serve(stored);
        var ownEntries = await SaveMembers(members, playerId);
        var generalInfo = JsonSerializer.Deserialize<Root>(response);
        await SaveGeneralInfo(generalInfo);
        var selected = generalInfo.profiles.Where(p => p.selected).FirstOrDefault();
        if (selected != null)
        {
            // update active profile user has selected (currently playing on)
            await activeProfiles.Insert(new ActiveProfile()
            {
                PlayerId = playerId,
                ProfileId = Guid.Parse(selected.profile_id),
                LastChange = DateTime.UtcNow
            }).ExecuteAsync();
            if (profileId == Guid.Empty)
                profileId = Guid.Parse(selected.profile_id);
        }
        var refreshed = ownEntries.Find(e => e.ProfileId == profileId);
        return refreshed?.Data ?? await Serve(stored);
    }

    private async Task<string?> Serve(ProfileStore.StoredProfile? stored)
    {
        if (stored == null)
            return null;
        await profiles.KeepAvailable(stored);
        return stored.Entry.Data;
    }

    /// <summary>Stores every member of every profile and returns the entries of <paramref name="playerId"/>.</summary>
    private async Task<List<ProfileEntry>> SaveMembers(ProfileResponse response, Guid playerId)
    {
        var ownEntries = new List<ProfileEntry>();
        foreach (var profile in response.profiles)
        {
            foreach (var member in profile.members)
            {
                var entry = CreateEntry(profile.profile_id, Guid.Parse(member.Key), JsonSerializer.Serialize(member.Value));
                await profiles.Save(entry);
                if (entry.Part == playerId)
                    ownEntries.Add(entry);
            }
        }
        return ownEntries;
    }

    private async Task SaveGeneralInfo(Root generalInfo)
    {
        foreach (var profile in generalInfo.profiles)
        {
            foreach (var member in profile.members.Keys)
            {
                var copy = new Member();
                copy.profile = profile.members[member].profile;
                profile.members[member] = copy;
            }
            await profiles.Save(CreateEntry(Guid.Parse(profile.profile_id), Guid.Empty, JsonSerializer.Serialize(profile)));
        }
    }

    private static ProfileEntry CreateEntry(Guid profileId, Guid part, string data) => new()
    {
        ProfileId = profileId,
        Part = part,
        Data = data,
        LastChange = GetHighestTimestamp(data),
        SavedAt = DateTimeOffset.UtcNow
    };

    private static DateTimeOffset GetHighestTimestamp(string playerData)
    {
        var timestamps = Regex.Matches(playerData, "\"(?:timestamp|last_[a-zA-Z_]+|completed_at|created_at)\"\\s*:\\s*(\\d+)").Select(t => long.Parse(t.Groups[1].Value));
        var minimumTime = new DateTimeOffset(DateTime.UtcNow.AddDays(-10).Date.RoundDown(TimeSpan.FromDays(30))).ToUnixTimeMilliseconds();
        var lastChange = DateTimeOffset.FromUnixTimeMilliseconds(timestamps.DefaultIfEmpty(0).Append(minimumTime).Where(t => t <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).Max());
        return lastChange;
    }

    public async Task<Coflnet.Sky.PlayerInfo.Models.HypixelProfile.Player> GetProfileData(Guid playerId, DateTimeOffset maxAge = default)
    {
        var latest = await hypixelProfiles.Where(p => p.PlayerId == playerId).FirstOrDefault().ExecuteAsync();
        if (latest != null && latest.LastLogout > maxAge)
        {
            return JsonSerializer.Deserialize<Coflnet.Sky.PlayerInfo.Models.HypixelProfile.Root>(latest.Content).player;
        }
        string response;
        try
        {
            response = await Proxy($"/v2/player?uuid={playerId}");
        }
        catch when (latest != null)
        {
            return JsonSerializer.Deserialize<Coflnet.Sky.PlayerInfo.Models.HypixelProfile.Root>(latest.Content).player;
        }
        var profile = JsonSerializer.Deserialize<Coflnet.Sky.PlayerInfo.Models.HypixelProfile.Root>(response);
        await hypixelProfiles.Insert(new HypixelProfile()
        {
            PlayerId = playerId,
            LastLogout = DateTimeOffset.FromUnixTimeMilliseconds(profile.player.lastLogout),
            Content = response
        }).ExecuteAsync();
        return profile.player;
    }

    private async Task<string> GetResponseForPlayer(string playerId)
    {
        var response = await Proxy($"/v2/skyblock/profiles?uuid={playerId}");
        return response;
    }

    private async Task<string> Proxy(string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var data = await proxyApi.ProxyHypixelGetAsync(path, cancellationToken: timeout.Token);
        if (data[0] != '{')
            data = JsonSerializer.Deserialize<string>(data);
        using var parsed = JsonDocument.Parse(data);
        if (parsed.RootElement.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False)
            throw new InvalidOperationException("Hypixel profile refresh was unsuccessful");
        return data;
    }

    /// <summary>Raw Hypixel garden document of a profile (the garden is shared by all coop members).</summary>
    internal Task<string> GetGardenJson(Guid profileId) => Proxy($"/v2/skyblock/garden?profile={profileId:n}");

    internal async Task<string?> GetActiveProfile(string playerId)
    {
        var activeProfile = activeProfiles.Where(p => p.PlayerId == Guid.Parse(playerId)).FirstOrDefault().Execute();
        if (activeProfile == null)
        {
            await GetProfileJson(Guid.Parse(playerId), Guid.Empty, DateTime.UtcNow.AddDays(-1));
            activeProfile = activeProfiles.Where(p => p.PlayerId == Guid.Parse(playerId)).FirstOrDefault().Execute();
        }
        return activeProfile?.ProfileId.ToString();
    }

    internal async Task<Models.Museum.Player> GetMuseum(Guid parsedUserId, Guid parsedProfile, DateTimeOffset after)
    {
        if (parsedProfile == default)
            parsedProfile = Guid.Parse(await GetActiveProfile(parsedUserId.ToString("n")));
        var profile = await museumProfiles.Where(p => p.ProfileId == parsedProfile && p.PlayerId == parsedUserId).FirstOrDefault().ExecuteAsync();
        if (profile != null && profile.SavedAt > after)
        {
            return JsonSerializer.Deserialize<Models.Museum.Player>(profile.Content);
        }
        string response;
        try
        {
            response = await Proxy($"/v2/skyblock/museum?profile={parsedProfile:n}");
        }
        catch when (profile != null)
        {
            return JsonSerializer.Deserialize<Models.Museum.Player>(profile.Content);
        }
        var parsed = JsonSerializer.Deserialize<Models.Museum.MuseumRoot>(response);
        var player = parsed.members.FirstOrDefault(p => p.Key == parsedUserId.ToString("n"));
        foreach (var item in parsed.members)
        {
            var playerData = JsonSerializer.Serialize(item.Value);
            var playerProfile = new MuseumProfile()
            {
                ProfileId = parsedProfile,
                PlayerId = Guid.Parse(item.Key),
                Content = playerData,
                SavedAt = DateTimeOffset.UtcNow
            };
            var insert = museumProfiles.Insert(playerProfile);
            insert.SetTTL(60 * 60 * 24 * 7);
            await insert.ExecuteAsync();
        }
        return player.Value;
    }

    public class ProfileEntry
    {
        public Guid ProfileId { get; set; }
        /// <summary>
        /// Highest timestamp in the response object
        /// </summary>
        public DateTimeOffset LastChange { get; set; }
        public DateTimeOffset SavedAt { get; set; }
        /// <summary>
        /// The the uuid of the member or profile (containing  banking, community_upgrades, cute_name)
        /// </summary>
        public Guid Part { get; set; }
        public string Data { get; set; }
    }

    public class ActiveProfile
    {
        public Guid PlayerId { get; set; }
        public Guid ProfileId { get; set; }
        public DateTime LastChange { get; set; }
    }

    public class ProfileResponse
    {
        [JsonPropertyName("profiles")]
        public List<SingleProfile> profiles { get; set; }
    }

    public class SingleProfile
    {
        [JsonPropertyName("profile_id")]
        public Guid profile_id { get; set; }
        [JsonPropertyName("members")]
        public Dictionary<string, object> members { get; set; }
    }

    public class HypixelProfile
    {
        public Guid PlayerId { get; set; }
        public DateTimeOffset LastLogout { get; set; }
        public string Content { get; set; }
    }

    public class MuseumProfile
    {
        public Guid ProfileId { get; set; }
        public Guid PlayerId { get; set; }
        public DateTimeOffset SavedAt { get; set; }
        public string Content { get; set; }
    }
}
