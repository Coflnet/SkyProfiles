using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Coflnet.Sky.Proxy.Client.Api;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using RestSharp;
using Sky.PlayerInfo.Models;

namespace Sky.PlayerInfo.Service
{
    public class ProfileServie
    {
        private RestClient client;
        IConfiguration config;
        private IProxyApi proxyApi;
        private CacheService cacheService;

        IDistributedCache distributedCache;

        /// <summary>
        /// Oldest profile data that is served without a refresh, applies to the raw profile and the entries derived from it
        /// </summary>
        public static readonly TimeSpan MaxCacheAge = TimeSpan.FromHours(3);

        public ProfileServie(IDistributedCache distributedCache, IConfiguration config, IProxyApi proxyApi, CacheService cacheService)
        {
            this.distributedCache = distributedCache;
            this.config = config;
            client = new RestClient(config["SKYCRYPT_BASE_URL"]);
            this.proxyApi = proxyApi;
            this.cacheService = cacheService;
        }

        public async Task<Data> GetProfileData(string playerId, string profileId)
        {
            profileId = await MapProfileId(playerId, profileId);
            return await GetOrLoad<Data>(GetKey("data", profileId), playerId, profileId);
        }
        public async Task<Dictionary<string, CollectionItem>> GetCollections(string playerId, string profileId)
        {
            profileId = await MapProfileId(playerId, profileId);
            var unlockedList = await GetOrLoad<List<string>>(GetKey("collections", profileId), playerId, profileId);
            if (unlockedList == null)
                return new Dictionary<string, CollectionItem>();
            return ConvertCollections(unlockedList);
        }

        private Dictionary<string, CollectionItem> ConvertCollections(List<string> unlockedList)
        {
            if (unlockedList == null || unlockedList.Count == 0)
                return new Dictionary<string, CollectionItem>();
            return unlockedList.Select(c => (GetCollectionName(c), // name without level at the end
                 new CollectionItem() { Tier = int.Parse(c.Split('_').Last()) })).GroupBy(c => c.Item1).ToDictionary(c => c.Key, c => c.OrderByDescending(c => c.Item2.Tier).First().Item2);
        }

        public async Task<Dictionary<string, Coflnet.Sky.PlayerInfo.Models.Hypixel.SlayerBoss>> GetSlayer(string playerId, string profileId)
        {
            profileId = await MapProfileId(playerId, profileId);
            var data = await GetOrLoad<Dictionary<string, Coflnet.Sky.PlayerInfo.Models.Hypixel.SlayerBoss>>(GetKey("slayer_boss", profileId), playerId, profileId);
            return data;
        }

        private string GetCollectionName(string name)
        {
            // name can have multiple underscores, join all but the last
            return string.Join("_", name.Split('_').Reverse().Skip(1).Reverse());
        }

        public async Task<ProfileRoot> GetProfiles(string playerId, DateTimeOffset maxAge = default)
        {
            var hypixelResponse = await cacheService.GetProfileData(Guid.Parse(playerId), maxAge);
            return BuildProfileRoot(hypixelResponse);
        }

        /// <summary>
        /// Maps the hypixel player response to the profile name/id lookup.
        /// Players that never played skyblock have no stats/SkyBlock/profiles; they simply have no profiles.
        /// </summary>
        public static ProfileRoot BuildProfileRoot(Coflnet.Sky.PlayerInfo.Models.HypixelProfile.Player hypixelResponse)
        {
            var root = new ProfileRoot();
            var profiles = hypixelResponse?.stats?.SkyBlock?.profiles;
            if (profiles == null)
                return root;
            foreach (var profile in profiles.Values)
            {
                if (profile?.cute_name == null)
                    continue;
                root.Profiles[profile.cute_name] = profile.profile_id;
            }
            return root;
        }

        public async Task<string?> GetActiveProfile(string playerId)
        {
            return await (ActiveProfileLookup ?? cacheService.GetActiveProfile)(playerId);
        }

        /// <summary>The active profile lookup, replaceable in tests.</summary>
        internal Func<string, Task<string?>>? ActiveProfileLookup { get; set; }

        /// <summary>Resolves "current" to the active profile. Throws <see cref="ProfileNotFoundException"/> instead of passing null on, which would share cache keys between players.</summary>
        private async Task<string> MapProfileId(string playerId, string profileId)
        {
            if (!string.IsNullOrEmpty(profileId) && profileId != "current")
                return profileId;
            return await GetActiveProfile(playerId) ?? throw new ProfileNotFoundException(playerId);
        }

        /// <summary>Lifetime of an empty garden answer after a failed Hypixel read or an unknown player, so repeats do not hit Hypixel again.</summary>
        internal static readonly TimeSpan GardenFailureTtl = TimeSpan.FromMinutes(20);

        /// <summary>The Hypixel garden read, replaceable in tests.</summary>
        internal Func<Guid, Task<string>>? GardenFetcher { get; set; }

        /// <summary>
        /// Garden experience of the profile, cached for <see cref="MaxCacheAge"/>. The garden is not part of the member
        /// document, it needs its own Hypixel request. A failed read (any proxy error, <c>success:false</c>, bad JSON) yields an
        /// empty answer cached for <see cref="GardenFailureTtl"/>. Null when the player has no resolvable profile (also cached that long).
        /// </summary>
        public async Task<GardenData?> GetGardenData(string playerId, string profileId)
        {
            var notFoundKey = "p2garden-nf" + playerId;
            var isCurrent = profileId is null or "" or "current";
            if (isCurrent && await distributedCache.GetAsync(notFoundKey) != null)
                return null;
            var profile = await ResolveGardenProfile(playerId, profileId);
            if (profile == Guid.Empty)
            {
                // only a failed "current" lookup says something about the player, a bad explicit id must not hide a real profile
                if (isCurrent)
                    await Save(notFoundKey, [1], GardenFailureTtl);
                return null;
            }
            var key = GetKey("garden", profile.ToString());
            var cached = await distributedCache.GetAsync(key);
            if (cached != null)
                return JsonSerializer.Deserialize<GardenData>(cached) ?? new GardenData();
            var (data, ttl) = await ReadGarden(profile);
            await Save(key, JsonSerializer.SerializeToUtf8Bytes(data), ttl);
            return data;
        }

        /// <summary>The profile uuid, <see cref="Guid.Empty"/> when it cannot be resolved (no profile, lookup failure, not a uuid).</summary>
        private async Task<Guid> ResolveGardenProfile(string playerId, string profileId)
        {
            try
            {
                var mapped = await MapProfileId(playerId, profileId);
                return Guid.TryParse(mapped, out var profile) ? profile : Guid.Empty;
            }
            catch (Exception e)
            {
                Console.WriteLine($"no profile for {playerId}: {e.Message}");
                return Guid.Empty;
            }
        }

        private async Task<(GardenData Data, TimeSpan Ttl)> ReadGarden(Guid profile)
        {
            try
            {
                var fetch = GardenFetcher ?? cacheService.GetGardenJson;
                return (ParseGarden(await fetch(profile)), MaxCacheAge);
            }
            catch (Exception e)
            {
                // the proxy client throws ApiException (status 0 and >= 400), an empty body gives IndexOutOfRangeException
                Console.WriteLine($"garden read for {profile} failed: {e.GetType().Name} {e.Message}");
                return (new GardenData(), GardenFailureTtl);
            }
        }

        /// <summary>Reads <c>garden.garden_experience</c>; a missing or mistyped field means the experience is unknown (null), not zero.</summary>
        internal static GardenData ParseGarden(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return new GardenData();
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("garden", out var garden) || garden.ValueKind != JsonValueKind.Object)
                return new GardenData();
            if (!garden.TryGetProperty("garden_experience", out var experience) || experience.ValueKind != JsonValueKind.Number)
                return new GardenData();
            return new GardenData { Experience = experience.GetDouble() };
        }

        private async Task GetProfileStats(string uuid, string profileId, bool forceRefresh = false)
        {
            var memberProfile = await GetFullResponse(uuid, profileId, forceRefresh);
            Console.WriteLine("Saving " + profileId + " " + JsonSerializer.Serialize(memberProfile.slayer?.slayer_bosses ?? new()));
            await Task.WhenAll(
                Save(GetKey("items", profileId), JsonSerializer.SerializeToUtf8Bytes(memberProfile.item_data)),
                Save(GetKey("collections", profileId), JsonSerializer.SerializeToUtf8Bytes(memberProfile.player_data.unlocked_coll_tiers)),
                Save(GetKey("slayer_boss", profileId), JsonSerializer.SerializeToUtf8Bytes(memberProfile.slayer?.slayer_bosses ?? new())),
                Save(GetKey("forge", profileId), JsonSerializer.SerializeToUtf8Bytes(GetForgeDetails(memberProfile))),
                Save(GetKey("greenhouse", profileId), JsonSerializer.SerializeToUtf8Bytes(GetGreenhouseData(memberProfile)))
            );
        }

        private static GreenhouseData GetGreenhouseData(Coflnet.Sky.PlayerInfo.Models.Hypixel.Member member)
        {
            Console.WriteLine($"Garden data for {member.player_id}: {Newtonsoft.Json.JsonConvert.SerializeObject(member.garden_player_data)}");
            return new GreenhouseData
            {
                DiscoveredCrops = member.garden_player_data?.discovered_greenhouse_crops ?? new List<string>()
            };
        }

        public async Task<GreenhouseData> GetGreenhouseData(string playerId, string profileId, bool forceRefresh = false)
        {
            profileId = await MapProfileId(playerId, profileId);
            var key = GetKey("greenhouse", profileId);
            if (forceRefresh)
            {
                await distributedCache.RemoveAsync(key);
                Console.WriteLine($"Cache invalidated for {key}");
            }
            return await GetOrLoad<GreenhouseData>(key, playerId, profileId, forceRefresh);
        }

        /// <summary>
        /// Heart of the Mountain level of a member. Hypixel moved the experience from
        /// mining_core.experience to skill_tree.experience.mining, the old field is only a fallback for older profiles.
        /// </summary>
        public static int GetHotMLevel(Coflnet.Sky.PlayerInfo.Models.Hypixel.Member member)
        {
            return GetHotMLevel(member.skill_tree?.experience?.mining ?? member.mining_core?.experience);
        }

        /// <summary>
        /// Converts cumulative Heart of the Mountain experience to its level.
        /// Missing or zero experience is level 1 (the lowest level), experience beyond the last threshold is the max level.
        /// </summary>
        public static int GetHotMLevel(double? experience)
        {
            var level = 1;
            var expRequired = 0.0;
            foreach (var item in MappingConstants.HotMexpToLevel.OrderBy(c => c.Key))
            {
                expRequired += item.Value;
                if (experience >= expRequired)
                    level = item.Key;
                else
                    break;
            }
            return level;
        }

        private ForgeData GetForgeDetails(Coflnet.Sky.PlayerInfo.Models.Hypixel.Member member)
        {
            var data = new ForgeData();
            var collections = ConvertCollections(member.player_data.unlocked_coll_tiers).ToDictionary(c => c.Key, c => (int)c.Value.Tier);
            data.HotMLevel = GetHotMLevel(member);
            if (member.mining_core?.nodes?.forge_time != null && member.mining_core.nodes.forge_time <= 20)
                data.QuickForgeSpeed = MappingConstants.QuickForgeToPercent[member.mining_core.nodes.forge_time.Value];
            data.CollectionLevels = collections;
            return data;
        }

        private Task Save(string key, byte[] data) => Save(key, data, MaxCacheAge);

        private async Task Save(string key, byte[] data, TimeSpan ttl)
        {
            await distributedCache.SetAsync(key, data, new DistributedCacheEntryOptions() { AbsoluteExpirationRelativeToNow = ttl });
        }

        public async Task<ForgeData> GetForgeData(string playerId, string profileId)
        {
            profileId = await MapProfileId(playerId, profileId);
            return await GetOrLoad<ForgeData>(GetKey("forge", profileId), playerId, profileId);
        }

        private async Task<T> GetOrLoad<T>(string key, string userId, string profileId, bool forceRefresh = false)
        {
            var data = await distributedCache.GetAsync(key);
            if (data == null || System.Text.Encoding.UTF8.GetString(data) == "null")
            {
                await GetProfileStats(userId, profileId, forceRefresh);
                data = await distributedCache.GetAsync(key);
            }
            Console.WriteLine($"loaded {key} {System.Text.Encoding.UTF8.GetString(data).Truncate(100)}");
            return JsonSerializer.Deserialize<T>(data, new JsonSerializerOptions()
            {
                NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString
            });
        }

        private static string GetKey(string part, string profileId)
        {
            // v2: entries written before the 3 hour limit had a 7 day lifetime
            return "p2" + part + profileId;
        }

        public async Task<object> GetGreenhouseDebugData(string playerId, string profileId, bool forceRefresh = false)
        {
            profileId = await MapProfileId(playerId, profileId);
            var key = GetKey("greenhouse", profileId);
            
            var rawJsonString = await GetFullRawResponse(playerId, profileId, forceRefresh);
            var fullDeserilizedProfile = JsonSerializer.Deserialize<Coflnet.Sky.PlayerInfo.Models.Hypixel.Member>(rawJsonString);
            var generatedGreenhouseData = GetGreenhouseData(fullDeserilizedProfile);

            var generatedGreenhouseDataBytes = JsonSerializer.SerializeToUtf8Bytes(generatedGreenhouseData);

            var dbCachedBytes = await distributedCache.GetAsync(key);
            var deserializedFromCache = dbCachedBytes != null ? JsonSerializer.Deserialize<GreenhouseData>(dbCachedBytes, new JsonSerializerOptions()
            {
                NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString
            }) : null;

            return new 
            {
                Key = key,
                RawJsonContainsDiscoveredCrops = rawJsonString.Contains("discovered_greenhouse_crops"),
                DeserializedCrops = fullDeserilizedProfile?.garden_player_data?.discovered_greenhouse_crops,
                GeneratedGreenhouseData = generatedGreenhouseData,
                GeneratedBytesString = System.Text.Encoding.UTF8.GetString(generatedGreenhouseDataBytes),
                DbCachedBytesString = dbCachedBytes != null ? System.Text.Encoding.UTF8.GetString(dbCachedBytes) : null,
                DeserializedFromCache = deserializedFromCache
            };
        }

        public async Task<string> GetFullRawResponse(string uuid, string profileId, bool forceRefresh = false)
        {
            Guid.TryParse(profileId, out var guid);
            var maxAge = forceRefresh ? DateTime.UtcNow.AddMinutes(-10) : DateTime.UtcNow - MaxCacheAge;
            return await cacheService.GetProfileJson(Guid.Parse(uuid), guid, maxAge);
        }

        public async Task<Coflnet.Sky.PlayerInfo.Models.Hypixel.Member> GetFullResponse(string uuid, string profileId, bool forceRefresh = false)
        {
            Guid.TryParse(profileId, out var guid);
            var maxAge = forceRefresh ? DateTime.UtcNow.AddMinutes(-10) : DateTime.UtcNow - MaxCacheAge;
            var response = await cacheService.GetProfileJson(Guid.Parse(uuid), guid, maxAge);
            return JsonSerializer.Deserialize<Coflnet.Sky.PlayerInfo.Models.Hypixel.Member>(response);
        }
    }

    public class ForgeData
    {
        public int HotMLevel { get; set; }
        public float QuickForgeSpeed { get; set; }
        public Dictionary<string, int> CollectionLevels { get; set; }
    }

    public class GreenhouseData
    {
        public List<string> DiscoveredCrops { get; set; } = new();
    }

    /// <summary>The player has no resolvable profile; mapped to 404.</summary>
    public class ProfileNotFoundException(string playerId) : Exception($"no profile found for {playerId}");

    public class GardenData
    {
        /// <summary>Total garden experience of the profile, null when Hypixel did not report it.</summary>
        public double? Experience { get; set; }
    }

    public class MappingConstants
    {
        public static Dictionary<int, int> HotMexpToLevel = new(){
            {1, 0},
            {2, 3000},
            {3, 9000},
            {4, 25000},
            {5, 60000},
            {6, 100000},
            {7, 150000},
            {8, 210000},
            {9, 290000},
            {10, 400000},
        };

        public static Dictionary<int, float> QuickForgeToPercent = new(){
            {1, 0.895f},
            {2, 0.89f},
            {3, 0.885f},
            {4, 0.88f},
            {5, 0.875f},
            {6, 0.87f},
            {7, 0.865f},
            {8, 0.86f},
            {9, 0.855f},
            {10, 0.85f},
            {11, 0.845f},
            {12, 0.84f},
            {13, 0.835f},
            {14, 0.83f},
            {15, 0.825f},
            {16, 0.82f},
            {17, 0.815f},
            {18, 0.81f},
            {19, 0.805f},
            {20, 0.7f}
        };
    }
}