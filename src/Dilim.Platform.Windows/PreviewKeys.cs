// When the Space key means "preview the selected file": the list of files of an Explorer window, the desktop or
// RustyFiles has the keyboard focus, and nothing is being typed (a rename box, the search box, the address bar, a menu).

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Dilim.Core.Platform;

namespace Dilim.Platform.Windows;

[SupportedOSPlatform("windows")]
public static partial class PreviewKeys
{
    /// <summary>The list of files: DirectUIHWND / UIItemsView in Windows 10/11 folder windows, SysListView32 on the desktop and in old dialogs.</summary>
    private static readonly HashSet<string> ListClasses = new(StringComparer.Ordinal)
    {
        "DirectUIHWND",
        "SysListView32",
        "SHELLDLL_DefView",
        "DUIViewWndClassName",
        "ShellTabWindowClass",
        "UIItemsView",
    };

    private static readonly (string ProcessName, string DisplayName)[] KnownSpacePreviews =
    [
        ("QuickLook", "QuickLook"),
        (RustyFiles.PreviewProcessName, "RustyFiles DirectLook"),
        ("PowerToys.Peek.UI", "PowerToys Peek"),
    ];

    internal static bool IsFileListClass(string? className) =>
        className is not null && ListClasses.Contains(className);

    /// <summary>
    /// Validates that a reported caret handle actually belongs to a visible window in the active process.
    /// Windows 11 can leave hidden or destroyed background console handles in <c>GUITHREADINFO.hwndCaret</c>.
    /// </summary>
    internal static bool IsActiveCaret(nint caretHwnd, bool caretVisible, uint caretPid, uint activePid) =>
        caretHwnd != 0 && caretVisible && (activePid == 0 || caretPid == activePid);

    /// <summary>The display name of the first running program known to handle Space previews, or null.</summary>
    internal static string? OtherSpacePreviewName(IEnumerable<string> runningProcesses, bool rustyFilesDirectLookEnabled = true)
    {
        var names = new HashSet<string>(runningProcesses, StringComparer.OrdinalIgnoreCase);
        foreach (var (processName, displayName) in KnownSpacePreviews)
        {
            if (string.Equals(processName, RustyFiles.PreviewProcessName, StringComparison.OrdinalIgnoreCase) && !rustyFilesDirectLookEnabled)
                continue;
            if (names.Contains(processName))
                return displayName;
        }
        return null;
    }

    /// <summary>
    /// Classifies why Space preview in a file manager may not open Dilim right now, for the Shortcuts page.
    /// </summary>
    internal static SpacePreviewIssue? DetectSpacePreviewIssue(IEnumerable<string> runningProcesses, string? rustyFilesSettings)
    {
        var names = new HashSet<string>(runningProcesses, StringComparer.OrdinalIgnoreCase);
        if (names.Contains(RustyFiles.ProcessName) || names.Contains(RustyFiles.PreviewProcessName))
        {
            var directLookOn = rustyFilesSettings is null || RustyFiles.PreviewsWithSpace(rustyFilesSettings);
            var pipeOn = rustyFilesSettings is not null && RustyFiles.StateApiEnabled(rustyFilesSettings);
            if (directLookOn)
                return new SpacePreviewIssue(SpacePreviewIssueKind.RustyFilesDirectLook, NeedsRustyFilesPipe: !pipeOn);
            if (!pipeOn)
                return new SpacePreviewIssue(SpacePreviewIssueKind.RustyFilesPipeOff);
        }
        if (OtherSpacePreviewName(names, rustyFilesDirectLookEnabled: false) is { } other)
            return new SpacePreviewIssue(SpacePreviewIssueKind.OtherPreviewer, Program: other);
        return null;
    }

    /// <summary>True when Space in the foreground window should open Dilim's preview.</summary>
    public static bool FileListFocused()
    {
        var foreground = NativeMethods.GetForegroundWindow();
        if (foreground == 0)
            return false;
        var process = WindowsPlatformServices.ProcessNameOf(foreground);
        if (string.Equals(process, RustyFiles.ProcessName, StringComparison.OrdinalIgnoreCase))
            return !RustyFiles.PreviewsWithSpace();
        // Only Explorer and the desktop: other file managers use Space themselves (Total Commander marks files with it).
        var windowClass = NativeMethods.ClassNameOf(foreground);
        if (windowClass is not ("CabinetWClass" or "ExploreWClass" or "Progman" or "WorkerW"))
            return false;
        return IsFileListClass(FocusedClass(foreground));
    }

    /// <summary>The class of the control that has the focus in <paramref name="window"/>'s thread; null while text is edited or a menu is open.</summary>
    private static string? FocusedClass(nint window)
    {
        var info = new NativeMethods.GUITHREADINFO { cbSize = Marshal.SizeOf<NativeMethods.GUITHREADINFO>() };
        var thread = NativeMethods.GetWindowThreadProcessId(window, out var windowPid);
        var hasInfo = NativeMethods.GetGUIThreadInfo(thread, ref info) && info.hwndFocus != 0;
        if (!hasInfo)
        {
            // Windows 11 multi-thread tabs / WorkerW can place focus on a thread different from the top-level window.
            info = new NativeMethods.GUITHREADINFO { cbSize = Marshal.SizeOf<NativeMethods.GUITHREADINFO>() };
            if (!NativeMethods.GetGUIThreadInfo(0, ref info) || info.hwndFocus == 0)
                return null;
            if (info.hwndFocus != window && NativeMethods.GetAncestor(info.hwndFocus, NativeMethods.GA_ROOT) != window)
                return null;
        }
        const uint Busy = NativeMethods.GUI_INMENUMODE | NativeMethods.GUI_POPUPMENUMODE | NativeMethods.GUI_SYSTEMMENUMODE | NativeMethods.GUI_INMOVESIZE;
        if ((info.flags & Busy) != 0)
            return null;
        if (info.hwndCaret != 0)
        {
            var visible = NativeMethods.IsWindowVisible(info.hwndCaret);
            NativeMethods.GetWindowThreadProcessId(info.hwndCaret, out var caretPid);
            var activePid = windowPid;
            if (info.hwndActive != 0)
                NativeMethods.GetWindowThreadProcessId(info.hwndActive, out activePid);
            if (IsActiveCaret(info.hwndCaret, visible, caretPid, activePid))
                return null;
        }
        return NativeMethods.ClassNameOf(info.hwndFocus);
    }

    /// <summary>True for an Explorer window, the desktop or RustyFiles in front: an open preview follows its selection.</summary>
    public static bool FileManagerInFront()
    {
        var foreground = NativeMethods.GetForegroundWindow();
        return foreground != 0 && (NativeMethods.ClassNameOf(foreground) is "CabinetWClass" or "ExploreWClass" or "Progman" or "WorkerW"
            || RustyFiles.Owns(WindowsPlatformServices.ProcessNameOf(foreground)));
    }

    /// <summary>Puts <paramref name="window"/> above the other normal windows without taking the focus from the one in front.</summary>
    public static void RaiseWithoutActivating(nint window)
    {
        if (window == 0)
            return;
        const uint Flags = NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOOWNERZORDER;
        NativeMethods.SetWindowPos(window, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0, Flags);
        NativeMethods.SetWindowPos(window, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0, Flags);
    }

    /// <summary>Other programs that open their own preview with Space (QuickLook, RustyFiles DirectLook, PowerToys Peek).</summary>
    public static string? OtherSpacePreviewName()
    {
        foreach (var (processName, displayName) in KnownSpacePreviews)
        {
            if (!IsProcessRunning(processName))
                continue;
            if (string.Equals(processName, RustyFiles.PreviewProcessName, StringComparison.OrdinalIgnoreCase) && !RustyFiles.PreviewsWithSpace())
                continue;
            return displayName;
        }
        return null;
    }

    /// <summary>Whether another Space previewer or a RustyFiles setting currently blocks or competes with Dilim's Space preview.</summary>
    public static SpacePreviewIssue? DetectSpacePreviewIssue()
    {
        var running = new List<string>();
        if (IsProcessRunning(RustyFiles.ProcessName))
            running.Add(RustyFiles.ProcessName);
        foreach (var (processName, _) in KnownSpacePreviews)
        {
            if (IsProcessRunning(processName))
                running.Add(processName);
        }
        var hasRustyFiles = running.Contains(RustyFiles.ProcessName) || running.Contains(RustyFiles.PreviewProcessName);
        return DetectSpacePreviewIssue(running, hasRustyFiles ? RustyFiles.ReadSettingsText() : null);
    }

    private static bool IsProcessRunning(string processName)
    {
        var found = System.Diagnostics.Process.GetProcessesByName(processName);
        foreach (var process in found)
            process.Dispose();
        return found.Length > 0;
    }

    /// <summary>"directlook_enabled = false" in RustyFiles' settings file.</summary>
    [GeneratedRegex(@"^\s*directlook_enabled\s*=\s*(true|false)", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    internal static partial Regex DirectLookSetting();

    /// <summary>"state_api = true" in RustyFiles' settings file.</summary>
    [GeneratedRegex(@"^\s*state_api\s*=\s*(true|false)", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    internal static partial Regex StateApiSetting();
}
