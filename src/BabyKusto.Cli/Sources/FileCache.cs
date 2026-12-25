// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BabyKusto.Core;

namespace BabyKusto.Cli.Sources;

/// <summary>
/// A cross-call cache of parsed files. While a file is parsed, its typed columns are streamed to a
/// temporary entry under <c>&lt;agent-kql home&gt;/cache</c>; the entry is committed only if the whole
/// file was read without truncation. Later calls with the same path, size, last-write time and format
/// load the columns instead of re-parsing. Strings are stored as ids into per-column tables that the
/// parser's string pool already maintains, so writing costs no extra lookups. Stale or unreadable
/// entries are ignored; the directory is capped at <see cref="MaxCacheBytes"/>. AGENT_KQL_NO_CACHE=1
/// disables it.
/// </summary>
/// <remarks>
/// Layout: magic, key, column defs, trailer offset, then per chunk its row count and columns (strings as
/// int ids: non-negative into the pool table, negative into the overflow table; value columns as a
/// 1-byte state per row followed by raw values), then the trailer: metadata JSON, warnings JSON, per
/// string column the pool and overflow tables, and the chunk count.
/// </remarks>
internal sealed class FileCache
{
    public const long MinFileBytes = 1 << 20;
    public const long MaxCacheBytes = 2L << 30;
    private const long MaxEntryBytes = 1L << 30;
    private const int Version = 3;
    private static readonly byte[] Magic = "AKQLC"u8.ToArray();
    private static readonly JsonDocumentOptions CachedJsonOptions = new() { MaxDepth = 64 };

    private readonly string _path;
    private readonly string _key;

    private FileCache(string path, string key)
    {
        _path = path;
        _key = key;
    }

    public static string Directory => Path.Combine(Session.Root, "cache");

    /// <summary>Returns the cache entry for a file, or null when caching doesn't apply.</summary>
    public static FileCache? For(string file, string format, long maxBytes)
    {
        if (Environment.GetEnvironmentVariable("AGENT_KQL_NO_CACHE") == "1") return null;
        var info = new FileInfo(file);
        if (info.Length < MinFileBytes || info.Length > maxBytes) return null;
        var key = $"{Version}|{format}|{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToUpperInvariant())));
        return new FileCache(Path.Combine(Directory, hash + ".akc"), key);
    }

    /// <summary>Loads the cached columns if the entry exists and matches; restores the source's stats.</summary>
    public List<Column[]>? TryRead(ColumnDef[] columns, SourceStats stats)
    {
        if (!File.Exists(_path)) return null;
        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
            using var reader = new BinaryReader(stream, Encoding.UTF8);
            if (!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic) || reader.ReadString() != _key || reader.ReadInt32() != columns.Length) return null;
            foreach (var c in columns)
                if (reader.ReadString() != c.name || reader.ReadString() != c.type) return null;
            var trailer = reader.ReadInt64();
            var chunksStart = stream.Position;

            stream.Position = trailer;
            var metadata = JsonSerializer.Deserialize(reader.ReadString(), ManifestJsonContext.Default.DictionaryStringObject) ?? [];
            var warnings = JsonSerializer.Deserialize(reader.ReadString(), ManifestJsonContext.Default.StringArray) ?? [];
            var pools = new string[]?[columns.Length];
            var overflows = new string[]?[columns.Length];
            for (var i = 0; i < columns.Length; i++)
                if (columns[i].Kind == ColumnKind.String)
                {
                    pools[i] = ReadStrings(reader);
                    overflows[i] = ReadStrings(reader);
                }
            var chunkCount = reader.ReadInt32();

            stream.Position = chunksStart;
            var chunks = new List<Column[]>(chunkCount);
            for (var n = 0; n < chunkCount; n++)
            {
                var rows = reader.ReadInt32();
                var chunk = new Column[columns.Length];
                for (var i = 0; i < columns.Length; i++) chunk[i] = ReadColumn(reader, columns[i], rows, pools[i], overflows[i]);
                chunks.Add(chunk);
            }

            foreach (var (k, v) in metadata) stats.Metadata[k] = v;
            stats.Metadata["readFromCache"] = true;
            stats.Warnings.AddRange(warnings);
            Touch(_path);
            EvaluationTrace.CacheHit();
            return chunks;
        }
        catch (Exception ex) when (ex is IOException or JsonException or FormatException or InvalidCastException or ArgumentException or IndexOutOfRangeException or UnauthorizedAccessException)
        {
            TryDelete(_path);
            return null;
        }
    }

    /// <summary>Starts streaming a new entry; null if the cache directory isn't writable.</summary>
    public EntryWriter? BeginWrite(ColumnDef[] columns)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            return new EntryWriter(this, columns);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Appends chunks as they are parsed. <see cref="Complete"/> commits the entry; disposing without
    /// completing (an abandoned or truncated read, or a write error) discards it.
    /// </summary>
    public sealed class EntryWriter : IDisposable
    {
        private readonly FileCache _cache;
        private readonly ColumnDef[] _columns;
        private readonly string _temp;
        private readonly FileStream _stream;
        private readonly BinaryWriter _writer;
        private readonly long _trailerSlot;
        private readonly List<string>?[] _overflows;
        private int _chunks;
        private bool _failed, _done;

        internal EntryWriter(FileCache cache, ColumnDef[] columns)
        {
            _cache = cache;
            _columns = columns;
            _temp = cache._path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            _stream = new FileStream(_temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
            _writer = new BinaryWriter(_stream, Encoding.UTF8);
            _writer.Write(Magic);
            _writer.Write(cache._key);
            _writer.Write(columns.Length);
            foreach (var c in columns) { _writer.Write(c.name); _writer.Write(c.type); }
            _trailerSlot = _stream.Position;
            _writer.Write(0L);
            _overflows = [.. columns.Select(c => c.Kind == ColumnKind.String ? new List<string>() : null)];
        }

        /// <summary>Appends a chunk; <paramref name="ids"/> holds its string columns' pool ids (-1 = not pooled) and may be modified.</summary>
        public void Append(Column[] chunk, ChunkWriter ids)
        {
            if (_failed) return;
            try
            {
                var rows = chunk[0].RowCount;
                _writer.Write(rows);
                for (var i = 0; i < chunk.Length; i++)
                {
                    if (_overflows[i] is { } overflow)
                    {
                        var columnIds = ids.StringIds(i, rows);
                        var values = ((Column<string>)chunk[i]).Span;
                        for (var r = 0; r < rows; r++)
                        {
                            if (columnIds[r] >= 0) continue;
                            overflow.Add(values[r] ?? "");
                            columnIds[r] = -overflow.Count;
                        }
                        _writer.Write(MemoryMarshal.AsBytes((ReadOnlySpan<int>)columnIds));
                    }
                    else
                    {
                        WriteColumn(_writer, chunk[i]);
                    }
                }
                _chunks++;
                if (_stream.Position > MaxEntryBytes) _failed = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _failed = true;
            }
        }

        /// <summary>Writes the trailer and commits the entry. <paramref name="pools"/> are the string columns' pool tables.</summary>
        public void Complete(SourceStats stats, IReadOnlyList<string>?[] pools)
        {
            if (_failed || stats.TruncatedReason != null) return;
            try
            {
                var trailer = _stream.Position;
                _writer.Write(JsonSerializer.Serialize(stats.Metadata, Json.ManifestOptions));
                _writer.Write(JsonSerializer.Serialize(stats.Warnings.ToArray(), ManifestJsonContext.Default.StringArray));
                for (var i = 0; i < _columns.Length; i++)
                {
                    if (_overflows[i] is not { } overflow) continue;
                    WriteStrings(_writer, pools[i] ?? []);
                    WriteStrings(_writer, overflow);
                }
                _writer.Write(_chunks);
                _stream.Position = _trailerSlot;
                _writer.Write(trailer);
                _writer.Dispose();
                File.Move(_temp, _cache._path, overwrite: true);
                _done = true;
                Evict();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _failed = true;
            }
        }

        public void Dispose()
        {
            _writer.Dispose();
            if (!_done) TryDelete(_temp);
        }
    }

    private static void WriteStrings(BinaryWriter writer, IReadOnlyList<string> values)
    {
        writer.Write(values.Count);
        foreach (var value in values) writer.Write(value);
    }

    private static string[] ReadStrings(BinaryReader reader)
    {
        var values = new string[reader.ReadInt32()];
        for (var i = 0; i < values.Length; i++) values[i] = reader.ReadString();
        return values;
    }

    private static void WriteColumn(BinaryWriter writer, Column column)
    {
        switch (column)
        {
            case Column<long?> l: WriteValues<long, long>(writer, l.Span, static v => v); break;
            case Column<double?> d: WriteValues<double, double>(writer, d.Span, static v => v); break;
            case Column<DateTime?> t: WriteValues<DateTime, long>(writer, t.Span, static v => v.Ticks); break;
            case Column<bool?> b:
            {
                var data = b.Span;
                var states = ArrayPool<byte>.Shared.Rent(data.Length);
                try
                {
                    for (var r = 0; r < data.Length; r++) states[r] = data[r] switch { null => 0, false => 1, true => 2 };
                    writer.Write(states, 0, data.Length);
                }
                finally { ArrayPool<byte>.Shared.Return(states); }
                break;
            }
            case Column<JsonNode> j:
            {
                // Dynamic cells are UTF-8 JSON with a length prefix (-1 = null), so loading parses the bytes directly.
                var buffer = new ArrayBufferWriter<byte>(256);
                using var json = new Utf8JsonWriter(buffer);
                foreach (var node in j.Span)
                {
                    if (node is null) { writer.Write(-1); continue; }
                    buffer.ResetWrittenCount();
                    json.Reset();
                    node.WriteTo(json);
                    json.Flush();
                    writer.Write(buffer.WrittenCount);
                    writer.Write(buffer.WrittenSpan);
                }
                break;
            }
            default:
                throw new IOException("Unsupported column type for the cache.");
        }
    }

    private static void WriteValues<T, TRaw>(BinaryWriter writer, ReadOnlySpan<T?> data, Func<T, TRaw> raw)
        where T : struct
        where TRaw : unmanaged
    {
        var states = ArrayPool<byte>.Shared.Rent(data.Length);
        var values = ArrayPool<TRaw>.Shared.Rent(data.Length);
        try
        {
            var present = 0;
            for (var r = 0; r < data.Length; r++)
            {
                if (data[r] is { } value) { states[r] = 1; values[present++] = raw(value); }
                else states[r] = 0;
            }
            writer.Write(states, 0, data.Length);
            writer.Write(MemoryMarshal.AsBytes(values.AsSpan(0, present)));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(states);
            ArrayPool<TRaw>.Shared.Return(values);
        }
    }

    private static Column ReadColumn(BinaryReader reader, ColumnDef def, int rows, string[]? pool, string[]? overflow)
    {
        var symbol = def.Symbol;
        switch (def.Kind)
        {
            case ColumnKind.String:
            {
                var ids = ArrayPool<int>.Shared.Rent(rows);
                try
                {
                    reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(ids.AsSpan(0, rows)));
                    var data = new string[rows];
                    for (var r = 0; r < rows; r++)
                    {
                        var id = ids[r];
                        data[r] = id >= 0 ? pool![id] : overflow![-id - 1];
                    }
                    return Column.Create(symbol, data);
                }
                finally { ArrayPool<int>.Shared.Return(ids); }
            }
            case ColumnKind.Long: return Column.Create(symbol, ReadValues<long, long>(reader, rows, static v => v));
            case ColumnKind.Real: return Column.Create(symbol, ReadValues<double, double>(reader, rows, static v => v));
            case ColumnKind.DateTime: return Column.Create(symbol, ReadValues<DateTime, long>(reader, rows, static ticks => new DateTime(ticks, DateTimeKind.Utc)));
            case ColumnKind.Bool:
            {
                var states = ArrayPool<byte>.Shared.Rent(rows);
                try
                {
                    reader.BaseStream.ReadExactly(states.AsSpan(0, rows));
                    var data = new bool?[rows];
                    for (var r = 0; r < rows; r++) data[r] = states[r] switch { 0 => null, 1 => false, _ => true };
                    return Column.Create(symbol, data);
                }
                finally { ArrayPool<byte>.Shared.Return(states); }
            }
            default:
            {
                var data = new JsonNode?[rows];
                var buffer = ArrayPool<byte>.Shared.Rent(256);
                try
                {
                    for (var r = 0; r < rows; r++)
                    {
                        var length = reader.ReadInt32();
                        if (length < 0) continue;
                        if (length > buffer.Length)
                        {
                            ArrayPool<byte>.Shared.Return(buffer);
                            buffer = ArrayPool<byte>.Shared.Rent(length);
                        }
                        reader.BaseStream.ReadExactly(buffer.AsSpan(0, length));
                        data[r] = JsonNode.Parse(buffer.AsSpan(0, length), documentOptions: CachedJsonOptions);
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
                return Column.Create(symbol, data);
            }
        }
    }

    private static T?[] ReadValues<T, TRaw>(BinaryReader reader, int rows, Func<TRaw, T> convert)
        where T : struct
        where TRaw : unmanaged
    {
        var states = ArrayPool<byte>.Shared.Rent(rows);
        var values = ArrayPool<TRaw>.Shared.Rent(rows);
        try
        {
            reader.BaseStream.ReadExactly(states.AsSpan(0, rows));
            var present = 0;
            for (var r = 0; r < rows; r++) present += states[r];
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(values.AsSpan(0, present)));
            var data = new T?[rows];
            for (int r = 0, v = 0; r < rows; r++)
                if (states[r] != 0) data[r] = convert(values[v++]);
            return data;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(states);
            ArrayPool<TRaw>.Shared.Return(values);
        }
    }

    private static void Touch(string path)
    {
        try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Deletes least recently used entries beyond <see cref="MaxCacheBytes"/> and stale temp files.</summary>
    private static void Evict()
    {
        var directory = new DirectoryInfo(Directory);
        foreach (var temp in directory.GetFiles("*.tmp"))
            if (temp.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-1)) TryDelete(temp.FullName);
        long total = 0;
        foreach (var file in directory.GetFiles("*.akc").OrderByDescending(f => f.LastWriteTimeUtc))
        {
            total += file.Length;
            if (total > MaxCacheBytes) TryDelete(file.FullName);
        }
    }

    public static int Clear()
    {
        if (!System.IO.Directory.Exists(Directory)) return 0;
        var count = 0;
        foreach (var file in System.IO.Directory.EnumerateFiles(Directory))
        {
            TryDelete(file);
            count++;
        }
        return count;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
