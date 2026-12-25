// A PDF kept open while it is previewed, drawn with PDFium itself: PDFtoImage, which the conversions use, opens the
// file again for every page. PDFium runs one call at a time in the whole process, so this takes the same lock as
// PDFtoImage (an interned string, the way PdfiumViewer shared it).

using System.Runtime.InteropServices;
using System.Text;
using SkiaSharp;

namespace Dilim.Engines.Preview;

internal sealed class PdfPages : IPageSource
{
    private static readonly object PdfiumLock = string.Intern("e362349b-001d-4cb2-bf55-a71606a3e36f");
    private static bool _started;

    /// <summary>Space between pages, in points.</summary>
    private const double Gap = 14;

    /// <summary>A page of at most this many pixels is drawn whole and kept, so scrolling only copies it.</summary>
    private const double WholePagePixels = 9_000_000;

    /// <summary>Kept pages together: about 110 MB.</summary>
    private const long KeptPixels = 28_000_000;

    /// <summary>
    /// The pages used last stay loaded: PDFium needs up to two seconds to read a full drawing, and a tenth of that to
    /// draw the part one looks at.
    /// </summary>
    private const int LoadedPages = 3;

    private readonly FileStream _file;
    private readonly Native.GetBlock _read; // kept: PDFium calls it as long as the document is open
    private nint _access, _document;
    private readonly (double X, double Y, double Width, double Height)[] _sheets;
    private readonly LinkedList<(int Page, double Scale, SKBitmap Bitmap)> _kept = new();
    private readonly LinkedList<(int Page, nint Handle)> _loaded = new();

    public PdfPages(string path)
    {
        // Shared for writing and deleting: a file that is only looked at can still be renamed, replaced or deleted.
        _file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        _read = ReadBlock;
        try
        {
            lock (PdfiumLock)
            {
                if (!_started)
                {
                    Native.FPDF_InitLibrary(); // nothing happens when PDFtoImage did it before
                    _started = true;
                }
                _access = Marshal.AllocHGlobal(Marshal.SizeOf<Native.FileAccess>());
                var access = new Native.FileAccess
                {
                    Length = new CULong((uint)Math.Min(_file.Length, uint.MaxValue)),
                    Read = Marshal.GetFunctionPointerForDelegate(_read),
                };
                Marshal.StructureToPtr(access, _access, false);
                _document = Native.FPDF_LoadCustomDocument(_access, null);
                if (_document == 0)
                    throw new InvalidDataException(Native.FPDF_GetLastError().Value == 4 ? "preview.pdf_password" : "preview.pdf_damaged");
                _sheets = Lay(_document);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
        Extent = _sheets.Length == 0 ? (595, 842) : (_sheets.Max(s => s.X + s.Width), _sheets[^1].Y + _sheets[^1].Height);
    }

    public int PageCount => _sheets.Length;
    public (double Width, double Height) Extent { get; }
    public IReadOnlyList<(double X, double Y, double Width, double Height)> Sheets => _sheets;
    public bool DrawsInParallel => false;

    /// <summary>The page at height <paramref name="y"/> (0-based).</summary>
    public int PageAt(double y)
    {
        int low = 0, high = _sheets.Length - 1;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (_sheets[middle].Y + _sheets[middle].Height < y) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    /// <summary>The pages one under another, each centred on the widest.</summary>
    private static (double X, double Y, double Width, double Height)[] Lay(nint document)
    {
        var sizes = new (double Width, double Height)[Native.FPDF_GetPageCount(document)];
        for (var i = 0; i < sizes.Length; i++)
            sizes[i] = Native.FPDF_GetPageSizeByIndexF(document, i, out var size) != 0 && size is { Width: > 0, Height: > 0 } ? (size.Width, size.Height) : (595, 842);
        var widest = sizes.Length == 0 ? 0 : sizes.Max(s => s.Width);
        var y = 0.0;
        var sheets = new (double, double, double, double)[sizes.Length];
        for (var i = 0; i < sizes.Length; i++)
        {
            sheets[i] = ((widest - sizes[i].Width) / 2, y, sizes[i].Width, sizes[i].Height);
            y += sizes[i].Height + Gap;
        }
        return sheets;
    }

    public void Draw(PageTarget target, PageView view, CancellationToken ct)
    {
        if (_sheets.Length == 0)
            return;
        for (var page = PageAt(view.Top); page < _sheets.Length && _sheets[page].Y < view.Bottom; page++)
        {
            ct.ThrowIfCancellationRequested();
            DrawSheet(target, view, page, ct);
        }
    }

    private void DrawSheet(PageTarget target, PageView view, int page, CancellationToken ct)
    {
        var sheet = _sheets[page];
        if (sheet.X + sheet.Width <= view.Left || sheet.X >= view.Right)
            return;
        var x = (int)Math.Round((sheet.X - view.Left) * view.Scale);
        var y = (int)Math.Round((sheet.Y - view.Top) * view.Scale);
        int width = Math.Max(1, (int)Math.Round(sheet.Width * view.Scale)), height = Math.Max(1, (int)Math.Round(sheet.Height * view.Scale));
        if ((double)width * height <= WholePagePixels)
            UseWhole(page, view.Scale, width, height, ct, whole => target.Canvas.DrawBitmap(whole, x, y));
        else
            DrawPart(target, view, page, x, y, width, height);
    }

    /// <summary>One page by itself. The file stays open until this object is disposed, whatever happens to the page.</summary>
    public IPageSource Single(int page) => new SinglePage(this, page);

    private sealed class SinglePage(PdfPages pages, int page) : IPageSource
    {
        private readonly (double X, double Y, double Width, double Height) _sheet = pages._sheets[page];

        public (double Width, double Height) Extent => (_sheet.Width, _sheet.Height);
        public IReadOnlyList<(double X, double Y, double Width, double Height)> Sheets => [(0, 0, _sheet.Width, _sheet.Height)];
        public bool DrawsInParallel => false;

        public void Draw(PageTarget target, PageView view, CancellationToken ct) =>
            pages.DrawSheet(target, view with { Left = view.Left + _sheet.X, Top = view.Top + _sheet.Y }, page, ct);

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// A small picture of a page that fits into <paramref name="width"/> × <paramref name="height"/> pixels. It is drawn
    /// larger first: PDFium makes every line at least a pixel wide, which would turn a full drawing black.
    /// </summary>
    public SKBitmap Small(int page, int width, int height)
    {
        var scale = Math.Min(width / _sheets[page].Width, height / _sheets[page].Height);
        var size = new SKImageInfo(Math.Max(1, (int)Math.Round(_sheets[page].Width * scale)), Math.Max(1, (int)Math.Round(_sheets[page].Height * scale)),
            SKColorType.Bgra8888, SKAlphaType.Premul);
        using var large = new SKBitmap(size.WithSize(size.Width * 4, size.Height * 4));
        large.Erase(SKColors.White);
        Render(page, large.GetPixels(), large.RowBytes, large.Width, large.Height, 0, 0, large.Width, large.Height);
        // Halved twice: each pixel is the mean of four then, so no line gets lost.
        using var half = large.Resize(size.WithSize(size.Width * 2, size.Height * 2), new SKSamplingOptions(SKFilterMode.Linear));
        return half.Resize(size, new SKSamplingOptions(SKFilterMode.Linear));
    }

    /// <summary>
    /// The lines of text on a page in the order they were drawn, with the size of their letters in points. Drawings write
    /// a title in one go, so letters that belong together follow each other, whichever way the line runs; what comes
    /// farther away is another text, even at the same height.
    /// </summary>
    public IReadOnlyList<(string Text, double Size)> Texts(int page)
    {
        lock (PdfiumLock)
        {
            var handle = Load(page);
            var text = handle == 0 ? 0 : Native.FPDFText_LoadPage(handle);
            if (text == 0)
                return [];
            try
            {
                return Lines(text);
            }
            finally
            {
                Native.FPDFText_ClosePage(text);
            }
        }
    }

    private static List<(string Text, double Size)> Lines(nint text)
    {
        var lines = new List<(string, double)>();
        var line = new StringBuilder();
        double size = 0, reach = 0, lastSize = 0, lastX = 0, lastY = 0;
        var isApart = false;
        var count = Native.FPDFText_CountChars(text);
        for (var i = 0; i < count; i++)
        {
            var letter = Native.FPDFText_GetUnicode(text, i);
            if (letter < ' ' || Native.FPDFText_IsGenerated(text, i) == 1)
            {
                isApart = true; // a gap PDFium takes for a space or for the end of the line
                continue;
            }
            if (Native.FPDFText_GetMatrix(text, i, out var m) == 0 || Native.FPDFText_GetCharOrigin(text, i, out var x, out var y) == 0)
                continue;
            var points = Native.FPDFText_GetFontSize(text, i);
            var (width, height) = (points * Math.Sqrt(m.A * m.A + m.B * m.B), points * Math.Sqrt(m.C * m.C + m.D * m.D));
            if (line.Length > 0 && width > 0)
            {
                var (dx, dy) = ((x - lastX) * points / width, (y - lastY) * points / width);
                var along = dx * m.A + dy * m.B;
                if (Math.Abs(dx * m.B - dy * m.A) > size * 0.3 || along < -size * 0.5 || along > reach * 2.5 || Math.Abs(height - lastSize) > size * 0.3)
                    End();
            }
            (lastX, lastY, lastSize) = (x, y, height);
            if (letter is ' ' or 0xA0)
            {
                isApart = true;
                continue;
            }
            if (isApart && line.Length > 0)
                line.Append(' ');
            isApart = false;
            line.Append(Rune.TryCreate(letter, out var rune) ? rune.ToString() : ((char)letter).ToString());
            (size, reach) = (Math.Max(size, height), Math.Max(reach, Math.Max(width, height)));
        }
        End();
        return lines;

        void End()
        {
            if (line.Length > 0)
                lines.Add((line.ToString(), size));
            line.Clear();
            (size, reach) = (0, 0);
        }
    }

    /// <summary>The page after the last one on screen, so it is there when it scrolls into view.</summary>
    public void Prepare(PageView view, CancellationToken ct)
    {
        if (_sheets.Length == 0)
            return;
        var next = PageAt(view.Bottom) + 1;
        if (next >= _sheets.Length)
            return;
        int width = Math.Max(1, (int)Math.Round(_sheets[next].Width * view.Scale)), height = Math.Max(1, (int)Math.Round(_sheets[next].Height * view.Scale));
        if ((double)width * height <= WholePagePixels)
            UseWhole(next, view.Scale, width, height, ct, _ => { });
    }

    /// <summary>The whole page at this scale: kept from before, or drawn now.</summary>
    private void UseWhole(int page, double scale, int width, int height, CancellationToken ct, Action<SKBitmap> use)
    {
        lock (_kept)
        {
            for (var node = _kept.First; node is not null; node = node.Next)
            {
                if (node.Value.Page != page || Math.Abs(node.Value.Scale - scale) > scale * 1e-6)
                    continue;
                _kept.Remove(node);
                _kept.AddFirst(node);
                use(node.Value.Bitmap);
                return;
            }
            ct.ThrowIfCancellationRequested();
            var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
            bitmap.Erase(SKColors.White);
            Render(page, bitmap.GetPixels(), bitmap.RowBytes, width, height, 0, 0, width, height);
            bitmap.SetImmutable();
            _kept.AddFirst((page, scale, bitmap));
            while (_kept.Count > 1 && _kept.Sum(k => (long)k.Bitmap.Width * k.Bitmap.Height) > KeptPixels)
            {
                _kept.Last!.Value.Bitmap.Dispose();
                _kept.RemoveLast();
            }
            use(bitmap);
        }
    }

    /// <summary>The part of a strongly enlarged page that is on screen, straight into the picture.</summary>
    private void DrawPart(PageTarget target, PageView view, int page, int x, int y, int width, int height)
    {
        using var white = new SKPaint { Color = SKColors.White };
        target.Canvas.DrawRect(x, y, width, height, white);
        target.Canvas.Flush();
        Render(page, target.Pixels, target.RowBytes, view.Width, view.Height, x, y, width, height);
    }

    /// <summary>A page that is loaded until others take its place, or 0 when PDFium can't read it. Only inside the lock.</summary>
    private nint Load(int page)
    {
        if (_document == 0)
            return 0;
        for (var node = _loaded.First; node is not null; node = node.Next)
        {
            if (node.Value.Page != page)
                continue;
            _loaded.Remove(node);
            _loaded.AddFirst(node);
            return node.Value.Handle;
        }
        var handle = Native.FPDF_LoadPage(_document, page);
        if (handle == 0)
            return 0;
        _loaded.AddFirst((page, handle));
        if (_loaded.Count > LoadedPages)
        {
            Native.FPDF_ClosePage(_loaded.Last!.Value.Handle);
            _loaded.RemoveLast();
        }
        return handle;
    }

    private void Render(int page, nint pixels, int rowBytes, int bitmapWidth, int bitmapHeight, int x, int y, int width, int height)
    {
        lock (PdfiumLock)
        {
            var handle = Load(page);
            var bitmap = handle == 0 ? 0 : Native.FPDFBitmap_CreateEx(bitmapWidth, bitmapHeight, Native.Bgra, pixels, rowBytes);
            if (bitmap == 0)
                return;
            try
            {
                Native.FPDF_RenderPageBitmap(bitmap, handle, x, y, width, height, 0, Native.Annotations);
            }
            finally
            {
                Native.FPDFBitmap_Destroy(bitmap);
            }
        }
    }

    private int ReadBlock(nint parameter, CULong position, nint buffer, CULong size)
    {
        try
        {
            var bytes = new byte[(int)size.Value];
            lock (_file)
            {
                _file.Position = (long)position.Value;
                _file.ReadExactly(bytes);
            }
            Marshal.Copy(bytes, 0, buffer, bytes.Length);
            return 1;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return 0;
        }
    }

    public void Dispose()
    {
        lock (_kept)
        {
            lock (PdfiumLock)
            {
                foreach (var (_, handle) in _loaded)
                    Native.FPDF_ClosePage(handle);
                _loaded.Clear();
                if (_document != 0)
                    Native.FPDF_CloseDocument(_document);
                _document = 0;
                if (_access != 0)
                    Marshal.FreeHGlobal(_access);
                _access = 0;
            }
            foreach (var kept in _kept)
                kept.Bitmap.Dispose();
            _kept.Clear();
        }
        _file.Dispose();
        GC.KeepAlive(_read);
    }

    private static class Native
    {
        private const string Library = "pdfium";
        public const int Bgra = 4;
        public const int Annotations = 0x01;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int GetBlock(nint parameter, CULong position, nint buffer, CULong size);

        [StructLayout(LayoutKind.Sequential)]
        public struct FileAccess
        {
            public CULong Length;
            public nint Read;
            public nint Parameter;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SizeF
        {
            public float Width, Height;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Matrix
        {
            public float A, B, C, D, E, F;
        }

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] public static extern void FPDF_InitLibrary();
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] public static extern nint FPDF_LoadCustomDocument(nint access, [MarshalAs(UnmanagedType.LPStr)] string? password);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] public static extern CULong FPDF_GetLastError();
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] public static extern void FPDF_CloseDocument(nint document);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] public static extern int FPDF_GetPageCount(nint document);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] public static extern int FPDF_GetPageSizeByIndexF(nint document, int page, out SizeF size);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] public static extern nint FPDF_LoadPage(nint document, int page);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] public static extern void FPDF_ClosePage(nint page);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] public static extern nint FPDFBitmap_CreateEx(int width, int height, int format, nint pixels, int rowBytes);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] public static extern void FPDFBitmap_Destroy(nint bitmap);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] public static extern void FPDF_RenderPageBitmap(nint bitmap, nint page, int x, int y, int width, int height, int rotate, int flags);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] public static extern nint FPDFText_LoadPage(nint page);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] public static extern void FPDFText_ClosePage(nint text);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] public static extern int FPDFText_CountChars(nint text);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] public static extern uint FPDFText_GetUnicode(nint text, int index);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] public static extern int FPDFText_IsGenerated(nint text, int index);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] public static extern double FPDFText_GetFontSize(nint text, int index);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] public static extern int FPDFText_GetMatrix(nint text, int index, out Matrix matrix);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] public static extern int FPDFText_GetCharOrigin(nint text, int index, out double x, out double y);
    }
}
