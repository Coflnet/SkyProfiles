using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Cassandra;
using Moq;

namespace Sky.PlayerInfo.Service;

/// <summary>A session that keeps profile rows and resolves writes and deletes by write timestamp the way Cassandra does. Other tables are empty.</summary>
internal sealed class FakeProfileTables : IDisposable
{
    private record Key(string Table, Guid Profile, Guid Part);
    private record Version(string Data, DateTimeOffset SavedAt, long WrittenAt);
    private record Deletion(DateTimeOffset Before, long WrittenAt);

    private readonly Dictionary<Key, SortedDictionary<DateTimeOffset, Version>> rows = new();
    private readonly Dictionary<Key, List<Deletion>> deletions = new();
    private readonly Mock<ICluster> clusterMock = new();
    private readonly Cluster cluster = Cluster.Builder().AddContactPoint("127.0.0.1").Build();

    public Mock<ISession> Session { get; } = new();
    public List<(string Cql, object[] Values)> Executed { get; } = new();
    public List<string> Schema { get; } = new();
    public List<BatchStatement> Batches { get; } = new();
    public Func<string, Exception?> Failure { get; set; } = _ => null;

    public IEnumerable<(string Cql, object[] Values)> ProfileWrites =>
        Executed.Where(e => !e.Cql.StartsWith("SELECT") && e.Cql.Contains("skyblock_profiles"));

    public FakeProfileTables()
    {
        clusterMock.SetupGet(c => c.Configuration).Returns(cluster.Configuration);
        // Skip the driver's own schema creation: those tables already exist in the fake session.
        clusterMock.SetupGet(c => c.Metadata).Throws(new AlreadyExistsException("cache_test", "profiles"));
        Session.SetupGet(s => s.Cluster).Returns(clusterMock.Object);
        Session.SetupGet(s => s.Keyspace).Returns("cache_test");
        Session.SetupGet(s => s.BinaryProtocolVersion).Returns(4);
        Session.Setup(s => s.Execute(It.IsAny<string>())).Returns((string cql) =>
        {
            Schema.Add(cql);
            return Failure(cql) is { } error ? throw error : new RowSet();
        });
        var bound = new Dictionary<IStatement, (string Cql, object[] Values)>();
        Session.Setup(s => s.PrepareAsync(It.IsAny<string>())).Returns((string cql) =>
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
        Session.Setup(s => s.ExecuteAsync(It.IsAny<IStatement>(), It.IsAny<string>())).Returns((IStatement statement, string _) =>
            statement is BatchStatement batch ? RunBatch(batch) : Run(bound[statement]));
    }

    public void Dispose() => cluster.Dispose();

    public void RefuseDriverCreates() => clusterMock.SetupGet(c => c.Metadata).Throws(new UnauthorizedException("no CREATE permission"));

    public static long Micros(DateTimeOffset time) => (time - DateTimeOffset.UnixEpoch).Ticks / TimeSpan.TicksPerMicrosecond;

    public void Put(string table, Guid profile, Guid part, string data, DateTimeOffset lastChange, DateTimeOffset savedAt) =>
        Write(table, profile, part, data, lastChange, savedAt, savedAt);

    public void Write(string table, Guid profile, Guid part, string data, DateTimeOffset lastChange, DateTimeOffset savedAt, DateTimeOffset writtenAt) =>
        Upsert(new Key(table, profile, part), lastChange, new Version(data, savedAt, Micros(writtenAt)));

    public void Erase(string table, Guid profile, Guid part) =>
        Delete(new Key(table, profile, part), new Deletion(DateTimeOffset.MaxValue, Micros(DateTimeOffset.UtcNow)));

    public string? Newest(string table, Guid profile, Guid part) => Versions(table, profile, part).LastOrDefault();

    public IEnumerable<string> Versions(string table, Guid profile, Guid part) =>
        rows.GetValueOrDefault(new Key(table, profile, part))?.Values.Select(v => v.Data) ?? [];

    public DateTimeOffset SavedAt(string table, Guid profile, Guid part) => rows[new Key(table, profile, part)].Values.Last().SavedAt;

    private async Task<RowSet> RunBatch(BatchStatement batch)
    {
        Batches.Add(batch);
        // the driver does not publish the statements of a batch
        var queries = typeof(BatchStatement).GetProperty("Queries", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        foreach (var statement in ((IEnumerable<IStatement>)queries.GetValue(batch)!).Cast<SimpleStatement>())
            await Run((statement.QueryString, statement.QueryValues));
        return new RowSet();
    }

    private Task<RowSet> Run((string Cql, object[] Values) statement)
    {
        Executed.Add(statement);
        if (Failure(statement.Cql) is { } error)
            return Task.FromException<RowSet>(error);
        var (cql, values) = statement;
        var table = Regex.Match(cql, @"(?:FROM|INTO) (\w+)").Groups[1].Value;
        if (table is not (ProfileStore.TableName or ProfileStore.LegacyTableName))
            return Task.FromResult(new RowSet());
        if (cql.StartsWith("SELECT"))
            return Task.FromResult(Select(new Key(table, (Guid)values[0], (Guid)values[1]), (DateTimeOffset)values[2]));
        if (cql.StartsWith("DELETE"))
            Delete(new Key(table, (Guid)values[1], (Guid)values[2]), new Deletion((DateTimeOffset)values[3], (long)values[0]));
        else
            Insert(table, cql, values);
        return Task.FromResult(new RowSet());
    }

    private void Insert(string table, string cql, object[] values)
    {
        var columns = Regex.Match(cql, @"\(([^)]+)\)").Groups[1].Value.Split(", ").ToList();
        T Value<T>(string column) => (T)values[columns.IndexOf(column)];
        Upsert(new Key(table, Value<Guid>("ProfileId"), Value<Guid>("Part")), Value<DateTimeOffset>("LastChange"),
            new Version(Value<string>("Data"), Value<DateTimeOffset>("SavedAt"), (long)values[^1]));
    }

    private RowSet Select(Key key, DateTimeOffset before)
    {
        var found = (rows.GetValueOrDefault(key) ?? new()).Where(r => r.Key < before).ToList();
        var (lastChange, version) = found.Count > 0 ? found[^1] : new(default, new Version("", default, 0));
        // an empty result still has its columns, the driver caches how to map them
        return new CacheServiceTests.CachedRows(new()
        {
            ["ProfileId"] = key.Profile, ["Part"] = key.Part, ["Data"] = version.Data, ["SavedAt"] = version.SavedAt, ["LastChange"] = lastChange
        }, empty: found.Count == 0);
    }

    private void Upsert(Key key, DateTimeOffset lastChange, Version version)
    {
        if (deletions.GetValueOrDefault(key)?.Any(d => lastChange < d.Before && version.WrittenAt <= d.WrittenAt) == true)
            return;
        if (!rows.TryGetValue(key, out var versions))
            rows[key] = versions = new();
        if (!versions.TryGetValue(lastChange, out var existing) || version.WrittenAt > existing.WrittenAt)
            versions[lastChange] = version;
    }

    private void Delete(Key key, Deletion deletion)
    {
        deletions.TryAdd(key, new());
        deletions[key].Add(deletion);
        if (!rows.TryGetValue(key, out var versions))
            return;
        foreach (var (lastChange, version) in versions.ToList())
            if (lastChange < deletion.Before && version.WrittenAt <= deletion.WrittenAt)
                versions.Remove(lastChange);
    }
}
