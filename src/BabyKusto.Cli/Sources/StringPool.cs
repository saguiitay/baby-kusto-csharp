// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace BabyKusto.Cli.Sources;

/// <summary>
/// Deduplicates a column's repeated short strings, so low-cardinality text is allocated once. Pooled
/// strings get a stable id (an index into <see cref="Values"/>, with 0 for empty); others get -1.
/// </summary>
internal sealed class StringPool
{
    private const int MaxEntries = 50_000, MaxLength = 128;
    private readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal) { [""] = 0 };
    private readonly Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> _lookup;

    public StringPool() => _lookup = _ids.GetAlternateLookup<ReadOnlySpan<char>>();

    public List<string> Values { get; } = [""];

    public string Get(ReadOnlySpan<char> text, out int id)
    {
        if (text.Length > MaxLength) { id = -1; return new string(text); }
        if (_lookup.TryGetValue(text, out id)) return Values[id];
        var value = new string(text);
        id = Add(value);
        return value;
    }

    public string Get(string text, out int id)
    {
        if (text.Length > MaxLength) { id = -1; return text; }
        if (_ids.TryGetValue(text, out id)) return Values[id];
        id = Add(text);
        return text;
    }

    private int Add(string value)
    {
        if (value.Length > MaxLength || Values.Count >= MaxEntries) return -1;
        _ids.Add(value, Values.Count);
        Values.Add(value);
        return Values.Count - 1;
    }
}
