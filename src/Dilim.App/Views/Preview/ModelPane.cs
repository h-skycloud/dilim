// The viewer of 3D models: drag turns, the right button (or Shift) moves, the wheel zooms to the pointer. Where the
// graphics card can't be used, a still picture of the model is shown instead.

using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Dilim.Core.Localization;
using Dilim.Engines.Models3D;
using Dilim.Engines.Preview;

namespace Dilim.App.Views.Preview;

internal sealed class ModelPane : PreviewPane
{
    private static readonly TimeSpan CardAnswers = TimeSpan.FromMilliseconds(1500);

    /// <summary>Tests have no graphics card: the still picture is drawn at once.</summary>
    internal static bool NoCard { get; set; }

    private readonly ModelView _view;
    private readonly PreviewModel _source;
    private readonly Button _edges;
    private readonly CancellationTokenSource _closed = new();
    private Point? _from;
    private bool _pans, _turned, _still;

    private ModelPane(PreviewModel source, GpuModel model, ILocalizer loc)
    {
        _source = source;
        var dark = Application.Current?.ActualThemeVariant == ThemeVariant.Dark;
        _view = new ModelView(model) { IsHitTestVisible = false };
        _view.Failed += () => Dispatcher.UIThread.Post(() =>
        {
            if (!_closed.IsCancellationRequested && !_still)
                _ = ShowStillAsync();
        });
        if (dark)
            _view.EdgeColor = new Vector4(0.05f, 0.06f, 0.07f, 0.9f);
        Background = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = dark
                ? [new GradientStop(Color.FromRgb(0x4A, 0x4F, 0x55), 0), new GradientStop(Color.FromRgb(0x2A, 0x2D, 0x31), 1)]
                : [new GradientStop(Color.FromRgb(0xFB, 0xFC, 0xFD), 0), new GradientStop(Color.FromRgb(0xDD, 0xE2, 0xE7), 1)],
        };
        Children.Add(_view);
        Wanted = new Size(1180, 800);
        Focusable = true;

        _edges = IconButton("Edges", loc["preview.edges"], ToggleEdges, 17);
        _edges.Classes.Set("on", _view.ShowEdges);
        _edges.IsVisible = model.Edges.Length > 0 && model.TriangleCount > 0;
        Tools =
        [
            _edges,
            IconButton("PlanView", loc["preview.top_view"], () => Look(0, 1.5707f), 17),
            IconButton("FrontView", loc["preview.front_view"], () => Look(0, 0), 17),
            IconButton("Cube", loc["preview.whole_model"], Fit, 17),
        ];
        Details = string.Join("  ·  ", new[]
        {
            source.Kind, SizeText(model.Size, source.Unitless), model.TriangleCount > 0 ? loc.Format("preview.triangles", model.TriangleCount.ToString("N0")) : "",
            source.Skipped > 0 ? loc.Format("preview.skipped_parts", source.Skipped.ToString("N0")) : "",
        }.Where(p => p.Length > 0));
        SizeChanged += (_, _) =>
        {
            if (!_turned && Bounds.Width > 0)
                _view.Camera.Fit(Bounds.Width, Bounds.Height);
            _view.Refresh();
        };
    }

    public override IReadOnlyList<Control> Tools { get; }

    internal ModelView View => _view;

    public static async Task<PreviewPane> OpenAsync(string path, ILocalizer loc, CancellationToken ct)
    {
        var (source, model) = await Task.Run(() =>
        {
            var read = PreviewModels.Read(path, ct);
            return (read, GpuModel.Build(read, ct));
        }, ct);
        return await ReadyAsync(new ModelPane(source, model, loc));
    }

    public static async Task<ModelPane> FromAsync(PreviewModel source, ILocalizer loc, CancellationToken ct) =>
        await ReadyAsync(new ModelPane(source, await Task.Run(() => GpuModel.Build(source, ct), ct), loc));

    private static async Task<ModelPane> ReadyAsync(ModelPane pane)
    {
        if (NoCard)
            await pane.ShowStillAsync();
        return pane;
    }

    /// <summary>"12.4 × 8.1 × 3.2 m" from millimetres: width, depth and height.</summary>
    internal static string SizeText(Vector3 size, bool unitless = false)
    {
        var largest = Math.Max(size.X, Math.Max(size.Y, size.Z));
        if (!(largest > 0))
            return "";
        var (unit, scale) = unitless ? ("", 1.0) : largest >= 1000 ? ("m", 0.001) : largest >= 10 ? ("cm", 0.1) : ("mm", 1);
        string N(float value) => (value * scale).ToString(value * scale >= 100 ? "N0" : "0.##");
        return $"{N(size.X)} × {N(size.Z)} × {N(size.Y)} {unit}".TrimEnd();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        DispatcherTimer.RunOnce(() =>
        {
            if (!_closed.IsCancellationRequested && !_still && (!_view.IsReady || _view.Problem is not null))
                _ = ShowStillAsync();
        }, CardAnswers);
    }

    private async Task ShowStillAsync()
    {
        _still = true;
        if (_source.Model.TriangleCount == 0)
            return;
        try
        {
            var png = await Task.Run(() => MeshRenderer.RenderPng(_source.Model, 1400, _closed.Token), _closed.Token);
            using var stream = new MemoryStream(png);
            _view.IsVisible = false;
            Children.Add(new Image { Source = new Bitmap(stream), Stretch = Stretch.Uniform });
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Fit()
    {
        _turned = false;
        _view.Camera.Fit(Bounds.Width, Bounds.Height);
        _view.Refresh();
    }

    private void Look(float yaw, float pitch)
    {
        _turned = true;
        _view.Camera.Look(yaw, pitch, true, Bounds.Width, Bounds.Height);
        _view.Refresh();
    }

    private void ToggleEdges()
    {
        _view.ShowEdges = !_view.ShowEdges;
        _edges.Classes.Set("on", _view.ShowEdges);
        _view.Refresh();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        Focus();
        e.Handled = true;
        if (e.ClickCount == 2 && point.Properties.IsLeftButtonPressed)
        {
            Fit();
            return;
        }
        _from = point.Position;
        _pans = point.Properties.IsRightButtonPressed || e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        Cursor = new Cursor(_pans ? StandardCursorType.SizeAll : StandardCursorType.Hand);
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_from is not { } from)
            return;
        var now = e.GetPosition(this);
        if (_pans)
            _view.Camera.Pan(now.X - from.X, now.Y - from.Y, Bounds.Height);
        else
            _view.Camera.Orbit(now.X - from.X, now.Y - from.Y);
        _from = now;
        _turned = true;
        _view.Refresh();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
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
        _from = null;
        Cursor = Cursor.Default;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var at = e.GetPosition(this);
        _view.Camera.Zoom(Math.Pow(1.18, e.Delta.Y), at.X, at.Y, Bounds.Width, Bounds.Height);
        _turned = true;
        _view.Refresh();
        e.Handled = true;
    }

    public override bool HandleKey(Key key, KeyModifiers modifiers)
    {
        switch (key)
        {
            case Key.OemPlus or Key.Add: Zoom(1.25); return true;
            case Key.OemMinus or Key.Subtract: Zoom(0.8); return true;
            case Key.D0 or Key.NumPad0: Fit(); return true;
            case Key.T: Look(0, 1.5707f); return true;
            case Key.F: Look(0, 0); return true;
            case Key.E: ToggleEdges(); return true;
            default: return false;
        }
        void Zoom(double factor)
        {
            _turned = true;
            _view.Camera.Zoom(factor, Bounds.Width / 2, Bounds.Height / 2, Bounds.Width, Bounds.Height);
            _view.Refresh();
        }
    }

    public override void Dispose()
    {
        _closed.Cancel();
        Children.Clear();
        base.Dispose();
    }
}
