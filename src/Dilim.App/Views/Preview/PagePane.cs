// The viewers of PDFs, SVGs and fonts: one PageCanvas and its line of details.

using Avalonia;
using Avalonia.Input;
using Avalonia.Styling;
using Dilim.Core.Localization;
using Dilim.Engines.Preview;
using SkiaSharp;

namespace Dilim.App.Views.Preview;

internal sealed class PagePane : PreviewPane
{
    private PagePane(PageCanvas canvas, Size wanted, string details, bool keepsProportions)
    {
        Canvas = canvas;
        Children.Add(canvas);
        Wanted = wanted;
        KeepsProportions = keepsProportions;
        Details = details;
    }

    internal PageCanvas Canvas { get; }

    internal override Task Settled => Canvas.Drawn;

    public static async Task<PreviewPane> OpenPdfAsync(string path, ILocalizer loc, CancellationToken ct)
    {
        PdfPages pdf;
        try
        {
            pdf = await Task.Run(() => new PdfPages(path), ct);
        }
        catch (InvalidDataException ex) when (ex.Message.StartsWith("preview.", StringComparison.Ordinal))
        {
            return new InfoPane(path, loc, loc[ex.Message]);
        }
        var canvas = new PageCanvas(pdf, scrolls: true, PageBackdrop.None);
        // A portrait page as wide as reading needs; a drawing sheet or a slide gets a wide window.
        var first = pdf.Sheets.Count > 0 ? pdf.Sheets[0] : (X: 0, Y: 0, Width: 595, Height: 842);
        var wide = first.Width > first.Height;
        var wanted = wide ? new Size(1280, (1280 - 36) * first.Height / first.Width + 34) : new Size(860, 1100);
        var pane = new PagePane(canvas, wanted, "", keepsProportions: wide);
        void ShowPage() => pane.Details = pdf.PageCount == 1
            ? loc["preview.one_page"]
            : loc.Format("preview.page_of", pdf.PageAt(canvas.ReadingPosition) + 1, pdf.PageCount);
        canvas.Moved += ShowPage;
        ShowPage();
        return pane;
    }

    /// <summary>Word, PowerPoint, e-books, Markdown: laid out by Dilim itself.</summary>
    public static async Task<PreviewPane> OpenDocumentAsync(string path, string format, ILocalizer loc, CancellationToken ct)
    {
        var pages = await DocumentPages.OpenAsync(path, format, ct);
        var canvas = new PageCanvas(pages, scrolls: true, PageBackdrop.None);
        var first = pages.PageCount > 0 ? pages.Sheets[0] : (X: 0, Y: 0, Width: 595, Height: 842);
        var wide = first.Width > first.Height;
        var pane = new PagePane(canvas, wide ? new Size(1180, (1180 - 36) * first.Height / first.Width + 34) : new Size(860, 1100), "", keepsProportions: wide);
        void ShowPage() => pane.Details = pages.PageCount == 1
            ? loc["preview.one_page"]
            : loc.Format("preview.page_of", pages.PageAt(canvas.ReadingPosition) + 1, pages.PageCount + (pages.Cut ? "+" : ""));
        canvas.Moved += ShowPage;
        ShowPage();
        return pane;
    }

    public static async Task<PreviewPane> OpenSvgAsync(string path, CancellationToken ct)
    {
        var svg = await Task.Run(() => new SvgPage(path), ct);
        var (width, height) = svg.Extent;
        // A small icon is shown larger: it is drawn sharply at any size.
        var grow = Math.Max(1, 520 / Math.Max(width, height));
        return new PagePane(new PageCanvas(svg, scrolls: false, PageBackdrop.Checks), new Size(width * grow, height * grow),
            $"{width:0.#} × {height:0.#}", keepsProportions: true);
    }

    public static async Task<PreviewPane> OpenFontAsync(string path, ILocalizer loc, CancellationToken ct)
    {
        var dark = Application.Current?.ActualThemeVariant == ThemeVariant.Dark;
        var ink = dark ? new SKColor(0xF0, 0xF0, 0xEC) : new SKColor(0x1C, 0x1C, 0x1A);
        var font = await Task.Run(() => new FontPage(path, loc["preview.font_sample"], ink), ct);
        return new PagePane(new PageCanvas(font, scrolls: true, PageBackdrop.None), new Size(940, 760),
            $"{font.Family} {font.StyleName}  ·  {loc.Format("preview.glyphs", font.GlyphCount.ToString("N0"))}", keepsProportions: false);
    }

    public override bool HandleKey(Key key, KeyModifiers modifiers) => Canvas.HandleKey(key, modifiers);

    public override void Dispose()
    {
        Children.Clear();
        Canvas.Dispose();
        base.Dispose();
    }
}
