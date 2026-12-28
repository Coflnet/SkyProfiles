using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Cassandra;
using Moq;
using NUnit.Framework;

namespace Sky.PlayerInfo.Service;

public class ProfileHistoryTests
{
    private readonly Guid profile = Guid.NewGuid(), member = Guid.NewGuid();
    private readonly DateTimeOffset now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    private List<object?[]> rows = null!;
    private Dictionary<int, byte[]> blocks = null!;
    private List<SimpleStatement> writes = null!;
    private ProfileHistory history = null!;
    private Dictionary<int, int> revisions = null!;
    private bool changedByOther;
    private object? refreshedAt;

    [SetUp]
    public void Setup()
    {
        rows = new();
        blocks = new();
        writes = new();
        revisions = new();
        changedByOther = false;
        refreshedAt = null;
        AppContext.SetSwitch("System.IO.Compression.UseStrictValidation", true);
        var session = new Mock<ISession>();
        session.Setup(s => s.ExecuteAsync(It.IsAny<IStatement>())).ReturnsAsync((IStatement s) => Answer((SimpleStatement)s));
        history = new ProfileHistory(session.Object);
    }

    private RowSet Answer(SimpleStatement query)
    {
        Assert.That(query.ConsistencyLevel, Is.EqualTo(ConsistencyLevel.Quorum));
        var (cql, values) = (query.QueryString, query.QueryValues);
        if (cql.StartsWith("SELECT part"))
            return new Rows(rows.Select(r => r[..3]));
        if (cql.StartsWith("SELECT lastchange"))
            return new Rows(rows.Select(r => r[1..4]));
        if (cql.StartsWith("SELECT data, writetime"))
            return new Rows(rows.Where(r => r[1]!.Equals(values[2])).Select(r => new[] { r[3], r[4], refreshedAt ?? r[2] }));
        if (cql.StartsWith("SELECT data"))
            return new Rows(blocks.Where(b => values.Length < 3 || b.Key == (int)values[2]).Select(b => new object?[] { b.Value, revisions.GetValueOrDefault(b.Key) }));
        writes.Add(query);
        if (!cql.StartsWith("UPDATE"))
            return new RowSet();
        var quarter = (int)values[4];
        var applied = Equals(values[5], blocks.ContainsKey(quarter) ? revisions.GetValueOrDefault(quarter) : null) && !changedByOther;
        if (applied)
            (blocks[quarter], revisions[quarter]) = ((byte[])values[0], (int)values[1]);
        return new Rows([[applied]]);
    }

    private void AddRow(TimeSpan age, string data, long writeTime = 1)
        => rows.Add(new object?[] { member, now - age, (DateTimeOffset?)(now - age), data, writeTime });

    private static string Gzip(string text)
    {
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.SmallestSize))
            gzip.Write(Encoding.UTF8.GetBytes(text));
        return Convert.ToBase64String(packed.ToArray());
    }

    private static string Unzip(string base64)
    {
        using var gzip = new GZipStream(new MemoryStream(Convert.FromBase64String(base64)), CompressionMode.Decompress);
        return new StreamReader(gzip).ReadToEnd();
    }

    // ends in the middle, but its last bytes look like the right length
    private const string Truncated = "H4sIAAAAAAAE/wEIAPf/BAAAAA==";

    [Test]
    public void RoundTripRestoresEscapedInventoriesAndKeepsBrokenOnesAsText()
    {
        var items = string.Concat(Enumerable.Range(0, 300).Select(i => Guid.NewGuid()));
        var escaped = Gzip(items).Replace("+", "\\u002B").Replace("/", "\\/").Replace("=", "\\u003d");
        var cut = Gzip(items)[..200];
        var json = $"{{\"a\":\"{escaped}\",\"broken\":\"H4sIAAAA\",\"cut\":\"{cut}\",\"sameLength\":\"{Truncated}\",\"name\":\"ä\"}}";

        var block = HistoryBlock.EncodeVerified([HistoryBlock.Parse(now, now, json)]);
        var version = HistoryBlock.Decode(block).Single();

        Assert.That((version.LastChange, version.SavedAt), Is.EqualTo((now, now)));
        Assert.That(version.Pieces.Count(p => p.Gzipped), Is.EqualTo(1));
        using var restored = JsonDocument.Parse(HistoryBlock.ToJson(version));
        Assert.That(Unzip(restored.RootElement.GetProperty("a").GetString()!), Is.EqualTo(items));
        Assert.That(restored.RootElement.GetProperty("broken").GetString(), Is.EqualTo("H4sIAAAA"));
        Assert.That(restored.RootElement.GetProperty("cut").GetString(), Is.EqualTo(cut));
        Assert.That(restored.RootElement.GetProperty("sameLength").GetString(), Is.EqualTo(Truncated));
        Assert.That(restored.RootElement.GetProperty("name").GetString(), Is.EqualTo("ä"));
    }

    [Test]
    public async Task ServedAndFutureRowsStayAndOthersAreDeletedWithTheirWriteTime()
    {
        AddRow(TimeSpan.FromDays(-1), "{\"v\":\"future\"}");
        AddRow(TimeSpan.FromMinutes(-30), "{\"v\":\"served\"}");
        AddRow(TimeSpan.FromDays(1), "{\"v\":\"old\"}", 42);

        await history.Move(profile, true);

        Assert.That(blocks.Values.SelectMany(HistoryBlock.Decode).Select(HistoryBlock.ToJson), Is.EqualTo(new[] { "{\"v\":\"old\"}" }));
        var delete = writes.Single(w => w.QueryString.StartsWith("DELETE"));
        Assert.That(delete.QueryString, Does.Contain("USING TIMESTAMP ?"));
        Assert.That(delete.QueryValues, Is.EqualTo(new object[] { 42L, profile, member, now.AddDays(-1) }));
        Assert.That(writes[0].QueryString, Does.StartWith("UPDATE"));
    }

    [Test]
    public async Task WithoutDeleteOptionRunningAgainMergesIntoTheSameBlock()
    {
        AddRow(TimeSpan.Zero, "{\"v\":3}");
        AddRow(TimeSpan.FromSeconds(2), "{\"v\":2}");
        await history.Move(profile, false);
        var first = blocks.Values.SelectMany(HistoryBlock.Decode).Count();
        AddRow(TimeSpan.FromSeconds(3), "{\"v\":1}");
        await history.Move(profile, false);
        var merged = blocks.Values.ToList();
        await history.Move(profile, false);

        Assert.That(first, Is.EqualTo(1));
        Assert.That(blocks.Values, Is.EqualTo(merged));
        Assert.That(writes, Has.All.Matches<SimpleStatement>(w => w.QueryString.StartsWith("UPDATE")));
        var versions = await history.ReadVersions(profile, member);
        Assert.That(versions.Select(v => v.Data), Is.EqualTo(new[] { "{\"v\":1}", "{\"v\":2}", "{\"v\":3}" }));
    }

    [Test]
    public void FailedComparisonWritesAndDeletesNothing()
    {
        AddRow(TimeSpan.Zero, "{}");
        AddRow(TimeSpan.FromSeconds(1), "{\"v\":\"row\"}");
        var time = now.AddSeconds(-1);
        // the stored version claims the same times with different content
        blocks[time.UtcDateTime.Year * 10 + (time.UtcDateTime.Month + 2) / 3] = HistoryBlock.EncodeVerified([HistoryBlock.Parse(time, time, "{\"v\":\"block\"}")]);

        Assert.ThrowsAsync<AggregateException>(() => history.Move(profile, true));
        Assert.That(writes, Is.Empty);
    }

    [Test]
    public void BlockChangedByAnotherInstanceIsNotReplacedAndNothingDeleted()
    {
        AddRow(TimeSpan.Zero, "{}");
        AddRow(TimeSpan.FromSeconds(1), "{\"v\":1}");
        changedByOther = true;

        Assert.ThrowsAsync<AggregateException>(() => history.Move(profile, true));
        Assert.That(blocks, Is.Empty);
        Assert.That(writes.Single().QueryString, Does.EndWith("IF revision = ?"));
    }

    [Test]
    public async Task RowRefreshedWhileReadingWaitsForTheNextRun()
    {
        AddRow(TimeSpan.Zero, "{}");
        AddRow(TimeSpan.FromSeconds(1), "{\"v\":1}");
        refreshedAt = (DateTimeOffset?)now;

        await history.Move(profile, true);

        Assert.That(writes, Is.Empty);
    }

    [Test]
    public async Task SizeLimitCountsStoredVersionsOnceAndOnlyStopsItsQuarter()
    {
        var normal = ProfileHistory.MaxBlockBytes;
        ProfileHistory.MaxBlockBytes = 20;
        try
        {
            AddRow(TimeSpan.Zero, "{}");
            AddRow(TimeSpan.FromSeconds(1), "{\"v\":\"123456\"}");
            await history.Move(profile, false);
            await history.Move(profile, false);
            AddRow(TimeSpan.FromSeconds(2), "{\"v\":\"abcdef\"}");
            AddRow(TimeSpan.FromDays(200), "{\"v\":\"old\"}");
            Assert.ThrowsAsync<AggregateException>(() => history.Move(profile, false));
        }
        finally
        {
            ProfileHistory.MaxBlockBytes = normal;
        }
        Assert.That(blocks.Values.SelectMany(HistoryBlock.Decode).Select(HistoryBlock.ToJson), Is.EquivalentTo(new[] { "{\"v\":\"123456\"}", "{\"v\":\"old\"}" }));
    }

    [Test]
    public async Task OnlyReadsThatTimedOutAreRepeated()
    {
        AddRow(TimeSpan.Zero, "{}");
        AddRow(TimeSpan.FromDays(1), "{}");
        await history.Move(profile, false);
        var policy = writes.Single().RetryPolicy;
        Assert.That(policy.OnReadTimeout(null, ConsistencyLevel.Quorum, 2, 0, false, 4).DecisionType, Is.EqualTo(RetryDecision.RetryDecisionType.Retry));
        Assert.That(policy.OnReadTimeout(null, ConsistencyLevel.Quorum, 2, 0, false, 5).DecisionType, Is.EqualTo(RetryDecision.RetryDecisionType.Rethrow));
        Assert.That(policy.OnWriteTimeout(null, ConsistencyLevel.Quorum, "CAS", 2, 0, 0).DecisionType, Is.EqualTo(RetryDecision.RetryDecisionType.Rethrow));
    }

    private class Rows : RowSet
    {
        public Rows(IEnumerable<object?[]> values)
        {
            Columns = Array.Empty<CqlColumn>();
            foreach (var value in values)
            {
                var row = new Mock<Row>();
                for (var i = 0; i < value.Length; i++)
                    Setup(row, i, value[i]);
                RowQueue.Enqueue(row.Object);
            }
        }

        private static void Setup(Mock<Row> row, int i, object? value)
        {
            if (value is Guid id) row.Setup(r => r.GetValue<Guid>(i)).Returns(id);
            if (value is DateTimeOffset date) row.Setup(r => r.GetValue<DateTimeOffset>(i)).Returns(date);
            if (value is DateTimeOffset optional) row.Setup(r => r.GetValue<DateTimeOffset?>(i)).Returns(optional);
            if (value is string text) row.Setup(r => r.GetValue<string>(i)).Returns(text);
            if (value is long number) row.Setup(r => r.GetValue<long>(i)).Returns(number);
            if (value is int revision) row.Setup(r => r.GetValue<int>(i)).Returns(revision);
            if (value is bool applied) row.Setup(r => r.GetValue<bool>("[applied]")).Returns(applied);
            if (value is byte[] bytes) row.Setup(r => r.GetValue<byte[]>(i)).Returns(bytes);
        }
    }
}
