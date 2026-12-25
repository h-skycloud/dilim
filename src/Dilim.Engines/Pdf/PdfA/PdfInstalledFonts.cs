// Fonts a PDF names but doesn't contain. Viewers write such text with the font of that name installed in Windows, so
// that is how the sheet has looked all along; Dilim puts the same font into the file, as PDF/A asks for.

using System.Buffers.Binary;
using Dilim.Engines.Fonts;
using SkiaSharp;

namespace Dilim.Engines.Pdf.PdfA;

/// <summary>Looks fonts up by the names PDFs give them. Not for use by several threads at once.</summary>
internal sealed class PdfInstalledFonts
{
    /// <summary>The fonts every viewer has to know without having them, and the ones in Windows made to the same widths.</summary>
    private static readonly (string Name, string Installed)[] Standard = [("helvetica", "arial"), ("times", "timesnewroman"), ("courier", "couriernew")];

    /// <summary>Style words in font names, longer ones before those they contain.</summary>
    private static readonly (string Word, int Weight, bool Italic, bool Narrow)[] Words =
    [
        ("extralight", 200, false, false), ("ultralight", 200, false, false), ("semilight", 350, false, false),
        ("semibold", 600, false, false), ("demibold", 600, false, false), ("extrabold", 800, false, false), ("ultrabold", 800, false, false),
        ("condensed", 0, false, true), ("narrow", 0, false, true), ("regular", 0, false, false), ("oblique", 0, true, false), ("medium", 500, false, false),
        ("italic", 0, true, false), ("normal", 0, false, false), ("light", 300, false, false), ("black", 900, false, false), ("heavy", 900, false, false),
        ("roman", 0, false, false), ("bold", 700, false, false), ("demi", 600, false, false), ("thin", 100, false, false), ("ps", 0, false, false), ("mt", 0, false, false),
    ];

    private static readonly string[] Tables = ["head", "hhea", "hmtx", "maxp", "glyf", "loca", "cmap", "post", "OS/2", "cvt ", "fpgm", "prep", "fvar"];

    private readonly Dictionary<string, TrueTypeProgram?> _found = new(StringComparer.Ordinal);
    private List<(string Letters, string Family)>? _families;

    /// <summary>The installed font a PDF means by a name ("Arial,Bold", "TimesNewRomanPS-BoldItalicMT"), or null.</summary>
    public TrueTypeProgram? Find(string name)
    {
        if (!_found.TryGetValue(name, out var program))
            _found[name] = program = Search(Letters(name.Length > 7 && name[6] == '+' ? name[7..] : name));
        return program;
    }

    private static string Letters(string? name) => string.Concat((name ?? "").Where(char.IsLetterOrDigit)).ToLowerInvariant();

    private TrueTypeProgram? Search(string name)
    {
        _families ??= [.. SKFontManager.Default.FontFamilies.Select(f => (Letters(f), f)).Where(f => f.Item1.Length > 0).OrderByDescending(f => f.Item1.Length)];
        var names = Standard.Where(s => name.StartsWith(s.Name, StringComparison.Ordinal)).Select(s => s.Installed + name[s.Name.Length..]).Prepend(name);
        foreach (var wanted in names)
            foreach (var (letters, family) in _families)
                if (wanted.StartsWith(letters, StringComparison.Ordinal) && Style(wanted[letters.Length..]) is var (weight, italic, narrow)
                    && Load(wanted, family, weight, italic, narrow) is { } program)
                    return program;
        return null;
    }

    /// <summary>Reads what follows the family in a name; null when there is more than style in it.</summary>
    private static (int Weight, bool Italic, bool Narrow)? Style(string rest)
    {
        var (weight, italic, narrow) = (400, false, false);
        while (rest.Length > 0)
        {
            var word = Words.FirstOrDefault(w => rest.StartsWith(w.Word, StringComparison.Ordinal));
            if (word.Word is null)
                return null;
            weight = word.Weight > 0 ? word.Weight : weight;
            italic |= word.Italic;
            narrow |= word.Narrow;
            rest = rest[word.Word.Length..];
        }
        return (weight, italic, narrow);
    }

    private static TrueTypeProgram? Load(string wanted, string family, int weight, bool italic, bool narrow)
    {
        using var style = new SKFontStyle(weight, (int)(narrow ? SKFontStyleWidth.Condensed : SKFontStyleWidth.Normal), italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);
        using var face = SKFontManager.Default.MatchFamily(family, style);
        if (face is null)
            return null;
        // Windows gives the nearest style a family has. Another look than the one asked for doesn't help.
        var isNear = Math.Abs(face.FontWeight - weight) <= 50 && face.FontSlant != SKFontStyleSlant.Upright == italic && (!narrow || face.FontWidth < (int)SKFontStyleWidth.Normal);
        if (!isNear && Letters(face.PostScriptName) != wanted)
            return null;

        var font = new SfntFont(SfntFont.TrueTypeFlavor);
        foreach (var tag in Tables)
            if (face.TryGetTableData(SfntFont.TagValue(tag), out var table) && table.Length > 0)
                font.Tables[tag] = table;
        // A font with adjustable styles holds the outlines of its normal style only.
        if (font.Tables.Remove("fvar") && (weight != 400 || italic || narrow))
            return null;
        return MayBeEmbedded(font["OS/2"]) ? TrueTypeProgram.From(font) : null;
    }

    /// <summary>What the font's maker allows (OS/2 fsType): 2 alone forbids putting it into documents, 0x200 allows only bitmaps.</summary>
    private static bool MayBeEmbedded(byte[]? os2) =>
        os2 is not { Length: >= 10 } || BinaryPrimitives.ReadUInt16BigEndian(os2.AsSpan(8)) is var rights && (rights & 0xF) != 2 && (rights & 0x200) == 0;
}
