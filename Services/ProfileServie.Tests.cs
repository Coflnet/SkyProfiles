using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Text.Json;
using AwesomeAssertions;
using Coflnet.Sky.PlayerInfo.Models.Hypixel;
using NUnit.Framework;

namespace Sky.PlayerInfo.Service;

public class ProfileServieHotMTests
{
    [TestCase(null, 1)]
    [TestCase(0d, 1)]
    [TestCase(2999d, 1)]
    [TestCase(3000d, 2)]
    [TestCase(11999d, 2)]
    [TestCase(12000d, 3)]
    [TestCase(96999d, 4)]
    [TestCase(97000d, 5)]
    [TestCase(132494d, 5)]
    [TestCase(196999d, 5)]
    [TestCase(197000d, 6)]
    [TestCase(1_246_999d, 9)]
    [TestCase(1_247_000d, 10)]
    [TestCase(99_000_000d, 10)]
    public void LevelFromExperience(double? xp, int expected)
    {
        ProfileServie.GetHotMLevel(xp).Should().Be(expected);
    }

    private static int LevelOf(string json) => ProfileServie.GetHotMLevel(JsonSerializer.Deserialize<Member>(json));

    [Test]
    public void ReadsSkillTreeExperience()
    {
        LevelOf("""{"skill_tree":{"experience":{"mining":132494.0,"foraging":547000.0}},"mining_core":{"tokens":0}}""").Should().Be(5);
    }

    [Test]
    public void FallsBackToLegacyMiningCore()
    {
        LevelOf("""{"mining_core":{"experience":132494.0}}""").Should().Be(5);
    }

    [Test]
    public void PrefersSkillTreeOverMiningCore()
    {
        LevelOf("""{"skill_tree":{"experience":{"mining":132494.0}},"mining_core":{"experience":3000.0}}""").Should().Be(5);
    }

    [Test]
    public void MissingDataIsLevelOne()
    {
        LevelOf("{}").Should().Be(1);
        LevelOf("""{"skill_tree":{"experience":{"foraging":5.0}}}""").Should().Be(1);
    }
}

public class ProfileServieProfilesTests
{
    [Test]
    public void ReadsCurrentInventoryLocations()
    {
        var member = JsonSerializer.Deserialize<Member>("""
            {
              "inventory": { "bag_contents": { "sacks_bag": { "type": 0, "data": "sacks" } } },
              "shards": { "owned": [{ "type": "PEST", "amount_owned": 3 }] },
              "shared_inventory": { "carnival_mask_inventory_contents": { "type": 0, "data": "masks" } },
              "loadout": { "armor": { "1": { "HELMET": { "data": "helmet" } }, "equipped_set": 2 } }
            }
            """);

        var profile = JsonSerializer.SerializeToElement(member);
        var bags = profile.GetProperty("inventory").GetProperty("bag_contents");
        bags.GetProperty("sacks_bag").GetProperty("data").GetString().Should().Be("sacks");
        var masks = profile.GetProperty("shared_inventory").GetProperty("carnival_mask_inventory_contents");
        masks.GetProperty("data").GetString().Should().Be("masks");
        profile.GetProperty("shards").GetProperty("owned")[0].GetProperty("amount_owned").GetInt32().Should().Be(3);
        var armor = profile.GetProperty("loadout").GetProperty("armor");
        armor.GetProperty("1").GetProperty("HELMET").GetProperty("data").GetString().Should().Be("helmet");
    }

    [Test]
    public void PlayerWithoutSkyblockStatsHasNoProfiles()
    {
        ProfileServie.BuildProfileRoot(null).Profiles.Should().BeEmpty();
        ProfileServie.BuildProfileRoot(new()).Profiles.Should().BeEmpty();
        ProfileServie.BuildProfileRoot(new() { stats = new() }).Profiles.Should().BeEmpty();
        ProfileServie.BuildProfileRoot(new() { stats = new() { SkyBlock = new() } }).Profiles.Should().BeEmpty();
    }

    [Test]
    public void MapsCuteNameToProfileId()
    {
        var player = JsonSerializer.Deserialize<Coflnet.Sky.PlayerInfo.Models.HypixelProfile.Player>(
            """{"stats":{"SkyBlock":{"profiles":{"a":{"profile_id":"abc","cute_name":"Apple"},"b":{"profile_id":"def","cute_name":"Apple"}}}}}""");
        var root = ProfileServie.BuildProfileRoot(player);
        root.Profiles.Should().ContainKey("Apple");
    }
}

public class ProfileServieGardenTests
{
    [Test]
    public void ReadsGardenExperience()
    {
        ProfileServie.ParseGarden("""{"success":true,"garden":{"garden_experience":1234.5,"commission_data":{}}}""")
            .Experience.Should().Be(1234.5);
    }

    [TestCase("""{"success":true}""")]
    [TestCase("""{"garden":{"garden_experience":"many"}}""")]
    [TestCase("""{"garden":5}""")]
    [TestCase("[]")]
    [TestCase("")]
    public void MissingOrMistypedExperienceIsUnknown(string json)
    {
        ProfileServie.ParseGarden(json).Experience.Should().BeNull();
    }
}

public class ProfileServieGardenCacheTests
{
    private const string Player = "11111111111111111111111111111111";
    private const string Profile = "22222222-2222-2222-2222-222222222222";

    private sealed class MemoryCache : IDistributedCache
    {
        public readonly Dictionary<string, (byte[] Data, TimeSpan? Ttl)> Entries = new();
        public byte[] Get(string key) => Entries.TryGetValue(key, out var e) ? e.Data : null;
        public Task<byte[]> GetAsync(string key, System.Threading.CancellationToken token = default) => Task.FromResult(Get(key));
        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => Entries[key] = (value, options.AbsoluteExpirationRelativeToNow);
        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, System.Threading.CancellationToken token = default)
        {
            Set(key, value, options);
            return Task.CompletedTask;
        }
        public void Refresh(string key) { }
        public Task RefreshAsync(string key, System.Threading.CancellationToken token = default) => Task.CompletedTask;
        public void Remove(string key) => Entries.Remove(key);
        public Task RemoveAsync(string key, System.Threading.CancellationToken token = default) => Task.CompletedTask;
    }

    private static (ProfileServie Service, MemoryCache Cache, int[] Calls) Create(Func<Guid, Task<string>> fetch)
    {
        var config = new Mock<IConfiguration>();
        config.SetupGet(c => c[It.IsAny<string>()]).Returns("http://localhost:1");
        var cache = new MemoryCache();
        var calls = new int[1];
        var service = new ProfileServie(cache, config.Object, null, null)
        {
            GardenFetcher = profile => { calls[0]++; return fetch(profile); }
        };
        return (service, cache, calls);
    }

    [Test]
    public async Task SuccessIsCachedForTheFullLifetime()
    {
        var (service, cache, calls) = Create(_ => Task.FromResult("""{"garden":{"garden_experience":500}}"""));

        (await service.GetGardenData(Player, Profile)).Experience.Should().Be(500);
        (await service.GetGardenData(Player, Profile)).Experience.Should().Be(500);

        calls[0].Should().Be(1);
        cache.Entries.Values.Should().ContainSingle().Which.Ttl.Should().Be(ProfileServie.MaxCacheAge);
    }

    [TestCase("proxy")]
    [TestCase("api429")]
    [TestCase("api0")]
    [TestCase("emptyBody")]
    [TestCase("unsuccessful")]
    [TestCase("invalid")]
    public async Task FailedReadIsEmptyAndCachedBriefly(string failure)
    {
        var (service, cache, calls) = Create(_ => failure switch
        {
            "proxy" => throw new System.Net.Http.HttpRequestException("down"),
            "api429" => throw new Coflnet.Sky.Proxy.Client.Client.ApiException(429, "too many requests"),
            "api0" => throw new Coflnet.Sky.Proxy.Client.Client.ApiException(0, "connection refused"),
            "emptyBody" => throw new IndexOutOfRangeException(),
            "unsuccessful" => throw new InvalidOperationException("Hypixel profile refresh was unsuccessful"),
            _ => Task.FromException<string>(new JsonException("bad"))
        });

        (await service.GetGardenData(Player, Profile)).Experience.Should().BeNull();
        (await service.GetGardenData(Player, Profile)).Experience.Should().BeNull();

        calls[0].Should().Be(1);
        cache.Entries.Values.Should().ContainSingle().Which.Ttl.Should().Be(ProfileServie.GardenFailureTtl);
    }

    private static (ProfileServie Service, MemoryCache Cache, int[] Lookups) CreateWithLookup(Func<string, Task<string?>> lookup)
    {
        var (service, cache, _) = Create(_ => Task.FromResult("""{"garden":{"garden_experience":5}}"""));
        var lookups = new int[1];
        service.ActiveProfileLookup = id => { lookups[0]++; return lookup(id); };
        return (service, cache, lookups);
    }

    [Test]
    public async Task CurrentWithoutActiveProfileIsNullAndCachedBriefly()
    {
        var (service, cache, lookups) = CreateWithLookup(_ => Task.FromResult<string?>(null));

        (await service.GetGardenData(Player, "current")).Should().BeNull();
        (await service.GetGardenData(Player, "current")).Should().BeNull();

        lookups[0].Should().Be(1);
        cache.Entries.Values.Should().ContainSingle().Which.Ttl.Should().Be(ProfileServie.GardenFailureTtl);
    }

    [Test]
    public async Task FailingActiveProfileLookupIsNull()
    {
        var (service, _, _) = CreateWithLookup(_ => throw new NullReferenceException());

        (await service.GetGardenData(Player, "current")).Should().BeNull();
    }

    [Test]
    public async Task BadExplicitProfileDoesNotPoisonCurrent()
    {
        var (service, _, _) = CreateWithLookup(_ => Task.FromResult<string?>(Profile));

        (await service.GetGardenData(Player, "nope")).Should().BeNull();
        (await service.GetGardenData(Player, "current")).Experience.Should().Be(5);
    }

    [Test]
    public async Task NullActiveProfileNeverReachesTheCaches()
    {
        var (service, cache, _) = CreateWithLookup(_ => Task.FromResult<string?>(null));

        Func<Task> forge = () => service.GetForgeData(Player, "current");
        Func<Task> slayers = () => service.GetSlayer(Player, "");
        Func<Task> collections = () => service.GetCollections(Player, "current");

        await forge.Should().ThrowAsync<ProfileNotFoundException>();
        await slayers.Should().ThrowAsync<ProfileNotFoundException>();
        await collections.Should().ThrowAsync<ProfileNotFoundException>();
        cache.Entries.Should().BeEmpty();
    }

    [Test]
    public void FilterMapsProfileNotFoundTo404()
    {
        var context = new Microsoft.AspNetCore.Mvc.Filters.ExceptionContext(
            new Microsoft.AspNetCore.Mvc.ActionContext(new Microsoft.AspNetCore.Http.DefaultHttpContext(), new Microsoft.AspNetCore.Routing.RouteData(),
                new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()), [])
        { Exception = new ProfileNotFoundException(Player) };

        new ProfileNotFoundFilter().OnException(context);

        context.Result.Should().BeOfType<NotFoundObjectResult>();
        context.ExceptionHandled.Should().BeTrue();
    }

    [Test]
    public async Task UnresolvableProfileIsNull()
    {
        var (service, _, calls) = Create(_ => Task.FromResult("{}"));

        (await service.GetGardenData(Player, "not-a-guid")).Should().BeNull();
        calls[0].Should().Be(0);
    }

    [Test]
    public async Task ControllerRejectsNonUuidUser()
    {
        var (service, _, _) = Create(_ => Task.FromResult("{}"));
        var controller = new Sky.PlayerInfo.Controllers.ProfileController(NullLogger<Sky.PlayerInfo.Controllers.ProfileController>.Instance, service, null);

        var result = await controller.GetProfileGarden("Ekwav", Profile);

        result.Result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Test]
    public async Task ControllerReturnsNotFoundWithoutProfile()
    {
        var (service, _, _) = Create(_ => Task.FromResult("{}"));
        var controller = new Sky.PlayerInfo.Controllers.ProfileController(NullLogger<Sky.PlayerInfo.Controllers.ProfileController>.Instance, service, null);

        var result = await controller.GetProfileGarden(Player, "nope");

        result.Result.Should().BeOfType<NotFoundObjectResult>();
    }
}
