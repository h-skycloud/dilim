// A font file as a page: its name, the alphabet, a sentence at growing sizes, and a table of its characters. A font
// without Latin letters (icons, another script) starts with the table, as the sentence would only be empty boxes.

using Dilim.Engines.Fonts;
using SkiaSharp;

namespace Dilim.Engines.Preview;

internal sealed class FontPage : IPageSource
{
    private const float Width = 900, Margin = 36, Cell = 69;
    private const int Columns = 12, MostCharacters = 1800;

    private readonly SKTypeface _face, _label;
    private readonly List<(string Text, float Size, float Y, bool Label)> _lines = [];
    private readonly int[] _characters;
    private readonly float _table, _height;
    private readonly SKColor _ink, _faint;

    /// <param name="path">The font file.</param>
    /// <param name="sample">The sentence to set.</param>
    /// <param name="ink">Text colour (the window's, light or dark).</param>
    public FontPage(string path, string sample, SKColor ink)
    {
        var data = File.ReadAllBytes(path);
        var extension = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        if (extension is "woff" or "woff2" or "eot")
            data = FontFile.Save(FontFile.Load(data), "ttf");
        _face = SKTypeface.FromData(SKData.CreateCopy(data)) ?? throw new InvalidDataException("The font is damaged or of an unknown kind.");
        _label = SKTypeface.FromFamilyName("Segoe UI") ?? SKTypeface.Default;
        _ink = ink;
        _faint = ink.WithAlpha(120);
        _characters = Characters(_face);

        // Icon fonts often hold a few letters by accident: count most of the alphabet.
        var latin = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz".Count(c => _face.GetGlyph(c) != 0) >= 50;
        var y = Margin;
        void Add(string text, float size, bool label = false)
        {
            foreach (var line in Wrap(text, size, label))
            {
                y += size * (label ? 1.2f : 1.15f);
                _lines.Add((line, size, y, label));
                y += size * 0.35f;
            }
        }
        Add(_face.FamilyName, 46, label: !latin);
        y += 10;
        if (latin)
        {
            Add("ABCÇDEFGĞHIİJKLMNOÖPQRSŞTUÜVWXYZ", 26);
            Add("abcçdefgğhıijklmnoöpqrsştuüvwxyz", 26);
            Add("0123456789  .,:;!?  &@#%  ()[]{}  +−×÷=  €₺$£", 26);
            foreach (var size in new[] { 12f, 16, 22, 32, 48, 68 })
            {
                y += 12;
                Add($"{size:0}", 11, label: true);
                Add(sample, size);
            }
            y += 24;
        }
        _table = y;
        _height = y + (_characters.Length + Columns - 1) / Columns * Cell + Margin;
    }

    public string Family => _face.FamilyName;
    public int GlyphCount => _face.GlyphCount;
    public string StyleName => string.Join(" ", new[] { Weight(_face.FontWeight), _face.IsItalic ? "Italic" : "" }.Where(s => s.Length > 0));
    (double Width, double Height) IPageSource.Extent => (Width, _height);
    public bool DrawsInParallel => true;

    private static string Weight(int weight) => weight switch
    {
        <= 150 => "Thin",
        <= 250 => "ExtraLight",
        <= 350 => "Light",
        <= 450 => "Regular",
        <= 550 => "Medium",
        <= 650 => "SemiBold",
        <= 750 => "Bold",
        <= 850 => "ExtraBold",
        _ => "Black",
    };

    /// <summary>The characters the font has, in order: the basic plane, the private use areas of icon fonts, emoji.</summary>
    private static int[] Characters(SKTypeface face)
    {
        var found = new List<int>();
        foreach (var (from, to) in new[] { (0x21, 0xD7FF), (0xE000, 0xFFFD), (0x1F000, 0x1FAFF), (0xF0000, 0xF2000) })
        {
            for (var c = from; c <= to && found.Count < MostCharacters; c++)
            {
                if (c is not (>= 0x7F and <= 0xA0) && face.GetGlyph(c) != 0)
                    found.Add(c);
            }
        }
        return [.. found];
    }

    private List<string> Wrap(string text, float size, bool label)
    {
        using var font = new SKFont(label ? _label : _face, size);
        var lines = new List<string>();
        var line = "";
        foreach (var word in text.Split(' '))
        {
            var longer = line.Length == 0 ? word : line + " " + word;
            if (line.Length > 0 && font.MeasureText(longer) > Width - 2 * Margin)
            {
                lines.Add(line);
                line = word;
            }
            else
                line = longer;
        }
        lines.Add(line);
        return lines;
    }

    public void Draw(PageTarget target, PageView view, CancellationToken ct)
    {
        var canvas = target.Canvas;
        canvas.Scale((float)view.Scale);
        canvas.Translate((float)-view.Left, (float)-view.Top);
        using var ink = new SKPaint { Color = _ink, IsAntialias = true };
        using var faint = new SKPaint { Color = _faint, IsAntialias = true };
        foreach (var (text, size, y, label) in _lines)
        {
            if (y + size < view.Top || y - 1.5 * size > view.Bottom)
                continue;
            using var font = Font(label ? _label : _face, size);
            canvas.DrawText(text, Margin, y, font, label && size < 40 ? faint : ink);
        }

        using var large = Font(_face, 32);
        using var small = Font(_label, 9);
        var first = Math.Max(0, (int)((view.Top - _table) / Cell)) * Columns;
        for (var i = first; i < _characters.Length; i++)
        {
            var top = _table + i / Columns * Cell;
            if (top > view.Bottom)
                break;
            var middle = Margin + i % Columns * Cell + Cell / 2;
            var text = char.ConvertFromUtf32(_characters[i]);
            canvas.DrawText(text, middle - large.MeasureText(text) / 2, top + 40, large, ink);
            var code = _characters[i].ToString("X4");
            canvas.DrawText(code, middle - small.MeasureText(code) / 2, top + 58, small, faint);
        }
    }

    private static SKFont Font(SKTypeface face, float size) =>
        new(face, size) { Edging = SKFontEdging.Antialias, Subpixel = true, Hinting = SKFontHinting.None };

    public void Dispose() => _face.Dispose();
}
