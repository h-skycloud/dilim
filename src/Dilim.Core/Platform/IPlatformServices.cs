namespace Dilim.Core.Platform;

/// <summary>Operating-system specific services.</summary>
public interface IPlatformServices
{
    bool SupportsGlobalPointerGestures => true;
    bool SupportsSelectionShortcut => true;

    /// <summary>Current global pointer position, when the platform can query it without a movement event.</summary>
    (int X, int Y)? CursorPosition => null;

    /// <summary>
    /// False where mouse presses arrive without a position (Wayland reports them at (0, 0)), so the gesture has to
    /// start from the last known cursor estimate instead.
    /// </summary>
    bool PressCarriesPosition => true;

    /// <summary>Whether this platform can show or hide Dilim in the Dock.</summary>
    bool SupportsDockVisibility => false;

    /// <summary>Sets whether Dilim appears in the Dock, returning whether the platform accepted the change.</summary>
    bool TrySetShowInDock(bool show) => false;

    /// <summary>True if the window at the screen point belongs to the file manager or desktop. Coordinates are pixels on Windows/Linux and desktop points on macOS.</summary>
    bool IsFileManagerAt(int x, int y);

    /// <summary>Process name (without extension) owning the window under the point, or <c>null</c>.</summary>
    string? ProcessNameAt(int x, int y);

    /// <summary>
    /// Names of the apps that have a window open now, as <see cref="ProcessNameAt"/> reports them, sorted, without
    /// Dilim. Windows reports a main window per process; macOS and Linux list the windows on screen.
    /// </summary>
    IReadOnlyList<string> RunningAppNames() => AppNames(System.Diagnostics.Process.GetProcesses()
        .Where(p => { try { return p.MainWindowHandle != 0; } catch (InvalidOperationException) { return false; } })
        .Select(p => { using (p) return p.ProcessName; }));

    /// <summary>Distinct, sorted, Dilim itself left out.</summary>
    static IReadOnlyList<string> AppNames(IEnumerable<string?> names)
    {
        var own = System.Diagnostics.Process.GetCurrentProcess().ProcessName;
        return [.. names.OfType<string>().Where(n => n.Length > 0 && !n.Equals(own, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>
    /// The existing file or folder the shortcut at <paramref name="path"/> points to (a .lnk on Windows); null for
    /// anything else, a broken shortcut, or a platform whose shortcuts Dilim doesn't follow (macOS aliases and Linux
    /// .desktop links aren't followed yet).
    /// </summary>
    string? ShortcutTarget(string path) => null;

    /// <summary>
    /// <paramref name="paths"/> with every shortcut replaced by what it points to, for files that come into Dilim
    /// (drops, the file manager's menu and selection). A broken shortcut stays, so it is reported as unsupported.
    /// </summary>
    IReadOnlyList<string> ResolveShortcuts(IReadOnlyList<string> paths) => ResolveShortcuts(paths, ShortcutTarget);

    /// <summary>
    /// Replaces each path by <paramref name="target"/>'s answer, if any, keeping the order. A shortcut and its target
    /// brought in together, or two shortcuts to one file, give that file once.
    /// </summary>
    static IReadOnlyList<string> ResolveShortcuts(IReadOnlyList<string> paths, Func<string, string?> target)
    {
        var resolved = paths.Select(p => target(p) ?? p).ToList();
        return resolved.SequenceEqual(paths) ? paths : [.. resolved.Distinct(FileSystemPaths.Comparer)];
    }

    /// <summary>Files currently selected in the foreground file manager window (empty if none).</summary>
    IReadOnlyList<string> GetFileManagerSelection();

    /// <summary>
    /// For the log when a shortcut found no selected files: the foreground window's class and process
    /// ("CabinetWClass / explorer"). Empty where the platform can't tell.
    /// </summary>
    string DescribeForegroundWindow() => "";

    /// <summary>
    /// The user's Downloads folder, where files dragged from a browser are saved unless Settings says otherwise.
    /// Windows asks the shell (the folder can be moved); elsewhere ~/Downloads.
    /// </summary>
    string DownloadsFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    /// <summary>
    /// Whether another program has registered the keyboard shortcut <paramref name="modifiers"/> + <paramref name="key"/>
    /// (a key name as the settings keep it: "Space", "T"): pressing it then works there too. Null where the platform
    /// can't tell, or for a key it doesn't check.
    /// </summary>
    bool? IsShortcutTakenElsewhere(Settings.ModifierKeys modifiers, string key) => null;

    /// <summary>
    /// True when the list of files of the file manager in front has the keyboard focus and nothing is being typed
    /// there, so that Space can mean "preview the selected file". False where the platform can't tell.
    /// </summary>
    bool IsFileListFocused => false;

    /// <summary>True while a file manager whose selection an open preview can follow is in front.</summary>
    bool IsFileManagerInFront => false;

    /// <summary>Puts a window above the other normal ones; the window in front keeps the keyboard focus.</summary>
    void RaiseWithoutActivating(nint windowHandle) { }

    /// <summary>Live OS modifier key state when the platform can query it directly (avoids stale hook modifier masks); null to trust the hook mask.</summary>
    Settings.ModifierKeys? CurrentModifiers => null;

    /// <summary>Milliseconds elapsed since the last OS mouse or keyboard input, when the platform can report it; null otherwise.</summary>
    long? MillisecondsSinceLastOsInput => null;

    /// <summary>True if any standard (non-modifier) key was pressed since the previous call, when the platform can tell.</summary>
    bool PollAnyStandardKeyPressed() => false;

    /// <summary>True when the foreground window belongs to a higher-integrity (elevated) process whose input hooks cannot observe.</summary>
    bool IsForegroundElevated => false;

    /// <summary>True while Dilim itself is sending brief synthetic keystrokes (e.g. reading RustyFiles' desktop selection) that the hook should ignore.</summary>
    bool IsInjectingInput => false;

    /// <summary>The name of a running program that opens its own preview with Space too (QuickLook), or null.</summary>
    string? OtherSpacePreview => null;

    /// <summary>Whether another previewer or a RustyFiles setting currently blocks or competes with Space preview; null when clear.</summary>
    SpacePreviewIssue? SpacePreviewIssue => null;

    /// <summary>The default speakers for 16-bit stereo samples, or null when there are none (or none are supported).</summary>
    IAudioOutput? OpenAudioOutput(int sampleRate) => null;

    /// <summary>System drag threshold in the same units as screen coordinates.</summary>
    int SystemDragThreshold { get; }

    /// <summary>True if the user asked the OS to reduce animations.</summary>
    bool PrefersReducedMotion { get; }

    /// <summary>Adds or removes "start with the system".</summary>
    void SetStartWithSystem(bool enabled, string executablePath);

    /// <summary>Adds or removes the file manager context-menu entry ("Convert with Dilim") and Send To shortcut.</summary>
    void SetContextMenu(bool enabled, string executablePath, string label);

    /// <summary>State of the Windows 11 top-level File Explorer menu entry for the app at <paramref name="executablePath"/>.</summary>
    ModernContextMenuState GetModernContextMenuState(string executablePath);

    /// <summary>
    /// Adds (the OS asks for administrator permission once) or removes the Windows 11 top-level menu entry.
    /// Runs in the background and never blocks the calling thread.
    /// </summary>
    Task<ModernContextMenuResult> SetModernContextMenuAsync(bool enabled, string executablePath);

    /// <summary>Opens a folder in the file manager and selects the file, if given.</summary>
    void RevealInFileManager(string path);

    /// <summary>
    /// Puts an always-on-top window back at the top of the z-order without activating it. Windows can push such a
    /// window below normal ones (seen after the Photos app opened) while it still reports itself as topmost.
    /// </summary>
    void RaiseTopmost(nint windowHandle);
}

/// <summary>Whether "Convert with Dilim" is in the top-level Windows 11 File Explorer menu (not just "Show more options").</summary>
public enum ModernContextMenuState
{
    /// <summary>Not possible here: another OS, Windows 10, ARM64, or a build without the Explorer extension files.</summary>
    Unsupported,

    /// <summary>Possible but not registered.</summary>
    Off,

    /// <summary>Registered for this installation.</summary>
    On,

    /// <summary>Registered, but for an older package version or another install folder: registering again fixes it.</summary>
    Outdated,
}

/// <summary>Outcome of <see cref="IPlatformServices.SetModernContextMenuAsync"/>.</summary>
/// <param name="Succeeded">True when the entry is now in the requested state.</param>
/// <param name="Cancelled">True when the user declined the administrator prompt.</param>
/// <param name="Error">Why it failed (English, from the OS), when it failed for another reason.</param>
public sealed record ModernContextMenuResult(bool Succeeded, bool Cancelled = false, string? Error = null);

/// <summary>Why Space preview in a file manager may not open Dilim right now, for the Shortcuts page.</summary>
public enum SpacePreviewIssueKind
{
    /// <summary>RustyFiles is running with DirectLook on, so Space inside RustyFiles opens DirectLook instead of Dilim.</summary>
    RustyFilesDirectLook,

    /// <summary>RustyFiles is running with DirectLook off, but its "Let scripts read the open folders" setting is off.</summary>
    RustyFilesPipeOff,

    /// <summary>Another Space previewer (QuickLook, PowerToys Peek) is running alongside Dilim.</summary>
    OtherPreviewer,
}

/// <summary>Status shown under "Preview with Space" on the Shortcuts page when something prevents or competes with it.</summary>
/// <param name="Kind">What is getting in the way.</param>
/// <param name="Program">Name of the competing program for <see cref="SpacePreviewIssueKind.OtherPreviewer"/>.</param>
/// <param name="NeedsRustyFilesPipe">True when <see cref="SpacePreviewIssueKind.RustyFilesDirectLook"/> also has RustyFiles' script pipe off.</param>
public sealed record SpacePreviewIssue(SpacePreviewIssueKind Kind, string? Program = null, bool NeedsRustyFilesPipe = false);

/// <summary>Fallback used on platforms without an implementation yet. Everything is a no-op.</summary>
public sealed class NullPlatformServices : IPlatformServices
{
    public bool SupportsGlobalPointerGestures => false;
    public bool SupportsSelectionShortcut => false;
    public bool IsFileManagerAt(int x, int y) => false;
    public string? ProcessNameAt(int x, int y) => null;
    public IReadOnlyList<string> GetFileManagerSelection() => [];
    public int SystemDragThreshold => 4;
    public bool PrefersReducedMotion => false;
    public void SetStartWithSystem(bool enabled, string executablePath) { }
    public void SetContextMenu(bool enabled, string executablePath, string label) { }
    public ModernContextMenuState GetModernContextMenuState(string executablePath) => ModernContextMenuState.Unsupported;

    public Task<ModernContextMenuResult> SetModernContextMenuAsync(bool enabled, string executablePath) =>
        Task.FromResult(new ModernContextMenuResult(false, Error: "Not supported on this platform."));

    public void RaiseTopmost(nint windowHandle) { }

    public void RevealInFileManager(string path)
    {
        var target = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        if (target is null)
            return;
        var opener = OperatingSystem.IsMacOS() ? "open" : "xdg-open";
        var start = new System.Diagnostics.ProcessStartInfo(opener) { UseShellExecute = false };
        start.ArgumentList.Add(target);
        System.Diagnostics.Process.Start(start)?.Dispose();
    }
}
