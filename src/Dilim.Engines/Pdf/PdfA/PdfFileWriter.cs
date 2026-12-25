// Writes a PDF file object by object, from what PDFsharp read and what Dilim changed.
//
// PDFsharp can't write the PDF/A sheets itself: it puts its own XMP packet into every file it saves (PDF/A-1 at most),
// and a page it copies into another document loses its layer settings, its scale (/UserUnit) and its viewports. Here
// every object reachable from the new catalog is copied as it was read, except those with a changed version (PdfNode).

using System.Globalization;
using System.Text;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;

namespace Dilim.Engines.Pdf.PdfA;

/// <summary>A name in the file: its bytes as characters 0–255, with the slash ("/DeviceRGB").</summary>
internal readonly record struct PdfRawName(string Value)
{
    /// <summary>
    /// The bytes behind a name as PDFsharp gives it. It reads names as UTF-8; Dilim keeps bytes, because the names in the
    /// drawing itself are bytes too and have to match.
    /// </summary>
    public static string Of(string name)
    {
        foreach (var c in name)
            if (c > 126)
                return Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(name));
        return name;
    }

    /// <summary>The name PDFsharp gives for these bytes (the other direction of <see cref="Of"/>).</summary>
    public static string Read(string raw)
    {
        foreach (var c in raw)
            if (c >= 0xC0)
                return Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(raw));
        return raw;
    }
}

/// <summary>
/// A dictionary of the file being written, or a stream when it has <see cref="Data"/>. Keys are names with their slash.
/// Values are items of the source (<see cref="PdfItem"/>), other nodes, <see cref="PdfRawName"/>, numbers, booleans,
/// text (<see cref="string"/>), bytes, or arrays of these (<c>object?[]</c>).
/// </summary>
internal sealed class PdfNode
{
    public PdfNode() { }

    /// <summary>A copy of a source dictionary to change; a stream keeps the source's data until it gets its own.</summary>
    public PdfNode(PdfDictionary source)
    {
        foreach (var (key, value) in EntriesOf(source))
            Entries[key] = value;
        Data = source.Stream?.Value;
    }

    /// <summary>
    /// Entries that never go into the new file: other programs' private data, XMP of single objects (PDF/A checks it like
    /// the document's own), references into the document's structure, and print-shop leftovers PDF/A forbids.
    /// </summary>
    private static readonly HashSet<string> Dropped =
    [
        "/Metadata", "/PieceInfo", "/StructParent", "/StructParents", "/OPI", "/Alternates", "/LastModified", "/Thumb",
    ];

    /// <summary>The entries of a source dictionary that belong in the new file, by the bytes of their names.</summary>
    public static IEnumerable<(string Key, object? Value)> EntriesOf(PdfDictionary source)
    {
        foreach (var key in source.Elements.Keys)
            if (!Dropped.Contains(key))
                yield return (PdfRawName.Of(key), source.Elements[key]);
    }

    public Dictionary<string, object?> Entries { get; } = new(StringComparer.Ordinal);

    public byte[]? Data { get; set; }

    /// <summary>Written as an object of its own even without data (shared by several others).</summary>
    public bool Indirect { get; init; }

    public object? this[string key]
    {
        get => Entries.GetValueOrDefault(key);
        set
        {
            if (value is null) Entries.Remove(key);
            else Entries[key] = value;
        }
    }

    public static PdfRawName Name(string name) => new(name);
}

/// <param name="changed">The changed version of source objects: written wherever the original is referred to.</param>
internal sealed class PdfFileWriter(IReadOnlyDictionary<PdfObject, PdfNode> changed)
{
    private readonly Dictionary<object, int> _numbers = new(ReferenceEqualityComparer.Instance);
    private readonly List<object> _objects = [];
    private readonly MemoryStream _out = new();

    /// <summary>The whole file. <paramref name="root"/> is the catalog, <paramref name="info"/> the document information.</summary>
    public byte[] Write(PdfNode root, PdfNode info)
    {
        // The second line marks the file as binary, as PDF/A requires.
        Raw("%PDF-1.7\n%");
        _out.Write([0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n']);
        var rootNumber = NumberOf(root);
        var infoNumber = NumberOf(info);
        var offsets = new List<long>();
        for (var i = 0; i < _objects.Count; i++) // grows while objects refer to further ones
        {
            offsets.Add(_out.Position);
            Raw($"{i + 1} 0 obj\n");
            Body(_objects[i]);
            Raw("\nendobj\n");
        }
        var start = _out.Position;
        Raw($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f\r\n");
        foreach (var offset in offsets)
            Raw(offset.ToString("0000000000", CultureInfo.InvariantCulture) + " 00000 n\r\n");
        var id = Convert.ToHexString(Guid.NewGuid().ToByteArray());
        Raw($"trailer\n<</Size {offsets.Count + 1}/Root {rootNumber} 0 R/Info {infoNumber} 0 R/ID[<{id}><{id}>]>>\nstartxref\n{start}\n%%EOF\n");
        return _out.ToArray();
    }

    private int NumberOf(object item)
    {
        if (_numbers.TryGetValue(item, out var number))
            return number;
        _objects.Add(item);
        return _numbers[item] = _objects.Count;
    }

    // ───────── Objects ─────────

    /// <summary>An object of its own: dictionaries, streams and arrays (simple values are written where they are used).</summary>
    private void Body(object item)
    {
        switch (item)
        {
            case PdfNode node:
                Dictionary(node.Entries.Select(e => (e.Key, e.Value)), node.Data);
                break;
            case PdfDictionary dictionary:
                Dictionary(PdfNode.EntriesOf(dictionary), dictionary.Stream?.Value);
                break;
            case PdfArray array:
                Array(array.Elements);
                break;
            default:
                Value(item);
                break;
        }
    }

    private void Dictionary(IEnumerable<(string Key, object? Value)> entries, byte[]? data)
    {
        if (data is not null)
        {
            Stream(entries, data);
            return;
        }
        Raw("<<");
        foreach (var (key, value) in entries)
        {
            Name(key);
            Value(value);
        }
        Raw(">>");
    }

    private void Stream(IEnumerable<(string Key, object? Value)> entries, byte[] data)
    {
        var all = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in entries)
            all[key] = value;
        // The document's XMP stays readable for programs that search files for it, as PDF/A wants.
        var (packed, filter, parms) = PdfStreamData.ForPdfA(data, all.GetValueOrDefault("/Filter"),
            all.GetValueOrDefault("/DecodeParms") ?? all.GetValueOrDefault("/DP"),
            compress: all.GetValueOrDefault("/Type") is not PdfRawName { Value: "/Metadata" });
        foreach (var key in new[] { "/Filter", "/DecodeParms", "/DP", "/Length", "/F", "/FFilter", "/FDecodeParms", "/DL" })
            all.Remove(key);
        Raw("<<");
        foreach (var (key, value) in all)
        {
            Name(key);
            Value(value);
        }
        if (filter is not null)
        {
            Name("/Filter");
            Value(filter);
        }
        if (parms is not null)
        {
            Name("/DecodeParms");
            Value(parms);
        }
        Raw($"/Length {packed.Length}>>\nstream\n");
        _out.Write(packed);
        Raw("\nendstream");
    }

    private void Array(IEnumerable<object?> items)
    {
        Raw("[");
        var first = true;
        foreach (var item in items)
        {
            if (!first) Raw(" ");
            first = false;
            Value(item);
        }
        Raw("]");
    }

    // ───────── Values ─────────

    private void Value(object? value)
    {
        switch (value)
        {
            case null or PdfNull or PdfNullObject: Raw(" null"); break;
            case PdfReference reference: Value(reference.Value); break;
            case PdfNode node:
                if (node.Data is not null || node.Indirect) Raw($" {NumberOf(node)} 0 R");
                else Body(node);
                break;
            case PdfObject source when changed.TryGetValue(source, out var other): Value(other); break;
            // Another page of the source (a stray reference): it would pull the whole document into this file.
            case PdfDictionary page when page.Elements.GetName("/Type") is "/Page" or "/Pages": Raw(" null"); break;
            case PdfDictionary dictionary:
                if (dictionary.Stream is not null || dictionary.Reference is not null) Raw($" {NumberOf(dictionary)} 0 R");
                else Body(dictionary);
                break;
            case PdfArray array:
                if (array.Reference is not null) Raw($" {NumberOf(array)} 0 R");
                else Body(array);
                break;
            case PdfRawName name: Name(name.Value); break;
            case PdfName name: Name(PdfRawName.Of(name.Value)); break;
            case PdfNameObject name: Name(PdfRawName.Of(name.Value)); break;
            case PdfString text: Bytes(BytesOf(text.Value, text.Encoding)); break;
            case PdfStringObject text: Bytes(BytesOf(text.Value, text.Encoding)); break;
            case string text: Bytes(TextBytes(text)); break;
            case byte[] bytes: Bytes(bytes); break;
            case PdfRectangle box: Array([box.X1, box.Y1, box.X2, box.Y2]); break;
            case object?[] array: Array(array); break;
            case bool flag: Raw(flag ? " true" : " false"); break;
            case PdfBoolean flag: Raw(flag.Value ? " true" : " false"); break;
            case PdfBooleanObject flag: Raw(flag.Value ? " true" : " false"); break;
            default:
                if (Number(value) is not { } number)
                    throw new NotSupportedException($"A PDF value of type {value.GetType().Name}");
                Raw(" " + number);
                break;
        }
    }

    /// <summary>
    /// A number as text. PDF/A allows integers up to 2³¹ − 1 only (AutoCAD writes larger ones): beyond that it is
    /// written as a real number. Ten decimals keep small scales exact.
    /// </summary>
    private static string? Number(object value)
    {
        double real;
        switch (value)
        {
            case int n: return n.ToString(CultureInfo.InvariantCulture);
            case PdfInteger n: return n.Value.ToString(CultureInfo.InvariantCulture);
            case PdfIntegerObject n: return n.Value.ToString(CultureInfo.InvariantCulture);
            case PdfLongInteger n: return Long(n.Value);
            case PdfLongIntegerObject n: return Long(n.Value);
            case long n: return Long(n);
            case double d: real = d; break;
            case PdfReal d: real = d.Value; break;
            case PdfRealObject d: real = d.Value; break;
            default: return null;
        }
        var text = real.ToString("0.##########", CultureInfo.InvariantCulture);
        return text == "-0" ? "0" : text;

        static string Long(long n) => n is >= int.MinValue and <= int.MaxValue
            ? n.ToString(CultureInfo.InvariantCulture)
            : n.ToString(CultureInfo.InvariantCulture) + ".0";
    }

    /// <summary>
    /// A name with everything outside plain ASCII written as #xx. Bytes that aren't UTF-8 are kept: they only have to
    /// match each other.
    /// </summary>
    private void Name(string raw)
    {
        var text = new StringBuilder("/", raw.Length + 8);
        for (var i = 1; i < raw.Length; i++)
        {
            var c = raw[i];
            if (c is > ' ' and <= '~' and not ('%' or '/' or '<' or '>' or '(' or ')' or '[' or ']' or '{' or '}' or '#')) text.Append(c);
            else text.Append('#').Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
        }
        Raw(text.ToString());
    }

    /// <summary>Always in hexadecimal: no escapes to get wrong, and an even number of digits as PDF/A wants.</summary>
    private void Bytes(byte[] bytes) => Raw("<" + Convert.ToHexString(bytes) + ">");

    /// <summary>
    /// The bytes of a source string. PDFsharp keeps one byte per character, except for strings it recognised as Unicode
    /// (they started with a byte order mark), which go back to UTF-16.
    /// </summary>
    internal static byte[] BytesOf(string value, PdfStringEncoding encoding)
    {
        if (encoding != PdfStringEncoding.Unicode && !value.Any(c => c > 0xFF))
            return Encoding.Latin1.GetBytes(value);
        var bytes = new byte[2 + value.Length * 2];
        (bytes[0], bytes[1]) = (0xFE, 0xFF);
        for (var i = 0; i < value.Length; i++)
            (bytes[2 + i * 2], bytes[3 + i * 2]) = ((byte)(value[i] >> 8), (byte)value[i]);
        return bytes;
    }

    /// <summary>Dilim's own text: plain ASCII as it is, everything else as UTF-16 with a byte order mark.</summary>
    private static byte[] TextBytes(string text) =>
        text.All(c => c is >= ' ' and <= '~') ? Encoding.ASCII.GetBytes(text) : BytesOf(text, PdfStringEncoding.Unicode);

    private void Raw(string ascii)
    {
        foreach (var c in ascii)
            _out.WriteByte((byte)c);
    }
}
