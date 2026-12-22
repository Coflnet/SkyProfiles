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
using Moq;
using NUnit.Framework;

namespace Sky.PlayerInfo.Service;

public class ProfileStoreTests
{
    private const string New = ProfileStore.TableName;
    private const string Legacy = ProfileStore.LegacyTableName;
    private const int DefaultTtl = 90 * 24 * 60 * 60;
    private readonly Guid player = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private readonly Guid mate = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private readonly Guid profile = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private readonly Dictionary<string, Dictionary<string, object>> rows = new();
    private readonly List<(string Cql, object[] Values)> executed = new();
    private readonly List<string> schema = new();
    private readonly Dictionary<string, string> settings = new();
    private Func<string, Exception?> failure = _ => null;
    private Cluster cluster = null!;
    private Mock<ISession> session = null!;
    private Mock<IProxyApi> proxy = null!;

    private IEnumerable<(string Cql, object[] Values)> ProfileInserts => executed.Where(e => e.Cql.StartsWith("INSERT") && e.Cql.Contains("skyblock_profiles"));

    [SetUp]
    public void Setup()
    {
        rows.Clear();
        executed.Clear();
        schema.Clear();
        settings.Clear();
        failure = _ => null;
        cluster = Cluster.Builder().AddContactPoint("127.0.0.1").Build();
        proxy = new Mock<IProxyApi>();
        HypixelAnswers("""{"success":true,"profiles":null}""");
        session = CreateSession();
    }

    [TearDown]
    public void Cleanup() => cluster.Dispose();

    [Test]
    public async Task NewTableIsReadFirst()
    {
        rows[New] = Row("new", DateTimeOffset.UtcNow);
        rows[Legacy] = Row("old", DateTimeOffset.UtcNow);

        (await Cache().GetProfileJson(player, profile)).Should().Be("new");

        executed.Should().ContainSingle().Which.Cql.Should().Contain(New);
    }

    [Test]
    public async Task LegacyRowIsServedCountedAndCopied()
    {
        rows[Legacy] = Row("old", DateTimeOffset.UtcNow.AddDays(-400));
        var before = LegacyReads();

        (await Cache().GetProfileJson(player, profile)).Should().Be("old");

        var (cql, values) = ProfileInserts.Should().ContainSingle().Subject;
        cql.Should().Contain(New).And.EndWith("USING TTL ? AND TIMESTAMP ?");
        values.Should().Contain(["old", player, profile]);
        TtlAndTimestamp(values).Should().Be((DefaultTtl, 0L), "a copy must lose against a refresh at the same time");
        LegacyReads().Should().Be(before + 1);
    }

    [Test]
    public async Task LegacyRowReplacedByARefreshIsNeitherCountedNorCopied()
    {
        rows[Legacy] = Row("old", DateTimeOffset.UtcNow.AddDays(-400));
        HypixelAnswers(Profiles(profile));
        var before = LegacyReads();

        (await Cache().GetProfileJson(player, profile, DateTimeOffset.UtcNow)).Should().Contain("\"level\":5");

        ProfileInserts.SelectMany(i => i.Values).Should().NotContain("old");
        LegacyReads().Should().Be(before);
    }

    [Test]
    public async Task LegacyTableIsNeverTouchedWhenSwitchedOff()
    {
        settings["PROFILE_CACHE:READ_LEGACY_TABLE"] = "false";
        rows[Legacy] = Row("old", DateTimeOffset.UtcNow);
        var cache = Cache();
        (await cache.GetProfileJson(player, profile)).Should().BeNull();
        (await cache.GetProfileJson(Guid.Empty, profile)).Should().BeNull();
        HypixelAnswers(Profiles(profile));
        (await cache.GetProfileJson(player, Guid.Empty)).Should().Contain("\"level\":5");
        await cache.GetActiveProfile(player.ToString());

        executed.Select(e => e.Cql).Concat(schema).Should().NotContain(cql => cql.Contains(Legacy));
    }

    [Test]
    public async Task LegacyTableIsNeverCreatedOrWritten()
    {
        HypixelAnswers(Profiles(profile));

        await Cache().GetProfileJson(player, profile);

        schema.Should().NotContain(cql => cql.Contains(Legacy));
        executed.Where(e => e.Cql.Contains(Legacy)).Should().OnlyContain(e => e.Cql.StartsWith("SELECT"));
    }

    [TestCase(14, false)]
    [TestCase(16, true)]
    public async Task UnchangedRowInUseIsRenewedOnlyWhenDue(int daysSinceSave, bool renewed)
    {
        var savedAt = DateTimeOffset.UtcNow.AddDays(-daysSinceSave);
        rows[New] = Row("same", savedAt);

        (await Cache().GetProfileJson(player, profile)).Should().Be("same");

        ProfileInserts.Should().HaveCount(renewed ? 1 : 0);
        if (!renewed)
            return;
        var values = ProfileInserts.Single().Values;
        TtlAndTimestamp(values).Should().Be((DefaultTtl, Micros(savedAt.AddMilliseconds(1))), "it must replace the stored row but lose against a refresh");
        values.OfType<DateTimeOffset>().Should().Contain(d => d > DateTimeOffset.UtcNow.AddMinutes(-1), "the next read must not renew again");
        values.Should().Contain(savedAt, "the time of the last change stays");
    }

    [Test]
    public async Task LastKnownProfileIsKeptWhenHypixelFailsOrNoLongerListsIt([Values] bool hypixelFails)
    {
        rows[New] = Row("last known", DateTimeOffset.UtcNow.AddDays(-80));
        if (hypixelFails)
            proxy.Setup(p => p.ProxyHypixelGetAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException());
        else
            HypixelAnswers(Profiles(Guid.NewGuid()));

        (await Cache().GetProfileJson(player, profile, DateTimeOffset.UtcNow)).Should().Be("last known");

        ProfileInserts.Should().ContainSingle(i => i.Values.Contains("last known"));
    }

    [Test]
    public async Task EveryProfileWriteOfARefreshHasTheConfiguredTtl()
    {
        settings["PROFILE_CACHE:TTL_DAYS"] = "30";
        HypixelAnswers(Profiles(profile));

        (await Cache().GetProfileJson(player, profile)).Should().Contain("\"level\":5");

        ProfileInserts.Should().HaveCount(3, "both members and the shared part are stored");
        ProfileInserts.Should().OnlyContain(i => i.Cql.Contains(New) && i.Cql.EndsWith("USING TTL ? AND TIMESTAMP ?"));
        foreach (var (_, values) in ProfileInserts)
        {
            var (ttl, timestamp) = TtlAndTimestamp(values);
            ttl.Should().Be(30 * 24 * 60 * 60);
            timestamp.Should().BeCloseTo(Micros(DateTimeOffset.UtcNow), 60_000_000);
        }
        schema.Should().ContainSingle(cql => cql.Contains(New)).Which.Should().Contain("default_time_to_live = 2592000 ");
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

        schema.Should().ContainSingle(cql => cql.Contains(New)).Which.Should().StartWith("CREATE TABLE IF NOT EXISTS ")
            .And.Contain("default_time_to_live = 7776000 ").And.Contain("gc_grace_seconds = 864000 ").And.Contain("LeveledCompactionStrategy");
    }

    [Test]
    public async Task UnusableNewTableStillAnswersFromHypixel()
    {
        failure = cql => cql.Contains(New) ? new InvalidQueryException("unconfigured table") : null;
        HypixelAnswers(Profiles(profile));

        (await Cache().GetProfileJson(player, profile)).Should().Contain("\"level\":5");
    }

    [Test]
    public async Task DroppedLegacyTableReadsAsEmpty()
    {
        failure = cql => cql.Contains(Legacy) ? new InvalidQueryException("unconfigured table") : null;

        (await Cache().GetProfileJson(player, profile)).Should().BeNull();
    }

    [Test]
    public async Task FailedCopyStillServesTheProfile()
    {
        rows[Legacy] = Row("old", DateTimeOffset.UtcNow);
        failure = cql => cql.StartsWith("INSERT") ? new TimeoutException() : null;

        (await Cache().GetProfileJson(player, profile)).Should().Be("old");
    }

    [Test]
    public void TemporaryDatabaseErrorIsNotTreatedAsAMissingProfile()
    {
        failure = cql => cql.StartsWith("SELECT") ? new TimeoutException() : null;

        Assert.ThrowsAsync<TimeoutException>(() => Cache().GetProfileJson(player, profile));
    }

    private CacheService Cache() => new(new ConfigurationBuilder().AddInMemoryCollection(settings!).Build(), proxy.Object, session.Object);

    private Dictionary<string, object> Row(string data, DateTimeOffset savedAt) => new()
    {
        ["ProfileId"] = profile, ["Part"] = player, ["Data"] = data, ["SavedAt"] = savedAt, ["LastChange"] = savedAt
    };

    private string Profiles(Guid id) =>
        $$"""{"success":true,"profiles":[{"profile_id":"{{id}}","selected":true,"members":{"{{player:n}}":{"level":5},"{{mate:n}}":{"level":6} } }]}""";

    private void HypixelAnswers(string json) =>
        proxy.Setup(p => p.ProxyHypixelGetAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(json);

    private static (int Ttl, long Timestamp) TtlAndTimestamp(object[] values) => ((int)values[^2], (long)values[^1]);

    private static long Micros(DateTimeOffset time) => (time - DateTimeOffset.UnixEpoch).Ticks / TimeSpan.TicksPerMicrosecond;

    private static double LegacyReads()
    {
        using var stream = new System.IO.MemoryStream();
        Prometheus.Metrics.DefaultRegistry.CollectAndExportAsTextAsync(stream).GetAwaiter().GetResult();
        var line = System.Text.Encoding.UTF8.GetString(stream.ToArray()).Split('\n').FirstOrDefault(l => l.StartsWith("sky_profiles_legacy_reads_total "));
        return line == null ? 0 : double.Parse(line.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
    }

    private Mock<ISession> CreateSession()
    {
        var clusterMock = new Mock<ICluster>();
        clusterMock.SetupGet(c => c.Configuration).Returns(cluster.Configuration);
        // Skip the driver's own schema creation: those tables already exist in the fake session.
        clusterMock.SetupGet(c => c.Metadata).Throws(new AlreadyExistsException("cache_test", "profiles"));
        var mock = new Mock<ISession>();
        mock.SetupGet(s => s.Cluster).Returns(clusterMock.Object);
        mock.SetupGet(s => s.Keyspace).Returns("cache_test");
        mock.Setup(s => s.Execute(It.IsAny<string>())).Returns((string cql) =>
        {
            schema.Add(cql);
            return failure(cql) is { } error ? throw error : new RowSet();
        });
        var bound = new Dictionary<IStatement, (string Cql, object[] Values)>();
        mock.Setup(s => s.PrepareAsync(It.IsAny<string>())).Returns((string cql) =>
        {
            var prepared = new Mock<PreparedStatement>();
            prepared.Setup(p => p.Bind(It.IsAny<object[]>())).Returns((object[] values) =>
            {
                var statement = new BoundStatement();
                bound[statement] = (cql, values);
                return statement;
            });
            return Task.FromResult(prepared.Object);
        });
        mock.Setup(s => s.ExecuteAsync(It.IsAny<IStatement>(), It.IsAny<string>())).Returns((IStatement statement, string _) => Run(bound[statement]));
        return mock;
    }

    private Task<RowSet> Run((string Cql, object[] Values) statement)
    {
        executed.Add(statement);
        if (failure(statement.Cql) is { } error)
            return Task.FromException<RowSet>(error);
        var table = rows.Keys.FirstOrDefault(name => statement.Cql.StartsWith("SELECT") && statement.Cql.Contains(name));
        return Task.FromResult<RowSet>(table == null ? new RowSet() : new CacheServiceTests.CachedRows(rows[table]));
    }
}
