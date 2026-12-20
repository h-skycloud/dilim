// Windows implementation of IPlatformServices.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Dilim.Core.Platform;
using Microsoft.Win32;

namespace Dilim.Platform.Windows;

/// <summary>Explorer integration, auto-start and system settings on Windows.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsPlatformServices : IPlatformServices
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ContextMenuKey = @"Software\Classes\*\shell\Dilim";
    private const string AppName = Core.ProductIdentity.Name;

    /// <summary>Window classes that belong to Explorer windows and the desktop.</summary>
    private static readonly HashSet<string> FileManagerClasses = new(StringComparer.Ordinal)
    {
        "CabinetWClass", // File Explorer window
        "ExploreWClass", // legacy Explorer
        "Progman",       // desktop
        "WorkerW",       // desktop (when wallpaper slideshow / Win+Tab created a WorkerW)
    };

    /// <summary>
    /// File managers people use instead of Explorer, by process name (issue #124): their windows count as "over the
    /// file manager" for gestures too. Dragging files out of them reaches the donut like a drag from Explorer.
    /// </summary>
    private static readonly HashSet<string> FileManagerProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer",
        "Files",          // Files (files.community)
        "dopus",          // Directory Opus
        "TOTALCMD64",     // Total Commander
        "TOTALCMD",
        "XYplorer",
        "OneCommander",
        "Q-Dir",
        "FreeCommander",
        RustyFiles.ProcessName,        // its folder windows, its dock and the desktop it covers
        RustyFiles.PreviewProcessName, // its preview of the selected item
    };

    public void RaiseTopmost(nint windowHandle)
    {
        if (windowHandle != 0)
            NativeMethods.SetWindowPos(windowHandle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOOWNERZORDER);
    }

    public bool IsFileManagerAt(int x, int y)
    {
        var root = RootWindowAt(x, y);
        if (root == 0)
            return false;
        return IsFileManager(NativeMethods.ClassNameOf(root), ProcessNameOf(root));
    }

    /// <summary>True for a top-level window of Explorer, the desktop or another file manager.</summary>
    public static bool IsFileManager(string? windowClass, string? processName) =>
        windowClass is not null && FileManagerClasses.Contains(windowClass)
        || processName is not null && FileManagerProcesses.Contains(processName);

    public string? ProcessNameAt(int x, int y)
    {
        var root = RootWindowAt(x, y);
        return root == 0 ? null : ProcessNameOf(root);
    }

    public string? ShortcutTarget(string path) => ShellLinks.TargetOf(path);

    public string DownloadsFolder => KnownFolders.Downloads
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    private int _injectingInput;

    public bool IsInjectingInput => Volatile.Read(ref _injectingInput) > 0;

    private void SetInjectingInput(bool on)
    {
        if (on) Interlocked.Increment(ref _injectingInput);
        else Interlocked.Decrement(ref _injectingInput);
    }

    /// <summary>
    /// Reads the selection of the foreground Explorer window through the Shell automation object.
    /// Must be called on an STA thread (the Avalonia UI thread is STA).
    /// </summary>
    public IReadOnlyList<string> GetFileManagerSelection()
    {
        var foreground = NativeMethods.GetForegroundWindow();
        if (foreground == 0)
            return [];
        if (RustyFilesDesktop.IsDesktopWindow(foreground))
            return RustyFilesDesktop.ReadSelection(foreground, SetInjectingInput);
        return IsRustyFiles(foreground) ? Existing(RustyFiles.Read().Selection) : SelectionOf(foreground, SelectionDiagnostics);
    }

    public Action<string>? SelectionDiagnostics { get; set; }

    /// <summary>
    /// The selection of the file manager in front. Explorer can briefly report an empty selection just after
    /// activation: retried without blocking the UI when <paramref name="retry"/> is true. RustyFiles is always asked
    /// through its pipe, off the UI thread. When <paramref name="includeCursor"/> is true (Space preview), a focused
    /// RustyFiles cursor item is used if Escape cleared the selection.
    /// </summary>
    public async Task<FileManagerSelection> GetFileManagerSelectionAsync(bool retry = true, bool includeCursor = false)
    {
        var foreground = NativeMethods.GetForegroundWindow();
        if (foreground == 0) return FileManagerSelection.None;
        if (RustyFilesDesktop.IsDesktopWindow(foreground))
        {
            var desktopFiles = await Task.Run(() => RustyFilesDesktop.ReadSelection(foreground, SetInjectingInput));
            return new FileManagerSelection(desktopFiles, RustyFilesUnreadable: false);
        }
        if (IsRustyFiles(foreground))
        {
            var view = await Task.Run(RustyFiles.Read);
            var files = Existing(view.Selection);
            if (files.Count == 0 && includeCursor && view.Cursor is { } cursor && (File.Exists(cursor) || Directory.Exists(cursor)))
                files = [cursor];
            return new FileManagerSelection(files, RustyFilesUnreadable: !view.Readable);
        }
        var attempts = retry ? 3 : 1;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (NativeMethods.GetForegroundWindow() != foreground) return FileManagerSelection.None;
            var selected = SelectionOf(foreground, SelectionDiagnostics);
            if (selected.Count > 0) return new FileManagerSelection(selected, false);
            if (attempt + 1 < attempts) await Task.Delay(100);
        }
        return FileManagerSelection.None;
    }

    /// <summary>True when <paramref name="window"/> (or the top-level window it belongs to) is RustyFiles' or its preview's.</summary>
    private static bool IsRustyFiles(nint window)
    {
        var root = NativeMethods.GetAncestor(window, NativeMethods.GA_ROOT);
        return RustyFiles.Owns(ProcessNameOf(root == 0 ? window : root));
    }

    private static IReadOnlyList<string> Existing(IReadOnlyList<string> paths) =>
        [.. paths.Where(path => File.Exists(path) || Directory.Exists(path))];

    /// <summary>The selected files of an Explorer window (active tab, see <see cref="ExplorerTabs"/>) or of the desktop.</summary>
    internal static IReadOnlyList<string> SelectionOf(nint foreground, Action<string>? trace = null)
    {
        if (NativeMethods.ClassNameOf(foreground) is "Progman" or "WorkerW")
        {
            try
            {
                return ShellInterop.WithDesktopFolderView<IReadOnlyList<string>>(folderView => ReadSelectedItems(folderView, trace, "Desktop")) ?? [];
            }
            catch (COMException) { return []; }
            catch (InvalidOperationException) { return []; }
            catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return []; }
        }
        return FromExplorer<IReadOnlyList<string>>(foreground, trace, (window, i) =>
            ReadSelectedItems(window.Document, trace, $"Explorer entry {i}")) ?? [];
    }

    private static IReadOnlyList<string>? ReadSelectedItems(dynamic document, Action<string>? trace, string source)
    {
        dynamic items = document.SelectedItems();
        trace?.Invoke($"{source}: {items.Count} selected items");
        var paths = new List<string>();
        foreach (dynamic item in items)
        {
            string path = item.Path;
            trace?.Invoke($"{source} item exists: file {File.Exists(path)}, directory {Directory.Exists(path)}");
            if (File.Exists(path) || Directory.Exists(path))
                paths.Add(path);
        }
        return paths.Count > 0 ? paths : null;
    }

    /// <summary>
    /// The folder open in the foreground file manager window (its active tab), or the Desktop folder when the desktop
    /// is in front. Null for another window, or a place that isn't a folder on disk (This PC, Home, a library).
    /// </summary>
    public string? FileManagerFolder()
    {
        var foreground = NativeMethods.GetForegroundWindow();
        if (foreground == 0)
            return null;
        var root = NativeMethods.GetAncestor(foreground, NativeMethods.GA_ROOT);
        if (root == 0)
            root = foreground;
        if (NativeMethods.ClassNameOf(root) is "Progman" or "WorkerW" || RustyFilesDesktop.IsDesktopWindow(root))
            return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) is { Length: > 0 } desktop && Directory.Exists(desktop) ? desktop : null;
        if (IsRustyFiles(root))
            return RustyFiles.Read().Folder is { } open && Directory.Exists(open) ? open : null;
        return FromExplorer<string>(root, null, (window, _) =>
        {
            string path = window.Document.Folder.Self.Path;
            return Directory.Exists(path) ? path : null;
        });
    }

    /// <summary>Same as <see cref="FileManagerFolder"/>, reading RustyFiles' pipe off the UI thread.</summary>
    public async Task<string?> FileManagerFolderAsync()
    {
        var foreground = NativeMethods.GetForegroundWindow();
        if (foreground == 0)
            return null;
        var root = NativeMethods.GetAncestor(foreground, NativeMethods.GA_ROOT);
        if (root == 0)
            root = foreground;
        if (NativeMethods.ClassNameOf(root) is "Progman" or "WorkerW" || RustyFilesDesktop.IsDesktopWindow(root))
            return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) is { Length: > 0 } desktop && Directory.Exists(desktop) ? desktop : null;
        if (IsRustyFiles(root))
            return (await Task.Run(RustyFiles.Read)).Folder is { } open && Directory.Exists(open) ? open : null;
        return FromExplorer<string>(root, null, (window, _) =>
        {
            string path = window.Document.Folder.Self.Path;
            return Directory.Exists(path) ? path : null;
        });
    }

    /// <summary>
    /// The first answer <paramref name="read"/> gives for the Shell.Application windows of the foreground Explorer
    /// window: its active tab when it has tabs (see <see cref="ExplorerTabs"/>). Null when none answers.
    /// </summary>
    private static T? FromExplorer<T>(nint foreground, Action<string>? trace, Func<dynamic, int, T?> read) where T : class
    {
        var type = Type.GetTypeFromProgID("Shell.Application");
        if (type is null)
            return null;

        dynamic? shell = null;
        try
        {
            shell = Activator.CreateInstance(type)!;
            dynamic windows = shell.Windows();
            int count = windows.Count;

            // With Explorer tabs (Windows 11) every tab is an entry with the window's HWND: find the active one.
            var activeTab = ExplorerTabs.ActiveTabOf(foreground);
            trace?.Invoke($"Explorer selection: foreground {foreground}, active tab {activeTab}, {count} shell entries");
            var found = new List<object?>(count);
            var entries = new List<ShellWindowEntry>(count);
            for (var i = 0; i < count; i++)
            {
                object? window = null;
                nint topLevel = 0, tab = 0;
                try
                {
                    window = windows.Item(i);
                    if (window is not null)
                    {
                        topLevel = (nint)(long)((dynamic)window).HWND;
                        if (topLevel == foreground && activeTab != 0)
                            tab = ExplorerTabs.TabOf(window);
                    }
                }
                catch (COMException) { }
                catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { } // e.g. Internet Explorer windows
                found.Add(window);
                entries.Add(new ShellWindowEntry(topLevel, tab));
                trace?.Invoke($"Explorer entry {i}: top {topLevel}, tab {tab}");
            }

            foreach (var i in ExplorerTabs.Candidates(entries, foreground, activeTab))
            {
                dynamic? window = found[i];
                if (window is null)
                    continue;
                try
                {
                    if (read(window, i) is { } answer)
                        return answer;
                }
                catch (COMException) { }
                catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { } // e.g. Internet Explorer windows
            }
        }
        catch (COMException)
        {
        }
        finally
        {
            if (shell is not null)
                Marshal.FinalReleaseComObject(shell);
        }
        return null;
    }

    public string DescribeForegroundWindow()
    {
        var foreground = NativeMethods.GetForegroundWindow();
        if (foreground == 0)
            return "no foreground window";
        var root = NativeMethods.GetAncestor(foreground, NativeMethods.GA_ROOT);
        if (root == 0)
            root = foreground;
        return $"{NativeMethods.ClassNameOf(root)} / {ProcessNameOf(root) ?? "?"}";
    }

    public bool IsFileListFocused => PreviewKeys.FileListFocused();

    public bool IsFileManagerInFront => PreviewKeys.FileManagerInFront();

    public void RaiseWithoutActivating(nint windowHandle) => PreviewKeys.RaiseWithoutActivating(windowHandle);

    public IAudioOutput? OpenAudioOutput(int sampleRate) => WaveOutput.Open(sampleRate);

    public Core.Settings.ModifierKeys? CurrentModifiers => ReadLiveModifiers();

    public long? MillisecondsSinceLastOsInput
    {
        get
        {
            var info = new NativeMethods.LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<NativeMethods.LASTINPUTINFO>() };
            if (!NativeMethods.GetLastInputInfo(ref info))
                return null;
            return (uint)((uint)Environment.TickCount - info.dwTime);
        }
    }

    private static readonly int[] WatchdogKeys =
    [
        NativeMethods.VK_SPACE, NativeMethods.VK_RETURN, NativeMethods.VK_ESCAPE, NativeMethods.VK_BACK,
        NativeMethods.VK_LEFT, NativeMethods.VK_UP, NativeMethods.VK_RIGHT, NativeMethods.VK_DOWN,
        'A', 'E', 'I', 'N', 'O', 'R', 'S', 'T',
    ];

    public bool PollAnyStandardKeyPressed()
    {
        var pressed = false;
        foreach (var vk in WatchdogKeys)
        {
            var state = NativeMethods.GetAsyncKeyState(vk);
            if ((state & 0x8001) != 0)
                pressed = true;
        }
        return pressed;
    }

    public bool IsForegroundElevated => Elevation.IsForegroundWindowElevated();

    private static Core.Settings.ModifierKeys ReadLiveModifiers()
    {
        var result = Core.Settings.ModifierKeys.None;
        if ((NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0) result |= Core.Settings.ModifierKeys.Ctrl;
        if ((NativeMethods.GetAsyncKeyState(NativeMethods.VK_MENU) & 0x8000) != 0) result |= Core.Settings.ModifierKeys.Alt;
        if ((NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0) result |= Core.Settings.ModifierKeys.Shift;
        if (((NativeMethods.GetAsyncKeyState(NativeMethods.VK_LWIN) | NativeMethods.GetAsyncKeyState(NativeMethods.VK_RWIN)) & 0x8000) != 0)
            result |= Core.Settings.ModifierKeys.Meta;
        return result;
    }

    public string? OtherSpacePreview => PreviewKeys.OtherSpacePreviewName();

    public SpacePreviewIssue? SpacePreviewIssue => PreviewKeys.DetectSpacePreviewIssue();

    public bool? IsShortcutTakenElsewhere(Core.Settings.ModifierKeys modifiers, string key) => ShortcutProbe.IsTaken(modifiers, key);

    public int SystemDragThreshold => Math.Max(2, NativeMethods.GetSystemMetrics(NativeMethods.SM_CXDRAG));

    public (int X, int Y)? CursorPosition => NativeMethods.GetCursorPos(out var point) ? (point.X, point.Y) : null;

    public bool PrefersReducedMotion =>
        NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETCLIENTAREAANIMATION, 0, out var enabled, 0) && !enabled;

    public void SetStartWithSystem(bool enabled, string executablePath)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
            key.SetValue(AppName, $"\"{executablePath}\" --background");
        else
            key.DeleteValue(AppName, throwOnMissingValue: false);
    }

    /// <summary>
    /// Registers a per-user "Convert with Dilim" verb for all files (no admin rights needed) and a Send To shortcut.
    /// On Windows 11 the classic verb appears under "Show more options"; the top-level entry is the packaged
    /// IExplorerCommand (<see cref="ExplorerMenuRegistration"/>), which this switches on and off through its title file.
    /// When that package is registered the classic verb is removed, because Windows also lists the packaged command
    /// under "Show more options" and the entry would appear twice there.
    /// </summary>
    public void SetContextMenu(bool enabled, string executablePath, string label)
    {
        if (ExplorerMenuRegistration.IsSupportedOs)
            ExplorerMenuRegistration.SetTitle(enabled ? label : null);

        if (!enabled)
        {
            RemoveClassicVerb();
            TryDelete(SendToShortcutPath);
            return;
        }

        if (GetModernContextMenuState(executablePath) == ModernContextMenuState.On)
            RemoveClassicVerb();
        else
            WriteClassicVerb(executablePath, label);

        CreateShortcut(SendToShortcutPath, executablePath, "--convert", label);
    }

    public ModernContextMenuState GetModernContextMenuState(string executablePath)
    {
        try
        {
            return Path.GetDirectoryName(executablePath) is { Length: > 0 } folder
                ? ExplorerMenuRegistration.GetState(folder)
                : ModernContextMenuState.Unsupported;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Asking Windows about packages must never take the app or the settings page down.
            Trace.TraceWarning($"Reading the Explorer menu state failed: {ex}");
            return ModernContextMenuState.Unsupported;
        }
    }

    public Task<ModernContextMenuResult> SetModernContextMenuAsync(bool enabled, string executablePath) => Task.Run(async () =>
    {
        var folder = Path.GetDirectoryName(executablePath);
        if (string.IsNullOrEmpty(folder))
            return new ModernContextMenuResult(false, Error: "Unknown install folder.");

        ModernContextMenuResult result;
        try
        {
            result = enabled
                ? await ExplorerMenuRegistration.AddAsync(folder)
                : await ExplorerMenuRegistration.RemoveAsync(allowElevation: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            result = new ModernContextMenuResult(false, Error: ex.Message);
        }

        // Keep exactly one entry: the title file exists while the Explorer menu setting is on.
        if (ExplorerMenuRegistration.ReadTitle() is { Length: > 0 } title)
        {
            if (GetModernContextMenuState(executablePath) == ModernContextMenuState.On)
                RemoveClassicVerb();
            else
                WriteClassicVerb(executablePath, title);
        }
        return result;
    });

    private static void WriteClassicVerb(string executablePath, string label)
    {
        using var verb = Registry.CurrentUser.CreateSubKey(ContextMenuKey);
        verb.SetValue("MUIVerb", label);
        verb.SetValue("Icon", $"\"{executablePath}\",0");
        // "Player": Explorer invokes the verb once per selected file; the running instance
        // collects the calls (see SingleInstance / --convert handling in the app).
        verb.SetValue("MultiSelectModel", "Player");
        using var command = verb.CreateSubKey("command");
        command.SetValue(null, $"\"{executablePath}\" --convert \"%1\"");
    }

    private static void RemoveClassicVerb() =>
        Registry.CurrentUser.DeleteSubKeyTree(ContextMenuKey, throwOnMissingSubKey: false);

    public void RevealInFileManager(string path)
    {
        var args = File.Exists(path) ? $"/select,\"{path}\"" : $"\"{path}\"";
        Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
    }

    private static string SendToShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SendTo), Core.ProductIdentity.Name + ".lnk");

    private static nint RootWindowAt(int x, int y)
    {
        var hwnd = NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = x, Y = y });
        return hwnd == 0 ? 0 : NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
    }

    internal static string? ProcessNameOf(nint hwnd)
    {
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0)
            return null;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Creates a .lnk file through the WScript.Shell automation object.</summary>
    private static void CreateShortcut(string shortcutPath, string target, string arguments, string description)
    {
        var type = Type.GetTypeFromProgID("WScript.Shell");
        if (type is null)
            return;
        dynamic? shell = null;
        try
        {
            shell = Activator.CreateInstance(type)!;
            dynamic link = shell.CreateShortcut(shortcutPath);
            link.TargetPath = target;
            link.Arguments = arguments;
            link.Description = description;
            link.IconLocation = target + ",0";
            link.Save();
        }
        catch (COMException)
        {
        }
        finally
        {
            if (shell is not null)
                Marshal.FinalReleaseComObject(shell);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>The selected files of the file manager in front.</summary>
/// <param name="RustyFilesUnreadable">RustyFiles is in front but doesn't say what is selected: its setting is off.</param>
public sealed record FileManagerSelection(IReadOnlyList<string> Files, bool RustyFilesUnreadable)
{
    public static readonly FileManagerSelection None = new([], false);
}
