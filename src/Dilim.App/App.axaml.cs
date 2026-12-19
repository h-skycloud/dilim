// Application start-up: builds services, applies settings, wires global gestures to the donut toolbar.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Dilim.App.Controls;
using Dilim.App.Services;
using Dilim.App.Services.Triggers;
using Dilim.Core.Conversion;
using Dilim.Core.Localization;
using Dilim.Core.Platform;
using Dilim.Core.Settings;
using Dilim.Engines.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Dilim.App;

public partial class App : Application
{
    private readonly List<string> _pendingConvertFiles = [];
    private IDisposable? _convertDebounce;
    private bool _selectionPending;

    /// <summary>Forwarded launches and empty selections can come in bursts: a few lines a minute are enough.</summary>
    private static readonly LogThrottle Throttle = new(TimeSpan.FromSeconds(30));

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        SingleSelectionGuard.Register();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            AppHost.Build(preloadedStore: Program.PreloadedStore);
            Start(desktop);
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Ends Dilim as the tray's Quit does.</summary>
    public static void Quit() => (Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();

    private void Start(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var log = AppHost.Get<ILogger<App>>();
        // macOS: "Convert with Dilim" in Finder's right-click menu. Registered first, so a service picked while
        // Dilim wasn't running is delivered as soon as it starts. A request without files Dilim can find (another
        // file manager put its selection on the pasteboard in a form Dilim doesn't read) is logged with what it held.
        if (OperatingSystem.IsMacOS())
            Dilim.Platform.MacOS.MacOSServicesProvider.Register(
                files => Dispatcher.UIThread.Post(() => HandleCommandLine(CommandLine.Parse(["--convert", .. files]))),
                types => log.LogWarning("Convert with Dilim was picked, but the request named no existing file; it held: {Types}",
                    types.Count == 0 ? "nothing" : string.Join(", ", types)));
        // Exceptions in UI event handlers end Dilim; write them down first (they are not marked handled).
        Dispatcher.UIThread.UnhandledException += (_, e) =>
            log.LogCritical(e.Exception, "Unhandled exception on the UI thread");
        var watchdog = new UiWatchdog(action => Dispatcher.UIThread.Post(action), AppHost.Get<ILogger<UiWatchdog>>());
        watchdog.Start();
        var store = AppHost.Get<UserDataStore>();
        if (Program.PreloadedStore is null)
            store.Load();
        DilimService.EnsureGestures(store);
        DilimService.EnsureBackgroundDefaults(store);

        var loc = AppHost.Get<LocalizationService>();
        loc.Attach(this);
        ApplySettings(store.Settings);
        // Every engine's availability, checked once off the UI thread: the first donut or drop otherwise starts
        // every engine's check (FFmpeg -version, folder searches) on the UI thread and freezes it meanwhile.
        _ = AppHost.Get<ConverterCatalog>().CheckInBackgroundAsync();

        // Global gestures → donut toolbar
        AppHost.Get<ConversionService>().ResultsReady += outputs => AppHost.Get<DilimService>().OfferResults(outputs);
        var triggers = AppHost.Get<TriggerService>();
        var radial = AppHost.Get<RadialController>();
        var platform = AppHost.Get<IPlatformServices>();
        if (OperatingSystem.IsWindows() && platform is Dilim.Platform.Windows.WindowsPlatformServices windowsPlatform && Environment.GetEnvironmentVariable("DILIM_TRACE_GESTURES") == "1")
            windowsPlatform.SelectionDiagnostics = message => log.LogInformation("{SelectionDiagnostic}", message);
        triggers.DragStarted += (_, e) => radial.ShowForDrag(e.X, e.Y, e.Gesture?.Menu ?? PieMode.Convert);
        triggers.DragEnded += (_, _) => radial.OnDragGestureEnded();
        triggers.SelectionGesture += async (_, e) =>
        {
            if (_selectionPending || store.Settings.Paused)
                return;
            _selectionPending = true;
            try
            {
                IReadOnlyList<string> files;
                var rustyFilesUnreadable = false;
                if (OperatingSystem.IsWindows() && platform is Dilim.Platform.Windows.WindowsPlatformServices windowsSelection)
                {
                    var selection = await windowsSelection.GetFileManagerSelectionAsync();
                    files = selection.Files;
                    rustyFilesUnreadable = selection.RustyFilesUnreadable;
                }
                else
                    files = OperatingSystem.IsMacOS() ? await Task.Run(platform.GetFileManagerSelection) : platform.GetFileManagerSelection();
                var mode = e.Gesture?.Menu ?? PieMode.Convert;
                var fromKeys = e.Gesture?.Kind == TriggerKind.KeyChord;
                if (files.Count > 0 && !store.Settings.Paused)
                    radial.ShowForFiles(e.X, e.Y, files, mode: mode, fromKeys: fromKeys);
                // RustyFiles in front, its "Let scripts read the open folders" off: say which setting, rather than open
                // the clipboard's picture as if nothing were selected.
                else if (rustyFilesUnreadable)
                {
                    if (Throttle.TryEnter("rustyfiles-unreadable", out var held))
                        log.LogInformation("The selection shortcut can't read RustyFiles: its \"Let scripts read the open folders\" setting is off{Held}",
                            LogThrottle.HeldText(held));
                    AppHost.Get<WindowService>().ShowRustyFilesNotice();
                }
                // Nothing selected but a picture on the clipboard: convert it, or open a tool on it, in the folder in front.
                else if (files.Count == 0 && mode != PieMode.Actions && OperatingSystem.IsWindows()
                         && platform is Dilim.Platform.Windows.WindowsPlatformServices windowsClipboard
                         && await ClipboardPictures.TakeAsync(windowsClipboard, loc, AppHost.Get<ConversionService>().BrowserDropOptions().Folder) is { } picture)
                {
                    if (store.Settings.Paused)
                    {
                        picture.Dispose();
                        return;
                    }
                    log.LogInformation("The selection shortcut found no selected files; the clipboard's picture opens instead");
                    radial.ShowForFiles(e.X, e.Y, picture.Placeholders, web: picture, mode: mode, fromKeys: fromKeys);
                }
                else if (files.Count == 0 && Throttle.TryEnter("empty-selection", out var held))
                    log.LogInformation("The selection shortcut found no selected files in {Window}{Elevation}{Held}",
                        platform.DescribeForegroundWindow() is { Length: > 0 } window ? window : "the foreground window",
                        Program.Elevation.ShellCannotReachDilim ? " (Dilim runs as administrator and can't read Explorer)" : "",
                        LogThrottle.HeldText(held));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                log.LogWarning(ex, "Could not read the file manager selection");
                AppHost.Get<WindowService>().ShowMain("triggers");
                if (AppHost.Get<WindowService>().Main is { } window)
                    _ = AppHost.Get<WindowService>().MessageAsync(window, ex.Message);
            }
            finally
            {
                _selectionPending = false;
            }
        };
        AppHost.Get<PreviewService>().Start();
        triggers.Start();
        log.LogInformation("Dilim {Version} started", UpdateService.CurrentVersion);
        // Another program may have registered one of Dilim's keyboard shortcuts (Orbit: Ctrl + Alt + Space). Programs
        // started at sign-in register theirs after Dilim, so this looks a minute later.
        if (OperatingSystem.IsWindows())
            DispatcherTimer.RunOnce(() => NoticeShortcutClashes(store, platform, loc, log), TimeSpan.FromMinutes(1));
        // macOS: ask for Accessibility with the system's own alert when the user opened Dilim (not at sign-in) and
        // a drag gesture is on. The home page keeps a reminder until it is given. Asked once the main window is up:
        // asked earlier, the alert ends up behind it.
        if (OperatingSystem.IsMacOS() && triggers.NeedsPermission && !Program.Options.Background
            && platform is Dilim.Platform.MacOS.MacOSPlatformServices mac
            && store.Settings.Triggers.Any(t => t.Enabled && t.Kind == TriggerKind.Drag))
            DispatcherTimer.RunOnce(() =>
            {
                if (OperatingSystem.IsMacOS() && triggers.NeedsPermission)
                    mac.RequestAccessibilityPermission();
            }, TimeSpan.FromSeconds(1.5));

        store.SettingsChanged += (_, _) => ApplySettings(store.Settings);

        AppHost.Get<TrayService>().Create(this);
        AppHost.Get<WindowService>().EnsureToast();
        if (UpdateService.HasRepository)
            AppHost.Get<ConversionService>().FeedbackDue += (_, _) => AppHost.Get<WindowService>().ShowFeedbackNotice();
        AppHost.Get<WatchFolderService>().Start();
        // Originals of files from a browser that a crash kept from being deleted ("Save only the converted file").
        _ = Task.Run(() => Dilim.Core.Web.WebDrop.DeleteStale(Dilim.Core.Web.WebDrop.DefaultWorkRoot, TimeSpan.FromDays(1)));
        _ = Task.Run(() => Dilim.Core.Web.WebDrop.DeleteStale(Dilim.Engines.Preview.DocumentPages.WorkRoot, TimeSpan.FromDays(1)));
        // Once LibreOffice is installed: prepare its profiles while the user isn't converting yet.
        AppHost.Get<EngineDownloadService>().WarmUpInBackground(TimeSpan.FromSeconds(10));

        // Later launches (context menu, Send To, double-clicking the exe) forward their arguments here.
        if (Program.Instance is { } instance)
            ListenForLaterLaunches(instance, log);
        Program.InstanceAcquired += again => ListenForLaterLaunches(again, log);

        desktop.Exit += (_, _) =>
        {
            watchdog.Dispose();
            AppHost.Get<PreviewService>().Close(); // deletes the pictures it unpacked, ends FFmpeg
            AppHost.Get<MemoryTrimmer>().Dispose();
            AppHost.Get<TriggerService>().Dispose();
            AppHost.Get<TrayService>().Dispose();
            AppHost.Get<WatchFolderService>().DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
        };

        // Before HandleCommandLine marks the first run complete: a fresh install gets no slides. Without the main
        // window (sign-in, the Explorer menu) they wait until the user opens Dilim, unless the installer asked for them.
        AppHost.Get<WhatsNewService>().CheckAtStartup(
            background: Program.Options.Background && !Program.Options.ShowSettings && !Program.Options.WhatsNew
                        || Program.Options.ConvertFiles.Count > 0 || Program.Options.PreviewFiles is not null);
        HandleCommandLine(Program.Options, firstLaunch: true);
        if (OperatingSystem.IsMacOS())
            this.TryGetFeature<IActivatableLifetime>()?.Activated += (_, e) =>
            {
                if (e.Kind == ActivationKind.Reopen)
                    Dispatcher.UIThread.Post(() =>
                    {
                        // Clicking the Dock icon or opening Dilim again in Finder brings the window back, as Mac apps do
                        // (#232), also while it only runs in the background.
                        AppHost.Get<WindowService>().ShowMain(store.Settings.FirstRunCompleted ? null : "home");
                        if (!store.Settings.ShowInDock && !platform.TrySetShowInDock(false))
                            log.LogWarning("Could not restore the macOS Dock visibility policy after reopening Dilim");
                    });
            };
        WatchForUpdates(store);
        // Dilim runs as administrator while Explorer doesn't (an installer started "as administrator" started it):
        // say so once, next to the tray, and on the Home page for as long as it lasts.
        if (AppHost.Get<ElevationService>().ShellCannotReachDilim)
            DispatcherTimer.RunOnce(() => AppHost.Get<WindowService>().ShowElevationNotice(), TimeSpan.FromSeconds(2));
    }

    /// <summary>
    /// Says once per shortcut, in the bottom-right corner, that another program registered one of Dilim's keyboard
    /// shortcuts too; the log names them every time.
    /// </summary>
    private static void NoticeShortcutClashes(UserDataStore store, IPlatformServices platform, ILocalizer loc, ILogger log)
    {
        if (store.Settings.Paused)
            return;
        var clashing = ShortcutClashes.Find(store.Settings.Triggers, platform.IsShortcutTakenElsewhere);
        if (clashing.Count == 0)
            return;
        var names = clashing.Select(g => ShortcutClashes.Describe(g.Modifiers, g.Key!)).Distinct().ToList();
        log.LogInformation("Another program registered Dilim's keyboard shortcut(s) {Shortcuts}", string.Join(", ", names));
        var ids = clashing.Select(g => $"{g.Modifiers}|{g.Key}").Distinct().ToList();
        var noticed = store.Settings.ShortcutClashesNoticed;
        if (ids.All(noticed.Contains))
            return;
        noticed.AddRange(ids.Where(id => !noticed.Contains(id)));
        store.SaveSettings();
        AppHost.Get<WindowService>().ShowShortcutClashNotice(loc.Format("triggers.clash_notice_text", string.Join(", ", names)));
    }

    private void ListenForLaterLaunches(SingleInstance instance, ILogger log)
    {
        instance.ArgumentsReceived += args =>
        {
            if (Throttle.TryEnter("forwarded", out var held))
                log.LogInformation("A later launch handed over {Count} argument(s){Held}", args.Length, LogThrottle.HeldText(held));
            Dispatcher.UIThread.Post(() => HandleCommandLine(CommandLine.Parse(args), forwarded: true));
        };
        instance.StartListening();
    }

    /// <summary>
    /// Looks for new releases in the background. A new version shows up at the bottom of the navigation and in the
    /// tray menu; the bottom-right notice appears once per version.
    /// </summary>
    private static void WatchForUpdates(UserDataStore store)
    {
        var updates = AppHost.Get<UpdateService>();
        // Required: the card every time Dilim starts (UpdateFound fires once per run). Recommended: once per version.
        // Optional: no card, the sidebar button only. Frequent releases no longer ask every day.
        updates.UpdateFound += (_, version) =>
        {
            if (updates.Level == UpdateLevel.Optional
                || updates.Level == UpdateLevel.Recommended && store.Settings.NotifiedUpdateVersion == version)
                return;
            store.Settings.NotifiedUpdateVersion = version;
            store.SaveSettings();
            AppHost.Get<WindowService>().ShowUpdateNotice(version);
        };
        updates.UpdateFailed += async (_, _) => await AppHost.Get<WindowService>().ShowUpdateFailedAsync();
        updates.StartPeriodicChecks(() => store.Settings.CheckForUpdates, TimeSpan.FromSeconds(20));
        DispatcherTimer.RunOnce(() => NotifyEngineUpdates(store), TimeSpan.FromSeconds(25));
    }

    /// <summary>
    /// Engines the user downloaded that are older than the versions this Dilim pins (it was updated since): one
    /// notice per new version, only to people who installed that engine, and only while update checks are on.
    /// </summary>
    private static void NotifyEngineUpdates(UserDataStore store)
    {
        if (!store.Settings.CheckForUpdates)
            return;
        var downloads = AppHost.Get<EngineDownloadService>();
        downloads.RefreshStatus();
        var outdated = downloads.Outdated;
        if (!outdated.Any(p => store.Settings.NotifiedEngineVersions.GetValueOrDefault(p.Package.Id) != p.Version))
            return;
        foreach (var package in outdated)
            store.Settings.NotifiedEngineVersions[package.Package.Id] = package.Version ?? "";
        store.SaveSettings();
        AppHost.Get<WindowService>().ShowEngineUpdateNotice(outdated);
    }

    /// <summary>Applies everything derived from settings. Called at start-up and whenever settings are saved.</summary>
    private static void ApplySettings(AppSettings settings)
    {
        // Before the catalog is created (the first time) or re-checked: engines look for the user's own copies first.
        var ownCopiesChanged = !EngineEnvironment.OwnCopies.OrderBy(p => p.Key).SequenceEqual(settings.EngineOwnCopies.OrderBy(p => p.Key));
        if (ownCopiesChanged)
            EngineEnvironment.OwnCopies = new Dictionary<string, string>(settings.EngineOwnCopies);
        var routesChanged = EngineEnvironment.LibreOfficeForSlides != settings.LibreOfficeForSlides
                            || EngineEnvironment.LibreOfficeForHwp != settings.LibreOfficeForHwp
                            || EngineEnvironment.LibreOfficeForDocuments != settings.LibreOfficeForDocuments
                            || EngineEnvironment.LibreOfficeForSheets != settings.LibreOfficeForSheets;
        EngineEnvironment.LibreOfficeForSlides = settings.LibreOfficeForSlides;
        EngineEnvironment.LibreOfficeForHwp = settings.LibreOfficeForHwp;
        EngineEnvironment.LibreOfficeForDocuments = settings.LibreOfficeForDocuments;
        EngineEnvironment.LibreOfficeForSheets = settings.LibreOfficeForSheets;

        var loc = AppHost.Get<LocalizationService>();
        if (loc.NeedsUpdate(settings.Language))
            loc.SetLanguage(settings.Language);

        var custom = CustomTheme.Load(AppHost.Get<UserDataStore>().Directory, AppHost.Get<ILogger<App>>());
        AppHost.Get<ThemeService>().Apply(settings.Theme, loc.Language, custom);
        AppHost.Get<TriggerService>().Apply(settings);
        AppHost.Get<ConverterCatalog>().Priority = settings.EnginePriority;
        if (ownCopiesChanged || routesChanged)
        {
            AppHost.Get<ConverterCatalog>().Refresh();
            AppHost.Get<EngineDownloadService>().RefreshStatus();
        }
        AppHost.Get<SystemIntegrationService>().Apply(settings);
    }

    private void HandleCommandLine(CommandLine options, bool firstLaunch = false, bool forwarded = false)
    {
        // Pairs with "A later launch handed over …": the request reached the UI thread too.
        if (forwarded && Throttle.TryEnter("forwarded-handled", out var held))
            AppHost.Get<ILogger<App>>().LogInformation("Handling a later launch: {Request}{Held}",
                options.Quit ? "quit" : options.PreviewFiles is not null ? "preview" : options.ConvertFiles.Count > 0 ? $"convert {options.ConvertFiles.Count} file(s)" : "show Dilim",
                LogThrottle.HeldText(held));
        if (options.Quit)
        {
            // The installer is about to replace or remove Dilim's files (Program.RunInstallerCommand waits for this).
            (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
            return;
        }
        // The Windows 11 Explorer menu hands over huge selections in a temp file; its paths are in ConvertFiles now.
        options.DeleteListFile();
        if (options.PreviewFiles is { } previews)
        {
            AppHost.Get<PreviewService>().Show(previews);
            return;
        }
        if (options.ConvertFiles.Count > 0)
        {
            // Explorer may start one process per selected file: collect them for a moment, then open once.
            _pendingConvertFiles.AddRange(options.ConvertFiles);
            _convertDebounce?.Dispose();
            _convertDebounce = DispatcherTimer.RunOnce(OpenPendingFiles, TimeSpan.FromMilliseconds(350));
            return;
        }

        var store = AppHost.Get<UserDataStore>();
        ApplyInstallerChoices(options, store);
        if (!options.Background || options.ShowSettings || !firstLaunch)
            AppHost.Get<WindowService>().ShowMain(store.Settings.FirstRunCompleted ? null : "home");

        if (options.InstallEngines is { } engines)
        {
            // Picked on the installer's engine page: download them now. Picking none answers the first-run question.
            if (engines.Count > 0)
                AppHost.Get<WindowService>().ShowEngineSetup(engines);
        }
        else if (!store.Settings.FirstRunCompleted)
        {
            // The installer only contains the small engines: offer the large ones on first run (portable zip, or an
            // installation that skipped the engine page).
            if (AppHost.Get<EngineDownloadService>().Packages.Any(p => !p.IsInstalled))
                AppHost.Get<WindowService>().ShowEngineSetup();
        }
        if (!store.Settings.FirstRunCompleted)
        {
            store.Settings.FirstRunCompleted = true;
            store.SaveSettings();
        }
    }

    /// <summary>
    /// Options ticked in Setup, and the language picked there. Saving applies them (SystemIntegrationService, the
    /// language) as if they had been switched on the General page.
    /// </summary>
    private static void ApplyInstallerChoices(CommandLine options, UserDataStore store)
    {
        // Only Dilim's languages; anything else keeps the setting (normally "auto", Windows' language).
        var language = LocalizationService.Languages.FirstOrDefault(l => l.Code.Equals(options.Language, StringComparison.OrdinalIgnoreCase)).Code;
        if (options.StartWithWindows is null && options.ContextMenu is null && language is null)
            return;
        if (options.StartWithWindows is { } start)
            store.Settings.StartWithSystem = start;
        if (options.ContextMenu is { } menu)
            store.Settings.ContextMenuEnabled = menu;
        if (language is not null)
            store.Settings.Language = language;
        store.SaveSettings();
    }

    private void OpenPendingFiles()
    {
        var files = _pendingConvertFiles.Distinct(FileSystemPaths.Comparer).ToList();
        _pendingConvertFiles.Clear();
        var (x, y) = AppHost.Get<TriggerService>().LastCursor;
        if (x == 0 && y == 0 && AppHost.Get<WindowService>().Main is { } main)
            (x, y) = (main.Position.X + 200, main.Position.Y + 200);
        AppHost.Get<RadialController>().ShowForFiles(x, y, files, forAnotherProcess: true);
    }

}
