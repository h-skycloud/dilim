// A DWG or DXF drawing, an SVG and a font sample as content the preview draws at any zoom.

using Dilim.Engines.Cad;
using Dilim.Engines.Fonts;
using Dilim.Engines.Vector;
using SkiaSharp;

namespace Dilim.Engines.Preview;

/// <summary>A CAD scene on white paper. Lines keep their weight on the screen at every zoom.</summary>
internal sealed class DrawingPage : IPageSource
{
    private readonly Box2 _box;
    private readonly (ScenePrimitive Item, Box2 Bounds)[] _items;

    public DrawingPage(CadScene scene)
    {
        _items = [.. scene.Items.AsParallel().AsOrdered().Select(item => (item, CadRenderer.BoundsOf(item)))];
        foreach (var item in scene.Items)
            if (item is not FillPrimitive)
                item.Color = Readable(item.Color);
        var box = scene.Extents;
        if (box.IsEmpty)
            box = new Box2 { MinX = 0, MinY = 0, MaxX = 1, MaxY = 1 };
        // A little room around the drawing, and a size even for a single horizontal line.
        var room = Math.Max(Math.Max(box.Width, box.Height) * 0.02, 1e-6);
        _box = new Box2 { MinX = box.MinX - room, MinY = box.MinY - room, MaxX = box.MaxX + room, MaxY = box.MaxY + room };
        FirstView = Core();
    }

    /// <summary>Yellow and the other bright colours are made for a black screen: on paper their lines are darker here.</summary>
    internal static SKColor Readable(SKColor color)
    {
        const double Most = 0.6;
        var light = (0.299 * color.Red + 0.587 * color.Green + 0.114 * color.Blue) / 255;
        if (light <= Most)
            return color;
        var k = Most / light;
        return new SKColor((byte)(color.Red * k), (byte)(color.Green * k), (byte)(color.Blue * k), color.Alpha);
    }

    public int ItemCount => _items.Length;
    public (double Width, double Height) Extent => (_box.Width, _box.Height);
    public (double X, double Y, double Width, double Height)? FirstView { get; }
    public bool DrawsInParallel => true;

    /// <summary>
    /// Where nearly all of the drawing is, when a few strays far away make it a dot in its full extents: the box of the
    /// middle 98 % of its parts, if that is less than a sixth of the whole.
    /// </summary>
    private (double X, double Y, double Width, double Height)? Core()
    {
        var finite = _items.Where(i => !i.Bounds.IsEmpty).Select(i => i.Bounds).ToList();
        if (finite.Count < 60)
            return null;
        static double At(List<double> sorted, double share) => sorted[(int)Math.Clamp(share * (sorted.Count - 1), 0, sorted.Count - 1)];
        var xs = finite.Select(b => (b.MinX + b.MaxX) / 2).Order().ToList();
        var ys = finite.Select(b => (b.MinY + b.MaxY) / 2).Order().ToList();
        double left = At(xs, 0.01), right = At(xs, 0.99), low = At(ys, 0.01), high = At(ys, 0.99);
        double width = (right - left) * 1.15, height = (high - low) * 1.15;
        if (width <= 0 || height <= 0 || width > _box.Width / 6 && height > _box.Height / 6)
            return null;
        double x = (left + right) / 2 - width / 2, y = (low + high) / 2 + height / 2;
        return (x - _box.MinX, _box.MaxY - y, width, height);
    }

    public void Draw(PageTarget target, PageView view, CancellationToken ct)
    {
        var page = PageLayout.ForView(view.Width, view.Height, view.PixelsPerMm, view.Scale, _box.MinX + view.Left, _box.MaxY - view.Top);
        // What can touch the picture, with room for wide lines.
        var room = 20 / view.Scale;
        double minX = _box.MinX + view.Left - room, maxX = _box.MinX + view.Right + room;
        double maxY = _box.MaxY - view.Top + room, minY = _box.MaxY - view.Bottom - room;
        // Parts smaller than a third of a pixel: a dot at most, and thousands of them make a large drawing slow.
        var speck = 0.3 / view.Scale;
        CadRenderer.DrawItems(target.Canvas, Visible(), page);

        IEnumerable<ScenePrimitive> Visible()
        {
            var count = 0;
            foreach (var (item, bounds) in _items)
            {
                if ((++count & 4095) == 0)
                    ct.ThrowIfCancellationRequested();
                if (bounds.IsEmpty)
                    yield return item; // endless lines
                else if (bounds.MaxX >= minX && bounds.MinX <= maxX && bounds.MaxY >= minY && bounds.MinY <= maxY
                         && (bounds.Width > speck || bounds.Height > speck || item is PointPrimitive || (count & 7) == 0))
                    yield return item;
            }
        }
    }

    public void Dispose() { }
}

/// <summary>An SVG, sharp at every zoom.</summary>
internal sealed class SvgPage(string path) : IPageSource
{
    private readonly SvgRenderer.Drawing _drawing = SvgRenderer.Load(path);

    public (double Width, double Height) Extent => (_drawing.Bounds.Width, _drawing.Bounds.Height);
    public bool DrawsInParallel => true;

    public void Draw(PageTarget target, PageView view, CancellationToken ct)
    {
        var canvas = target.Canvas;
        canvas.Scale((float)view.Scale);
        canvas.Translate((float)(-view.Left - _drawing.Bounds.Left), (float)(-view.Top - _drawing.Bounds.Top));
        canvas.ClipRect(_drawing.Bounds);
        canvas.DrawPicture(_drawing.Picture);
    }

    public void Dispose() => _drawing.Dispose();
}
