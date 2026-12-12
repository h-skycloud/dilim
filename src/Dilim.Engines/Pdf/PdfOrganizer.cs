// Writes a PDF from pages picked, ordered, turned and repeated by the user, from one PDF or several, with blank pages
// and pictures added as pages of their own.
//
// Pages are copied as they are (text, links and vector drawings kept); a turn is added to the page's own rotation.
// A blank page takes the size of the page before it (the one after it when it comes first; A4 when there is none). A
// picture fills a page as wide as an A4 page's matching side (portrait: 595 pt wide, landscape: 842 pt), at its own
// proportions, turned upright from its EXIF orientation.
// "Same width" scales every page to the width of the narrowest one (as shown, turns included): those pages are drawn
// into new pages of the new size, which keeps their look but not their links or form fields.

using ImageMagick;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace Dilim.Engines.Pdf;

/// <summary>What a page of the result is made of.</summary>
public enum PdfPageKind
{
    /// <summary>Page <see cref="PdfPageChoice.Page"/> of the PDF <see cref="PdfPageChoice.File"/>.</summary>
    Pdf,
    /// <summary>The picture <see cref="PdfPageChoice.File"/> on a page of its own.</summary>
    Image,
    /// <summary>An empty page.</summary>
    Blank,
}

/// <summary>
/// One page of the result: page <paramref name="Page"/> (0-based) of <paramref name="File"/>, turned clockwise; or a
/// picture, or a blank page (<paramref name="Kind"/>).
/// </summary>
public sealed record PdfPageChoice(string File, int Page, int Rotation = 0, PdfPageKind Kind = PdfPageKind.Pdf)
{
    public static PdfPageChoice Blank(int rotation = 0) => new("", 0, rotation, PdfPageKind.Blank);
    public static PdfPageChoice Picture(string file, int rotation = 0) => new(file, 0, rotation, PdfPageKind.Image);
}

public static class PdfOrganizer
{
    /// <summary>A4 in points (portrait).</summary>
    public const double A4Width = 595.28, A4Height = 841.89;

    /// <summary>Pictures Dilim adds as pages (anything ImageMagick reads; these are the usual ones).</summary>
    public static readonly IReadOnlySet<string> PictureExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".webp", ".gif", ".bmp", ".tif", ".tiff", ".heic", ".heif", ".avif",
    };

    public static bool IsPicture(string path) => PictureExtensions.Contains(Path.GetExtension(path));

    public static Task SaveAsync(IReadOnlyList<PdfPageChoice> pages, bool sameWidth, string output, CancellationToken ct) =>
        Task.Run(() => Save(pages, sameWidth, output, ct), ct);

    public static void Save(IReadOnlyList<PdfPageChoice> pages, bool sameWidth, string output, CancellationToken ct)
    {
        if (pages.Count == 0) throw new ArgumentException("tool.error.pages");
        if (pages.Any(p => p.Rotation % 90 != 0)) throw new ArgumentException("tool.error.rotation");
        var sources = new Dictionary<string, PdfDocument>(StringComparer.Ordinal);
        var pictures = new Dictionary<string, (XImage Image, string Temp)>(StringComparer.Ordinal);
        var forms = new Dictionary<string, XPdfForm>(StringComparer.Ordinal);
        try
        {
            PdfDocument Source(string file)
            {
                if (!sources.TryGetValue(file, out var document))
                    sources[file] = document = PdfSharpConverter.Open(file, PdfDocumentOpenMode.Import);
                return document;
            }

            XImage Picture(string file)
            {
                if (!pictures.TryGetValue(file, out var picture))
                    pictures[file] = picture = LoadPicture(file);
                return picture.Image;
            }

            // Each page's own size (unturned) and its turn as shown: a blank page borrows its neighbour's.
            var sizes = new (double W, double H, int Turn)[pages.Count];
            for (var i = 0; i < pages.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var choice = pages[i];
                switch (choice.Kind)
                {
                    case PdfPageKind.Pdf:
                        var source = Source(choice.File);
                        if (choice.Page < 0 || choice.Page >= source.PageCount) throw new ArgumentException("tool.error.pages");
                        var page = source.Pages[choice.Page];
                        sizes[i] = (page.Width.Point, page.Height.Point, Normalize(page.Rotate + choice.Rotation));
                        break;
                    case PdfPageKind.Image:
                        var image = Picture(choice.File);
                        var (pw, ph) = PictureSize(image.PixelWidth, image.PixelHeight);
                        sizes[i] = (pw, ph, Normalize(choice.Rotation));
                        break;
                }
            }
            for (var i = 0; i < pages.Count; i++)
            {
                if (pages[i].Kind != PdfPageKind.Blank) continue;
                var neighbour = Neighbour(pages, i);
                var (w, h) = neighbour < 0 ? (A4Width, A4Height) : Shown(sizes[neighbour]);
                sizes[i] = (w, h, Normalize(pages[i].Rotation));
            }

            using var result = new PdfDocument();
            var width = sameWidth ? sizes.Min(s => Shown(s).W) : 0;
            for (var i = 0; i < pages.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var choice = pages[i];
                var (w, h, turn) = sizes[i];
                if (!sameWidth && choice.Kind == PdfPageKind.Pdf)
                {
                    var copied = result.AddPage(Source(choice.File).Pages[choice.Page]);
                    copied.Rotate = turn;
                    continue;
                }
                var (shownWidth, shownHeight) = Shown(sizes[i]);
                var scale = sameWidth ? width / shownWidth : 1;
                var page = result.AddPage();
                page.Width = XUnit.FromPoint(shownWidth * scale);
                page.Height = XUnit.FromPoint(shownHeight * scale);
                if (choice.Kind == PdfPageKind.Blank)
                    continue;
                using var gfx = XGraphics.FromPdfPage(page);
                // Turn clockwise around the new page: the source's top-left corner goes to the matching corner.
                switch (turn)
                {
                    case 90: gfx.TranslateTransform(page.Width.Point, 0); break;
                    case 180: gfx.TranslateTransform(page.Width.Point, page.Height.Point); break;
                    case 270: gfx.TranslateTransform(0, page.Height.Point); break;
                }
                if (turn != 0) gfx.RotateTransform(turn);
                if (choice.Kind == PdfPageKind.Image)
                {
                    gfx.DrawImage(Picture(choice.File), 0, 0, w * scale, h * scale);
                    continue;
                }
                if (!forms.TryGetValue(choice.File, out var form))
                    forms[choice.File] = form = XPdfForm.FromFile(choice.File);
                form.PageIndex = choice.Page;
                // A PDF page drawn as a form keeps its own rotation in its content: draw it unturned, then turn.
                gfx.DrawImage(form, 0, 0, w * scale, h * scale);
            }
            result.Options.CompressContentStreams = true;
            result.Save(output);
        }
        finally
        {
            foreach (var form in forms.Values) form.Dispose();
            foreach (var document in sources.Values) document.Dispose();
            foreach (var (image, temp) in pictures.Values)
            {
                image.Dispose();
                try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>The page a picture of this many pixels gets: an A4 side wide, at the picture's proportions.</summary>
    public static (double Width, double Height) PictureSize(int pixelWidth, int pixelHeight)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0) return (A4Width, A4Height);
        var width = pixelWidth > pixelHeight ? A4Height : A4Width;
        return (width, width * pixelHeight / pixelWidth);
    }

    /// <summary>The page a blank page at <paramref name="index"/> copies its size from: the nearest non-blank before it, else after.</summary>
    private static int Neighbour(IReadOnlyList<PdfPageChoice> pages, int index)
    {
        for (var i = index - 1; i >= 0; i--)
            if (pages[i].Kind != PdfPageKind.Blank) return i;
        for (var i = index + 1; i < pages.Count; i++)
            if (pages[i].Kind != PdfPageKind.Blank) return i;
        return -1;
    }

    private static (double W, double H) Shown((double W, double H, int Turn) size) =>
        size.Turn is 90 or 270 ? (size.H, size.W) : (size.W, size.H);

    /// <summary>
    /// A picture upright (EXIF orientation applied) as a JPEG (or a PNG when it has transparency) PdfSharp can embed,
    /// in a temporary file removed after saving.
    /// </summary>
    private static (XImage Image, string Temp) LoadPicture(string file)
    {
        using var image = new MagickImage(file);
        image.AutoOrient();
        var alpha = image.HasAlpha && !image.IsOpaque;
        var temp = Path.Combine(Path.GetTempPath(), "dilim-page-" + Guid.NewGuid().ToString("N") + (alpha ? ".png" : ".jpg"));
        if (!alpha)
        {
            image.ColorSpace = ColorSpace.sRGB;
            image.Quality = 92;
        }
        image.Write(temp, alpha ? MagickFormat.Png : MagickFormat.Jpeg);
        return (XImage.FromFile(temp), temp);
    }

    private static int Normalize(int degrees) => ((degrees % 360) + 360) % 360;
}
