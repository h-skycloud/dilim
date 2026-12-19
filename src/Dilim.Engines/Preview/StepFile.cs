// A STEP file (ISO 10303-21), the container of IFC: "#12=IFCWALL('…',#5,$,…);". One quick pass notes where every entry
// starts; an entry is taken apart only when somebody asks for it.

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Dilim.Engines.Preview;

internal readonly record struct StepRef(int Id);

internal readonly record struct StepEnum(string Name);

/// <summary>A value with its type written before it: IFCPARAMETERVALUE(0.5).</summary>
internal sealed record StepTyped(string Type, object?[] Values);

internal sealed class StepFile
{
    private readonly byte[] _data;
    private readonly Dictionary<int, (int Start, int End, int Type)> _entries;
    private readonly List<string> _types = [];
    private readonly Dictionary<string, List<int>> _byType = new(StringComparer.Ordinal);
    private static readonly double[] Powers = [.. Enumerable.Range(0, 23).Select(i => double.Parse("1e" + i, CultureInfo.InvariantCulture))];

    /// <summary>From the header: "IFC4", "IFC2X3"…</summary>
    public string Schema { get; private set; } = "";

    public StepFile(byte[] data, CancellationToken ct)
    {
        _data = data;
        _entries = new(Math.Max(16, data.Length / 70));
        Index(ct);
    }

    private void Index(CancellationToken ct)
    {
        var text = _data.AsSpan();
        var schema = text.IndexOf("FILE_SCHEMA"u8);
        if (schema >= 0)
        {
            var rest = text[schema..Math.Min(text.Length, schema + 400)];
            var open = rest.IndexOf((byte)'\'');
            if (open >= 0 && rest[(open + 1)..].IndexOf((byte)'\'') is > 0 and var length)
                Schema = Encoding.ASCII.GetString(rest.Slice(open + 1, length));
        }
        var at = text.IndexOf("DATA;"u8);
        if (at < 0)
            throw new InvalidDataException("The file has no data section.");
        at += 5;
        var names = new Dictionary<string, int>(StringComparer.Ordinal);
        var lookup = names.GetAlternateLookup<ReadOnlySpan<char>>();
        Span<char> name = stackalloc char[96];
        var count = 0;
        while (at < text.Length)
        {
            if ((++count & 0x3FFF) == 0)
                ct.ThrowIfCancellationRequested();
            // To the next entry, past blanks, comments and the headings of further sections.
            var c = text[at];
            if (c != '#')
            {
                if (c == '/' && at + 1 < text.Length && text[at + 1] == '*')
                {
                    var end = text[at..].IndexOf("*/"u8);
                    at = end < 0 ? text.Length : at + end + 2;
                }
                else
                    at++;
                continue;
            }
            at++;
            var id = 0;
            while (at < text.Length && text[at] is >= (byte)'0' and <= (byte)'9')
                id = unchecked(id * 10 + text[at++] - '0');
            while (at < text.Length && (text[at] <= ' ' || text[at] == '='))
                at++;
            var letters = 0;
            while (at < text.Length && text[at] is var b && (b is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z' or >= (byte)'0' and <= (byte)'9' or (byte)'_'))
            {
                if (letters < name.Length)
                    name[letters++] = char.ToUpperInvariant((char)b);
                at++;
            }
            while (at < text.Length && text[at] <= ' ')
                at++;
            var start = at + 1; // after the bracket
            // The end: the next semicolon outside of a text.
            while (at < text.Length)
            {
                var step = text[at..].IndexOfAny((byte)';', (byte)'\'');
                if (step < 0)
                {
                    at = text.Length;
                    break;
                }
                at += step;
                if (text[at] == ';')
                    break;
                var close = text[(at + 1)..].IndexOf((byte)'\'');
                at = close < 0 ? text.Length : at + close + 2; // a doubled quote simply opens the next text
            }
            if (letters > 0 && start < at)
            {
                if (!lookup.TryGetValue(name[..letters], out var type))
                {
                    type = _types.Count;
                    var key = name[..letters].ToString();
                    names[key] = type;
                    _types.Add(key);
                    _byType[key] = [];
                }
                if (_entries.TryAdd(id, (start, at, type)))
                    _byType[_types[type]].Add(id);
            }
            at++;
        }
    }

    public int Count => _entries.Count;
    public IReadOnlyCollection<string> Types => _types;
    public IReadOnlyList<int> Of(string type) => _byType.TryGetValue(type, out var list) ? list : [];
    public string TypeOf(int id) => _entries.TryGetValue(id, out var entry) ? _types[entry.Type] : "";

    // ───────── Whole entries ─────────

    /// <summary>The values of an entry: double, string, <see cref="StepRef"/>, <see cref="StepEnum"/>, <see cref="StepTyped"/>, object?[] or null.</summary>
    public object?[] Values(int id)
    {
        if (!_entries.TryGetValue(id, out var entry))
            return [];
        var at = entry.Start;
        return List(ref at, entry.End, 0);
    }

    private object?[] List(ref int at, int end, int depth)
    {
        var values = new List<object?>();
        if (depth > 40)
            return [];
        while (at < end)
        {
            var c = _data[at];
            if (c == ')')
            {
                at++;
                break;
            }
            if (c <= ' ' || c == ',')
            {
                at++;
                continue;
            }
            switch (c)
            {
                case (byte)'(':
                    at++;
                    values.Add(List(ref at, end, depth + 1));
                    break;
                case (byte)'#':
                    values.Add(new StepRef(Reference(ref at, end)));
                    break;
                case (byte)'$' or (byte)'*':
                    at++;
                    values.Add(null);
                    break;
                case (byte)'\'':
                    values.Add(Text(ref at, end));
                    break;
                case (byte)'.' when at + 1 < end && _data[at + 1] is >= (byte)'A' and <= (byte)'Z':
                    var close = _data.AsSpan((at + 1)..end).IndexOf((byte)'.');
                    if (close < 0)
                        close = end - at - 1;
                    values.Add(new StepEnum(Encoding.ASCII.GetString(_data, at + 1, close)));
                    at += close + 2;
                    break;
                case (byte)'"':
                    var stop = _data.AsSpan((at + 1)..end).IndexOf((byte)'"');
                    at = stop < 0 ? end : at + stop + 2;
                    values.Add(null);
                    break;
                case >= (byte)'A' and <= (byte)'Z':
                    var from = at;
                    while (at < end && _data[at] != '(' && _data[at] != ',' && _data[at] != ')')
                        at++;
                    var name = Encoding.ASCII.GetString(_data, from, at - from).Trim();
                    if (at < end && _data[at] == '(')
                    {
                        at++;
                        values.Add(new StepTyped(name, List(ref at, end, depth + 1)));
                    }
                    break;
                default:
                    var before = at;
                    values.Add(Number(ref at, end));
                    if (at == before)
                        at++;
                    break;
            }
        }
        return [.. values];
    }

    private int Reference(ref int at, int end)
    {
        at++;
        var id = 0;
        while (at < end && _data[at] is >= (byte)'0' and <= (byte)'9')
            id = unchecked(id * 10 + _data[at++] - '0');
        return id;
    }

    private string Text(ref int at, int end)
    {
        var from = ++at;
        while (at < end)
        {
            if (_data[at] == '\'')
            {
                if (at + 1 < end && _data[at + 1] == '\'')
                {
                    at += 2;
                    continue;
                }
                break;
            }
            at++;
        }
        var text = Encoding.Latin1.GetString(_data, from, Math.Min(at, end) - from);
        at++;
        return text;
    }

    private double Number(ref int at, int end)
    {
        var from = at;
        var negative = false;
        if (at < end && _data[at] is (byte)'-' or (byte)'+')
            negative = _data[at++] == '-';
        long digits = 0;
        int count = 0, places = 0;
        var point = false;
        while (at < end)
        {
            var c = _data[at];
            if (c is >= (byte)'0' and <= (byte)'9')
            {
                if (digits != 0 || c != '0')
                    count++;
                if (count <= 18)
                    digits = digits * 10 + c - '0';
                if (point)
                    places++;
            }
            else if (c == '.' && !point)
                point = true;
            else
                break;
            at++;
        }
        if (at < end && _data[at] is (byte)'E' or (byte)'e' or (byte)'d' or (byte)'D' || count > 15 || places > 22)
        {
            while (at < end && _data[at] is (byte)'E' or (byte)'e' or (byte)'+' or (byte)'-' or >= (byte)'0' and <= (byte)'9' or (byte)'.')
                at++;
            return double.TryParse(_data.AsSpan(from, at - from), NumberStyles.Float, CultureInfo.InvariantCulture, out var exact) ? exact : 0;
        }
        var value = places == 0 ? digits : digits / Powers[places]; // exact: both fit without rounding
        return negative ? -value : value;
    }

    // ───────── The entries a model has by the hundred thousand ─────────

    /// <summary>All numbers of an entry, whatever the brackets: a point, a direction, a list of points.</summary>
    public void Numbers(int id, List<double> into)
    {
        if (!_entries.TryGetValue(id, out var entry))
            return;
        var at = entry.Start;
        while (at < entry.End)
        {
            var c = _data[at];
            if (c is >= (byte)'0' and <= (byte)'9' or (byte)'-' or (byte)'+' or (byte)'.')
                into.Add(Number(ref at, entry.End));
            else if (c == '\'')
                Text(ref at, entry.End);
            else if (c == '#')
                Reference(ref at, entry.End);
            else
                at++;
        }
    }

    /// <summary>A point or direction; two numbers give z = 0.</summary>
    public P3 Point(int id)
    {
        Span<double> values = stackalloc double[3];
        if (_entries.TryGetValue(id, out var entry))
        {
            int at = entry.Start, count = 0;
            while (at < entry.End && count < 3)
            {
                if (_data[at] is >= (byte)'0' and <= (byte)'9' or (byte)'-' or (byte)'+' or (byte)'.')
                    values[count++] = Number(ref at, entry.End);
                else
                    at++;
            }
        }
        return new P3(values[0], values[1], values[2]);
    }

    /// <summary>All references of an entry, in their order.</summary>
    public void References(int id, List<int> into)
    {
        if (!_entries.TryGetValue(id, out var entry))
            return;
        var at = entry.Start;
        while (at < entry.End)
        {
            if (_data[at] == '#')
                into.Add(Reference(ref at, entry.End));
            else if (_data[at] == '\'')
                Text(ref at, entry.End);
            else
                at++;
        }
    }

    /// <summary>True when the entry's last value is .F.: a face loop that runs the other way round.</summary>
    public bool EndsWithFalse(int id)
    {
        if (!_entries.TryGetValue(id, out var entry))
            return false;
        var text = _data.AsSpan(entry.Start, entry.End - entry.Start).TrimEnd(" \t\r\n"u8);
        return text.EndsWith(".F.)"u8) || text.EndsWith(".F. )"u8);
    }

    /// <summary>The whole numbers of one argument, with the length of every inner list: ((1,2,3),(3,4,1,7)).</summary>
    public void Lists(int id, int argument, List<int> numbers, List<int> ends)
    {
        if (!_entries.TryGetValue(id, out var entry))
            return;
        int at = entry.Start, depth = 0, index = 0;
        while (at < entry.End)
        {
            var c = _data[at];
            if (c == '\'')
            {
                Text(ref at, entry.End);
                continue;
            }
            if (c == '(')
                depth++;
            else if (c == ')')
            {
                if (--depth < 0)
                    return;
                if (index == argument && numbers.Count > (ends.Count > 0 ? ends[^1] : 0))
                    ends.Add(numbers.Count);
            }
            else if (c == ',' && depth == 0)
            {
                if (++index > argument)
                    return;
            }
            else if (index == argument && c is >= (byte)'0' and <= (byte)'9')
            {
                numbers.Add((int)Number(ref at, entry.End));
                continue;
            }
            at++;
        }
    }
}
