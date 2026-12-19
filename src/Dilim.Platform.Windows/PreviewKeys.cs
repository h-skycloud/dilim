// When the Space key means "preview the selected file": the list of files of an Explorer window, the desktop or
// RustyFiles has the keyboard focus, and nothing is being typed (a rename box, the search box, the address bar, a menu).

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace Dilim.Platform.Windows;

[SupportedOSPlatform("windows")]
public static partial class PreviewKeys
{
    /// <summary>The list of files: DirectUIHWND in a folder window, SysListView32 on the desktop and in old dialogs.</summary>
    private static readonly HashSet<string> ListClasses = new(StringComparer.Ordinal) { "DirectUIHWND", "SysListView32", "SHELLDLL_DefView" };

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
        if (NativeMethods.ClassNameOf(foreground) is not ("CabinetWClass" or "ExploreWClass" or "Progman" or "WorkerW"))
            return false;
        return FocusedClass(foreground) is { } focused && ListClasses.Contains(focused);
    }

    /// <summary>The class of the control that has the focus in <paramref name="window"/>'s thread; null while text is edited or a menu is open.</summary>
    private static string? FocusedClass(nint window)
    {
        var info = new NativeMethods.GUITHREADINFO { cbSize = Marshal.SizeOf<NativeMethods.GUITHREADINFO>() };
        var thread = NativeMethods.GetWindowThreadProcessId(window, out _);
        if (!NativeMethods.GetGUIThreadInfo(thread, ref info))
            return null;
        const uint Busy = NativeMethods.GUI_INMENUMODE | NativeMethods.GUI_POPUPMENUMODE | NativeMethods.GUI_SYSTEMMENUMODE | NativeMethods.GUI_INMOVESIZE;
        if ((info.flags & Busy) != 0 || info.hwndCaret != 0 || info.hwndFocus == 0)
            return null;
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

    /// <summary>Other programs that open their own preview with Space (their process names).</summary>
    public static bool IsQuickLookRunning()
    {
        var found = System.Diagnostics.Process.GetProcessesByName("QuickLook");
        foreach (var process in found)
            process.Dispose();
        return found.Length > 0;
    }

    /// <summary>"directlook_enabled = false" in RustyFiles' settings file.</summary>
    [GeneratedRegex(@"^\s*directlook_enabled\s*=\s*(true|false)", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    internal static partial Regex DirectLookSetting();
}
