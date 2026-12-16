// Compare up to four pictures: side by side, one above the other, in a 2×2 grid, or on top of each other as layers
// with their own visibility, opacity, order and a "difference" blend. Zooming (wheel) and panning (drag) one picture
// moves the others with it unless "Move together" is off. "Save view" writes what is on screen as a PNG.

using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Dilim.App.Controls;
using Dilim.App.Services;
using Dilim.Core.Localization;
using ImageMagick;
using TextAlignment = Avalonia.Media.TextAlignment;

namespace Dilim.App.Views.Tools;

public enum CompareLayout { SideBySide, Stacked, Grid, Layers }

public sealed class CompareTool : ToolShell
{
    /// <summary>At most this many pictures are compared; the rest of a larger selection is left out.</summary>
    public const int MaxPictures = 4;

    /// <summary>
    /// Pixels of all pictures together (4 bytes each in memory): about 190 MB however many and however large they are.
    /// Two pictures keep up to 24 megapixels each (a usual camera photo, sharp at 100 %), four 12 each.
    /// </summary>
    internal const long PixelBudget = 48_000_000;

    /// <summary>The most one picture keeps, however few are compared.</summary>
    internal const long MaxPicturePixels = 24_000_000;

    private readonly IReadOnlyList<string> _files;
    private readonly CompareLayout[] _layouts;
    private readonly Segmented _layoutChoice;
    private readonly Grid _area = new();
    private readonly TextBlock _zoomText = new() { VerticalAlignment = VerticalAlignment.Center, MinWidth = 52, TextAlignment = TextAlignment.Right };
    private readonly CheckBox _together = new() { IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
    private readonly CompareView _shared = new();
    private readonly List<ComparePane> _panes = [];
    private readonly string _hint;
    private List<CompareLayer> _layers = [];
    private CompareLayout _layout;
    private bool _closed;

    public CompareTool(IReadOnlyList<string> files, ILocalizer loc) : base("tool.compareImages", loc, 1200, 820)
    {
        _files = [.. files.Take(MaxPictures)];
        _layouts = _files.Count > 2
            ? [CompareLayout.SideBySide, CompareLayout.Stacked, CompareLayout.Grid, CompareLayout.Layers]
            : [CompareLayout.SideBySide, CompareLayout.Stacked, CompareLayout.Layers];
        _layout = _files.Count > 2 ? CompareLayout.Grid : CompareLayout.SideBySide;
        _layoutChoice = new Segmented([.. _layouts.Select(l => loc["tool.compare.layout_" + l.ToString().ToLowerInvariant()])], Array.IndexOf(_layouts, _layout));
        _layoutChoice.HorizontalAlignment = HorizontalAlignment.Left;
        _layoutChoice.Changed += i => { _layout = _layouts[i]; Build(); };
        _together.Content = loc["tool.compare.together"];
        _together.IsCheckedChanged += (_, _) => Build();
        _shared.Changed += ShowZoom;
        BodyScrolls = false;

        var fit = new Button { Content = loc["tool.compare.fit"] };
        fit.Click += (_, _) => { foreach (var pane in _panes) pane.View.Fit(); };
        var actual = new Button { Content = "100 %" };
        ToolTip.SetTip(actual, loc["tool.compare.actual"]);
        actual.Click += (_, _) => ActualSize();
        var full = new Button { Content = loc["tool.compare.full_screen"] };
        full.Click += (_, _) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { _zoomText, fit, actual, _together, full } };
        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(0, 0, 0, 12) };
        bar.Children.Add(_layoutChoice);
        Grid.SetColumn(tools, 2); bar.Children.Add(tools);
        var body = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        body.Children.Add(bar);
        body.Children.Add(_area);
        Body = body;

        _hint = loc["tool.compare.hint"] + (files.Count > MaxPictures ? " " + loc.Format("tool.compare.first", MaxPictures) : "");
        PrimaryText = loc["tool.compare.save"];
        PrimaryEnabled = false;
        Status = files.Count < 2 ? loc["tool.order.need_two"] : loc["tool.compare.loading"];

        KeyDown += OnKey;
        Opened += (_, _) => FitToScreen();
        _ = LoadAsync();
    }

    /// <summary>The pictures, bottom layer first.</summary>
    internal IReadOnlyList<CompareLayer> Layers => _layers;

    internal IReadOnlyList<ComparePane> Panes => _panes;

    internal CompareLayout Layout
    {
        get => _layout;
        set => _layoutChoice.Selected = Array.IndexOf(_layouts, value);
    }

    /// <summary>A task that ends when the pictures are shown (tests).</summary>
    internal Task PicturesShown { get; private set; } = Task.CompletedTask;

    private async Task LoadAsync()
    {
        var done = new TaskCompletionSource();
        PicturesShown = done.Task;
        try
        {
            var loaded = await LoadPicturesAsync(_files);
            if (_closed)
            {
                foreach (var layer in loaded) layer.Bitmap.Dispose();
                return;
            }
            _layers = [.. loaded];
            for (var i = 1; i < _layers.Count; i++) _layers[i].Opacity = 0.5;
            Status = _hint;
            PrimaryEnabled = _layers.Count >= 2;
            Build();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Status = Loc.Format("tool.compare.cant_open", ex.Message);
        }
        finally
        {
            done.SetResult();
        }
    }

    /// <summary>
    /// The pictures, in order, two at a time: a large photo is decoded whole before it is made smaller, so four at once
    /// would hold four full sizes in memory together, and one at a time takes twice as long.
    /// </summary>
    internal static async Task<List<CompareLayer>> LoadPicturesAsync(IReadOnlyList<string> files)
    {
        var budget = Math.Min(MaxPicturePixels, PixelBudget / Math.Max(1, files.Count));
        using var gate = new SemaphoreSlim(2);
        var loads = files.Select(async file =>
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await LoadPictureAsync(file, budget).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }).ToList();
        try
        {
            return [.. await Task.WhenAll(loads).ConfigureAwait(false)];
        }
        catch
        {
            // Every load has ended here; free the ones that did open.
            foreach (var load in loads)
                if (load.IsCompletedSuccessfully) load.Result.Bitmap.Dispose();
            throw;
        }
    }

    /// <summary>
    /// A picture as a bitmap upright as taken (EXIF), at most <paramref name="maxPixels"/> pixels, with its size in the
    /// file. Every format the other picture tools read (RAW, HEIC, PSD…) works. A large JPEG is decoded straight at a
    /// half, quarter or eighth of its size, which takes a fraction of the memory and time of decoding it whole.
    /// </summary>
    internal static Task<CompareLayer> LoadPictureAsync(string path, long maxPixels) => Task.Run(() =>
    {
        var settings = CropService.CreateReadSettings(path);
        // The size in the file, from its header alone.
        var info = new MagickImageInfo(path, settings);
        var stored = (long)info.Width * info.Height;
        if (stored > maxPixels && info.Format is MagickFormat.Jpeg or MagickFormat.Jpg or MagickFormat.Jpe or MagickFormat.Pjpeg)
        {
            var scale = Math.Sqrt((double)maxPixels / stored);
            settings.SetDefines(new ImageMagick.Formats.JpegReadDefines
            {
                Size = new MagickGeometry((uint)Math.Max(1, info.Width * scale), (uint)Math.Max(1, info.Height * scale)),
            });
        }
        using var image = new MagickImage(path, settings);
        image.AutoOrient();
        // Turned upright, a portrait photo stored on its side swaps width and height.
        var turned = image.Width > image.Height != info.Width > info.Height;
        var original = turned ? new PixelSize((int)info.Height, (int)info.Width) : new PixelSize((int)info.Width, (int)info.Height);
        if ((long)image.Width * image.Height > maxPixels)
        {
            // Scale averages the pixels it merges: on screen as sharp as Resize for a picture made smaller, at about
            // half the time.
            var scale = Math.Sqrt((double)maxPixels / ((long)image.Width * image.Height));
            image.Scale(new MagickGeometry((uint)Math.Max(1, image.Width * scale), (uint)Math.Max(1, image.Height * scale)) { IgnoreAspectRatio = true });
        }
        // Eight bits a channel: a black-and-white scan (1 bit) or a 16-bit TIFF would be written with as many as it has.
        image.Depth = 8;
        var size = new PixelSize((int)image.Width, (int)image.Height);
        // A picture without see-through parts has every alpha at 255, which is the same premultiplied, the fast way to draw.
        var bitmap = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, image.HasAlpha ? AlphaFormat.Unpremul : AlphaFormat.Premul);
        try
        {
            // Straight into the bitmap's own (native) memory: a copy of every pixel on the managed heap would stay
            // claimed by the process long after it is freed.
            using (var frame = bitmap.Lock())
            {
                var into = new FrameStream(frame.Address, frame.RowBytes, size.Width * 4, size.Height);
                image.Write(into, MagickFormat.Bgra);
                if (into.Position != into.Length)
                    throw new InvalidDataException($"{into.Position} of {into.Length} bytes of pixels written.");
            }
            return new CompareLayer(path, bitmap, original);
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    });

    /// <summary>Writes pixels into a locked bitmap line by line; its lines may be longer than the picture's.</summary>
    private sealed class FrameStream(nint address, int rowBytes, int lineBytes, int lines) : Stream
    {
        private long _position;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => (long)lineBytes * lines;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (_position + count > Length)
                throw new InvalidDataException("More pixels than the picture has.");
            while (count > 0)
            {
                var line = _position / lineBytes;
                var at = (int)(_position % lineBytes);
                var part = Math.Min(count, lineBytes - at);
                Marshal.Copy(buffer, offset, address + (nint)(line * rowBytes + at), part);
                _position += part;
                offset += part;
                count -= part;
            }
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>Lays out the panes (and the layer list) for the chosen layout.</summary>
    private void Build()
    {
        _area.Children.Clear();
        _area.RowDefinitions.Clear();
        _area.ColumnDefinitions.Clear();
        _panes.Clear();
        if (_layers.Count == 0)
            return;
        if (_layout == CompareLayout.Layers)
        {
            BuildLayers();
            ShowZoom();
            return;
        }
        var count = _layers.Count;
        var (columns, rows) = _layout switch
        {
            CompareLayout.Stacked => (1, count),
            CompareLayout.Grid => (2, (count + 1) / 2),
            _ => (count, 1),
        };
        for (var c = 0; c < columns; c++) _area.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        for (var r = 0; r < rows; r++) _area.RowDefinitions.Add(new RowDefinition(GridLength.Star));
        var together = _together.IsChecked == true;
        for (var i = 0; i < count; i++)
        {
            var view = together ? _shared : CopyOf(_shared);
            if (!together) view.Changed += ShowZoom;
            var pane = new ComparePane([_layers[i]], view);
            if (i == 0) pane.SizeChanged += (_, _) => ShowZoom();
            _panes.Add(pane);
            var cell = PaneFrame(pane, _layers[i]);
            cell.Margin = new Thickness(i % columns == 0 ? 0 : 5, i / columns == 0 ? 0 : 5, i % columns == columns - 1 ? 0 : 5, i / columns == rows - 1 ? 0 : 5);
            Grid.SetColumn(cell, i % columns);
            Grid.SetRow(cell, i / columns);
            _area.Children.Add(cell);
        }
        ShowZoom();
    }

    private static CompareView CopyOf(CompareView view)
    {
        var copy = new CompareView();
        copy.CopyFrom(view);
        return copy;
    }

    /// <summary>A pane in its rounded frame with the file's name and size in the corner.</summary>
    private Border PaneFrame(ComparePane pane, CompareLayer? layer)
    {
        var stage = new Panel { Children = { pane } };
        if (layer is not null)
        {
            var name = new TextBlock
            {
                Text = $"{layer.Name} · {layer.Original.Width} × {layer.Original.Height}",
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var badge = new Border
            {
                Child = name,
                Margin = new Thickness(10),
                Padding = new Thickness(8, 4),
                CornerRadius = new CornerRadius(8),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
            };
            badge.Classes.Add("compare-badge");
            stage.Children.Add(badge);
        }
        var frame = Framed(stage);
        frame.Classes.Add("order-picture");
        return frame;
    }

    /// <summary>The layers mode: one pane with every picture, and the list of layers (top first) on the right.</summary>
    private void BuildLayers()
    {
        _area.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        _area.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(290)));
        var pane = new ComparePane(_layers, _shared) { AsLayers = true };
        pane.SizeChanged += (_, _) => ShowZoom();
        _panes.Add(pane);
        var frame = PaneFrame(pane, null);
        frame.Margin = new Thickness(0, 0, 12, 0);
        _area.Children.Add(frame);

        var list = new StackPanel { Spacing = 8 };
        for (var i = _layers.Count - 1; i >= 0; i--)
            list.Children.Add(LayerRow(_layers[i], pane));
        var panel = new DockPanel();
        var title = Label(Loc["tool.compare.layers"]);
        DockPanel.SetDock(title, Dock.Top);
        panel.Children.Add(title);
        panel.Children.Add(new ScrollViewer { Content = list, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Grid.SetColumn(panel, 1);
        _area.Children.Add(panel);
    }

    /// <summary>One layer: shown or not, its name, up (above) / down (below), opacity and the difference blend.</summary>
    private Border LayerRow(CompareLayer layer, ComparePane pane)
    {
        var index = _layers.IndexOf(layer);
        var visible = new CheckBox { IsChecked = layer.Visible, Content = new TextBlock { Text = layer.Name, TextTrimming = TextTrimming.CharacterEllipsis } };
        ToolTip.SetTip(visible, Loc["tool.compare.visible"]);
        visible.IsCheckedChanged += (_, _) => { layer.Visible = visible.IsChecked == true; pane.InvalidateVisual(); };
        var up = Arrow("Icon.ArrowUp", Loc["tool.compare.above"], index < _layers.Count - 1, () => Move(layer, +1));
        var down = Arrow("Icon.ArrowDown", Loc["tool.compare.below"], index > 0, () => Move(layer, -1));
        var arrows = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Children = { up, down } };
        var head = new DockPanel();
        DockPanel.SetDock(arrows, Dock.Right);
        head.Children.Add(arrows);
        head.Children.Add(visible);

        var percent = new TextBlock { Width = 44, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        var opacity = new Slider { Minimum = 0, Maximum = 100, Value = layer.Opacity * 100, VerticalAlignment = VerticalAlignment.Center };
        void ShowOpacity() => percent.Text = $"{Math.Round(opacity.Value)} %";
        ShowOpacity();
        opacity.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty) return;
            layer.Opacity = opacity.Value / 100;
            ShowOpacity();
            pane.InvalidateVisual();
        };
        var opacityRow = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var opacityName = new TextBlock { Text = Loc["tool.compare.opacity"], VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        opacityName.Classes.Add("muted");
        DockPanel.SetDock(opacityName, Dock.Left);
        DockPanel.SetDock(percent, Dock.Right);
        opacityRow.Children.Add(opacityName);
        opacityRow.Children.Add(percent);
        opacityRow.Children.Add(opacity);

        var difference = new CheckBox { IsChecked = layer.Difference, Content = Loc["tool.compare.difference"], Margin = new Thickness(0, 4, 0, 0) };
        ToolTip.SetTip(difference, Loc["tool.compare.difference_tip"]);
        difference.IsCheckedChanged += (_, _) =>
        {
            layer.Difference = difference.IsChecked == true;
            // Only fully opaque does what matches turn black; half see-through it is a dim mix.
            if (layer.Difference) opacity.Value = 100;
            pane.InvalidateVisual();
        };

        var row = new Border { Child = new StackPanel { Children = { head, opacityRow, difference } } };
        row.Classes.Add("order-row");
        return row;
    }

    private Button Arrow(string icon, string tip, bool enabled, Action move)
    {
        var button = new Button { Content = new PathIcon { Data = Geometry(icon), Width = 12, Height = 12 }, IsEnabled = enabled };
        button.Classes.Add("order-arrow");
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => move();
        return button;
    }

    /// <summary>Moves a layer one place up (+1, above the next) or down (−1).</summary>
    internal void Move(CompareLayer layer, int by)
    {
        var from = _layers.IndexOf(layer);
        var to = from + by;
        if (from < 0 || to < 0 || to >= _layers.Count)
            return;
        _layers.RemoveAt(from);
        _layers.Insert(to, layer);
        Build();
    }

    private void ShowZoom()
    {
        if (_panes.Count == 0)
        {
            _zoomText.Text = "";
            return;
        }
        var pane = _panes[0];
        var actual = pane.ActualSizeZoom;
        _zoomText.Text = actual > 0 ? $"{Math.Round(pane.View.Zoom / actual * 100)} %" : "";
    }

    /// <summary>Every pane at 100 % around its middle.</summary>
    private void ActualSize()
    {
        foreach (var pane in _panes)
            pane.ZoomAt(new Point(pane.Bounds.Width / 2, pane.Bounds.Height / 2), pane.ActualSizeZoom / pane.View.Zoom);
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (_panes.Count == 0) return;
        var pane = _panes.FirstOrDefault(p => p.IsFocused) ?? _panes[0];
        var middle = new Point(pane.Bounds.Width / 2, pane.Bounds.Height / 2);
        switch (e.Key)
        {
            case Key.D0 or Key.NumPad0: foreach (var p in _panes) p.View.Fit(); break;
            case Key.D1 or Key.NumPad1: ActualSize(); break;
            case Key.OemPlus or Key.Add: foreach (var p in _panes.DistinctBy(p => p.View)) p.ZoomAt(middle, 1.25); break;
            case Key.OemMinus or Key.Subtract: foreach (var p in _panes.DistinctBy(p => p.View)) p.ZoomAt(middle, 0.8); break;
            default: return;
        }
        ShowZoom();
        e.Handled = true;
    }

    /// <summary>Most of the screen the window opened on: pictures want room.</summary>
    private void FitToScreen()
    {
        if (Screens.ScreenFromWindow(this) is not { } screen)
            return;
        var area = screen.WorkingArea;
        var scaling = screen.Scaling;
        Width = Math.Min(1600, area.Width / scaling * 0.9);
        Height = area.Height / scaling * 0.9;
        Position = new PixelPoint(area.X + (int)((area.Width - Width * scaling) / 2), area.Y + (int)((area.Height - Height * scaling) / 2));
    }

    /// <summary>Saves what the pictures show (not the layer list) as a PNG next to the first picture.</summary>
    protected override Task<IReadOnlyList<string>> RunAsync(IProgress<double> progress, CancellationToken ct)
    {
        Control shown = _layout == CompareLayout.Layers && _area.Children.Count > 0 ? _area.Children[0] : _area;
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var size = new PixelSize(Math.Max(1, (int)(shown.Bounds.Width * scaling)), Math.Max(1, (int)(shown.Bounds.Height * scaling)));
        using var view = new RenderTargetBitmap(size, new Vector(96 * scaling, 96 * scaling));
        view.Render(shown);
        var output = OutputNextTo(_files[0], " " + Loc["tool.compare.file_suffix"] + ".png");
        view.Save(output, new PngBitmapEncoderOptions());
        return Task.FromResult<IReadOnlyList<string>>([output]);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        base.OnClosed(e);
        _area.Children.Clear();
        foreach (var layer in _layers) layer.Bitmap.Dispose();
    }
}
