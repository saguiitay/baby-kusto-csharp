// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Buffers;
using System.Runtime.CompilerServices;

namespace BabyKusto.Cli.Sources;

/// <summary>
/// A forward-only RFC 4180 reader that exposes each record's fields as spans over a reusable buffer,
/// so callers parse numbers and dates without allocating strings. Quoted fields may contain
/// delimiters, newlines and doubled quotes; blank lines are skipped. A quoted field followed by
/// anything but a delimiter or line end makes the record malformed (the rest of the line is skipped).
/// </summary>
internal sealed class CsvReader : IDisposable
{
    private readonly TextReader _reader;
    private readonly char _delimiter;
    private readonly SearchValues<char> _stops;
    private readonly char[] _input = ArrayPool<char>.Shared.Rent(1 << 16);
    private int _pos, _len;
    private bool _eof;
    private char[] _record = ArrayPool<char>.Shared.Rent(1024);
    private int _recordLength;
    private int[] _bounds = new int[32];

    public CsvReader(TextReader reader, char delimiter)
    {
        _reader = reader;
        _delimiter = delimiter;
        _stops = SearchValues.Create([delimiter, '\r', '\n']);
    }

    public int FieldCount { get; private set; }

    public ReadOnlySpan<char> this[int field] => _record.AsSpan(_bounds[2 * field], _bounds[2 * field + 1] - _bounds[2 * field]);

    public string GetString(int field) => new(this[field]);

    public string[] GetFields()
    {
        var fields = new string[FieldCount];
        for (var i = 0; i < fields.Length; i++) fields[i] = GetString(i);
        return fields;
    }

    /// <summary>Reads the next record. Returns false at end of input; sets <paramref name="malformed"/> for bad quoting.</summary>
    public bool Read(out bool malformed)
    {
        malformed = false;
        _recordLength = 0;
        FieldCount = 0;

        // Skip blank lines.
        while (true)
        {
            if (!Ensure()) return false;
            var c = _input[_pos];
            if (c is not ('\r' or '\n')) break;
            _pos++;
        }

        while (true)
        {
            var start = _recordLength;
            if (Ensure() && _input[_pos] == '"')
            {
                _pos++;
                if (!ReadQuoted())
                {
                    malformed = true;
                    return true;
                }
                if (Ensure() && _input[_pos] != _delimiter && _input[_pos] is not ('\r' or '\n'))
                {
                    SkipLine();
                    malformed = true;
                    return true;
                }
            }
            else
            {
                ReadUnquoted();
            }
            AddField(start);

            if (!Ensure()) return true;
            var c = _input[_pos++];
            if (c == _delimiter) continue;
            if (c == '\r' && Ensure() && _input[_pos] == '\n') _pos++;
            return true;
        }
    }

    private void ReadUnquoted()
    {
        while (Ensure())
        {
            var span = _input.AsSpan(_pos, _len - _pos);
            var stop = span.IndexOfAny(_stops);
            if (stop < 0)
            {
                Append(span);
                _pos = _len;
                continue;
            }
            Append(span[..stop]);
            _pos += stop;
            return;
        }
    }

    /// <summary>Reads a quoted field's content after the opening quote; false if it never closes.</summary>
    private bool ReadQuoted()
    {
        while (Ensure())
        {
            var span = _input.AsSpan(_pos, _len - _pos);
            var quote = span.IndexOf('"');
            if (quote < 0)
            {
                Append(span);
                _pos = _len;
                continue;
            }
            Append(span[..quote]);
            _pos += quote + 1;
            if (Ensure() && _input[_pos] == '"')
            {
                Append("\"");
                _pos++;
                continue;
            }
            return true;
        }
        return false;
    }

    private void SkipLine()
    {
        while (Ensure())
        {
            var span = _input.AsSpan(_pos, _len - _pos);
            var stop = span.IndexOfAny('\r', '\n');
            if (stop < 0) { _pos = _len; continue; }
            _pos += stop + 1;
            return;
        }
    }

    private void AddField(int start)
    {
        if (2 * FieldCount + 2 > _bounds.Length) Array.Resize(ref _bounds, _bounds.Length * 2);
        _bounds[2 * FieldCount] = start;
        _bounds[2 * FieldCount + 1] = _recordLength;
        FieldCount++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Ensure() => _pos < _len || Fill();

    private bool Fill()
    {
        if (_eof) return false;
        _len = _reader.Read(_input, 0, _input.Length);
        _pos = 0;
        _eof = _len == 0;
        return !_eof;
    }

    private void Append(ReadOnlySpan<char> chars)
    {
        if (_recordLength + chars.Length > _record.Length)
        {
            var larger = ArrayPool<char>.Shared.Rent(Math.Max(_record.Length * 2, _recordLength + chars.Length));
            _record.AsSpan(0, _recordLength).CopyTo(larger);
            ArrayPool<char>.Shared.Return(_record);
            _record = larger;
        }
        chars.CopyTo(_record.AsSpan(_recordLength));
        _recordLength += chars.Length;
    }

    public void Dispose()
    {
        ArrayPool<char>.Shared.Return(_input);
        ArrayPool<char>.Shared.Return(_record);
    }
}
