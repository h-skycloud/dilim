// The preview window: one soft card with the file's name on top and a viewer filling the rest. It opens without taking
// the keyboard from the file manager, so the arrow keys keep moving the selection there and the preview follows.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Dilim.App.Services;
using Dilim.Core.Localization;

namespace Dilim.App.Views.Preview;

public sealed class PreviewWindow : Window
{
    /// <summary>Room around the card for its shadow; its outer edge resizes the window.</summary>
    private const double Edge = 10;
    private const double HeaderHeight = 50;

    private readonly ILocalizer _loc;
    private readonly TextBlock _name = new() { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _details = new() { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _tools = new() { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
    private readonly Panel _body = new() { ClipToBounds = true };
    private readonly ProgressBar _busy = new() { IsIndeterminate = true, Height = 3, MinWidth = 0, VerticalAlignment = VerticalAlignment.Top, IsVisible = false };
    private readonly Button _previous, _next, _pin, _full;
    private readonly Border _card;
    private string _size = "";
    private bool _placed;

    public PreviewWindow(ILocalizer loc)
    {
        _loc = loc;
        Title = loc["tool.preview"];
        ShowActivated = false;
        ShowInTaskbar = true;
        WindowDecorations = WindowDecorations.None;
        Background = Brushes.Transparent;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        WindowStartupLocation = WindowStartupLocation.Manual;
        MinWidth = 360;
        MinHeight = 220;
        Motion.Track(this);

        var close = new Button { Content = new PathIcon { Data = PreviewIcon("Close"), Width = 11, Height = 11 }, Focusable = false, VerticalAlignment = VerticalAlignment.Center };
        close.Classes.Add("tool-close");
        close.Classes.Add("small");
        close.Click += (_, _) => Dismissed?.Invoke();
        ToolTip.SetTip(close, loc["tool.shell.close"]);
        Avalonia.Automation.AutomationProperties.SetName(close, loc["tool.shell.close"]);
        _name.Classes.Add("tool-title");
        _name.FontSize = 14;
        _details.Classes.Add("caption");
        _previous = PreviewPane.IconButton("StepBack", loc["preview.previous"], () => Stepped?.Invoke(-1), 14);
        _next = PreviewPane.IconButton("StepForward", loc["preview.next"], () => Stepped?.Invoke(1), 14);
        _pin = PreviewPane.IconButton("Pin", loc["preview.pin"], TogglePin, 15);
        _full = PreviewPane.IconButton("Square", loc["preview.full_screen"], ToggleFullScreen, 14);
        var slices = PreviewPane.IconButton("Donut", loc["preview.slices"], () => SlicesAsked?.Invoke(), 17);
        var open = new Button { Content = loc["preview.open"], Focusable = false, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(14, 5), Margin = new Thickness(6, 0, 0, 0) };
        open.Classes.Add("accent");
        open.Click += (_, _) => OpenAsked?.Invoke();

        var title = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10, ClipToBounds = true };
        title.Children.Add(_name);
        Grid.SetColumn(_details, 1);
        title.Children.Add(_details);
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { _tools, _previous, _next, slices, _pin, _full, open } };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 12, Height = HeaderHeight, Margin = new Thickness(14, 0) };
        header.Children.Add(close);
        Grid.SetColumn(title, 1);
        header.Children.Add(title);
        Grid.SetColumn(right, 2);
        header.Children.Add(right);
        title.SizeChanged += (_, _) => _name.MaxWidth = Math.Max(80, title.Bounds.Width * 0.62);
        var bar = new Border { Child = header, Background = Brushes.Transparent };
        bar.Classes.Add("tool-header");
        bar.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(bar).Properties.IsLeftButtonPressed || EdgeAt(e.GetPosition(this)) is not null)
                return;
            if (e.ClickCount == 2) ToggleFullScreen();
            else BeginMoveDrag(e);
        };

        var body = new Panel { Children = { _body, _busy } };
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        grid.Children.Add(bar);
        Grid.SetRow(body, 1);
        grid.Children.Add(body);
        _card = new Border { Child = grid, Margin = new Thickness(Edge) };
        _card.Classes.Add("tool-card");
        Content = new Panel { Background = Brushes.Transparent, Children = { _card } };
    }

    /// <summary>The close button, or the system closed the window.</summary>
    public event Action? Dismissed;

    /// <summary>Space closed the active preview window (lets PreviewService ignore the matching global-hook Space).</summary>
    public event Action? DismissedBySpace;

    /// <summary>"Open": the file in its own program.</summary>
    public event Action? OpenAsked;

    /// <summary>Dilim's slices for this file.</summary>
    public event Action? SlicesAsked;

    /// <summary>The next (1) or previous (-1) of several files.</summary>
    public event Action<int>? Stepped;

    public PreviewPane? Pane { get; private set; }

    /// <summary>The user keeps the window: it stays on top and no longer follows the file manager.</summary>
    public bool Pinned { get; private set; }

    /// <summary>Names the file in the header before its viewer is ready.</summary>
    public void Describe(string path, int index, int count)
    {
        _name.Text = Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path;
        Title = _name.Text;
        ToolTip.SetTip(_name, path);
        _size = "";
        try
        {
            if (File.Exists(path))
                _size = PreviewText.Size(new FileInfo(path).Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        _details.Text = _size;
        _previous.IsVisible = _next.IsVisible = count > 1;
        if (count > 1)
            _details.Text = $"{index + 1} / {count}  ·  {_size}";
    }

    public bool Busy { get => _busy.IsVisible; set => _busy.IsVisible = value; }

    /// <summary>Shows a viewer in place of the last one, which is freed.</summary>
    public void Display(PreviewPane pane, int index, int count)
    {
        var last = Pane;
        Pane = pane;
        _body.Children.Clear();
        _tools.Children.Clear();
        last?.Dispose();
        _body.Children.Add(pane);
        _tools.Children.AddRange(pane.Tools);
        void ShowDetails()
        {
            string[] parts = [count > 1 ? $"{index + 1} / {count}" : "", pane.Details, _size];
            _details.Text = string.Join("  ·  ", parts.Where(p => p.Length > 0));
        }
        pane.DetailsChanged += ShowDetails;
        ShowDetails();
        Busy = false;
    }

    /// <summary>Frees the viewer; the window itself is kept for the next preview.</summary>
    public void Clear()
    {
        _body.Children.Clear();
        _tools.Children.Clear();
        Pane?.Dispose();
        Pane = null;
        if (Pinned) TogglePin();
        if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
        ApplyFrame();
        _placed = false;
    }

    internal Border Card => _card;

    /// <summary>
    /// Sizes the window for its viewer: as large as it would like to be, within four fifths of the screen. Around the
    /// middle of the screen at first, then around its own middle, where the user may have moved it.
    /// </summary>
    public void Fit(PreviewPane pane, Screen screen)
    {
        if (WindowState != WindowState.Normal)
            return;
        var scaling = screen.Scaling;
        var area = CornerArea.Of(screen);
        var size = SizeFor(pane.Wanted, pane.KeepsProportions, new Size(area.Width / scaling, area.Height / scaling));
        var middle = _placed
            ? new Point(Position.X + Width * scaling / 2, Position.Y + Height * scaling / 2)
            : new Point(area.X + area.Width / 2.0, area.Y + area.Height / 2.0);
        Width = size.Width;
        Height = size.Height;
        var x = Math.Clamp(middle.X - size.Width * scaling / 2, area.X, Math.Max(area.X, area.Right - size.Width * scaling));
        var y = Math.Clamp(middle.Y - size.Height * scaling / 2, area.Y, Math.Max(area.Y, area.Bottom - size.Height * scaling));
        Position = new PixelPoint((int)x, (int)y);
        _placed = true;
    }

    /// <summary>The window's size for content of <paramref name="wanted"/> on a screen of <paramref name="screen"/>.</summary>
    internal static Size SizeFor(Size wanted, bool keepsProportions, Size screen)
    {
        const double Frame = 2 * Edge;
        var most = new Size(Math.Max(360, screen.Width * 0.82 - Frame), Math.Max(220, screen.Height * 0.86 - Frame - HeaderHeight));
        var width = wanted.Width;
        var height = wanted.Height;
        if (keepsProportions && width > 0 && height > 0)
        {
            var scale = Math.Min(1, Math.Min(most.Width / width, most.Height / height));
            (width, height) = (width * scale, height * scale);
        }
        // Wide enough for the header's buttons and a few letters of the name.
        width = Math.Clamp(width, Math.Min(560, most.Width), most.Width);
        height = Math.Clamp(height, Math.Min(260, most.Height), most.Height);
        return new Size(Math.Round(width + Frame), Math.Round(height + Frame + HeaderHeight));
    }

    private void TogglePin()
    {
        Pinned = !Pinned;
        Topmost = Pinned;
        _pin.Classes.Set("on", Pinned);
    }

    public void ToggleFullScreen()
    {
        WindowState = WindowState == WindowState.Normal ? WindowState.Maximized : WindowState.Normal;
        ApplyFrame();
    }

    private void ApplyFrame()
    {
        var normal = WindowState == WindowState.Normal;
        _card.Margin = new Thickness(normal ? Edge : 0);
        _card.CornerRadius = new CornerRadius(normal ? 22 : 0);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty && _card is not null)
            ApplyFrame();
    }

    private static Geometry? PreviewIcon(string name) =>
        Application.Current?.TryFindResource("Icon." + name, out var value) == true ? value as Geometry : null;

    // ───────── Keys while the preview itself has the focus ─────────

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled)
            return;
        e.Handled = true;
        var typing = FocusManager?.GetFocusedElement() is TextBox { IsReadOnly: false };
        if (e.Key is Key.Escape || e.Key is Key.Space && !typing)
        {
            if (e.Key == Key.Escape && WindowState != WindowState.Normal) ToggleFullScreen();
            else if (e.Key == Key.Escape) Dismissed?.Invoke();
            else if (Pane?.HandleKey(e.Key, e.KeyModifiers) != true)
            {
                if (DismissedBySpace is not null) DismissedBySpace.Invoke();
                else Dismissed?.Invoke();
            }
        }
        else if (Pane?.HandleKey(e.Key, e.KeyModifiers) == true) { }
        else if (e.Key == Key.F11) ToggleFullScreen();
        else if (e.Key == Key.Enter) OpenAsked?.Invoke();
        else if (e.Key is Key.Left or Key.Right or Key.PageUp or Key.PageDown && _next.IsVisible) Stepped?.Invoke(e.Key is Key.Left or Key.PageUp ? -1 : 1);
        else e.Handled = false;
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        // Alt + F4 and the taskbar: the window is kept for the next preview, unless Dilim quits.
        if (e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown || e.IsProgrammatic)
            return;
        e.Cancel = true;
        Dispatcher.UIThread.Post(() => Dismissed?.Invoke());
    }

    // ───────── Resizing at the edges (the window has no system frame) ─────────

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Cursor = EdgeAt(e.GetPosition(this)) switch
        {
            WindowEdge.West or WindowEdge.East => new Cursor(StandardCursorType.SizeWestEast),
            WindowEdge.North or WindowEdge.South => new Cursor(StandardCursorType.SizeNorthSouth),
            WindowEdge.NorthWest or WindowEdge.SouthEast => new Cursor(StandardCursorType.TopLeftCorner),
            WindowEdge.NorthEast or WindowEdge.SouthWest => new Cursor(StandardCursorType.TopRightCorner),
            _ => Cursor.Default,
        };
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.Handled && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && EdgeAt(e.GetPosition(this)) is { } edge)
            BeginResizeDrag(edge, e);
    }

    private WindowEdge? EdgeAt(Point p)
    {
        if (WindowState != WindowState.Normal)
            return null;
        const double Grip = Edge + 3, Corner = Edge + 14;
        bool left = p.X < Grip, right = p.X > Bounds.Width - Grip, top = p.Y < Grip, bottom = p.Y > Bounds.Height - Grip;
        if (!left && !right && !top && !bottom)
            return null;
        bool nearLeft = p.X < Corner, nearRight = p.X > Bounds.Width - Corner, nearTop = p.Y < Corner, nearBottom = p.Y > Bounds.Height - Corner;
        return (nearTop, nearBottom, nearLeft, nearRight) switch
        {
            (true, _, true, _) => WindowEdge.NorthWest,
            (true, _, _, true) => WindowEdge.NorthEast,
            (_, true, true, _) => WindowEdge.SouthWest,
            (_, true, _, true) => WindowEdge.SouthEast,
            _ => left ? WindowEdge.West : right ? WindowEdge.East : top ? WindowEdge.North : WindowEdge.South,
        };
    }
}
