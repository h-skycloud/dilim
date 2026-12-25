// The sheets in a PDF, to hand them in one by one: what each page is called and what is written on it, and each page as
// a PDF/A file of its own.

using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using PdfPages = Dilim.Engines.Preview.PdfPages;

namespace Dilim.Engines.Pdf.PdfA;

/// <summary>A page of a PDF as a sheet.</summary>
/// <param name="Width">In millimetres, as the page is shown.</param>
/// <param name="Label">What its bookmark says (AutoCAD writes the name of the layout there), or "".</param>
public sealed record PdfSheetPage(double Width, double Height, string Label);

/// <summary>A line of text on a sheet and the size of its letters in points.</summary>
public sealed record PdfSheetText(string Text, double Size);

/// <param name="Problems">Why there is no file; empty when it was saved.</param>
/// <param name="AddedFonts">Fonts the PDF only names: the ones installed in Windows were put into the file.</param>
public sealed record PdfSheetSaved(IReadOnlyList<PdfAProblem> Problems, IReadOnlyList<string> AddedFonts);

/// <summary>A PDF opened once, however many of its pages are read or saved. Several threads may use it.</summary>
public sealed class PdfSheets : IDisposable
{
    private readonly PdfDocument _document;
    private readonly PdfInstalledFonts _fonts = new();
    private readonly Lock _saving = new();
    private bool _closed;

    private PdfSheets(string file, PdfDocument document)
    {
        File = file;
        _document = document;
        var labels = Labels();
        Pages = [.. Enumerable.Range(0, document.PageCount).Select(i => Page(document.Pages[i], labels.GetValueOrDefault(Number(document.Pages[i]), "")))];
        try
        {
            Pictures = new PdfPages(file);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // Neither pictures nor titles then, but the sheets can still be saved.
        }
    }

    public string File { get; }

    public IReadOnlyList<PdfSheetPage> Pages { get; }

    /// <summary>Draws the pages; null when PDFium can't open the file.</summary>
    internal PdfPages? Pictures { get; }

    /// <exception cref="InvalidDataException">The file is damaged, no PDF, or needs a password.</exception>
    public static PdfSheets Open(string file)
    {
        try
        {
            return new PdfSheets(file, PdfSharpConverter.Open(file, PdfDocumentOpenMode.Import));
        }
        catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException or OutOfMemoryException) || ex is InvalidDataException or EndOfStreamException)
        {
            throw new InvalidDataException("tool.organize.unreadable", ex);
        }
    }

    /// <summary>Writes a page as a PDF/A-2b file; when that can't be done without changing the drawing, there is no file.</summary>
    public PdfSheetSaved Save(int page, string path, string title, CancellationToken cancellation)
    {
        PdfASheetFile made;
        lock (_saving)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            made = PdfASheet.Make(_document, page, new PdfAInfo(title, _document.Info.Creator, DateTimeOffset.Now), _fonts, cancellation);
        }
        cancellation.ThrowIfCancellationRequested();
        if (made.File is not null)
            System.IO.File.WriteAllBytes(path, made.File);
        return new PdfSheetSaved(made.Problems, made.AddedFonts);
    }

    public void Dispose()
    {
        lock (_saving)
        {
            if (_closed)
                return;
            _closed = true;
            _document.Dispose();
        }
        Pictures?.Dispose();
    }

    // ───────── What a page is ─────────

    private static int Number(PdfObject item) => item.Reference?.ObjectNumber ?? 0;

    private static PdfSheetPage Page(PdfPage page, string label)
    {
        var (width, height) = Size(page.Elements["/CropBox"]) ?? Size(page.Elements["/MediaBox"]) ?? (0, 0);
        var millimetres = (page.NumberOf("/UserUnit") ?? 1) * 25.4 / 72;
        return page.Rotate % 180 == 0
            ? new(width * millimetres, height * millimetres, label)
            : new(height * millimetres, width * millimetres, label);

        static (double, double)? Size(PdfItem? box) => PdfCompressor.Resolve(box) switch
        {
            PdfRectangle { IsZero: false } r => (Math.Abs(r.X2 - r.X1), Math.Abs(r.Y2 - r.Y1)),
            PdfArray { Elements.Count: >= 4 } a => (Math.Abs((a.NumberAt(2) ?? 0) - (a.NumberAt(0) ?? 0)), Math.Abs((a.NumberAt(3) ?? 0) - (a.NumberAt(1) ?? 0))),
            _ => null,
        };
    }

    /// <summary>The first bookmark of each page, by the object number of the page.</summary>
    private Dictionary<int, string> Labels()
    {
        var labels = new Dictionary<int, string>();
        var seen = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        var named = new Lazy<Dictionary<string, PdfItem?>>(NamedPlaces);
        Read(_document.Internals.Catalog.Dict("/Outlines")?.Dict("/First"), 0);
        return labels;

        void Read(PdfDictionary? bookmark, int depth)
        {
            for (; bookmark is not null && seen.Add(bookmark); bookmark = bookmark.Dict("/Next"))
            {
                var place = bookmark.Get("/Dest") ?? (bookmark.Dict("/A") is { } action && action.NameOf("/S") == "/GoTo" ? action.Get("/D") : null);
                if (TextOf(place) is { } name)
                    place = named.Value.GetValueOrDefault(name);
                if (place is PdfDictionary holder)
                    place = holder.Get("/D");
                if (place is PdfArray { Elements.Count: > 0 } target && target.At(0) is PdfObject page && TextOf(bookmark.Get("/Title"))?.Trim() is { Length: > 0 } title)
                    labels.TryAdd(Number(page), title);
                if (depth < 16)
                    Read(bookmark.Dict("/First"), depth + 1);
            }
        }
    }

    /// <summary>Places bookmarks refer to by name.</summary>
    private Dictionary<string, PdfItem?> NamedPlaces()
    {
        var places = new Dictionary<string, PdfItem?>(StringComparer.Ordinal);
        if (_document.Internals.Catalog.Dict("/Dests") is { } old)
            foreach (var key in old.Elements.Keys)
                places.TryAdd(key, old.Get(key));
        Read(_document.Internals.Catalog.Dict("/Names")?.Dict("/Dests"), 0);
        return places;

        void Read(PdfDictionary? node, int depth)
        {
            if (node?.Array("/Names") is { } names)
                for (var i = 0; i + 1 < names.Elements.Count; i += 2)
                    if (TextOf(names.At(i)) is { } name)
                        places.TryAdd(name, names.At(i + 1));
            if (node?.Array("/Kids") is { } kids && depth < 16)
                for (var i = 0; i < kids.Elements.Count; i++)
                    Read(kids.At(i) as PdfDictionary, depth + 1);
        }
    }

    private static string? TextOf(PdfItem? item) => item switch
    {
        PdfString text => text.Value,
        PdfStringObject text => text.Value,
        PdfName name => name.Value,
        _ => null,
    };

    // ───────── What is written on it ─────────

    /// <summary>
    /// The lines of text on a page, the largest letters first. Text in the line fonts of AutoCAD is drawn as lines; the
    /// comments AutoCAD keeps beside it say what it reads.
    /// </summary>
    public IReadOnlyList<PdfSheetText> Texts(int page, CancellationToken cancellation)
    {
        var lines = new List<PdfSheetText>();
        lock (_saving)
        {
            if (_closed)
                return [];
            LineFontTexts(_document.Pages[page], lines);
        }
        cancellation.ThrowIfCancellationRequested();
        if (page < Pictures?.PageCount)
            lines.AddRange(Pictures.Texts(page).Select(t => new PdfSheetText(t.Text, t.Size)));
        return [.. lines.OrderByDescending(l => l.Size)];
    }

    private static void LineFontTexts(PdfPage page, List<PdfSheetText> lines)
    {
        if (page.Array("/Annots") is not { } comments)
            return;
        for (var i = 0; i < comments.Elements.Count; i++)
            if (comments.At(i) is PdfDictionary comment && TextOf(comment.Get("/T")) == "AutoCAD SHX Text"
                && TextOf(comment.Get("/Contents"))?.Trim() is { Length: > 0 } text && comment.Get("/Rect") is { } box)
            {
                var (width, height) = box switch
                {
                    PdfRectangle r => (r.X2 - r.X1, r.Y2 - r.Y1),
                    PdfArray { Elements.Count: 4 } a => ((a.NumberAt(2) ?? 0) - (a.NumberAt(0) ?? 0), (a.NumberAt(3) ?? 0) - (a.NumberAt(1) ?? 0)),
                    _ => (0, 0),
                };
                lines.Add(new(text, Math.Min(Math.Abs(width), Math.Abs(height))));
            }
    }
}
