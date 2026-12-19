// Shows an IPageSource. The wheel, a drag and the keys move the last picture right away, on the graphics card; a sharp
// one for the new place is drawn on worker threads and takes over when it is ready. So moving stays smooth however
// long the content takes to draw.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Dilim.Engines.Preview;

namespace Dilim.App.Views.Preview;

internal enum PageBackdrop
{
    None,
    Paper,
    Checks,
}

/// <summary>A page source with zoom and pan. With <see cref="Scrolls"/> the wheel scrolls (a document) instead of zooming.</summary>
internal sealed class PageCanvas : Control, IDisposable
{
    /// <summary>The picture reaches this far past each edge, so a pan shows content at once.</summary>
    private const double Overlap = 0.2;

    private static readonly IPen SheetEdge = new Pen(new SolidColorBrush(Color.FromArgb(0x30, 0, 0, 0)), 1).ToImmutable();

    private readonly IPageSource _source;
    private readonly CancellationTokenSource _closed = new();
    private double _scale;      // units on screen per unit of the content
    private Point _origin;      // the content at the top left corner of the control
    private Shot? _overview, _sharp;
    private bool _drawing, _again, _placed, _moved, _dragsThumb;
    private Point? _dragFrom;

    public PageCanvas(IPageSource source, bool scrolls, PageBackdrop backdrop)
    {
        _source = source;
        Scrolls = scrolls;
        Backdrop = backdrop;
        ClipToBounds = true;
        Focusable = true;
        Cursor = new Cursor(scrolls ? StandardCursorType.Arrow : StandardCursorType.Hand);
    }

    public bool Scrolls { get; }
    public PageBackdrop Backdrop { get; }

    /// <summary>The place or the zoom changed.</summary>
    public event Action? Moved;

    /// <summary>The content could not be drawn.</summary>
    public event Action<Exception>? Failed;

    /// <summary>The content's height at a third of the control: the page being read.</summary>
    public double ReadingPosition => _origin.Y + Bounds.Height / 3 / Math.Max(_scale, 1e-12);

    public double Scale => _scale;

    /// <summary>Ends when the sharp picture for the current place is on screen (tests).</summary>
    internal Task Drawn { get; private set; } = Task.CompletedTask;

    private double PixelScale => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;

    /// <summary>A drawn picture and where it belongs in the content.</summary>
    private sealed record Shot(WriteableBitmap Bitmap, double Scale, double Left, double Top, double Width, double Height);

    // ───────── Where to look ─────────

    /// <summary>Everything (or a document's whole width) in the control.</summary>
    public void Fit(bool everything = false)
    {
        if (Bounds.Width <= 0 || Bounds.Height <= 0)
            return;
        var (width, height) = _source.Extent;
        if (Scrolls)
        {
            // A document fills the width, without growing past a comfortable size on a wide window.
            _scale = Math.Min((Bounds.Width - 36) / width, 1.9);
            _origin = new Point(0, -16 / _scale);
        }
        else
        {
            var (x, y, w, h) = !everything && _source.FirstView is { } first ? first : (0, 0, width, height);
            _scale = Math.Min((Bounds.Width - 24) / w, (Bounds.Height - 24) / h);
            _origin = new Point(x + w / 2 - Bounds.Width / 2 / _scale, y + h / 2 - Bounds.Height / 2 / _scale);
        }
        _moved = false;
        Place();
    }

    public void ZoomAt(Point pointer, double factor)
    {
        var fit = FitScale;
        var scale = Math.Clamp(_scale * factor, fit * 0.2, Math.Max(fit * (Scrolls ? 16 : 4000), Scrolls ? 12 : 40));
        var at = new Point(_origin.X + pointer.X / _scale, _origin.Y + pointer.Y / _scale);
        _scale = scale;
        _origin = new Point(at.X - pointer.X / scale, at.Y - pointer.Y / scale);
        _moved = true;
        Place();
    }

    public void PanBy(Vector delta)
    {
        _origin = new Point(_origin.X - delta.X / _scale, _origin.Y - delta.Y / _scale);
        _moved = true;
        Place();
    }

    /// <summary>The top of the control at height <paramref name="y"/> of the content.</summary>
    public void ScrollTo(double y)
    {
        _origin = new Point(_origin.X, y);
        _moved = true;
        Place();
    }

    private double FitScale
    {
        get
        {
            var (width, height) = _source.Extent;
            return Scrolls ? Math.Max(1, Bounds.Width) / width : Math.Min(Math.Max(1, Bounds.Width) / width, Math.Max(1, Bounds.Height) / height);
        }
    }

    /// <summary>Keeps the content in reach, on whole pixels of the screen, then draws.</summary>
    private void Place()
    {
        if (_scale <= 0 || !double.IsFinite(_scale))
            return;
        var (width, height) = _source.Extent;
        double seenWidth = Bounds.Width / _scale, seenHeight = Bounds.Height / _scale;
        double x = _origin.X, y = _origin.Y;
        if (Scrolls)
        {
            var edge = 16 / _scale;
            x = width <= seenWidth ? (width - seenWidth) / 2 : Math.Clamp(x, -edge, width - seenWidth + edge);
            y = height + 2 * edge <= seenHeight ? (height - seenHeight) / 2 : Math.Clamp(y, -edge, height - seenHeight + edge);
        }
        else
        {
            // At least a corner of the content stays in view.
            x = Math.Clamp(x, -seenWidth * 0.9, Math.Max(-seenWidth * 0.9, width - seenWidth * 0.1));
            y = Math.Clamp(y, -seenHeight * 0.9, Math.Max(-seenHeight * 0.9, height - seenHeight * 0.1));
        }
        var pixels = _scale * PixelScale;
        _origin = new Point(Math.Round(x * pixels) / pixels, Math.Round(y * pixels) / pixels);
        InvalidateVisual();
        RequestDrawing();
        Moved?.Invoke();
    }

    // ───────── Drawing in the background ─────────

    private void RequestDrawing()
    {
        if (_closed.IsCancellationRequested)
            return;
        _again = true;
        if (!_drawing)
            Drawn = DrawAsync();
    }

    private async Task DrawAsync()
    {
        _drawing = true;
        var token = _closed.Token;
        try
        {
            while (_again && !token.IsCancellationRequested)
            {
                _again = false;
                var view = ViewFor(_overview is null ? 0 : Overlap);
                if (view.Width <= 0 || view.Height <= 0)
                    break;
                var shot = await Task.Run(() => Take(view, token), token);
                if (token.IsCancellationRequested)
                {
                    shot.Bitmap.Dispose();
                    break;
                }
                var last = _sharp;
                _sharp = shot;
                // The first picture shows everything: it stays, for what is seen where a closer one hasn't reached.
                _overview ??= shot;
                if (last is not null && last != _overview)
                    last.Bitmap.Dispose();
                InvalidateVisual();
                if (!_again)
                    await Task.Run(() => _source.Prepare(view, token), token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Failed?.Invoke(ex);
        }
        finally
        {
            _drawing = false;
            if (_closed.IsCancellationRequested)
                Free();
        }
    }

    private PageView ViewFor(double overlap)
    {
        var pixels = PixelScale;
        int width = (int)Math.Ceiling(Bounds.Width * pixels), height = (int)Math.Ceiling(Bounds.Height * pixels);
        int aside = (int)(width * overlap), above = (int)(height * overlap);
        var scale = _scale * pixels;
        return new PageView(scale, _origin.X - aside / scale, _origin.Y - above / scale, width + 2 * aside, height + 2 * above, 96 / 25.4 * pixels);
    }

    private Shot Take(PageView view, CancellationToken token)
    {
        var bitmap = new WriteableBitmap(new PixelSize(view.Width, view.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        try
        {
            using var frame = bitmap.Lock();
            PageDrawing.Draw(_source, frame.Address, frame.RowBytes, view, token);
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
        return new Shot(bitmap, view.Scale, view.Left, view.Top, view.Width / view.Scale, view.Height / view.Scale);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var all = new Rect(Bounds.Size);
        context.DrawRectangle(Backdrop == PageBackdrop.Paper ? Brushes.White : Brushes.Transparent, null, all);
        if (_scale <= 0)
            return;
        foreach (var (x, y, width, height) in _source.Sheets)
        {
            var sheet = OnScreen(x, y, width, height);
            if (sheet.Bottom < 0)
                continue;
            if (sheet.Y > all.Height)
                break;
            context.DrawRectangle(Brushes.White, SheetEdge, sheet.Inflate(0.5));
        }
        if (Backdrop == PageBackdrop.Checks)
            context.DrawRectangle(Controls.ComparePane.Checks, null, OnScreen(0, 0, _source.Extent.Width, _source.Extent.Height).Intersect(all));

        var sharp = _sharp;
        var sharpPlace = sharp is null ? default : OnScreen(sharp.Left, sharp.Top, sharp.Width, sharp.Height);
        if (_overview is { } overview && overview != sharp && !sharpPlace.Contains(all.Deflate(0.5)))
        {
            // Around the sharp picture, not under it: drawn twice, lines would look bolder.
            var place = OnScreen(overview.Left, overview.Top, overview.Width, overview.Height);
            var inner = sharpPlace.Intersect(all);
            Rect[] strips =
            [
                new(0, 0, all.Width, Math.Max(0, inner.Y)),
                new(0, inner.Bottom, all.Width, Math.Max(0, all.Height - inner.Bottom)),
                new(0, inner.Y, Math.Max(0, inner.X), inner.Height),
                new(inner.Right, inner.Y, Math.Max(0, all.Width - inner.Right), inner.Height),
            ];
            foreach (var strip in strips)
            {
                if (strip.Width <= 0 || strip.Height <= 0)
                    continue;
                using (context.PushClip(strip))
                    Draw(overview, place);
            }
        }
        if (sharp is not null)
            Draw(sharp, sharpPlace);
        if (Scrolls)
            DrawThumb(context);

        void Draw(Shot picture, Rect place)
        {
            var same = Math.Abs(picture.Scale - _scale * PixelScale) < picture.Scale * 1e-9;
            var mode = same ? BitmapInterpolationMode.None : BitmapInterpolationMode.MediumQuality;
            using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = mode }))
                context.DrawImage(picture.Bitmap, new Rect(0, 0, picture.Bitmap.PixelSize.Width, picture.Bitmap.PixelSize.Height), place);
        }
    }

    private Rect OnScreen(double x, double y, double width, double height) =>
        new((x - _origin.X) * _scale, (y - _origin.Y) * _scale, width * _scale, height * _scale);

    // ───────── The thin scroll bar of a document ─────────

    private Rect Thumb
    {
        get
        {
            var height = _source.Extent.Height;
            var seen = Bounds.Height / _scale;
            if (seen >= height)
                return default;
            var length = Math.Max(28, Bounds.Height * seen / height);
            var at = Math.Clamp(_origin.Y / (height - seen), 0, 1) * (Bounds.Height - length - 8);
            return new Rect(Bounds.Width - 11, 4 + at, 7, length);
        }
    }

    private void DrawThumb(DrawingContext context)
    {
        if (Thumb is { Width: > 0 } thumb)
            context.DrawRectangle(new SolidColorBrush(Color.FromArgb((byte)(_dragsThumb ? 0xA0 : 0x60), 0x80, 0x80, 0x80)), null, new RoundedRect(thumb, 3.5));
    }

    private void DragThumb(double y)
    {
        var thumb = Thumb;
        var seen = Bounds.Height / _scale;
        ScrollTo((y - thumb.Height / 2 - 4) / Math.Max(1, Bounds.Height - thumb.Height - 8) * (_source.Extent.Height - seen));
    }

    // ───────── Pointer and keys ─────────

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        e.Handled = true;
        var zooms = Scrolls == e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (zooms)
            ZoomAt(e.GetPosition(this), Math.Pow(Scrolls ? 1.15 : 1.25, e.Delta.Y));
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.Delta.X == 0)
            PanBy(new Vector(e.Delta.Y * 90, 0));
        else
            PanBy(new Vector(e.Delta.X * 90, e.Delta.Y * 90));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed && !point.Properties.IsMiddleButtonPressed)
            return;
        Focus();
        e.Handled = true;
        if (e.ClickCount == 2)
        {
            if (Scrolls)
                ZoomAt(point.Position, _scale > FitScale * 1.3 ? FitScale / _scale : 2);
            else if (_moved)
                Fit();
            else
                ZoomAt(point.Position, 2.5);
            return;
        }
        _dragsThumb = Scrolls && Thumb.Width > 0 && point.Position.X > Bounds.Width - 16;
        _dragFrom = point.Position;
        e.Pointer.Capture(this);
        if (_dragsThumb)
            DragThumb(point.Position.Y);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragFrom is not { } from)
            return;
        var now = e.GetPosition(this);
        if (_dragsThumb)
            DragThumb(now.Y);
        else
            PanBy(now - from);
        _dragFrom = now;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragFrom is null)
            return;
        EndDrag();
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndDrag();
    }

    private void EndDrag()
    {
        _dragFrom = null;
        _dragsThumb = false;
        InvalidateVisual();
    }

    public bool HandleKey(Key key, KeyModifiers modifiers)
    {
        var middle = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var step = key is Key.PageDown or Key.PageUp ? Bounds.Height * 0.9 : 80;
        switch (key)
        {
            case Key.OemPlus or Key.Add: ZoomAt(middle, 1.25); return true;
            case Key.OemMinus or Key.Subtract: ZoomAt(middle, 0.8); return true;
            case Key.D0 or Key.NumPad0: Fit(); return true;
            case Key.Down or Key.PageDown when Scrolls: PanBy(new Vector(0, -step)); return true;
            case Key.Up or Key.PageUp when Scrolls: PanBy(new Vector(0, step)); return true;
            case Key.Home when Scrolls: ScrollTo(-1e9); return true;
            case Key.End when Scrolls: ScrollTo(_source.Extent.Height); return true;
            default: return false;
        }
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (Bounds.Width <= 0 || Bounds.Height <= 0)
            return;
        if (_placed && (_moved || Scrolls))
        {
            // A document keeps filling the width and stays at the line being read.
            if (Scrolls && !_moved)
            {
                var reading = _origin.Y;
                Fit();
                ScrollTo(reading);
                _moved = false;
            }
            else
                Place();
            return;
        }
        _placed = true;
        Fit();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_placed)
            RequestDrawing();
    }

    public void Dispose()
    {
        _closed.Cancel();
        if (!_drawing)
            Free();
    }

    private void Free()
    {
        _sharp?.Bitmap.Dispose();
        if (_overview != _sharp)
            _overview?.Bitmap.Dispose();
        (_sharp, _overview) = (null, null);
        _source.Dispose();
    }
}
