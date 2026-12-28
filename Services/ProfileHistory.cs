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
    public bool SameContent(ProfileVersion other) => Pieces.Length == other.Pieces.Length
        && Pieces.Zip(other.Pieces).All(p => p.First.Gzipped == p.Second.Gzipped && p.First.Bytes.AsSpan().SequenceEqual(p.Second.Bytes));
}

/// <summary>Binary format of the versions of one member and year, compressed together</summary>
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

/// <summary>
/// Moves old profile versions into one compressed block per member and year.
/// Run only one instance at a time, two could overwrite each others blocks.
/// </summary>
public class ProfileHistory(ISession session, double maxMbPerSecond = 0)
{
    private const string Profiles = "hypixel_skyblock_profiles";
    private const string History = "hypixel_skyblock_profile_history";
    private const string SelectRows = $"SELECT part, lastchange, savedat, data, writetime(data) FROM {Profiles} WHERE profileid = ?";

    private record StoredRow(Guid Part, DateTimeOffset LastChange, DateTimeOffset SavedAt, string Data, long WriteTime);

    /// <summary>Entry point of <c>move-history [--delete] [--max-mb-per-second N] [--from-token T]</c></summary>
    public static async Task<int> Run(ISession session, string[] args)
    {
        string Option(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault() ?? "";
        var rate = args.Contains("--max-mb-per-second") ? double.Parse(Option("--max-mb-per-second"), System.Globalization.CultureInfo.InvariantCulture) : 0;
        var fromToken = args.Contains("--from-token") ? long.Parse(Option("--from-token")) : long.MinValue;
        var history = new ProfileHistory(session, rate);
        await history.CreateTable();
        return await history.MoveAll(args.Contains("--delete"), fromToken) == 0 ? 0 : 1;
    }

    public Task CreateTable() => Execute($"CREATE TABLE IF NOT EXISTS {History} (profileid uuid, part uuid, year int, data blob, "
        + "PRIMARY KEY ((profileid, part), year)) WITH CLUSTERING ORDER BY (year DESC)");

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
        await foreach (var member in ReadMembers(profileId))
            foreach (var year in Movable(member, DateTimeOffset.UtcNow).GroupBy(r => r.SavedAt.UtcDateTime.Year))
                await MoveYear(profileId, member[0].Part, year.Key, year.ToList(), delete);
    }

    /// <summary>All but the version CacheService serves and those in the future, rows are newest first</summary>
    private static IEnumerable<StoredRow> Movable(List<StoredRow> rows, DateTimeOffset now)
    {
        var served = rows.FirstOrDefault(r => r.LastChange < now.AddHours(1));
        return rows.Where(r => r != served && r.LastChange <= now);
    }

    private async IAsyncEnumerable<List<StoredRow>> ReadMembers(Guid profileId)
    {
        var member = new List<StoredRow>();
        // small pages, a single row can be megabytes
        foreach (var row in await session.ExecuteAsync(Statement(SelectRows, profileId).SetPageSize(10)))
        {
            var next = ToRow(row);
            if (next == null)
                continue;
            await Throttle(next.Data.Length);
            if (member.Count > 0 && member[0].Part != next.Part)
            {
                yield return member;
                member = new();
            }
            member.Add(next);
        }
        if (member.Count > 0)
            yield return member;
    }

    /// <returns>null for incomplete rows, they stay where they are</returns>
    private static StoredRow? ToRow(Row row)
    {
        var savedAt = row.GetValue<DateTimeOffset?>(2);
        var data = row.GetValue<string>(3);
        if (savedAt == null || data == null)
            return null;
        return new(row.GetValue<Guid>(0), row.GetValue<DateTimeOffset>(1), savedAt.Value, data, row.GetValue<long>(4));
    }

    private async Task MoveYear(Guid profileId, Guid part, int year, List<StoredRow> rows, bool delete)
    {
        var existing = await Execute($"SELECT data FROM {History} WHERE profileid = ? AND part = ? AND year = ?", profileId, part, year);
        var stored = existing.SelectMany(r => HistoryBlock.Decode(r.GetValue<byte[]>(0)));
        var block = HistoryBlock.EncodeVerified(stored.Concat(rows.Select(r => HistoryBlock.Parse(r.LastChange, r.SavedAt, r.Data))).ToList());
        await Execute($"INSERT INTO {History} (profileid, part, year, data) VALUES (?, ?, ?, ?)", profileId, part, year, block);
        if (!delete)
            return;
        // the write time of the read row keeps a row that was overwritten in the meantime
        foreach (var row in rows)
            await Execute($"DELETE FROM {Profiles} USING TIMESTAMP ? WHERE profileid = ? AND part = ? AND lastchange = ?",
                row.WriteTime, profileId, part, row.LastChange);
    }

    /// <summary>Every known version of a member (or the profile itself for an empty part), oldest first</summary>
    public async Task<List<(DateTimeOffset LastChange, DateTimeOffset SavedAt, string Data)>> ReadVersions(Guid profileId, Guid part)
    {
        // rows before blocks, so a concurrently moved version is found in one of them
        var rows = (await Execute(SelectRows + " AND part = ?", profileId, part)).Select(ToRow).OfType<StoredRow>()
            .Select(r => (r.LastChange, r.SavedAt, r.Data)).ToList();
        var blocks = await Execute($"SELECT data FROM {History} WHERE profileid = ? AND part = ?", profileId, part);
        var moved = blocks.SelectMany(r => HistoryBlock.Decode(r.GetValue<byte[]>(0)))
            .Select(v => (v.LastChange, v.SavedAt, Data: HistoryBlock.ToJson(v)));
        return rows.Concat(moved).DistinctBy(v => (v.LastChange, v.SavedAt)).OrderBy(v => v.LastChange).ThenBy(v => v.SavedAt).ToList();
    }

    private Task Throttle(int bytes) => maxMbPerSecond <= 0 ? Task.CompletedTask
        : Task.Delay(TimeSpan.FromSeconds(bytes / (maxMbPerSecond * 1_000_000)));

    private static IStatement Statement(string cql, params object[] values)
        => new SimpleStatement(cql, values).SetConsistencyLevel(ConsistencyLevel.Quorum);

    private Task<RowSet> Execute(string cql, params object[] values) => session.ExecuteAsync(Statement(cql, values));
}
