// The data of PDF streams: taking filters off to read it, and giving it a filter PDF/A allows. LZW and encryption
// filters aren't allowed; text filters (hexadecimal, base 85) only make files larger, so they go as well.

using System.Globalization;
using System.IO.Compression;
using PdfSharp.Pdf;

namespace Dilim.Engines.Pdf.PdfA;

internal static class PdfStreamData
{
    /// <summary>Filters that may stay as they are: general ones and those of picture formats.</summary>
    private static readonly HashSet<string> Allowed =
        ["/FlateDecode", "/RunLengthDecode", "/DCTDecode", "/JPXDecode", "/CCITTFaxDecode", "/JBIG2Decode"];

    private static readonly HashSet<string> Pictures = ["/DCTDecode", "/JPXDecode", "/CCITTFaxDecode", "/JBIG2Decode"];

    /// <summary>The full names of filters; the short ones belong to inline pictures but turn up elsewhere too.</summary>
    public static string FullName(string name) => name switch
    {
        "/Fl" => "/FlateDecode",
        "/LZW" => "/LZWDecode",
        "/AHx" => "/ASCIIHexDecode",
        "/A85" => "/ASCII85Decode",
        "/RL" => "/RunLengthDecode",
        "/DCT" => "/DCTDecode",
        "/CCF" => "/CCITTFaxDecode",
        _ => name,
    };

    /// <summary>The data of a stream without its filters.</summary>
    /// <exception cref="InvalidDataException">The data is damaged, or packed as a picture.</exception>
    public static byte[] Plain(PdfDictionary stream)
    {
        var (data, left) = Unpack(stream.Stream.Value, Filters(stream.Elements["/Filter"], stream.Elements["/DecodeParms"] ?? stream.Elements["/DP"]));
        return left.Count == 0 ? data : throw new InvalidDataException("The data is a picture.");
    }

    /// <summary>The filters of a stream by their full names.</summary>
    public static IReadOnlyList<string> Names(PdfDictionary stream) => [.. Filters(stream.Elements["/Filter"], null).Select(f => f.Name)];

    /// <summary>Data with the general filters taken off; a picture's own filter stays (<c>Left</c>).</summary>
    public static byte[] PictureData(PdfDictionary stream, out string? pictureFilter)
    {
        var (data, left) = Unpack(stream.Stream.Value, Filters(stream.Elements["/Filter"], stream.Elements["/DecodeParms"] ?? stream.Elements["/DP"]));
        pictureFilter = left.Count > 0 ? left[0].Name : null;
        return data;
    }

    /// <summary>Data, filter and filter settings as they go into a PDF/A file.</summary>
    public static (byte[] Data, object? Filter, object? Parms) ForPdfA(byte[] data, object? filter, object? parms, bool compress)
    {
        if (!compress)
            return (data, null, null);
        var filters = Filters(filter, parms);
        if (filters.Count > 0 && filters.TrueForAll(f => Allowed.Contains(f.Name)) && filters.TrueForAll(f => f.Written == f.Name))
            return (data, filter, parms);
        var (plain, left) = Unpack(data, filters);
        if (left.Count == 0)
        {
            var packed = Deflate(plain);
            return packed.Length < plain.Length ? (packed, new PdfRawName("/FlateDecode"), null) : (plain, null, null);
        }
        return (plain,
            left.Count == 1 ? new PdfRawName(left[0].Name) : left.Select(f => (object?)new PdfRawName(f.Name)).ToArray(),
            left.TrueForAll(f => f.Parms is null) ? null : left.Count == 1 ? left[0].Parms : left.Select(f => (object?)f.Parms).ToArray());
    }

    private readonly record struct Filter(string Name, string Written, PdfDictionary? Parms);

    private static List<Filter> Filters(object? filter, object? parms)
    {
        filter = Resolved(filter);
        parms = Resolved(parms);
        var result = new List<Filter>();
        if (NameOf(filter) is { } single)
        {
            result.Add(new Filter(FullName(single), single, parms as PdfDictionary ?? Item(parms, 0) as PdfDictionary));
        }
        else
        {
            for (var i = 0; i < Count(filter); i++)
            {
                var name = NameOf(Item(filter, i)) ?? throw new InvalidDataException("A stream has an unknown filter.");
                result.Add(new Filter(FullName(name), name, Item(parms, i) as PdfDictionary ?? (Count(filter) == 1 ? parms as PdfDictionary : null)));
            }
        }
        return result;
    }

    private static object? Resolved(object? value) => value is PdfItem item ? PdfCompressor.Resolve(item) : value;

    private static string? NameOf(object? value) => value switch
    {
        PdfName name => name.Value,
        PdfRawName name => name.Value,
        _ => null,
    };

    private static int Count(object? value) => value switch
    {
        PdfArray array => array.Elements.Count,
        object?[] array => array.Length,
        _ => 0,
    };

    private static object? Item(object? value, int index) => index >= Count(value) ? null : value switch
    {
        PdfArray array => Resolved(array.Elements[index]),
        object?[] array => Resolved(array[index]),
        _ => null,
    };

    /// <summary>Takes the general filters off, up to a picture's own.</summary>
    private static (byte[] Data, List<Filter> Left) Unpack(byte[] data, List<Filter> filters)
    {
        for (var i = 0; i < filters.Count; i++)
        {
            var (name, _, parms) = filters[i];
            if (Pictures.Contains(name))
                return (data, filters[i..]);
            data = name switch
            {
                "/FlateDecode" => Unpredict(Inflate(data), parms),
                "/LZWDecode" => Unpredict(UndoLzw(data, Setting(parms, "/EarlyChange", 1)), parms),
                "/ASCIIHexDecode" => UndoHex(data),
                "/ASCII85Decode" => UndoBase85(data),
                "/RunLengthDecode" => PdfCompressor.UndoRunLength(data),
                "/Crypt" => data, // PDFsharp has decrypted it
                _ => throw new InvalidDataException($"The filter {name} is unknown."),
            };
        }
        return (data, []);
    }

    private static int Setting(PdfDictionary? parms, string key, int fallback) =>
        parms is null ? fallback : (int)(PdfItems.Number(parms.Get(key)) ?? fallback);

    // ───────── Flate ─────────

    /// <summary>
    /// Unpacks zlib data. Viewers draw what they can of a stream that ends too early or has a wrong checksum, so what
    /// was unpacked before the damage is kept.
    /// </summary>
    public static byte[] Inflate(byte[] data)
    {
        var output = new MemoryStream(data.Length * 4);
        if (Copy(new ZLibStream(new MemoryStream(data), CompressionMode.Decompress), output) || output.Length > 0)
            return output.ToArray();
        // No zlib header: plain deflate data.
        if (data.Length > 2 && (Copy(new DeflateStream(new MemoryStream(data), CompressionMode.Decompress), output) || output.Length > 0))
            return output.ToArray();
        return data.Length < 8 ? [] : throw new InvalidDataException("Packed data is damaged.");

        static bool Copy(Stream input, MemoryStream output)
        {
            using (input)
            {
                var buffer = new byte[81920];
                try
                {
                    int read;
                    while ((read = input.Read(buffer)) > 0)
                        output.Write(buffer, 0, read);
                    return true;
                }
                catch (InvalidDataException)
                {
                    return false;
                }
            }
        }
    }

    public static byte[] Deflate(byte[] data)
    {
        using var output = new MemoryStream(data.Length / 3 + 64);
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(data);
        return output.ToArray();
    }

    /// <summary>Reverses the prediction of PNG (/Predictor 10 and up) or TIFF (2) that general filters may have.</summary>
    private static byte[] Unpredict(byte[] data, PdfDictionary? parms)
    {
        var predictor = Setting(parms, "/Predictor", 1);
        if (predictor < 2)
            return data;
        var colors = Math.Clamp(Setting(parms, "/Colors", 1), 1, 64);
        var bits = Setting(parms, "/BitsPerComponent", 8);
        var columns = Math.Max(1, Setting(parms, "/Columns", 1));
        var stride = checked((int)(((long)colors * bits * columns + 7) / 8));
        var pixel = Math.Max(1, colors * bits / 8);
        if (predictor == 2)
        {
            if (bits != 8)
                throw new InvalidDataException("This prediction of packed data isn't supported.");
            var plain = (byte[])data.Clone();
            for (var row = 0; row < plain.Length; row += stride)
                for (var x = row + pixel; x < Math.Min(row + stride, plain.Length); x++)
                    plain[x] += plain[x - pixel];
            return plain;
        }
        // The last row may be cut short: it is filled up with zeros and cut again.
        var rows = (data.Length + stride) / (stride + 1);
        var whole = data;
        var missing = rows * (stride + 1) - data.Length;
        if (missing > 0)
            Array.Resize(ref whole, data.Length + missing);
        var result = PdfCompressor.UndoPngPredictor(whole, stride, rows, pixel) ?? throw new InvalidDataException("Packed data is damaged.");
        return missing > 0 ? result[..Math.Max(0, result.Length - missing)] : result;
    }

    // ───────── Older filters ─────────

    /// <summary>LZW with codes of 9 to 12 bits, as in TIFF; 256 clears the table, 257 ends the data.</summary>
    private static byte[] UndoLzw(byte[] data, int earlyChange)
    {
        var output = new MemoryStream(data.Length * 4);
        var prefix = new int[4096];
        var suffix = new byte[4096];
        var length = new int[4096];
        for (var i = 0; i < 256; i++)
            (suffix[i], length[i]) = ((byte)i, 1);
        var (next, width, previous) = (258, 9, -1);
        var text = new byte[4097];
        uint bits = 0;
        var available = 0;
        foreach (var b in data)
        {
            bits = bits << 8 | b;
            available += 8;
            if (available < width)
                continue;
            var code = (int)(bits >> (available - width)) & ((1 << width) - 1);
            available -= width;
            if (code == 257)
                break;
            if (code == 256)
            {
                (next, width, previous) = (258, 9, -1);
                continue;
            }
            if (code > next || code == next && previous < 0)
                break; // damaged: what was read so far stands
            var source = code < next ? code : previous;
            var count = length[source];
            for (var (at, c) = (count - 1, source); at >= 0; at--, c = prefix[c])
                text[at] = suffix[c];
            if (code == next)
                text[count++] = text[0];
            output.Write(text, 0, count);
            if (previous >= 0 && next < 4096)
            {
                (prefix[next], suffix[next], length[next]) = (previous, text[0], length[previous] + 1);
                next++;
            }
            if (next + earlyChange >= 1 << width && width < 12)
                width++;
            previous = code;
        }
        return output.ToArray();
    }

    private static byte[] UndoHex(byte[] data)
    {
        var output = new MemoryStream(data.Length / 2);
        var high = -1;
        foreach (var b in data)
        {
            if (b == '>')
                break;
            var digit = HexDigit(b);
            if (digit < 0)
                continue;
            if (high < 0)
            {
                high = digit;
                continue;
            }
            output.WriteByte((byte)(high << 4 | digit));
            high = -1;
        }
        if (high >= 0)
            output.WriteByte((byte)(high << 4));
        return output.ToArray();
    }

    /// <summary>The value of a hexadecimal digit, or -1.</summary>
    public static int HexDigit(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - '0',
        >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
        >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
        _ => -1,
    };

    private static byte[] UndoBase85(byte[] data)
    {
        var output = new MemoryStream(data.Length);
        Span<byte> group = stackalloc byte[5];
        var count = 0;
        foreach (var b in data)
        {
            if (b == '~')
                break;
            if (b == 'z' && count == 0)
            {
                output.Write([0, 0, 0, 0]);
                continue;
            }
            if (b is < (byte)'!' or > (byte)'u')
                continue;
            group[count++] = (byte)(b - '!');
            if (count == 5)
            {
                Write(group, 4, output);
                count = 0;
            }
        }
        if (count > 1)
        {
            group[count..].Fill(84);
            Write(group, count - 1, output);
        }
        return output.ToArray();

        static void Write(ReadOnlySpan<byte> group, int bytes, MemoryStream output)
        {
            uint value = 0;
            foreach (var digit in group)
                value = unchecked(value * 85 + digit);
            for (var i = 0; i < bytes; i++)
                output.WriteByte((byte)(value >> (24 - 8 * i)));
        }
    }
}

/// <summary>Reading values of PDFsharp dictionaries, whether they are written in place or as objects of their own.</summary>
internal static class PdfItems
{
    public static PdfItem? Get(this PdfDictionary dictionary, string key) => PdfCompressor.Resolve(dictionary.Elements[key]);

    public static PdfDictionary? Dict(this PdfDictionary dictionary, string key) => dictionary.Get(key) as PdfDictionary;

    public static PdfArray? Array(this PdfDictionary dictionary, string key) => dictionary.Get(key) as PdfArray;

    /// <summary>A name with its slash, or null.</summary>
    public static string? NameOf(this PdfDictionary dictionary, string key) => (dictionary.Get(key) as PdfName)?.Value;

    public static PdfItem? At(this PdfArray array, int index) =>
        index < array.Elements.Count ? PdfCompressor.Resolve(array.Elements[index]) : null;

    public static double? NumberAt(this PdfArray array, int index) => Number(array.At(index));

    public static double? NumberOf(this PdfDictionary dictionary, string key) => Number(dictionary.Get(key));

    public static double? Number(PdfItem? item) => item switch
    {
        PdfInteger n => n.Value,
        PdfReal n => n.Value,
        PdfLongInteger n => n.Value,
        PdfIntegerObject n => n.Value,
        PdfRealObject n => n.Value,
        PdfLongIntegerObject n => n.Value,
        _ => null,
    };

    public static bool Flag(this PdfDictionary dictionary, string key) => dictionary.Get(key) switch
    {
        PdfBoolean flag => flag.Value,
        PdfBooleanObject flag => flag.Value,
        _ => false,
    };

    /// <summary>A number as it is written in a content stream.</summary>
    public static string Text(double value)
    {
        var text = value.ToString("0.######", CultureInfo.InvariantCulture);
        return text == "-0" ? "0" : text;
    }
}
