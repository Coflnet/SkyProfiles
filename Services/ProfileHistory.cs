using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Cassandra;

namespace Sky.PlayerInfo.Service;

/// <summary>Text of the profile JSON, or the unpacked bytes of one of its inventories</summary>
public record Piece(bool Gzipped, byte[] Bytes);

public record ProfileVersion(DateTimeOffset LastChange, DateTimeOffset SavedAt, Piece[] Pieces)
{
    public (long, long) Key => (LastChange.ToUnixTimeMilliseconds(), SavedAt.ToUnixTimeMilliseconds());
    public long Size => Pieces.Sum(p => (long)p.Bytes.Length);
    public bool SameContent(ProfileVersion other) => Pieces.Length == other.Pieces.Length
        && Pieces.Zip(other.Pieces).All(p => p.First.Gzipped == p.Second.Gzipped && p.First.Bytes.AsSpan().SequenceEqual(p.Second.Bytes));
}

/// <summary>Binary format of the versions of one member and quarter, compressed together</summary>
public static class HistoryBlock
{
    private const byte Format = 1;
    // measured: higher qualities take several times as long for little gain
    private const int Quality = 5;
    private const int Window = 24;
    private static readonly Regex Inventory = new("""(?<=")(H4sI(?>[A-Za-z0-9+/=]+|\\u002[Bb]|\\u003[Dd]|\\/)*)(?=")""", RegexOptions.Compiled);

    public static ProfileVersion Parse(DateTimeOffset lastChange, DateTimeOffset savedAt, string json)
        // Split puts the captured inventories at the odd positions
        => new(lastChange, savedAt, Inventory.Split(json).Select((part, i) => ToPiece(part, i % 2 == 1)).ToArray());

    public static string ToJson(ProfileVersion version) => string.Concat(version.Pieces.Select(piece =>
        piece.Gzipped ? Convert.ToBase64String(Zip(piece.Bytes)) : Encoding.UTF8.GetString(piece.Bytes)));

    private static Piece ToPiece(string part, bool isInventory)
    {
        var unzipped = isInventory ? TryUnzip(part) : null;
        return unzipped == null ? new(false, Encoding.UTF8.GetBytes(part)) : new(true, unzipped);
    }

    private static byte[]? TryUnzip(string base64)
    {
        try
        {
            var packed = Convert.FromBase64String(Regex.Unescape(base64));
            using var unzipped = new MemoryStream();
            using (var gzip = new GZipStream(new MemoryStream(packed), CompressionMode.Decompress))
                gzip.CopyTo(unzipped);
            // GZipStream silently accepts cut off data, the size at the end of a complete stream has to match
            var complete = packed.Length >= 18 && BinaryPrimitives.ReadUInt32LittleEndian(packed.AsSpan(packed.Length - 4)) == (uint)unzipped.Length;
            return complete ? unzipped.ToArray() : null;
        }
        catch (Exception e) when (e is FormatException or InvalidDataException)
        {
            return null;
        }
    }

    private static byte[] Zip(byte[] data)
    {
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.Optimal))
            gzip.Write(data);
        return packed.ToArray();
    }

    /// <summary>Encodes the versions and throws unless each of them can be read back unchanged</summary>
    public static byte[] EncodeVerified(IReadOnlyCollection<ProfileVersion> versions)
    {
        var block = Encode(versions.DistinctBy(v => v.Key).OrderByDescending(v => v.Key).ToList());
        var decoded = Decode(block).ToDictionary(v => v.Key);
        if (!versions.All(v => decoded.TryGetValue(v.Key, out var copy) && copy.SameContent(v)))
            throw new InvalidDataException("The encoded history block does not match its input");
        return block;
    }

    private static byte[] Encode(List<ProfileVersion> versions)
    {
        using var raw = new MemoryStream();
        using var writer = new BinaryWriter(raw);
        writer.Write(Format);
        writer.Write(versions.Count);
        foreach (var version in versions)
            Write(writer, version);
        return Compress(raw.GetBuffer().AsSpan(0, (int)raw.Length));
    }

    private static void Write(BinaryWriter writer, ProfileVersion version)
    {
        writer.Write(version.Key.Item1);
        writer.Write(version.Key.Item2);
        writer.Write(version.Pieces.Length);
        foreach (var piece in version.Pieces)
        {
            writer.Write(piece.Gzipped);
            writer.Write(piece.Bytes.Length);
            writer.Write(piece.Bytes);
        }
    }

    private static byte[] Compress(ReadOnlySpan<byte> raw)
    {
        var target = new byte[BrotliEncoder.GetMaxCompressedLength(raw.Length)];
        if (!BrotliEncoder.TryCompress(raw, target, out var written, Quality, Window))
            throw new InvalidOperationException("Compressing the history block failed");
        return target.AsSpan(0, written).ToArray();
    }

    public static List<ProfileVersion> Decode(byte[] block)
    {
        using var reader = new BinaryReader(new BrotliStream(new MemoryStream(block), CompressionMode.Decompress));
        if (reader.ReadByte() != Format)
            throw new InvalidDataException("Unknown history block format");
        return Enumerable.Range(0, reader.ReadInt32()).Select(_ => Read(reader)).ToList();
    }

    private static ProfileVersion Read(BinaryReader reader)
    {
        var lastChange = DateTimeOffset.FromUnixTimeMilliseconds(reader.ReadInt64());
        var savedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.ReadInt64());
        var pieces = Enumerable.Range(0, reader.ReadInt32())
            .Select(_ => new Piece(reader.ReadBoolean(), reader.ReadBytes(reader.ReadInt32()))).ToArray();
        return new(lastChange, savedAt, pieces);
    }
}

/// <summary>One slow read must not end a run of many hours. Conditional writes are not repeated, they may have been applied.</summary>
internal class RetryReads : IRetryPolicy
{
    public RetryDecision OnReadTimeout(IStatement query, ConsistencyLevel cl, int required, int received, bool dataRetrieved, int retries)
        => retries < 5 ? RetryDecision.Retry(cl) : RetryDecision.Rethrow();

    public RetryDecision OnWriteTimeout(IStatement query, ConsistencyLevel cl, string writeType, int required, int received, int retries)
        => RetryDecision.Rethrow();

    public RetryDecision OnUnavailable(IStatement query, ConsistencyLevel cl, int required, int alive, int retries)
        => RetryDecision.Rethrow();
}

/// <summary>
/// Moves old profile versions into one compressed block per member and quarter
/// </summary>
public class ProfileHistory(ISession session, double maxMbPerSecond = 1000)
{
    private const string Profiles = "hypixel_skyblock_profiles";
    private const string History = "hypixel_skyblock_profile_history";
    // encoding needs several times this as memory, larger quarters stay in the table and are reported
    internal static long MaxBlockBytes = 500_000_000;

    private record StoredRow(Guid Part, DateTimeOffset LastChange, DateTimeOffset? SavedAt)
    {
        public int Quarter => SavedAt!.Value.UtcDateTime.Year * 10 + (SavedAt.Value.UtcDateTime.Month + 2) / 3;
    }

    /// <summary>Entry point of <c>move-history [--delete] [--max-mb-per-second N] [--from-token T]</c></summary>
    public static async Task<int> Run(ISession session, string[] args)
    {
        string Option(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault() ?? "";
        var rate = args.Contains("--max-mb-per-second") ? double.Parse(Option("--max-mb-per-second"), System.Globalization.CultureInfo.InvariantCulture) : 5;
        var fromToken = args.Contains("--from-token") ? long.Parse(Option("--from-token")) : long.MinValue;
        var history = new ProfileHistory(session, rate);
        await history.CreateTable();
        return await history.MoveAll(args.Contains("--delete"), fromToken) == 0 ? 0 : 1;
    }

    public Task CreateTable() => Execute($"CREATE TABLE IF NOT EXISTS {History} (profileid uuid, part uuid, quarter int, revision int, data blob, "
        + "PRIMARY KEY ((profileid, part), quarter)) WITH CLUSTERING ORDER BY (quarter DESC)");

    /// <returns>the number of profiles that failed</returns>
    public async Task<int> MoveAll(bool delete, long fromToken)
    {
        var ids = await session.ExecuteAsync(Statement($"SELECT DISTINCT profileid, token(profileid) FROM {Profiles} WHERE token(profileid) >= ?", fromToken)
            .SetPageSize(500));
        var sinceReport = Stopwatch.StartNew();
        int done = 0, failed = 0;
        foreach (var row in ids)
        {
            var profileId = row.GetValue<Guid>(0);
            if (done == 0 || sinceReport.Elapsed > TimeSpan.FromMinutes(1))
            {
                Console.WriteLine($"move-history: {done} profiles done, {failed} failed, at token {row.GetValue<long>(1)}");
                sinceReport.Restart();
            }
            if (!await TryMove(profileId, delete))
                failed++;
            done++;
            // the enumerator would fetch the next page itself, but gives up after 20 seconds
            if (ids.GetAvailableWithoutFetching() == 0)
                await ids.FetchMoreResultsAsync();
        }
        Console.WriteLine($"move-history: finished, {done} profiles, {failed} failed");
        return failed;
    }

    private async Task<bool> TryMove(Guid profileId, bool delete)
    {
        try
        {
            await Move(profileId, delete);
            return true;
        }
        catch (Exception e)
        {
            Console.WriteLine($"move-history: profile {profileId} failed: {e.Message}");
            return false;
        }
    }

    public async Task Move(Guid profileId, bool delete)
    {
        var rows = (await Execute($"SELECT part, lastchange, savedat FROM {Profiles} WHERE profileid = ?", profileId))
            .Select(r => new StoredRow(r.GetValue<Guid>(0), r.GetValue<DateTimeOffset>(1), r.GetValue<DateTimeOffset?>(2))).ToList();
        var errors = new List<Exception>();
        foreach (var block in rows.GroupBy(r => r.Part).SelectMany(m => Movable(m, DateTimeOffset.UtcNow)).GroupBy(r => (r.Part, r.Quarter)))
        {
            try
            {
                await MoveQuarter(profileId, block.Key.Part, block.Key.Quarter, block, delete);
            }
            catch (Exception e)
            {
                errors.Add(e);
            }
        }
        if (errors.Count > 0)
            throw new AggregateException(errors);
    }

    /// <summary>All but the version CacheService serves, incomplete ones and those in the future, rows are newest first</summary>
    private static IEnumerable<StoredRow> Movable(IEnumerable<StoredRow> rows, DateTimeOffset now)
    {
        var served = rows.FirstOrDefault(r => r.LastChange < now.AddHours(1));
        return rows.Where(r => r != served && r.LastChange <= now && r.SavedAt != null);
    }

    private async Task MoveQuarter(Guid profileId, Guid part, int quarter, IEnumerable<StoredRow> rows, bool delete)
    {
        var stored = (await Execute($"SELECT data, revision FROM {History} WHERE profileid = ? AND part = ? AND quarter = ?", profileId, part, quarter)).FirstOrDefault();
        var versions = stored == null ? new() : HistoryBlock.Decode(stored.GetValue<byte[]>(0));
        var revision = stored?.GetValue<int>(1);
        var moved = new List<(DateTimeOffset LastChange, long WriteTime)>();
        var size = versions.Sum(v => v.Size);
        foreach (var row in rows)
        {
            var found = (await Execute($"SELECT data, writetime(data), savedat FROM {Profiles} WHERE profileid = ? AND part = ? AND lastchange = ?",
                profileId, part, row.LastChange)).FirstOrDefault();
            // a row that was refreshed since its key was read waits for the next run
            if (found?.GetValue<string>(0) is not { } json || found.GetValue<DateTimeOffset?>(2) != row.SavedAt)
                continue;
            await Throttle(json.Length);
            var version = HistoryBlock.Parse(row.LastChange, row.SavedAt!.Value, json);
            moved.Add((row.LastChange, found.GetValue<long>(1)));
            if (versions.Any(v => v.Key == version.Key && v.SameContent(version)))
                continue;
            versions.Add(version);
            if ((size += version.Size) > MaxBlockBytes)
                throw new InvalidDataException($"quarter {quarter} of {part} is too large for one block");
        }
        if (moved.Count == 0)
            return;
        await Replace(profileId, part, quarter, HistoryBlock.EncodeVerified(versions), revision);
        if (!delete)
            return;
        // the write time of the read row keeps a row that was overwritten in the meantime
        foreach (var (lastChange, writeTime) in moved)
            await Execute($"DELETE FROM {Profiles} USING TIMESTAMP ? WHERE profileid = ? AND part = ? AND lastchange = ?",
                writeTime, profileId, part, lastChange);
    }

    /// <summary>Fails if another instance has changed the block since it was read</summary>
    private async Task Replace(Guid profileId, Guid part, int quarter, byte[] block, int? revision)
    {
        var result = await Execute($"UPDATE {History} SET data = ?, revision = ? WHERE profileid = ? AND part = ? AND quarter = ? IF revision = ?",
            block, (revision ?? 0) + 1, profileId, part, quarter, revision!);
        if (!result.First().GetValue<bool>("[applied]"))
            throw new InvalidOperationException($"quarter {quarter} of {part} was changed by another instance");
    }

    /// <summary>Every known version of a member (or the profile itself for an empty part), oldest first</summary>
    public async Task<List<(DateTimeOffset LastChange, DateTimeOffset SavedAt, string Data)>> ReadVersions(Guid profileId, Guid part)
    {
        // rows before blocks, so a concurrently moved version is found in one of them
        var rows = (await Execute($"SELECT lastchange, savedat, data FROM {Profiles} WHERE profileid = ? AND part = ?", profileId, part))
            .Select(r => (LastChange: r.GetValue<DateTimeOffset>(0), SavedAt: r.GetValue<DateTimeOffset?>(1) ?? r.GetValue<DateTimeOffset>(0), Data: r.GetValue<string>(2))).ToList();
        var blocks = await Execute($"SELECT data FROM {History} WHERE profileid = ? AND part = ?", profileId, part);
        var moved = blocks.SelectMany(r => HistoryBlock.Decode(r.GetValue<byte[]>(0)))
            .Select(v => (v.LastChange, v.SavedAt, Data: HistoryBlock.ToJson(v)));
        return rows.Concat(moved).DistinctBy(v => (v.LastChange, v.SavedAt)).OrderBy(v => v.LastChange).ThenBy(v => v.SavedAt).ToList();
    }

    private Task Throttle(int bytes) => Task.Delay(TimeSpan.FromSeconds(bytes / (maxMbPerSecond * 1_000_000)));

    private static IStatement Statement(string cql, params object[] values)
        // small pages, a row can be megabytes even if only its key is asked for
        => new SimpleStatement(cql, values).SetConsistencyLevel(ConsistencyLevel.Quorum).SetPageSize(100).SetRetryPolicy(new RetryReads());

    private Task<RowSet> Execute(string cql, params object[] values) => session.ExecuteAsync(Statement(cql, values));
}
