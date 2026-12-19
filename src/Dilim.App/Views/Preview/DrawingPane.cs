// The viewer of DWG and DXF: the plan on paper, and with one button the same drawing in space when it has anything
// there. While a large DWG is still being read, the small picture AutoCAD stored in it stands in.

using ACadSharp;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Dilim.Core.Localization;
using Dilim.Engines.Cad;
using Dilim.Engines.Preview;

namespace Dilim.App.Views.Preview;

internal sealed class DrawingPane : PreviewPane
{
    /// <summary>Most drawings are there before a placeholder would do more than flicker.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromMilliseconds(450);

    private readonly string _path;
    private readonly ILocalizer _loc;
    private readonly CancellationTokenSource _closed = new();
    private readonly Button _switch;
    private readonly StackPanel _modelTools = new() { Orientation = Orientation.Horizontal, Spacing = 2, IsVisible = false };
    private CadDocument? _document;
    private PageCanvas? _plan;
    private ModelPane? _model;
    private InfoPane? _problem;
    private string _planDetails = "";
    private bool _building;

    private DrawingPane(string path, ILocalizer loc)
    {
        (_path, _loc) = (path, loc);
        Wanted = new Size(1280, 840);
        _switch = IconButton("Cube", loc["preview.view_3d"], () => _ = SwitchAsync(), 17);
        _switch.IsVisible = false;
        Tools = [_modelTools, _switch];
    }

    public override IReadOnlyList<Control> Tools { get; }

    internal bool ShowsModel => _model?.IsVisible == true;

    /// <summary>Ends when the drawing has taken the place of the placeholder.</summary>
    private Task Loaded { get; set; } = Task.CompletedTask;

    internal override Task Settled => Loaded.IsCompleted && _plan is not null ? _plan.Drawn : Loaded;

    public static async Task<PreviewPane> OpenAsync(string path, ILocalizer loc, CancellationToken ct)
    {
        var pane = new DrawingPane(path, loc);
        try
        {
            var format = Path.GetExtension(path).Equals(".dxf", StringComparison.OrdinalIgnoreCase) ? "dxf" : "dwg";
            var reading = Task.Run(() => Read(path, format, pane._closed.Token));
            var thumbnail = format == "dwg" ? await Task.Run(() => CadFile.ReadThumbnail(path), ct) : null;
            if (thumbnail is not null && await Task.WhenAny(reading, Task.Delay(Patience, ct)) != reading)
            {
                ct.ThrowIfCancellationRequested();
                pane.ShowPlaceholder(thumbnail);
                pane.Loaded = pane.ShowLaterAsync(reading);
                return pane;
            }
            await pane.ShowAsync(await reading.WaitAsync(ct), ct);
            return pane;
        }
        catch
        {
            pane.Dispose();
            throw;
        }
    }

    private sealed record Drawing(CadDocument Document, DrawingPage Page, PreviewModel? Model, bool HasSpace);

    private static Drawing Read(string path, string format, CancellationToken ct)
    {
        var document = CadFile.Read(path, format);
        ct.ThrowIfCancellationRequested();
        var page = new DrawingPage(CadSceneBuilder.Build(document, ct));
        var space = CadSceneBuilder.HasSpace(document);
        // A drawing that is nothing but a model opens as one.
        return new Drawing(document, page, space && CadSceneBuilder.IsModel(document) ? CadSceneBuilder.BuildSpace(document, ct) : null, space);
    }

    private void ShowPlaceholder(byte[] png)
    {
        try
        {
            using var stream = new MemoryStream(png);
            Children.Add(new Border
            {
                Background = Brushes.White,
                Child = new Image { Source = new Bitmap(stream), Stretch = Stretch.Uniform, Opacity = 0.55, Margin = new Thickness(24) },
            });
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
        }
        Children.Add(new ProgressBar { IsIndeterminate = true, Height = 3, MinHeight = 3, VerticalAlignment = VerticalAlignment.Top });
        Details = _loc["preview.reading"];
    }

    private async Task ShowLaterAsync(Task<Drawing> reading)
    {
        try
        {
            await ShowAsync(await reading, _closed.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (_closed.IsCancellationRequested)
                return;
            Children.Clear();
            Children.Add(_problem = new InfoPane(_path, _loc, PreviewText.Problem(ex, _loc)));
            Details = "";
        }
    }

    private async Task ShowAsync(Drawing drawing, CancellationToken ct)
    {
        var model = drawing.Model is null ? null : await ModelPane.FromAsync(drawing.Model, _loc, ct);
        if (_closed.IsCancellationRequested)
            return;
        _document = drawing.HasSpace ? drawing.Document : null; // otherwise nobody needs it any more
        _planDetails = _loc.Format("preview.objects", drawing.Page.ItemCount.ToString("N0"));
        _plan = new PageCanvas(drawing.Page, scrolls: false, PageBackdrop.Paper);
        Children.Clear();
        Children.Add(_plan);
        Details = _planDetails;
        _switch.IsVisible = drawing.HasSpace;
        if (model is not null)
            Show(model);
    }

    internal async Task SwitchAsync()
    {
        if (_model is not null)
        {
            ShowModel(!_model.IsVisible);
            return;
        }
        if (_building || _document is not { } document)
            return;
        _building = true;
        try
        {
            var source = await Task.Run(() => CadSceneBuilder.BuildSpace(document, _closed.Token), _closed.Token);
            if (source is null)
            {
                _switch.IsVisible = false; // flat after all
                return;
            }
            var model = await ModelPane.FromAsync(source, _loc, _closed.Token);
            if (!_closed.IsCancellationRequested)
                Show(model);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _building = false;
        }
    }

    private void Show(ModelPane model)
    {
        _model = model;
        Children.Add(model);
        _modelTools.Children.AddRange(model.Tools);
        ShowModel(true);
    }

    private void ShowModel(bool on)
    {
        _model!.IsVisible = on;
        _plan!.IsVisible = !on;
        _modelTools.IsVisible = on;
        _switch.Classes.Set("on", on);
        Details = on ? _model.Details : _planDetails;
        if (on)
            _model.View.Refresh();
    }

    public override bool HandleKey(Key key, KeyModifiers modifiers)
    {
        if (key == Key.D3 && _document is not null && !ShowsModel || key == Key.D2 && ShowsModel)
        {
            _ = SwitchAsync();
            return true;
        }
        return ShowsModel ? _model!.HandleKey(key, modifiers) : _plan?.HandleKey(key, modifiers) == true;
    }

    public override void Dispose()
    {
        _closed.Cancel();
        Children.Clear();
        _model?.Dispose();
        _plan?.Dispose();
        _problem?.Dispose();
        _document = null;
        base.Dispose();
    }
}
