// One picture of the compare tool, or several on top of each other as layers. The wheel zooms around the pointer, a
// drag pans, a double click shows the picture fitted or at 100 %. Where it looks is a CompareView that the panes can
// share, so zooming or panning one moves the others the same way.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Dilim.App.Controls;

/// <summary>
/// Where a picture is looked at: <see cref="Zoom"/> (1 = the whole picture fitted in its pane) and the point of the
/// picture in the middle of the pane (<see cref="Center"/>, 0–1 of its width and height). Relative, so pictures of
/// different sizes show the same part.
/// </summary>
public sealed class CompareView
{
    public const double MinZoom = 0.5, MaxZoom = 64;

    public double Zoom { get; private set; } = 1;
    public Point Center { get; private set; } = new(0.5, 0.5);

    public event Action? Changed;

    public void Set(double zoom, Point center)
    {
        zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        center = new Point(Math.Clamp(center.X, 0, 1), Math.Clamp(center.Y, 0, 1));
        if (zoom.Equals(Zoom) && center == Center)
            return;
        (Zoom, Center) = (zoom, center);
        Changed?.Invoke();
    }

    public void Fit() => Set(1, new Point(0.5, 0.5));

    public void CopyFrom(CompareView other) => Set(other.Zoom, other.Center);
}

/// <summary>The arithmetic of a pane, apart from the control so it can be tested.</summary>
public static class CompareGeometry
{
    /// <summary>Where a picture of <paramref name="picture"/> pixels is drawn in a pane of <paramref name="pane"/>.</summary>
    public static Rect Frame(Size pane, Size picture, double zoom, Point center)
    {
        if (picture.Width <= 0 || picture.Height <= 0 || pane.Width <= 0 || pane.Height <= 0)
            return default;
        var fit = Math.Min(pane.Width / picture.Width, pane.Height / picture.Height);
        var size = new Size(picture.Width * fit * zoom, picture.Height * fit * zoom);
        return new Rect(pane.Width / 2 - center.X * size.Width, pane.Height / 2 - center.Y * size.Height, size.Width, size.Height);
    }

    /// <summary>
    /// The view after zooming by <paramref name="factor"/> around <paramref name="pointer"/>: the point of the picture
    /// under the pointer stays under it.
    /// </summary>
    public static (double Zoom, Point Center) ZoomAt(Size pane, Size picture, double zoom, Point center, Point pointer, double factor, double fit = 1)
    {
        var frame = Frame(pane, picture, zoom * fit, center);
        if (frame.Width <= 0)
            return (zoom, center);
        var target = Math.Clamp(zoom * factor, CompareView.MinZoom, Math.Max(CompareView.MaxZoom, 1 / fit));
        var at = new Point((pointer.X - frame.X) / frame.Width, (pointer.Y - frame.Y) / frame.Height);
        var size = new Size(frame.Width / zoom * target, frame.Height / zoom * target);
        var left = pointer.X - at.X * size.Width;
        var top = pointer.Y - at.Y * size.Height;
        return (target, new Point((pane.Width / 2 - left) / size.Width, (pane.Height / 2 - top) / size.Height));
    }

    /// <summary>The middle point after dragging the picture by <paramref name="delta"/>.</summary>
    public static Point Pan(Size pane, Size picture, double zoom, Point center, Vector delta)
    {
        var frame = Frame(pane, picture, zoom, center);
        return frame.Width <= 0 ? center : new Point(center.X - delta.X / frame.Width, center.Y - delta.Y / frame.Height);
    }

    /// <summary>
    /// The zoom at which a picture <paramref name="originalWidth"/> pixels wide shows one of its pixels on one pixel of
    /// the screen (100 %).
    /// </summary>
    public static double ActualSize(Size pane, Size picture, double originalWidth, double scaling)
    {
        var fitted = Frame(pane, picture, 1, new Point(0.5, 0.5)).Width;
        return fitted <= 0 ? 1 : originalWidth / scaling / fitted;
    }

    /// <summary>
    /// Where a layer of <paramref name="layer"/> pixels goes inside the frame of the bottom picture: as large as fits,
    /// centred (the whole frame when the proportions are the same).
    /// </summary>
    public static Rect Inside(Rect frame, Size layer)
    {
        if (layer.Width <= 0 || layer.Height <= 0)
            return frame;
        var scale = Math.Min(frame.Width / layer.Width, frame.Height / layer.Height);
        var size = new Size(layer.Width * scale, layer.Height * scale);
        return new Rect(frame.X + (frame.Width - size.Width) / 2, frame.Y + (frame.Height - size.Height) / 2, size.Width, size.Height);
    }
}

/// <summary>A picture to compare: the bitmap shown, its size in the file, and how it is drawn as a layer.</summary>
public sealed class CompareLayer(string path, Bitmap bitmap, PixelSize original)
{
    public string Path { get; } = path;
    public string Name { get; } = System.IO.Path.GetFileName(path);
    public Bitmap Bitmap { get; } = bitmap;

    /// <summary>The picture's size in the file (the bitmap may be smaller).</summary>
    public PixelSize Original { get; } = original;

    public Size PixelSize => new(Bitmap.PixelSize.Width, Bitmap.PixelSize.Height);
    public bool Visible { get; set; } = true;
    public double Opacity { get; set; } = 1;

    /// <summary>Drawn as the difference from what is under it: the same pixels turn black.</summary>
    public bool Difference { get; set; }
}

/// <summary>Draws one or more <see cref="CompareLayer"/>s at a <see cref="CompareView"/> and lets the pointer move it.</summary>
public sealed class ComparePane : Control
{
    private CompareView _view;
    private Point? _dragFrom;

    public ComparePane(IReadOnlyList<CompareLayer> layers, CompareView view)
    {
        Layers = layers;
        _view = view;
        ClipToBounds = true;
        Focusable = true;
        Cursor = new Cursor(StandardCursorType.Hand);
        DoubleTapped += (_, e) =>
        {
            ToggleActualSize(e.GetPosition(this));
            e.Handled = true;
        };
    }

    /// <summary>Bottom first; the first one's proportions make the frame the others are fitted into.</summary>
    public IReadOnlyList<CompareLayer> Layers { get; set; }

    /// <summary>
    /// The pictures are layers: each is drawn shown or hidden, with its opacity and blend. Otherwise (a picture of its
    /// own next to the others) it is drawn as it is.
    /// </summary>
    public bool AsLayers { get; init; }

    /// <summary>A checkerboard behind the picture shows where it is see-through.</summary>
    public bool Checkerboard { get; init; }

    /// <summary>
    /// The most a fitted picture is enlarged: 1 leaves an icon of 32 pixels at its own size in the middle. No limit
    /// unless set (pictures to compare fill their panes).
    /// </summary>
    public double MaxFit { get; init; } = double.PositiveInfinity;

    /// <summary>Light squares behind transparent pixels.</summary>
    internal static readonly IBrush Checks = new DrawingBrush
    {
        TileMode = TileMode.Tile,
        DestinationRect = new RelativeRect(0, 0, 16, 16, RelativeUnit.Absolute),
        Drawing = new DrawingGroup
        {
            Children =
            {
                new GeometryDrawing { Brush = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF)), Geometry = Geometry.Parse("M0,0H16V16H0Z") },
                new GeometryDrawing { Brush = new SolidColorBrush(Color.FromRgb(0xE4, 0xE4, 0xE4)), Geometry = Geometry.Parse("M0,0H8V8H0Z M8,8H16V16H8Z") },
            },
        },
    };

    public CompareView View
    {
        get => _view;
        set
        {
            if (ReferenceEquals(value, _view)) return;
            if (IsAttached) _view.Changed -= InvalidateVisual;
            _view = value;
            if (IsAttached) _view.Changed += InvalidateVisual;
            InvalidateVisual();
        }
    }

    private Size Picture => Layers.Count > 0 ? Layers[0].PixelSize : default;

    /// <summary>
    /// The pane the picture is fitted into. With <see cref="MaxFit"/> a small picture is fitted into a smaller one, so
    /// "fitted" means its own size.
    /// </summary>
    private Rect Frame(double zoom, Point center)
    {
        var fit = FitLimit;
        return CompareGeometry.Frame(Bounds.Size, Picture, zoom * fit, center);
    }

    private double FitLimit
    {
        get
        {
            if (double.IsPositiveInfinity(MaxFit) || Layers.Count == 0)
                return 1;
            var actual = CompareGeometry.ActualSize(Bounds.Size, Picture, Layers[0].Original.Width, TopLevel.GetTopLevel(this)?.RenderScaling ?? 1);
            return Math.Min(1, actual * MaxFit);
        }
    }

    /// <summary>The zoom at which the bottom picture is at 100 %.</summary>
    public double ActualSizeZoom => Layers.Count == 0 ? 1
        : CompareGeometry.ActualSize(Bounds.Size, Picture, Layers[0].Original.Width, TopLevel.GetTopLevel(this)?.RenderScaling ?? 1) / FitLimit;

    /// <summary>Fitted ⇄ 100 % around <paramref name="pointer"/>.</summary>
    public void ToggleActualSize(Point pointer)
    {
        if (Math.Abs(_view.Zoom - 1) > 0.001)
        {
            _view.Fit();
            return;
        }
        ZoomAt(pointer, ActualSizeZoom / _view.Zoom);
    }

    public void ZoomAt(Point pointer, double factor)
    {
        var (zoom, center) = CompareGeometry.ZoomAt(Bounds.Size, Picture, _view.Zoom, _view.Center, pointer, factor, FitLimit);
        _view.Set(zoom, center);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Layers.Count == 0)
            return;
        var frame = Frame(_view.Zoom, _view.Center);
        if (frame.Width <= 0)
            return;
        if (Checkerboard && Layers[0].Bitmap.AlphaFormat != AlphaFormat.Opaque)
            context.DrawRectangle(Checks, null, frame);
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        foreach (var layer in Layers)
        {
            if (AsLayers && (!layer.Visible || layer.Opacity <= 0))
                continue;
            var target = CompareGeometry.Inside(frame, layer.PixelSize);
            // Pixels drawn larger than two screen pixels stay sharp squares: what a close look is for.
            var enlarged = target.Width * scaling / layer.PixelSize.Width > 2;
            var options = new RenderOptions
            {
                BitmapInterpolationMode = enlarged ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality,
                BitmapBlendingMode = AsLayers && layer.Difference ? BitmapBlendingMode.Difference : BitmapBlendingMode.SourceOver,
            };
            using (context.PushRenderOptions(options))
            using (context.PushOpacity(AsLayers ? layer.Opacity : 1))
                context.DrawImage(layer.Bitmap, new Rect(layer.PixelSize), target);
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        ZoomAt(e.GetPosition(this), Math.Pow(1.2, e.Delta.Y));
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed && !point.Properties.IsMiddleButtonPressed)
            return;
        _dragFrom = point.Position;
        e.Pointer.Capture(this);
        Focus();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragFrom is not { } from)
            return;
        var now = e.GetPosition(this);
        _view.Set(_view.Zoom, CompareGeometry.Pan(Bounds.Size, Picture, _view.Zoom * FitLimit, _view.Center, now - from));
        _dragFrom = now;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragFrom is null) return;
        _dragFrom = null;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragFrom = null;
    }

    private bool IsAttached { get; set; }

    // Listens to the view only while shown: a pane the compare tool replaced must not stay alive through a shared view.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        IsAttached = true;
        _view.Changed += InvalidateVisual;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        IsAttached = false;
        _view.Changed -= InvalidateVisual;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        InvalidateVisual();
    }
}
