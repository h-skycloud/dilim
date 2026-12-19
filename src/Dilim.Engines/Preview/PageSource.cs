// Content the preview draws at any zoom: the pages of a PDF, a drawing, an SVG, a font sample. The preview asks for one
// rectangle at a time, on a worker thread, while the screen keeps moving the last picture.

using SkiaSharp;

namespace Dilim.Engines.Preview;

/// <summary>What to draw: <see cref="Width"/> × <see cref="Height"/> pixels from (<see cref="Left"/>, <see cref="Top"/>) on.</summary>
/// <param name="Scale">Pixels per unit of the content.</param>
/// <param name="Left">The content's x at the left edge of the picture.</param>
/// <param name="Top">The content's y at the top edge.</param>
/// <param name="PixelsPerMm">Pixels of one millimetre on the screen, for line weights.</param>
internal readonly record struct PageView(double Scale, double Left, double Top, int Width, int Height, double PixelsPerMm = 96 / 25.4)
{
    public double Right => Left + Width / Scale;
    public double Bottom => Top + Height / Scale;
}

/// <summary>A picture's memory (BGRA, premultiplied), and a canvas on it.</summary>
internal readonly record struct PageTarget(SKCanvas Canvas, nint Pixels, int RowBytes);

internal interface IPageSource : IDisposable
{
    /// <summary>Size of the content, its top left corner at (0, 0), y down.</summary>
    (double Width, double Height) Extent { get; }

    /// <summary>What to show first, when it isn't everything (a drawing with something lost far away from the rest).</summary>
    (double X, double Y, double Width, double Height)? FirstView => null;

    /// <summary>White sheets under the content, drawn at once wherever the picture isn't ready.</summary>
    IReadOnlyList<(double X, double Y, double Width, double Height)> Sheets => [];

    /// <summary>Several parts of a picture may be drawn at the same time.</summary>
    bool DrawsInParallel { get; }

    /// <summary>Draws onto a transparent picture.</summary>
    void Draw(PageTarget target, PageView view, CancellationToken ct);

    /// <summary>Nothing else is asked for right now: prepare what comes next (the following page).</summary>
    void Prepare(PageView view, CancellationToken ct) { }
}

internal static class PageDrawing
{
    /// <summary>Draws <paramref name="view"/> into the memory of a picture, in bands on several cores where the source allows it.</summary>
    public static void Draw(IPageSource source, nint pixels, int rowBytes, PageView view, CancellationToken ct)
    {
        var bands = source.DrawsInParallel ? Math.Clamp(Math.Min(Environment.ProcessorCount - 1, view.Height / 120), 1, 8) : 1;
        if (bands == 1)
        {
            DrawBand(source, pixels, rowBytes, view, ct);
            return;
        }
        Parallel.For(0, bands, new ParallelOptions { MaxDegreeOfParallelism = bands, CancellationToken = ct }, band =>
        {
            var from = view.Height * band / bands;
            var to = view.Height * (band + 1) / bands;
            DrawBand(source, pixels + (nint)from * rowBytes, rowBytes, view with { Top = view.Top + from / view.Scale, Height = to - from }, ct);
        });
    }

    private static void DrawBand(IPageSource source, nint pixels, int rowBytes, PageView view, CancellationToken ct)
    {
        var info = new SKImageInfo(view.Width, view.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info, pixels, rowBytes) ?? throw new InvalidOperationException("No picture memory.");
        surface.Canvas.Clear(SKColors.Transparent);
        source.Draw(new PageTarget(surface.Canvas, pixels, rowBytes), view, ct);
        surface.Canvas.Flush();
    }
}
