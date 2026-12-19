// What a laid out page consists of (texts, boxes, lines, pictures), in points, and the fonts to set it with.

using System.Collections.Concurrent;
using HarfBuzzSharp;
using SkiaSharp;

namespace Dilim.Engines.Preview;

/// <summary>One thing on a page. Positions are in points, y down.</summary>
internal abstract class Mark
{
    public abstract float Top { get; }
    public abstract float Bottom { get; }

    /// <summary>A page may end in the middle of it (a frame, a fill), unlike a line of text.</summary>
    public virtual bool Divisible => false;

    public abstract void Move(float dx, float dy);
    public abstract void Draw(SKCanvas canvas);

    /// <summary>The part above and the part below <paramref name="y"/>.</summary>
    public virtual (Mark Above, Mark Below) Divide(float y) => (this, this);
}

/// <summary>Characters in one font and colour.</summary>
internal sealed class TextMark(string text, SKTextBlob? glyphs, SKFont font, SKColor color, float x, float baseline) : Mark
{
    private float _x = x, _y = baseline;

    public override float Top => _y - font.Size;
    public override float Bottom => _y + font.Size * 0.3f;

    public override void Move(float dx, float dy) => (_x, _y) = (_x + dx, _y + dy);

    public override void Draw(SKCanvas canvas)
    {
        using var paint = new SKPaint { Color = color, IsAntialias = true };
        if (glyphs is not null)
            canvas.DrawText(glyphs, _x, _y, paint);
        else
            canvas.DrawText(text, _x, _y, SKTextAlign.Left, font, paint);
    }
}

/// <summary>A filled and/or outlined box or ellipse.</summary>
internal sealed class BoxMark(SKRect box) : Mark
{
    private SKRect _box = box;

    public SKColor? Fill { get; init; }
    public SKColor[]? Gradient { get; init; }
    public int GradientAngle { get; init; }
    public SKColor? Line { get; init; }
    public float LineWidth { get; init; }
    public float[]? Dashes { get; init; }
    public float Radius { get; init; }
    public bool Ellipse { get; init; }

    public override float Top => _box.Top;
    public override float Bottom => _box.Bottom;
    public override bool Divisible => !Ellipse && Radius == 0;
    public override void Move(float dx, float dy) => _box.Offset(dx, dy);

    public override (Mark Above, Mark Below) Divide(float y)
    {
        BoxMark Part(float top, float bottom) => new(new SKRect(_box.Left, top, _box.Right, bottom))
        {
            Fill = Fill, Gradient = Gradient, GradientAngle = GradientAngle, Line = Line, LineWidth = LineWidth, Dashes = Dashes,
        };
        return (Part(_box.Top, y), Part(y, _box.Bottom));
    }

    public override void Draw(SKCanvas canvas)
    {
        using var paint = new SKPaint { IsAntialias = true };
        if (Fill is { } fill || Gradient is { Length: > 1 })
        {
            paint.Color = Fill ?? SKColors.White;
            if (Gradient is { Length: > 1 } colors)
            {
                var (sin, cos) = Math.SinCos(GradientAngle * Math.PI / 180);
                var reach = (Math.Abs(_box.Width * cos) + Math.Abs(_box.Height * sin)) / 2;
                SKPoint d = new((float)(cos * reach), (float)(sin * reach)), m = new(_box.MidX, _box.MidY);
                paint.Shader = SKShader.CreateLinearGradient(m - d, m + d, colors, SKShaderTileMode.Clamp);
            }
            Shape(canvas, paint);
            paint.Shader?.Dispose();
            paint.Shader = null;
        }
        if (Line is { } line && LineWidth > 0)
        {
            paint.Style = SKPaintStyle.Stroke;
            paint.Color = line;
            paint.StrokeWidth = LineWidth;
            paint.PathEffect = Dashes is null ? null : SKPathEffect.CreateDash(Dashes, 0);
            Shape(canvas, paint);
        }
    }

    private void Shape(SKCanvas canvas, SKPaint paint)
    {
        if (Ellipse)
            canvas.DrawOval(_box, paint);
        else if (Radius > 0)
            canvas.DrawRoundRect(_box, Radius, Radius, paint);
        else
            canvas.DrawRect(_box, paint);
    }
}

internal sealed class LineMark(float x1, float y1, float x2, float y2, float width, SKColor color, float[]? dashes = null) : Mark
{
    private float _x1 = x1, _y1 = y1, _x2 = x2, _y2 = y2;

    public override float Top => Math.Min(_y1, _y2);
    public override float Bottom => Math.Max(_y1, _y2);
    public override bool Divisible => _x1 == _x2;
    public override void Move(float dx, float dy) => (_x1, _y1, _x2, _y2) = (_x1 + dx, _y1 + dy, _x2 + dx, _y2 + dy);

    public override (Mark Above, Mark Below) Divide(float y) =>
        (new LineMark(_x1, Top, _x2, y, width, color, dashes), new LineMark(_x1, y, _x2, Bottom, width, color, dashes));

    public override void Draw(SKCanvas canvas)
    {
        using var paint = new SKPaint { Color = color, StrokeWidth = width, Style = SKPaintStyle.Stroke, IsAntialias = true };
        if (dashes is not null)
            paint.PathEffect = SKPathEffect.CreateDash(dashes, 0);
        canvas.DrawLine(_x1, _y1, _x2, _y2, paint);
    }
}

internal sealed class PictureMark(PagePicture picture, SKRect box) : Mark
{
    private SKRect _box = box;

    public override float Top => _box.Top;
    public override float Bottom => _box.Bottom;
    public override void Move(float dx, float dy) => _box.Offset(dx, dy);

    public override void Draw(SKCanvas canvas)
    {
        if (picture.Image is { } image)
        {
            canvas.DrawImage(image, _box, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            return;
        }
        using var paint = new SKPaint { Color = new SKColor(0, 0, 0, 24) };
        canvas.DrawRect(_box, paint);
    }
}

/// <summary>A picture file of a document, decoded when its page is first drawn.</summary>
internal sealed class PagePicture : IDisposable
{
    private const int Most = 2400;

    private readonly Lazy<SKImage?> _image;

    public PagePicture(string path)
    {
        try
        {
            using var codec = SKCodec.Create(path);
            if (codec is not null)
                (Width, Height) = (codec.Info.Width, codec.Info.Height);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
        }
        _image = new Lazy<SKImage?>(() => Decode(path));
    }

    /// <summary>In pixels; 0 when the file is no picture Skia knows.</summary>
    public int Width { get; }
    public int Height { get; }

    public SKImage? Image => _image.Value;

    private SKImage? Decode(string path)
    {
        try
        {
            if (Width == 0)
                return null;
            using var bitmap = SKBitmap.Decode(path);
            if (bitmap is null)
                return null;
            var shrink = (double)Most / Math.Max(bitmap.Width, bitmap.Height);
            if (shrink >= 1)
            {
                bitmap.SetImmutable();
                return SKImage.FromBitmap(bitmap);
            }
            using var small = new SKBitmap(Math.Max(1, (int)(bitmap.Width * shrink)), Math.Max(1, (int)(bitmap.Height * shrink)), bitmap.ColorType, bitmap.AlphaType);
            bitmap.ScalePixels(small, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            small.SetImmutable();
            return SKImage.FromBitmap(small);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_image.IsValueCreated)
            _image.Value?.Dispose();
    }
}

/// <summary>How a piece of text looks.</summary>
internal readonly record struct TextLook(string Family, string EastFamily, float Size, bool Bold, bool Italic, SKColor Color, SKColor? Shade, bool Underline, bool Strike, float Rise, float Spacing);

/// <summary>A word, measured, in as many pieces as it needs fonts.</summary>
internal sealed record SetText(IReadOnlyList<(string Text, SKTextBlob? Glyphs, SKFont Font, float X)> Pieces, float Width, bool RightToLeft);

/// <summary>Finds typefaces and measures words. Every word is measured once.</summary>
internal sealed class PageFonts : IDisposable
{
    private readonly Dictionary<(string, bool, bool), SKTypeface> _faces = [];
    private readonly Dictionary<(SKTypeface, float, bool, bool), SKFont> _fonts = [];
    private readonly Dictionary<(string, TextLook), SetText> _words = [];
    private readonly Dictionary<int, SKTypeface?> _others = [];
    private static readonly ConcurrentDictionary<nint, Font?> Shapers = [];

    /// <summary>Fonts that come with other systems or programs, and what looks most like them.</summary>
    private static readonly Dictionary<string, string[]> Alike = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Helvetica"] = ["Arial"], ["Helvetica Neue"] = ["Arial"], ["Times"] = ["Times New Roman"], ["Courier"] = ["Courier New"], ["Aptos"] = ["Segoe UI", "Calibri"],
        ["Aptos Display"] = ["Segoe UI", "Calibri"], ["Liberation Sans"] = ["Arial"], ["Liberation Serif"] = ["Times New Roman"], ["Liberation Mono"] = ["Courier New"],
        ["Carlito"] = ["Calibri"], ["Caladea"] = ["Cambria"], ["sans-serif"] = ["Segoe UI", "Arial"], ["serif"] = ["Georgia", "Times New Roman"],
        ["monospace"] = ["Consolas", "Courier New"], ["Menlo"] = ["Consolas"], ["Monaco"] = ["Consolas"], ["SF Pro Text"] = ["Segoe UI"],
    };

    public SKTypeface Face(string family, bool bold, bool italic)
    {
        if (_faces.TryGetValue((family, bold, italic), out var known))
            return known;
        var style = new SKFontStyle(bold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal, SKFontStyleWidth.Normal, italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);
        SKTypeface? found = null;
        foreach (var name in new[] { family }.Concat(Alike.GetValueOrDefault(family) ?? []).Concat(["Calibri", "Segoe UI", "Arial", "DejaVu Sans"]))
        {
            if (name.Length == 0)
                continue;
            // Asking for an unknown family gives the system's default font: only take what was asked for.
            var face = SKFontManager.Default.MatchFamily(name, style);
            if (face is null)
                continue;
            found = face;
            break;
        }
        return _faces[(family, bold, italic)] = found ?? SKTypeface.Default;
    }

    public SKFont Font(SKTypeface face, float size, bool bold, bool italic)
    {
        var embolden = bold && face.FontWeight < 600;
        var slant = italic && !face.IsItalic;
        if (_fonts.TryGetValue((face, size, embolden, slant), out var font))
            return font;
        return _fonts[(face, size, embolden, slant)] = new SKFont(face, size) { Embolden = embolden, SkewX = slant ? -0.2f : 0, Subpixel = true, Edging = SKFontEdging.Antialias, Hinting = SKFontHinting.None, LinearMetrics = true };
    }

    /// <summary>Height above and below the baseline.</summary>
    public (float Ascent, float Descent) Metrics(TextLook look)
    {
        var metrics = Font(Face(look.Family, look.Bold, look.Italic), look.Size, look.Bold, look.Italic).Metrics;
        return (-metrics.Ascent, metrics.Descent);
    }

    public SetText Set(string text, TextLook look)
    {
        if (_words.TryGetValue((text, look), out var known))
            return known;
        var pieces = new List<(string, SKTextBlob?, SKFont, float)>();
        var face = Face(look.Family, look.Bold, look.Italic);
        float x = 0;
        var rightToLeft = false;
        if (look.Spacing != 0)
        {
            // Letter by letter, with the extra room between them.
            for (var i = 0; i < text.Length; i += char.IsSurrogatePair(text, i) ? 2 : 1)
                Piece(text.Substring(i, char.IsSurrogatePair(text, i) ? 2 : 1), look.Spacing);
        }
        else
            Piece(text, 0);
        return _words[(text, look)] = new SetText(pieces, x, rightToLeft);

        void Piece(string part, float room)
        {
            var font = Font(face, look.Size, look.Bold, look.Italic);
            if (IsComplex(part))
            {
                // Arabic, Hebrew, Hindi: letters change with their neighbours.
                var fitting = font.ContainsGlyphs(part) ? face : Other(First(part), look) ?? face;
                if (Shape(part, Font(fitting, look.Size, look.Bold, look.Italic), out var width) is { } blob)
                {
                    pieces.Add((part, blob.Blob, Font(fitting, look.Size, look.Bold, look.Italic), x));
                    rightToLeft |= blob.RightToLeft;
                    x += width + room;
                    return;
                }
            }
            if (font.ContainsGlyphs(part))
            {
                pieces.Add((part, null, font, x));
                x += font.MeasureText(part) + room;
                return;
            }
            // Character by character: whichever font has it.
            var start = 0;
            SKTypeface? current = null;
            for (var i = 0; i <= part.Length; i += i < part.Length && char.IsSurrogatePair(part, i) ? 2 : 1)
            {
                var wanted = i == part.Length ? null : FaceFor(char.ConvertToUtf32(part, i), look, face);
                if (i > 0 && !ReferenceEquals(wanted, current) || i == part.Length)
                {
                    var some = part[start..Math.Min(i, part.Length)];
                    var own = Font(current ?? face, look.Size, look.Bold, look.Italic);
                    if (some.Length > 0)
                    {
                        pieces.Add((some, null, own, x));
                        x += own.MeasureText(some);
                    }
                    start = i;
                }
                current = wanted;
                if (i == part.Length)
                    break;
            }
            x += room;
        }
    }

    private static int First(string text)
    {
        for (var i = 0; i < text.Length; i++)
            if (!char.IsWhiteSpace(text[i]) && !char.IsPunctuation(text[i]) && !char.IsSurrogate(text[i]))
                return text[i];
        return text.Length > 0 && !char.IsSurrogate(text[0]) ? text[0] : ' ';
    }

    private SKTypeface FaceFor(int character, TextLook look, SKTypeface usual)
    {
        if (character is < 0x20 or 0x200B or 0xFEFF)
            return usual;
        if (character >= 0x2E80 && look.EastFamily.Length > 0 && Face(look.EastFamily, look.Bold, look.Italic) is var east && east.ContainsGlyph(character))
            return east;
        return usual.ContainsGlyph(character) ? usual : Other(character, look) ?? usual;
    }

    private SKTypeface? Other(int character, TextLook look)
    {
        if (_others.TryGetValue(character, out var known))
            return known;
        return _others[character] = SKFontManager.Default.MatchCharacter(look.Family, character);
    }

    internal static bool IsComplex(string text)
    {
        foreach (var c in text)
            if (c is >= '\u0590' and <= '\u0DFF' or >= '\u0F00' and <= '\u109F' or >= '\u1780' and <= '\u17FF' or >= '\uFB1D' and <= '\uFDFF' or >= '\uFE70' and <= '\uFEFC')
                return true;
        return false;
    }

    private static (SKTextBlob Blob, bool RightToLeft)? Shape(string text, SKFont font, out float width)
    {
        width = 0;
        const int Units = 2048;
        var shaper = Shapers.GetOrAdd(font.Typeface.Handle, _ =>
        {
            using var stream = font.Typeface.OpenStream(out var index);
            if (stream is null || stream.Length <= 0)
                return null;
            var data = SKData.Create(stream, stream.Length);
            var blob = new Blob(data.Data, (int)data.Size, MemoryMode.ReadOnly, data.Dispose);
            var made = new Font(new Face(blob, index));
            made.SetScale(Units, Units);
            made.SetFunctionsOpenType();
            return made;
        });
        if (shaper is null)
            return null;
        using var buffer = new HarfBuzzSharp.Buffer();
        buffer.AddUtf16(text);
        buffer.GuessSegmentProperties();
        lock (shaper)
            shaper.Shape(buffer);
        var infos = buffer.GetGlyphInfoSpan();
        var places = buffer.GetGlyphPositionSpan();
        var glyphs = new ushort[infos.Length];
        var points = new SKPoint[infos.Length];
        var k = font.Size / Units;
        for (var i = 0; i < infos.Length; i++)
        {
            glyphs[i] = (ushort)infos[i].Codepoint;
            points[i] = new SKPoint(width + places[i].XOffset * k, -places[i].YOffset * k);
            width += places[i].XAdvance * k;
        }
        using var builder = new SKTextBlobBuilder();
        builder.AddPositionedRun(glyphs, font, points);
        return builder.Build() is { } blob2 ? (blob2, buffer.Direction == Direction.RightToLeft) : null;
    }

    public void Dispose()
    {
        foreach (var word in _words.Values)
            foreach (var piece in word.Pieces)
                piece.Glyphs?.Dispose();
        _words.Clear();
        foreach (var font in _fonts.Values)
            font.Dispose();
        _fonts.Clear();
    }
}
