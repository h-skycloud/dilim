// Opens, follows and closes the preview: Space in the file manager (TriggerService.PreviewKey), the Preview slice, and
// the buttons of the window itself.

using System.Diagnostics;
using Avalonia;
using Avalonia.Threading;
using Dilim.App.Services.Triggers;
using Dilim.App.Views.Preview;
using Dilim.Core.Localization;
using Dilim.Core.Platform;
using Dilim.Core.Presets;
using Dilim.Core.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Dilim.App.Services;

public sealed class PreviewService(IPlatformServices platform, TriggerService triggers, UserDataStore store, ILocalizer loc,
    IServiceProvider services, MemoryTrimmer trimmer, ILogger<PreviewService> log)
{
    /// <summary>Files that open faster than this show no "loading" state.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromMilliseconds(150);

    /// <summary>After a key or click, the file manager needs a moment before it reports the new selection.</summary>
    private static readonly TimeSpan SelectionSettles = TimeSpan.FromMilliseconds(45);

    /// <summary>Window after Space closes an active preview during which the matching global-hook Toggle is ignored.</summary>
    internal const long WindowSpaceCloseCooldown = 250;

    /// <summary>DILIM_TRACE_GESTURES=1 logs why Space preview was skipped or found no selection.</summary>
    private static readonly bool Trace = Environment.GetEnvironmentVariable("DILIM_TRACE_GESTURES") == "1";

    private PreviewWindow? _window;
    private IReadOnlyList<string> _files = [];
    private int _index;
    private CancellationTokenSource? _loading;
    private bool _fromFileManager, _reading, _readAgain;
    private long _closedByWindowSpaceAt = long.MinValue / 2;

    public bool IsOpen => _window is { IsVisible: true, WindowState: not Avalonia.Controls.WindowState.Minimized };

    internal PreviewWindow? Window => _window;

    /// <summary>The viewer for a file; tests replace it.</summary>
    internal Func<string, double, CancellationToken, Task<PreviewPane>>? Open { get; set; }

    public void Start() => triggers.PreviewKey += (_, action) => _ = OnKeyAsync(action);

    internal async Task OnKeyAsync(PreviewKeyAction action)
    {
        try
        {
            switch (action)
            {
                case PreviewKeyAction.Toggle when IsOpen && !_window!.IsActive:
                    // Space again in the file manager. In another program's window it has nothing to do with the preview.
                    if (platform.IsFileListFocused || platform.IsFileManagerInFront)
                        Close();
                    break;
                case PreviewKeyAction.Toggle when !IsOpen:
                    if (Environment.TickCount64 - _closedByWindowSpaceAt < WindowSpaceCloseCooldown)
                        break;
                    if (store.Settings.Paused || !store.Settings.PreviewWithSpace)
                    {
                        if (Trace)
                            log.LogInformation("Trace: preview Space ignored (paused: {Paused}, enabled: {Enabled})", store.Settings.Paused, store.Settings.PreviewWithSpace);
                        break;
                    }
                    if (!platform.IsFileListFocused)
                    {
                        if (Trace)
                        {
                            var window = platform.DescribeForegroundWindow();
                            var reason = OperatingSystem.IsWindows()
                                && window.EndsWith("/ " + Dilim.Platform.Windows.RustyFiles.ProcessName, StringComparison.OrdinalIgnoreCase)
                                && Dilim.Platform.Windows.RustyFiles.PreviewsWithSpace()
                                ? $"RustyFiles DirectLook handles Space in {window}"
                                : $"file list not focused in {window}";
                            log.LogInformation("Trace: preview Space ignored ({Reason})", reason);
                        }
                        break;
                    }
                    await ShowSelectionAsync(open: true);
                    break;
                case PreviewKeyAction.PeekEnded or PreviewKeyAction.FileOpened or PreviewKeyAction.Close:
                    if (IsOpen && _fromFileManager && !_window!.IsActive && !_window.Pinned && platform.IsFileManagerInFront)
                        Close();
                    break;
                case PreviewKeyAction.SelectionMoved:
                    if (IsOpen && _fromFileManager && !_window!.IsActive && !_window.Pinned && platform.IsFileManagerInFront)
                        await FollowSelectionAsync();
                    break;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogWarning(ex, "The preview could not follow the file manager ({Action})", action);
        }
    }

    /// <summary>Held arrow keys ask many times a second: one read at a time, and one more after the last key.</summary>
    private async Task FollowSelectionAsync()
    {
        if (_reading)
        {
            _readAgain = true;
            return;
        }
        _reading = true;
        try
        {
            do
            {
                _readAgain = false;
                await Task.Delay(SelectionSettles);
                await ShowSelectionAsync(open: false);
            }
            while (_readAgain && IsOpen);
        }
        finally
        {
            _reading = false;
        }
    }

    private async Task ShowSelectionAsync(bool open)
    {
        IReadOnlyList<string> files;
        var rustyFilesUnreadable = false;
        if (OperatingSystem.IsWindows() && platform is Dilim.Platform.Windows.WindowsPlatformServices windows)
        {
            var selection = await windows.GetFileManagerSelectionAsync(retry: open, includeCursor: true);
            files = selection.Files;
            rustyFilesUnreadable = selection.RustyFilesUnreadable;
        }
        else
            files = await Task.Run(platform.GetFileManagerSelection);
        if (open && files.Count == 0 && rustyFilesUnreadable)
        {
            log.LogInformation("Space preview can't read RustyFiles: its \"Let scripts read the open folders\" setting is off");
            services.GetRequiredService<WindowService>().ShowRustyFilesNotice();
            return;
        }
        if (files.Count == 0)
        {
            if (open && Trace)
                log.LogInformation("Trace: preview Space found no selected files in {Window}", platform.DescribeForegroundWindow());
            return;
        }
        if (!open && (!IsOpen || files.SequenceEqual(_files)))
            return;
        if (open)
            NoticeOtherPreview();
        Show(files, fromFileManager: true);
    }

    /// <summary>Opens (or moves) the preview to the first of <paramref name="files"/>.</summary>
    /// <param name="fromFileManager">Opened with Space: the window leaves the focus where it is and follows the selection.</param>
    public void Show(IReadOnlyList<string> files, bool fromFileManager = false)
    {
        if (files.Count == 0)
            return;
        _files = files;
        _index = 0;
        _fromFileManager = fromFileManager;
        _ = LoadAsync();
    }

    private void Step(int by)
    {
        if (_files.Count < 2)
            return;
        _index = (_index + by + _files.Count) % _files.Count;
        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        _loading?.Cancel();
        var loading = _loading = new CancellationTokenSource();
        var token = loading.Token;
        var path = _files[_index];
        var (index, count) = (_index, _files.Count);
        var window = _window ??= Create();
        var watch = Stopwatch.StartNew();
        var screen = (platform.CursorPosition is { } cursor ? window.Screens.ScreenFromPoint(new PixelPoint(cursor.X, cursor.Y)) : null)
                     ?? window.Screens.Primary ?? window.Screens.All[0];
        triggers.PreviewOpen = true;

        var opening = (Open ?? PreviewFactory.OpenAsync)(path, screen.Scaling, token);
        // A quick file shows at once, complete; a slower one first shows the window with its name and a moving bar.
        if (await Task.WhenAny(opening, Task.Delay(Patience)) != opening && !token.IsCancellationRequested)
        {
            window.Describe(path, index, count);
            window.Busy = true;
            if (!window.IsVisible)
            {
                window.Fit(new PreviewPlaceholder(), screen);
                Present(window);
            }
        }
        PreviewPane pane;
        try
        {
            pane = await opening;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (token.IsCancellationRequested)
                return;
            log.LogInformation("No preview for a .{Extension} file: {Error}", Path.GetExtension(path).TrimStart('.'), ex.Message);
            pane = new InfoPane(path, loc, PreviewText.Problem(ex, loc));
        }
        if (token.IsCancellationRequested)
        {
            pane.Dispose();
            return;
        }
        window.Describe(path, index, count);
        window.Display(pane, index, count);
        window.Fit(pane, window.IsVisible ? window.Screens.ScreenFromWindow(window) ?? screen : screen);
        if (!window.IsVisible)
            Present(window);
        log.LogInformation("Preview of a .{Extension} file ({Viewer}) in {Milliseconds} ms", Path.GetExtension(path).TrimStart('.'), pane.GetType().Name, watch.ElapsedMilliseconds);
    }

    private void Present(PreviewWindow window)
    {
        Motion.Refresh();
        if (window.WindowState == Avalonia.Controls.WindowState.Minimized)
            window.WindowState = Avalonia.Controls.WindowState.Normal;
        window.Show();
        if (_fromFileManager)
            platform.RaiseWithoutActivating(window.TryGetPlatformHandle()?.Handle ?? 0);
        else
            window.Activate();
    }

    private PreviewWindow Create()
    {
        var window = new PreviewWindow(loc);
        window.Dismissed += Close;
        window.DismissedBySpace += () =>
        {
            _closedByWindowSpaceAt = Environment.TickCount64;
            Close();
        };
        window.Stepped += Step;
        window.OpenAsked += OpenFile;
        window.SlicesAsked += () =>
        {
            var file = _files[_index];
            var at = platform.CursorPosition ?? (window.Position.X + 200, window.Position.Y + 120);
            services.GetRequiredService<RadialController>().ShowForFiles(at.X, at.Y, [file], mode: PieMode.Convert, fromKeys: false);
        };
        return window;
    }

    private void OpenFile()
    {
        try
        {
            Process.Start(new ProcessStartInfo(_files[_index]) { UseShellExecute = true })?.Dispose();
            Close();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            // No program for this type, or the user declined the choice: the preview stays.
            log.LogInformation("The previewed file could not be opened: {Error}", ex.Message);
        }
    }

    public void Close()
    {
        _loading?.Cancel();
        triggers.PreviewOpen = false;
        if (_window is not { } window)
            return;
        window.Hide();
        window.Clear();
        _files = [];
        trimmer.Request();
    }

    /// <summary>QuickLook answers Space too, so two previews open: said once, with both ways out.</summary>
    private void NoticeOtherPreview()
    {
        if (store.Settings.OtherPreviewNoticed || platform.OtherSpacePreview is not { } other)
            return;
        store.Settings.OtherPreviewNoticed = true;
        store.SaveSettings();
        services.GetRequiredService<WindowService>().ShowOtherPreviewNotice(other, () =>
        {
            store.Settings.PreviewWithSpace = false;
            store.SaveSettings();
            Close();
        });
    }

    /// <summary>Gives the window its first size while the viewer is still loading.</summary>
    private sealed class PreviewPlaceholder : PreviewPane;
}
