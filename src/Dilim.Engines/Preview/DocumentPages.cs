// A document as sheets one under another, like PdfPages.

using Dilim.Engines.Hwp.Hwpx;
using SkiaSharp;

namespace Dilim.Engines.Preview;

internal sealed class DocumentPages : IPageSource
{
    private const double Gap = 14;

    private readonly DocumentLayout _layout;
    private readonly (double X, double Y, double Width, double Height)[] _sheets;
    private readonly string? _folder;

    private DocumentPages(DocumentLayout layout, string? folder)
    {
        (_layout, _folder) = (layout, folder);
        var width = layout.Pages.Count == 0 ? 595 : layout.Pages.Max(p => p.Width);
        _sheets = new (double, double, double, double)[layout.Pages.Count];
        double y = 0;
        for (var i = 0; i < _sheets.Length; i++)
        {
            var page = layout.Pages[i];
            _sheets[i] = ((width - page.Width) / 2, y, page.Width, page.Height);
            y += page.Height + Gap;
        }
        Extent = (width, Math.Max(1, y - Gap));
    }

    public (double Width, double Height) Extent { get; }
    public IReadOnlyList<(double X, double Y, double Width, double Height)> Sheets => _sheets;
    public int PageCount => _sheets.Length;
    public bool Cut => _layout.Cut;
    public bool DrawsInParallel => true;

    /// <summary>Where the pictures of open documents are; what a crash left behind goes at the next start.</summary>
    public static string WorkRoot => Path.Combine(Path.GetTempPath(), "dilim-preview");

    private static readonly byte[] OleMagic = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];
    private static readonly byte[] ZipMagic = [0x50, 0x4B, 0x03, 0x04];

    /// <summary>
    /// Detects the real format of a file named <c>.doc</c>: older exports and generators often save RTF, HTML, MHTML
    /// or OOXML (<c>.docx</c>) under the <c>.doc</c> extension.
    /// </summary>
    internal static string SniffDocFormat(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 512);
            var head = new byte[512];
            var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            var span = head.AsSpan(0, read);
            if (span.StartsWith(OleMagic))
                return "doc";
            if (span.StartsWith(ZipMagic))
                return "docx";
            if (span.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
                span = span[3..];
            var text = System.Text.Encoding.ASCII.GetString(span);
            var trimmed = text.TrimStart();
            if (trimmed.StartsWith(@"{\rtf", StringComparison.OrdinalIgnoreCase))
                return "rtf";
            if (trimmed.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("<head", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("<meta", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("<body", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("<table", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase))
                return "html";
            if (trimmed.StartsWith("MIME-Version:", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("Content-Type: multipart/", StringComparison.OrdinalIgnoreCase))
                return "mhtml";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return "doc";
    }

    /// <summary>Reads a file with Dilim's own document readers. Its pictures live in a folder that goes with the preview.</summary>
    public static async Task<DocumentPages> OpenAsync(string path, string format, CancellationToken ct)
    {
        var folder = Path.Combine(WorkRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            // All of it away from the window's thread: even starting Pandoc can take Windows seconds.
            return await Task.Run(async () =>
            {
                var media = Path.Combine(folder, "media");
                var actual = format.Equals("doc", StringComparison.OrdinalIgnoreCase) ? SniffDocFormat(path) : format;
                var document = actual switch
                {
                    "doc" => WordBinaryReader.Read(path, media),
                    "rtf" => RtfReader.Read(path, media),
                    _ => await DocumentReaders.ReadAsync(path, actual, folder, ct).ConfigureAwait(false),
                };
                return Of(document, folder, ct);
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            Remove(folder);
            throw;
        }
    }

    /// <summary>Formats that Dilim lays out itself once Pandoc has read them: far quicker than turning them into a PDF.</summary>
    public static bool ReadsWithPandoc(string format) => DocumentReaders.NeedsPandoc(format) && Office.PandocConverter.Locate() is not null;

    internal static DocumentPages Of(HDocument document, string? folder, CancellationToken ct) => new(DocumentLayout.Build(document, ct), folder);

    public int PageAt(double y)
    {
        var low = 0;
        var high = _sheets.Length - 1;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (_sheets[middle].Y <= y)
                low = middle;
            else
                high = middle - 1;
        }
        return Math.Max(0, low);
    }

    public void Draw(PageTarget target, PageView view, CancellationToken ct)
    {
        var canvas = target.Canvas;
        for (var i = PageAt(view.Top); i < _sheets.Length && _sheets[i].Y < view.Bottom; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (x, y, width, height) = _sheets[i];
            if (y + height < view.Top)
                continue;
            var page = _layout.Pages[i];
            canvas.Save();
            canvas.Scale((float)view.Scale);
            canvas.Translate((float)(x - view.Left), (float)(y - view.Top));
            canvas.ClipRect(new SKRect(0, 0, (float)width, (float)height));
            canvas.DrawRect(0, 0, (float)width, (float)height, White);
            float from = (float)(view.Top - y) - 4, to = (float)(view.Bottom - y) + 4;
            foreach (var marks in new[] { page.Behind, page.Marks, page.Front })
                foreach (var mark in marks)
                    if (mark.Bottom >= from && mark.Top <= to)
                        mark.Draw(canvas);
            canvas.Restore();
        }
    }

    private static readonly SKPaint White = new() { Color = SKColors.White };

    public void Dispose()
    {
        _layout.Dispose();
        if (_folder is not null)
            Remove(_folder);
    }

    private static void Remove(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
