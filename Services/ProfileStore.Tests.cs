using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Cassandra;
using Coflnet.Sky.Proxy.Client.Api;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Sky.PlayerInfo.Controllers;

namespace Sky.PlayerInfo.Service;

public class ProfileStoreTests
{
    private const string New = ProfileStore.TableName;
    private const string Legacy = ProfileStore.LegacyTableName;
    private const int DefaultTtl = 90 * 24 * 60 * 60;
    private readonly Guid player = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private readonly Guid mate = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private readonly Guid profile = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private readonly Dictionary<string, string> settings = new();
    private FakeProfileTables db = null!;
    private Mock<IProxyApi> proxy = null!;

    private static DateTimeOffset Now => DateTimeOffset.UtcNow;

    [SetUp]
    public void Setup()
    {
        settings.Clear();
        db = new FakeProfileTables();
        proxy = new Mock<IProxyApi>();
        HypixelAnswers("""{"success":true,"profiles":null}""");
    }

    [TearDown]
    public void Cleanup() => db.Dispose();

    [Test]
    public async Task RowInBothTablesIsServedFromTheNewOneWithoutAWrite()
    {
        var lastChange = Now.AddDays(-3);
        db.Put(New, profile, player, "new", lastChange, Now);
        db.Put(Legacy, profile, player, "old", lastChange, Now);

        (await Cache().GetProfileJson(player, profile)).Should().Be("new");

        db.ProfileWrites.Should().BeEmpty();
    }

    [Test]
    public async Task LegacyRowIsServedCountedAndCopied()
    {
        var lastChange = Now.AddDays(-400);
        db.Put(Legacy, profile, player, "old", lastChange, lastChange);
        var before = Count("sky_profiles_stored_reads_total{table=\"legacy\"}");
        var cache = Cache();

        (await cache.GetProfileJson(player, profile)).Should().Be("old");
        (await cache.GetProfileJson(player, profile)).Should().Be("old");

        var copy = db.ProfileWrites.Should().ContainSingle("the second read finds the copy").Subject;
        copy.Cql.Should().StartWith($"INSERT INTO {New} ").And.EndWith("USING TTL ? AND TIMESTAMP ?");
        TtlAndTimestamp(copy.Values).Should().Be((DefaultTtl, 0L), "a copy must lose against a refresh at the same time");
        Count("sky_profiles_stored_reads_total{table=\"legacy\"}").Should().Be(before + 1);
    }

    [Test]
    public async Task LegacyRowReplacedByARefreshIsNeitherCountedNorCopied()
    {
        db.Put(Legacy, profile, player, "old", Now.AddDays(-400), Now.AddDays(-400));
        HypixelAnswers(Profiles(profile, Member(5)));
        var before = Count("sky_profiles_stored_reads_total{table=\"legacy\"}");

        (await Cache().GetProfileJson(player, profile, Now)).Should().Contain("\"level\":5");

        db.ProfileWrites.SelectMany(i => i.Values).Should().NotContain("old");
        Count("sky_profiles_stored_reads_total{table=\"legacy\"}").Should().Be(before);
    }

    [Test]
    public async Task NewerLegacyRowWinsAfterARollback()
    {
        db.Put(New, profile, player, "before the rollback", Now.AddDays(-5), Now.AddDays(-5));
        db.Put(Legacy, profile, player, "during the rollback", Now.AddDays(-1), Now.AddDays(-1));

        (await Cache().GetProfileJson(player, profile)).Should().Be("during the rollback");

        db.Newest(New, profile, player).Should().Be("during the rollback");
    }

    [Test]
    public async Task LegacyTableIsNeverTouchedWhenSwitchedOff()
    {
        settings["PROFILE_CACHE:READ_LEGACY_TABLE"] = "false";
        db.Put(Legacy, profile, player, "old", Now, Now);
        var cache = Cache();
        (await cache.GetProfileJson(player, profile)).Should().BeNull();
        (await cache.GetProfileJson(Guid.Empty, profile)).Should().BeNull();
        HypixelAnswers(Profiles(profile, Member(5)));
        (await cache.GetProfileJson(player, Guid.Empty)).Should().Contain("\"level\":5");
        await cache.GetActiveProfile(player.ToString());

        db.Executed.Select(e => e.Cql).Concat(db.Schema).Should().NotContain(cql => cql.Contains(Legacy));
    }

    [Test]
    public async Task LegacyTableIsNeverCreatedOrWritten()
    {
        HypixelAnswers(Profiles(profile, Member(5)));

        await Cache().GetProfileJson(player, profile);

        db.Schema.Should().NotContain(cql => cql.Contains(Legacy));
        db.Executed.Where(e => e.Cql.Contains(Legacy)).Should().OnlyContain(e => e.Cql.StartsWith("SELECT"));
    }

    [TestCase(14, false)]
    [TestCase(16, true)]
    public async Task UnchangedRowInUseIsRenewedOnlyWhenDue(int daysSinceSave, bool renewed)
    {
        var savedAt = Now.AddDays(-daysSinceSave);
        db.Put(New, profile, player, "same", savedAt, savedAt);
        var cache = Cache();

        (await cache.GetProfileJson(player, profile)).Should().Be("same");
        (await cache.GetProfileJson(player, profile)).Should().Be("same");

        db.ProfileWrites.Should().HaveCount(renewed ? 1 : 0, "a renewed row is not due again");
        if (!renewed)
            return;
        TtlAndTimestamp(db.ProfileWrites.Single().Values).Should()
            .Be((DefaultTtl, FakeProfileTables.Micros(savedAt.AddMilliseconds(1))), "it must replace the stored row but lose against a refresh");
    }

    [Test]
    public async Task SharedPartIsKeptTogetherWithAMember([Values(New, Legacy)] string table)
    {
        db.Put(table, profile, player, "member", Now.AddDays(-80), Now.AddDays(-80));
        db.Put(table, profile, Guid.Empty, "shared", Now.AddDays(-80), Now.AddDays(-80));
        var cache = Cache();

        await cache.GetProfileJson(player, profile);

        db.ProfileWrites.Should().HaveCount(2).And.OnlyContain(w => TtlAndTimestamp(w.Values).Ttl == DefaultTtl);
        db.Newest(New, profile, Guid.Empty).Should().Be("shared");
        db.SavedAt(New, profile, Guid.Empty).Should().BeCloseTo(Now, TimeSpan.FromMinutes(1));
    }

    [TestCase(1, 20, "shared")]
    [TestCase(20, 1, "member")]
    public async Task MemberAndSharedPartAreRenewedByTheirOwnAge(int memberDays, int sharedDays, string renewed)
    {
        db.Put(New, profile, player, "member", Now.AddDays(-memberDays), Now.AddDays(-memberDays));
        db.Put(New, profile, Guid.Empty, "shared", Now.AddDays(-sharedDays), Now.AddDays(-sharedDays));

        await Cache().GetProfileJson(player, profile);

        db.ProfileWrites.Should().ContainSingle().Which.Values.Should().Contain(renewed);
    }

    [Test]
    public async Task FailedSharedRenewalIsRetriedOnTheNextRead()
    {
        db.Put(New, profile, player, "member", Now, Now);
        db.Put(New, profile, Guid.Empty, "shared", Now.AddDays(-20), Now.AddDays(-20));
        var cache = Cache();
        db.Failure = cql => cql.StartsWith("INSERT") ? new TimeoutException() : null;
        (await cache.GetProfileJson(player, profile)).Should().Be("member");
        db.Failure = _ => null;

        await cache.GetProfileJson(player, profile);

        db.SavedAt(New, profile, Guid.Empty).Should().BeCloseTo(Now, TimeSpan.FromMinutes(1));
    }

    [Test]
    public async Task TwoMembersRenewTheSharedPartOnce()
    {
        foreach (var part in new[] { player, mate, Guid.Empty })
            db.Put(New, profile, part, "data", Now.AddDays(-20), Now.AddDays(-20));
        var cache = Cache();

        await cache.GetProfileJson(player, profile);
        await cache.GetProfileJson(mate, profile);

        db.ProfileWrites.Where(w => w.Values.Contains(Guid.Empty)).Should().ContainSingle();
    }

    [TestCase(",\"members\":{}")]
    [TestCase(",\"members\":null")]
    [TestCase(",\"members\":{\"11111111111111111111111111111111\":{}}")]
    [TestCase("")]
    public async Task ProfileWithoutUsableMembersWritesNothing(string members)
    {
        db.Put(New, profile, player, "stored", Now.AddDays(-1), Now.AddDays(-1));
        db.Put(New, profile, Guid.Empty, "shared", Now.AddDays(-1), Now.AddDays(-1));
        HypixelAnswers($$"""{"success":true,"profiles":[{"profile_id":"{{profile}}","selected":true{{members}}}]}""");

        (await Cache().GetProfileJson(player, profile, Now)).Should().Be("stored");

        db.Executed.Should().OnlyContain(e => e.Cql.StartsWith("SELECT"));
    }

    [Test]
    public async Task VersionAndDeleteOfTheOlderOnesAreOneBatch()
    {
        HypixelAnswers(Profiles(profile, Member(5)));

        await Cache().GetProfileJson(player, profile);

        db.Batches.Should().HaveCount(3).And.OnlyContain(b => b.BatchType == BatchType.Unlogged && b.ConsistencyLevel == null);
        db.ProfileWrites.Should().HaveCount(6);
        foreach (var pair in db.ProfileWrites.Chunk(2))
        {
            pair[0].Cql.Should().StartWith("INSERT");
            pair[1].Cql.Should().StartWith("DELETE").And.Contain("USING TIMESTAMP ?");
            pair[1].Values[0].Should().Be(TtlAndTimestamp(pair[0].Values).Timestamp);
        }
    }

    [Test]
    public void MissingSharedPartIsAMissingProfile()
    {
        var controller = new ProfileController(NullLogger<ProfileController>.Instance, null!, Cache())
        {
            ControllerContext = new() { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
        };

        Assert.ThrowsAsync<ProfileNotFoundException>(() => controller.GetProfile(Guid.Empty.ToString(), profile.ToString()));
    }

    [Test]
    public async Task LastKnownProfileIsKeptWhenHypixelFailsOrNoLongerListsIt([Values] bool hypixelFails)
    {
        db.Put(New, profile, player, "last known", Now.AddDays(-80), Now.AddDays(-80));
        if (hypixelFails)
            proxy.Setup(p => p.ProxyHypixelGetAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException());
        else
            HypixelAnswers(Profiles(Guid.NewGuid(), Member(5)));

        (await Cache().GetProfileJson(player, profile, Now)).Should().Be("last known");

        db.SavedAt(New, profile, player).Should().BeCloseTo(Now, TimeSpan.FromMinutes(1));
    }

    [Test]
    public async Task ResponseWithAnOlderLastChangeDoesNotReplaceTheStoredVersion([Values(New, Legacy)] string table)
    {
        var better = Now.AddHours(-4);
        foreach (var part in new[] { player, mate, Guid.Empty })
            db.Put(table, profile, part, "better", better, better);
        HypixelAnswers(Profiles(profile, Member(5, better.AddHours(-1))));
        var cache = Cache();

        (await cache.GetProfileJson(player, profile, Now)).Should().Be("better");

        (await cache.GetProfileJson(mate, profile)).Should().Be("better");
        (await cache.GetProfileJson(Guid.Empty, profile)).Should().Be("better");
    }

    [Test]
    public async Task NewerVersionRemovesTheOlderOnes()
    {
        db.Put(New, profile, player, "older", Now.AddDays(-2), Now.AddDays(-2));
        db.Put(New, profile, player, "old", Now.AddDays(-1), Now.AddDays(-1));
        HypixelAnswers(Profiles(profile, Member(5, Now.AddMinutes(-1))));

        await Cache().GetProfileJson(player, profile, Now);

        db.Versions(New, profile, player).Should().ContainSingle().Which.Should().Contain("\"level\":5");
    }

    [Test]
    public async Task ChangedDataWithTheSameLastChangeReplacesTheStoredVersion()
    {
        var lastChange = Now.AddHours(-1);
        var cache = Cache();
        HypixelAnswers(Profiles(profile, Member(9, lastChange)));
        await cache.GetProfileJson(player, profile, Now);
        HypixelAnswers(Profiles(profile, Member(5, lastChange)));

        (await cache.GetProfileJson(player, profile, Now)).Should().Contain("\"level\":5");

        db.Newest(New, profile, player).Should().Contain("\"level\":5");
    }

    [Test]
    public async Task StalledOlderResponseDoesNotReplaceALaterOne([Values] bool sameLastChange)
    {
        var lastChange = Now.AddHours(-1);
        var stalled = new TaskCompletionSource<string>();
        proxy.SetupSequence(p => p.ProxyHypixelGetAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(stalled.Task)
            .ReturnsAsync(Profiles(profile, Member(6, lastChange)));
        var cache = Cache();
        var first = cache.GetProfileJson(player, profile, Now);
        SpinWait.SpinUntil(() => proxy.Invocations.Count == 1, TimeSpan.FromSeconds(5)).Should().BeTrue();
        await Task.Delay(5);
        await cache.GetProfileJson(player, profile, Now);

        stalled.SetResult(Profiles(profile, Member(5, sameLastChange ? lastChange : lastChange.AddMinutes(-1))));

        (await first).Should().Contain("\"level\":6", "the later answer is the winning version");
        db.Newest(New, profile, player).Should().Contain("\"level\":6");
    }

    [Test]
    public async Task LastChangeInTheFutureDoesNotBlockUpdates()
    {
        db.Put(Legacy, profile, player, "future", Now.AddDays(2), Now.AddDays(-1));
        HypixelAnswers(Profiles(profile, Member(5, Now.AddDays(3))));
        var cache = Cache();
        (await cache.GetProfileJson(player, profile, Now)).Should().Contain("\"level\":5");
        HypixelAnswers(Profiles(profile, Member(6)));

        (await cache.GetProfileJson(player, profile, Now)).Should().Contain("\"level\":6");

        db.Versions(New, profile, player).Should().ContainSingle();
    }

    [TestCase("null")]
    [TestCase("{}")]
    public async Task MemberWithoutDataIsNotStored(string member)
    {
        db.Put(New, profile, player, "stored", Now.AddDays(-100), Now.AddDays(-1));
        HypixelAnswers(Profiles(profile, member));

        (await Cache().GetProfileJson(player, profile, Now)).Should().Be("stored");

        db.Versions(New, profile, player).Should().Equal("stored");
        db.Newest(New, profile, mate).Should().Contain("\"level\":7", "the other members are still refreshed");
    }

    [Test]
    public async Task ErasedProfileCanBeStoredAgainButNotByARenewal()
    {
        db.Put(New, profile, player, "erased", Now.AddDays(-20), Now.AddDays(-20));
        db.Erase(New, profile, player);
        db.Write(New, profile, player, "renewal in flight", Now.AddDays(-20), Now, Now.AddDays(-20).AddMilliseconds(1));
        db.Newest(New, profile, player).Should().BeNull();
        await Task.Delay(5);
        HypixelAnswers(Profiles(profile, Member(5, Now.AddDays(-20))));

        await Cache().GetProfileJson(player, profile);

        db.Newest(New, profile, player).Should().Contain("\"level\":5");
    }

    [Test]
    public async Task EveryProfileInsertOfARefreshHasTheConfiguredTtl()
    {
        settings["PROFILE_CACHE:TTL_DAYS"] = "30";
        HypixelAnswers(Profiles(profile, Member(5)));

        (await Cache().GetProfileJson(player, profile)).Should().Contain("\"level\":5");

        var inserts = db.ProfileWrites.Where(w => w.Cql.StartsWith("INSERT")).ToList();
        inserts.Should().HaveCount(3, "both members and the shared part are stored");
        inserts.Should().OnlyContain(i => i.Cql.Contains(New) && i.Cql.EndsWith("USING TTL ? AND TIMESTAMP ?"));
        foreach (var (_, values) in inserts)
        {
            var (ttl, timestamp) = TtlAndTimestamp(values);
            ttl.Should().Be(30 * 24 * 60 * 60);
            timestamp.Should().BeCloseTo(FakeProfileTables.Micros(Now), 60_000_000);
        }
        db.Schema.Should().ContainSingle(cql => cql.Contains(New)).Which.Should().Contain("default_time_to_live = 2592000 ");
    }

    [TestCase(null)]
    [TestCase("0")]
    [TestCase("-1")]
    [TestCase("9999")]
    public void TableDefaultTtlIsNinetyDaysWithoutAValidSetting(string? days)
    {
        if (days != null)
            settings["PROFILE_CACHE:TTL_DAYS"] = days;

        Cache();

        db.Schema.Should().ContainSingle(cql => cql.Contains(New)).Which.Should().StartWith("CREATE TABLE IF NOT EXISTS ")
            .And.Contain("PRIMARY KEY (ProfileId, Part, LastChange)").And.Contain("CLUSTERING ORDER BY (Part DESC, LastChange DESC)")
            .And.Contain("default_time_to_live = 7776000 ").And.Contain("gc_grace_seconds = 864000 ").And.Contain("LeveledCompactionStrategy");
    }

    [Test]
    public async Task UnusableNewTableStillAnswersFromHypixel()
    {
        db.Failure = cql => cql.Contains(New) ? new InvalidQueryException("unconfigured table") : null;
        HypixelAnswers(Profiles(profile, Member(5)));
        var failed = Count("sky_profiles_stored_writes_total{result=\"failed\"}");

        (await Cache().GetProfileJson(player, profile)).Should().Contain("\"level\":5");

        Count("sky_profiles_stored_writes_total{result=\"failed\"}").Should().BeGreaterThan(failed);
    }

    [Test]
    public async Task RefusedCreateOfExistingTablesDoesNotStopTheService()
    {
        db.RefuseDriverCreates();
        db.Put(New, profile, player, "stored", Now, Now);

        (await Cache().GetProfileJson(player, profile)).Should().Be("stored");
    }

    [Test]
    public async Task DroppedLegacyTableReadsAsEmpty()
    {
        db.Failure = cql => cql.Contains(Legacy) ? new InvalidQueryException("unconfigured table") : null;

        (await Cache().GetProfileJson(player, profile)).Should().BeNull();
    }

    [Test]
    public async Task FailedCopyStillServesTheProfile()
    {
        db.Put(Legacy, profile, player, "old", Now, Now);
        db.Failure = cql => cql.StartsWith("INSERT") ? new TimeoutException() : null;

        (await Cache().GetProfileJson(player, profile)).Should().Be("old");
    }

    [Test]
    public void TemporaryDatabaseErrorIsNotTreatedAsAMissingProfile()
    {
        db.Failure = cql => cql.StartsWith("SELECT") ? new TimeoutException() : null;

        Assert.ThrowsAsync<TimeoutException>(() => Cache().GetProfileJson(player, profile));
    }

    private CacheService Cache() => new(new ConfigurationBuilder().AddInMemoryCollection(settings!).Build(), proxy.Object, db.Session.Object);

    private static string Member(int level, DateTimeOffset? lastChange = null) =>
        $$"""{"level":{{level}},"last_save":{{(lastChange ?? Now).ToUnixTimeMilliseconds()}}}""";

    private string Profiles(Guid id, string member) =>
        $$"""{"success":true,"profiles":[{"profile_id":"{{id}}","selected":true,"members":{"{{player:n}}":{{member}},"{{mate:n}}":{"level":7} } }]}""";

    private void HypixelAnswers(string json) =>
        proxy.Setup(p => p.ProxyHypixelGetAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(json);

    private static (int Ttl, long Timestamp) TtlAndTimestamp(object[] values) => ((int)values[^2], (long)values[^1]);

    private static double Count(string metric)
    {
        using var stream = new System.IO.MemoryStream();
        Prometheus.Metrics.DefaultRegistry.CollectAndExportAsTextAsync(stream).GetAwaiter().GetResult();
        var line = System.Text.Encoding.UTF8.GetString(stream.ToArray()).Split('\n').FirstOrDefault(l => l.StartsWith(metric + " "));
        return line == null ? 0 : double.Parse(line.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
    }
}
