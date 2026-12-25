// The font files inside a PDF, as far as PDF/A looks at them: which characters they have, and how wide these are.
// TrueType fonts can also get other widths and another character map: what a viewer shows doesn't change by that (it
// takes widths from the PDF), but PDF/A wants font and PDF to agree.

using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Dilim.Engines.Fonts;
using Dilim.Engines.Fonts.Cff;

namespace Dilim.Engines.Pdf.PdfA;

/// <summary>A character map ("cmap" subtable) of a TrueType font: character codes and their glyphs.</summary>
internal sealed record CharacterMap(int Platform, int Encoding, Dictionary<int, int> Glyphs)
{
    public bool IsUnicode => Platform == 3 && Encoding is 1 or 10 || Platform == 0;
    public bool IsSymbol => Platform == 3 && Encoding == 0;
    public bool IsMacRoman => Platform == 1 && Encoding == 0;
}

internal sealed class TrueTypeProgram
{
    private readonly SfntFont _font;
    private readonly byte[] _metrics;
    private readonly int _metricCount;
    private readonly double _unitsPerEm;
    private List<CharacterMap>? _maps;
    private Dictionary<string, int>? _names;

    private TrueTypeProgram(SfntFont font)
    {
        _font = font;
        _metrics = font["hmtx"] ?? [];
        _metricCount = font["hhea"] is { Length: >= 36 } hhea ? FontTables.NumberOfMetrics(hhea) : 0;
        _unitsPerEm = font["head"] is { Length: >= 20 } head && FontTables.UnitsPerEm(head) is > 0 and var units ? units : 1000;
        GlyphCount = font.GlyphCount;
    }

    public int GlyphCount { get; }

    /// <summary>The CFF outlines of an OpenType font, or null.</summary>
    public byte[]? Cff => _font["CFF "];

    /// <summary>Reads a TrueType font as leniently as viewers do: a table that runs over the end of the file is cut.</summary>
    /// <returns>Null when it isn't a font, or lacks what is needed to draw with it.</returns>
    public static TrueTypeProgram? Read(byte[] data)
    {
        try
        {
            if (!SfntFont.IsSfnt(data))
                return null;
            var r = new BigEndianReader(data);
            var flavor = r.U32();
            if (flavor == SfntFont.CollectionTag)
                return null;
            var font = new SfntFont(flavor == SfntFont.AppleTrueTypeFlavor ? SfntFont.TrueTypeFlavor : flavor);
            int count = r.U16();
            r.Skip(6);
            for (var i = 0; i < count && r.Remaining >= 16; i++)
            {
                var tag = SfntFont.TagName(r.U32());
                r.Skip(4);
                long offset = r.U32(), length = r.U32();
                if (offset < data.Length)
                    font.Tables[tag] = data.AsSpan((int)offset, (int)Math.Min(length, data.Length - offset)).ToArray();
            }
            return From(font);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    public static TrueTypeProgram? From(SfntFont font)
    {
        var isComplete = font["maxp"] is { Length: >= 6 } && font["head"] is { Length: >= 54 }
            && (font["CFF "] is not null || font["glyf"] is not null && font["loca"] is not null && font["hhea"] is { Length: >= 36 } && font["hmtx"] is not null);
        return isComplete ? new TrueTypeProgram(font) : null;
    }

    /// <summary>What a PDF tells about a font (its "font descriptor"), without the font file.</summary>
    public PdfNode Description(string name)
    {
        var (head, hhea, post, os2) = (_font.Require("head"), _font.Require("hhea"), _font["post"], _font["OS/2"]);
        var ascent = Units(hhea, 4);
        var description = new PdfNode { Indirect = true };
        description["/Type"] = PdfNode.Name("/FontDescriptor");
        description["/FontName"] = PdfNode.Name(name);
        var slope = post is { Length: >= 16 } ? BinaryPrimitives.ReadInt32BigEndian(post.AsSpan(4)) / 65536.0 : 0;
        var isFixed = post is { Length: >= 16 } && BinaryPrimitives.ReadUInt32BigEndian(post.AsSpan(12)) != 0;
        description["/Flags"] = (isFixed ? 1 : 0) | (slope != 0 ? 64 : 0);
        description["/FontBBox"] = new object?[] { Units(head, 36), Units(head, 38), Units(head, 40), Units(head, 42) };
        description["/ItalicAngle"] = slope;
        description["/Ascent"] = ascent;
        description["/Descent"] = Units(hhea, 6);
        description["/CapHeight"] = os2 is { Length: >= 90 } && Units(os2, 88) is > 0 and var capitals ? capitals : ascent;
        description["/StemV"] = os2 is { Length: >= 6 } && BinaryPrimitives.ReadUInt16BigEndian(os2.AsSpan(4)) >= 600 ? 140 : 80;
        return description;

        double Units(byte[] table, int at) => Math.Round(BinaryPrimitives.ReadInt16BigEndian(table.AsSpan(at)) * 1000 / _unitsPerEm);
    }

    private int Advance(int glyph)
    {
        var at = Math.Min(glyph, _metricCount - 1) * 4;
        return at >= 0 && at + 2 <= _metrics.Length ? BinaryPrimitives.ReadUInt16BigEndian(_metrics.AsSpan(at)) : 0;
    }

    /// <summary>The width of a glyph in thousandths of the font size.</summary>
    public double Width(int glyph) => Advance(glyph) * 1000 / _unitsPerEm;

    // ───────── Character maps ─────────

    public IReadOnlyList<CharacterMap> Maps => _maps ??= ReadMaps(_font["cmap"] ?? []);

    private static List<CharacterMap> ReadMaps(byte[] cmap)
    {
        var maps = new List<CharacterMap>();
        try
        {
            var r = new BigEndianReader(cmap);
            if (r.Remaining < 4)
                return maps;
            r.Skip(2);
            int count = r.U16();
            for (var i = 0; i < count; i++)
            {
                int platform = r.U16(), encoding = r.U16();
                var offset = (int)r.U32();
                maps.Add(new CharacterMap(platform, encoding, ReadMap(cmap, offset)));
            }
        }
        catch (InvalidDataException)
        {
            // cut short: the maps read so far
        }
        return maps;
    }

    private static Dictionary<int, int> ReadMap(byte[] cmap, int offset)
    {
        var glyphs = new Dictionary<int, int>();
        try
        {
            var r = new BigEndianReader(cmap, offset);
            switch (r.U16())
            {
                case 0:
                    r.Skip(4);
                    for (var code = 0; code < 256; code++)
                        if (r.U8() is > 0 and var glyph)
                            glyphs[code] = glyph;
                    break;
                case 4:
                    r.Skip(4);
                    var segments = r.U16() / 2;
                    r.Skip(6);
                    var ends = Enumerable.Range(0, segments).Select(_ => (int)r.U16()).ToArray();
                    r.Skip(2);
                    var starts = Enumerable.Range(0, segments).Select(_ => (int)r.U16()).ToArray();
                    var deltas = Enumerable.Range(0, segments).Select(_ => (int)r.U16()).ToArray();
                    var rangesAt = r.Position;
                    var ranges = Enumerable.Range(0, segments).Select(_ => (int)r.U16()).ToArray();
                    for (var s = 0; s < segments; s++)
                    {
                        for (var code = starts[s]; code <= ends[s] && code != 0xFFFF; code++)
                        {
                            var glyph = code;
                            if (ranges[s] != 0)
                            {
                                var at = rangesAt + s * 2 + ranges[s] + (code - starts[s]) * 2;
                                if (at + 2 > cmap.Length)
                                    break;
                                glyph = BinaryPrimitives.ReadUInt16BigEndian(cmap.AsSpan(at));
                                if (glyph == 0)
                                    continue;
                            }
                            glyph = (glyph + deltas[s]) & 0xFFFF;
                            if (glyph != 0)
                                glyphs[code] = glyph;
                        }
                    }
                    break;
                case 6:
                    r.Skip(4);
                    int first = r.U16(), length = r.U16();
                    for (var i = 0; i < length; i++)
                        if (r.U16() is > 0 and var glyph)
                            glyphs[first + i] = glyph;
                    break;
                case 12:
                    r.Skip(10);
                    var groups = r.U32();
                    for (var g = 0; g < groups; g++)
                    {
                        long from = r.U32(), to = r.U32(), glyph = r.U32();
                        for (var code = from; code <= Math.Min(to, from + 0xFFFF); code++)
                            glyphs[(int)code] = (int)(glyph + code - from);
                    }
                    break;
            }
        }
        catch (InvalidDataException)
        {
            // cut short: the characters read so far
        }
        return glyphs;
    }

    /// <summary>The glyph of a Unicode letter, or 0.</summary>
    public int Letter(int letter) =>
        Maps.Where(m => m.IsUnicode).Select(m => m.Glyphs.GetValueOrDefault(letter)).FirstOrDefault(g => g > 0);

    /// <summary>The glyph with a name in the "post" table, or 0.</summary>
    public int Named(string name)
    {
        _names ??= ReadNames();
        return _names.GetValueOrDefault(name);
    }

    private Dictionary<string, int> ReadNames()
    {
        var names = new Dictionary<string, int>(StringComparer.Ordinal);
        if (_font["post"] is not { Length: >= 32 } post)
            return names;
        var version = BinaryPrimitives.ReadUInt32BigEndian(post);
        var standard = CffStandardData.MacGlyphNames;
        if (version == 0x00010000)
        {
            for (var glyph = 0; glyph < Math.Min(standard.Length, GlyphCount); glyph++)
                names.TryAdd(standard[glyph], glyph);
        }
        else if (version == 0x00020000)
        {
            try
            {
                var r = new BigEndianReader(post, 32);
                var indices = new int[r.U16()];
                for (var i = 0; i < indices.Length; i++)
                    indices[i] = r.U16();
                var own = new List<string>();
                while (r.Remaining > 0)
                    own.Add(Encoding.Latin1.GetString(r.Span(r.U8())));
                for (var glyph = 0; glyph < indices.Length; glyph++)
                {
                    var index = indices[glyph];
                    if (index < standard.Length) names.TryAdd(standard[index], glyph);
                    else if (index - standard.Length < own.Count) names.TryAdd(own[index - standard.Length], glyph);
                }
            }
            catch (InvalidDataException)
            {
                // cut short: the names read so far
            }
        }
        return names;
    }

    // ───────── Changes ─────────

    /// <summary>The font with other widths for some glyphs (in thousandths of the font size) and, if given, other character maps.</summary>
    /// <param name="maps">Empty for fonts whose characters are found by number.</param>
    /// <param name="only">Leaves out the outlines of all other glyphs, and what only programs need that write with the font.</param>
    public byte[] Changed(IReadOnlyDictionary<int, double> widths, IReadOnlyList<CharacterMap>? maps = null, IReadOnlyCollection<int>? only = null)
    {
        var font = _font.Clone();
        if (only is not null)
        {
            Keep(font, only);
            foreach (var tag in new[] { "OS/2", "post", "name", "kern" })
                font.Tables.Remove(tag);
        }
        if (widths.Count > 0)
        {
            var hmtx = new byte[GlyphCount * 4];
            var widest = 0;
            for (var glyph = 0; glyph < GlyphCount; glyph++)
            {
                var advance = widths.TryGetValue(glyph, out var width) ? Math.Clamp((int)Math.Round(width * _unitsPerEm / 1000), 0, ushort.MaxValue) : Advance(glyph);
                widest = Math.Max(widest, advance);
                BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(glyph * 4), (ushort)advance);
                var side = glyph < _metricCount ? glyph * 4 + 2 : _metricCount * 4 + (glyph - _metricCount) * 2;
                if (side + 2 <= _metrics.Length)
                    _metrics.AsSpan(side, 2).CopyTo(hmtx.AsSpan(glyph * 4 + 2));
            }
            var hhea = (byte[])font.Require("hhea").Clone();
            BinaryPrimitives.WriteUInt16BigEndian(hhea.AsSpan(10), (ushort)widest);
            BinaryPrimitives.WriteUInt16BigEndian(hhea.AsSpan(34), (ushort)GlyphCount);
            font.Tables["hmtx"] = hmtx;
            font.Tables["hhea"] = hhea;
            font.Tables.Remove("hdmx"); // widths for single sizes, which would contradict the new ones
        }
        if (maps is { Count: 0 })
            font.Tables.Remove("cmap");
        else if (maps is not null)
            font.Tables["cmap"] = WriteMaps(maps);
        return font.Write();
    }

    /// <summary>Empties all glyphs but some and the ones these are put together from. Their numbers stay.</summary>
    private void Keep(SfntFont font, IReadOnlyCollection<int> glyphs)
    {
        var outlines = font.Require("glyf");
        var places = GlyfTable.ReadLoca(font.Require("loca"), GlyphCount, FontTables.IndexToLocFormat(font.Require("head")) != 0, outlines.Length);
        var kept = new byte[GlyphCount][];
        Array.Fill(kept, []);
        var open = new Stack<int>(glyphs.Append(0));
        while (open.TryPop(out var glyph))
        {
            if (glyph >= GlyphCount || kept[glyph].Length > 0 || places[glyph].Length == 0)
                continue;
            kept[glyph] = outlines.AsSpan(places[glyph].Offset, places[glyph].Length).ToArray();
            foreach (var part in Parts(kept[glyph]))
                open.Push(part);
        }
        (font.Tables["glyf"], font.Tables["loca"], var isLong) = GlyfTable.Build(kept, longFormat: false);
        font.Tables["head"] = FontTables.WithIndexToLocFormat(font.Require("head"), isLong);
    }

    /// <summary>The glyphs a glyph is put together from, such as a letter and its accent.</summary>
    private static List<int> Parts(byte[] outline)
    {
        var parts = new List<int>();
        if (outline.Length < 10 || (sbyte)outline[0] >= 0)
            return parts;
        var r = new BigEndianReader(outline, 10);
        ushort flags;
        do
        {
            flags = r.U16();
            parts.Add(r.U16());
            r.Skip(((flags & TrueTypeGlyph.ArgsAreWords) != 0 ? 4 : 2)
                + ((flags & TrueTypeGlyph.HasScale) != 0 ? 2 : (flags & TrueTypeGlyph.HasXYScale) != 0 ? 4 : (flags & TrueTypeGlyph.HasTwoByTwo) != 0 ? 8 : 0));
        }
        while ((flags & TrueTypeGlyph.MoreComponents) != 0);
        return parts;
    }

    private static byte[] WriteMaps(IReadOnlyList<CharacterMap> maps)
    {
        var tables = maps.Select(m => WriteMap(m.Glyphs)).ToList();
        var w = new BigEndianWriter();
        w.U16(0);
        w.U16(maps.Count);
        var offset = 4 + maps.Count * 8;
        for (var i = 0; i < maps.Count; i++)
        {
            w.U16(maps[i].Platform);
            w.U16(maps[i].Encoding);
            w.U32((uint)offset);
            offset += tables[i].Length;
        }
        foreach (var table in tables)
            w.Bytes(table);
        return w.ToArray();
    }

    /// <summary>A map in format 4: runs of codes whose glyphs follow each other too.</summary>
    private static byte[] WriteMap(Dictionary<int, int> glyphs)
    {
        var runs = new List<(int First, int Last, int Delta)>();
        foreach (var (code, glyph) in glyphs.Where(g => g.Key is >= 0 and < 0xFFFF).OrderBy(g => g.Key))
        {
            var delta = (glyph - code) & 0xFFFF;
            if (runs.Count > 0 && runs[^1].Last == code - 1 && runs[^1].Delta == delta) runs[^1] = runs[^1] with { Last = code };
            else runs.Add((code, code, delta));
        }
        runs.Add((0xFFFF, 0xFFFF, 1));
        var power = 1 << System.Numerics.BitOperations.Log2((uint)runs.Count);
        var w = new BigEndianWriter();
        w.U16(4);
        w.U16(16 + runs.Count * 8);
        w.U16(0);
        w.U16(runs.Count * 2);
        w.U16(power * 2);
        w.U16(System.Numerics.BitOperations.Log2((uint)runs.Count));
        w.U16((runs.Count - power) * 2);
        foreach (var run in runs) w.U16(run.Last);
        w.U16(0);
        foreach (var run in runs) w.U16(run.First);
        foreach (var run in runs) w.U16(run.Delta);
        foreach (var _ in runs) w.U16(0);
        return w.ToArray();
    }
}

/// <summary>A font with PostScript outlines (CFF).</summary>
internal sealed class CffProgram
{
    private readonly CffFont _font;
    private readonly Type2Interpreter _interpreter;
    private Dictionary<string, int>? _names;
    private Dictionary<int, int>? _characters;

    private CffProgram(CffFont font) => (_font, _interpreter) = (font, new Type2Interpreter(font));

    public static CffProgram? Read(byte[] data)
    {
        try
        {
            return new CffProgram(CffFont.Parse(data));
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            return null;
        }
    }

    public int GlyphCount => _font.GlyphCount;

    /// <summary>The glyph of each code by the font's own encoding (0: none).</summary>
    public int[] Encoding => _font.Encoding;

    /// <summary>The glyph with a name, or -1.</summary>
    public int Named(string name)
    {
        if (_names is null)
        {
            _names = new(StringComparer.Ordinal);
            for (var glyph = 0; glyph < _font.GlyphCount; glyph++)
                if (_font.GlyphName(glyph) is { } own)
                    _names.TryAdd(own, glyph);
        }
        return _names.TryGetValue(name, out var found) ? found : -1;
    }

    public string? NameOf(int glyph) => _font.GlyphName(glyph);

    /// <summary>The glyph of a character number (CID), or -1.</summary>
    public int Character(int cid)
    {
        if (!_font.IsCid || _font.Charset is null)
            return cid < _font.GlyphCount ? cid : -1;
        if (_characters is null)
        {
            _characters = [];
            for (var glyph = 0; glyph < _font.Charset.Length; glyph++)
                _characters.TryAdd(_font.Charset[glyph], glyph);
        }
        return _characters.TryGetValue(cid, out var found) ? found : -1;
    }

    /// <summary>The width of a glyph in thousandths of the font size, or null when its outline is damaged.</summary>
    public double? Width(int glyph)
    {
        try
        {
            _interpreter.Run(glyph);
            var matrix = _font.FontMatrices[Math.Min(_font.FontDictIndex(glyph), _font.FontMatrices.Length - 1)];
            return _interpreter.Width * matrix[0] * 1000;
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            return null;
        }
    }
}

/// <summary>A Type 1 font as PostScript programs use them: a readable part, and an encrypted one with the characters.</summary>
internal sealed partial class Type1Program
{
    private readonly double _scale;

    /// <summary>The widths of the characters by name, in thousandths of the font size.</summary>
    public Dictionary<string, double> Widths { get; } = new(StringComparer.Ordinal);

    /// <summary>The names of the codes by the font's own encoding; null when it is the Standard one.</summary>
    public string?[]? Encoding { get; }

    private Type1Program(byte[] data)
    {
        data = WithoutSections(data);
        var split = data.AsSpan().IndexOf("eexec"u8);
        if (split < 0)
            throw new InvalidDataException("The Type 1 font has no characters.");
        var text = System.Text.Encoding.Latin1.GetString(data, 0, split);
        _scale = Matrix(text) * 1000;
        Encoding = ReadEncoding(text);

        var start = split + 5;
        while (start < data.Length && data[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            start++;
        var secret = data[start..];
        // The encrypted part may be written in hexadecimal digits.
        if (secret.Length >= 4 && secret.Take(4).All(b => PdfStreamData.HexDigit(b) >= 0))
            secret = Convert.FromHexString(string.Concat(secret.Where(b => PdfStreamData.HexDigit(b) >= 0).Select(b => (char)b)) is var hex && hex.Length % 2 == 1 ? hex[..^1] : hex);
        ReadCharacters(Decrypt(secret, 55665, 4));
    }

    public static Type1Program? Read(byte[] data)
    {
        try
        {
            var program = new Type1Program(data);
            return program.Widths.Count > 0 ? program : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Takes out the headers of Windows' form of these fonts (PFB): 0x80, a kind, and the length of a part.</summary>
    private static byte[] WithoutSections(byte[] data)
    {
        if (data.Length < 6 || data[0] != 0x80)
            return data;
        var result = new MemoryStream(data.Length);
        for (var at = 0; at + 6 <= data.Length && data[at] == 0x80 && data[at + 1] is 1 or 2;)
        {
            var length = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at + 2)), (uint)(data.Length - at - 6));
            result.Write(data, at + 6, length);
            at += 6 + length;
        }
        return result.ToArray();
    }

    private static byte[] Decrypt(ReadOnlySpan<byte> data, ushort key, int skip)
    {
        var result = new byte[data.Length];
        for (var i = 0; i < data.Length; i++)
        {
            result[i] = (byte)(data[i] ^ key >> 8);
            key = (ushort)((data[i] + key) * 52845 + 22719);
        }
        return result.Length <= skip ? [] : result[skip..];
    }

    private static double Matrix(string text)
    {
        var at = text.IndexOf("/FontMatrix", StringComparison.Ordinal);
        var open = at < 0 ? -1 : text.IndexOf('[', at);
        return open >= 0 && text[(open + 1)..Math.Min(text.Length, open + 120)].Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var first, ..]
            && double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out var scale) && scale > 0 ? scale : 0.001;
    }

    /// <summary>"dup 65 /A put" for each code after /Encoding; the code may also be written like 8#101.</summary>
    private static string?[]? ReadEncoding(string text)
    {
        var at = text.IndexOf("/Encoding", StringComparison.Ordinal);
        if (at < 0 || StandardEncoding().IsMatch(text, at))
            return null;
        var names = new string?[256];
        foreach (Match entry in EncodingEntry().Matches(text, at))
        {
            var isPlain = !entry.Groups["base"].Success;
            try
            {
                var code = isPlain ? int.Parse(entry.Groups["code"].Value, CultureInfo.InvariantCulture)
                    : Convert.ToInt32(entry.Groups["code"].Value, int.Parse(entry.Groups["base"].Value, CultureInfo.InvariantCulture));
                if (code is >= 0 and < 256)
                    names[code] = entry.Groups["name"].Value;
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
            {
                // not a code: the others are still good
            }
        }
        return names;
    }

    [GeneratedRegex(@"\G/Encoding\s+StandardEncoding\b")]
    private static partial Regex StandardEncoding();

    [GeneratedRegex(@"\bdup\s*(?:(?<base>\d+)#)?(?<code>[0-9A-Fa-f]+)\s*/(?<name>[^\s/\[\]{}()<>%]+)\s*put\b")]
    private static partial Regex EncodingEntry();

    /// <summary>"/A 123 RD …bytes… ND" after /CharStrings: the bytes start with the width.</summary>
    private void ReadCharacters(byte[] data)
    {
        var skip = 4;
        var lenIv = data.AsSpan().IndexOf("/lenIV"u8);
        if (lenIv >= 0 && Number(data, lenIv + 6, out var given, out _))
            skip = given;
        var at = data.AsSpan().IndexOf("/CharStrings"u8);
        if (at < 0)
            return;
        at += 12;
        while (at < data.Length)
        {
            if (data[at] != '/')
            {
                if (data[at] == 'e' && data.AsSpan(at).StartsWith("end"u8) && Widths.Count > 0)
                    return;
                at++;
                continue;
            }
            var end = at + 1;
            while (end < data.Length && data[end] > ' ')
                end++;
            var name = System.Text.Encoding.Latin1.GetString(data, at + 1, end - at - 1);
            if (!Number(data, end, out var length, out var next) || length < 0)
            {
                at = end;
                continue;
            }
            // "RD" or "-|", then one space, then the bytes.
            while (next < data.Length && data[next] <= ' ')
                next++;
            while (next < data.Length && data[next] > ' ')
                next++;
            next++;
            if (next + length > data.Length)
                return;
            var code = skip < 0 ? data.AsSpan(next, length).ToArray() : Decrypt(data.AsSpan(next, length), 4330, skip);
            if (Width(code) is { } width)
                Widths[name] = width * _scale;
            at = next + length;
        }
    }

    private static bool Number(byte[] data, int at, out int value, out int end)
    {
        while (at < data.Length && data[at] <= ' ')
            at++;
        end = at;
        while (end < data.Length && data[end] is (>= (byte)'0' and <= (byte)'9') or (byte)'-')
            end++;
        return int.TryParse(data.AsSpan(at, end - at), CultureInfo.InvariantCulture, out value);
    }

    /// <summary>The width from "side width hsbw", or "x y width height sbw".</summary>
    private static double? Width(byte[] code)
    {
        var stack = new List<double>();
        for (var i = 0; i < code.Length; i++)
        {
            int b = code[i];
            if (b >= 32)
            {
                if (b <= 246) stack.Add(b - 139);
                else if (b <= 250 && i + 1 < code.Length) stack.Add((b - 247) * 256 + code[++i] + 108);
                else if (b <= 254 && i + 1 < code.Length) stack.Add(-(b - 251) * 256 - code[++i] - 108);
                else if (i + 4 < code.Length)
                {
                    stack.Add(BinaryPrimitives.ReadInt32BigEndian(code.AsSpan(i + 1)));
                    i += 4;
                }
                continue;
            }
            if (b == 13 && stack.Count >= 2)
                return stack[1];
            if (b != 12 || ++i >= code.Length)
                return null;
            if (code[i] == 7 && stack.Count >= 4)
                return stack[2];
            if (code[i] != 12 || stack.Count < 2) // div is the only other thing that may come before the width
                return null;
            var by = stack[^1];
            stack.RemoveAt(stack.Count - 1);
            stack[^1] = by == 0 ? 0 : stack[^1] / by;
        }
        return null;
    }
}
