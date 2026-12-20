// Reads the selected files on RustyFiles' desktop cover (shell_desktop_cover = true).
//
// RustyFiles' desktop cover runs in its dock/shell process as a full-monitor, titleless WS_EX_TOOLWINDOW GPUI canvas
// and does not report desktop icon selections through its rustyfiles-state-* named pipe or UI Automation. It does,
// however, answer Ctrl + C with CF_HDROP for both mouse-clicked and keyboard-selected icons. We snapshot the user's
// clipboard, suppress Dilim's own global hook while sending Ctrl + C, read the dropped file paths, and immediately
// restore the original clipboard.

using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Dilim.Platform.Windows;

[SupportedOSPlatform("windows")]
internal static class RustyFilesDesktop
{
    private const nuint MaxSnapshotBytes = 32 * 1024 * 1024;
    private const int ClipboardOpenAttempts = 8;
    private const int WaitForCopyMs = 180;

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly Lazy<uint> HistoryFormat = new(() => NativeMethods.RegisterClipboardFormat("CanIncludeInClipboardHistory"));
    private static readonly Lazy<uint> CloudFormat = new(() => NativeMethods.RegisterClipboardFormat("CanUploadToCloudClipboard"));
    private static readonly Lazy<uint> ExcludeMonitorFormat = new(() => NativeMethods.RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing"));

    /// <summary>True when <paramref name="hwnd"/> is RustyFiles' full-monitor desktop cover window.</summary>
    public static bool IsDesktopWindow(nint hwnd)
    {
        if (hwnd == 0)
            return false;
        var root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        if (root != 0)
            hwnd = root;
        var process = WindowsPlatformServices.ProcessNameOf(hwnd);
        if (!string.Equals(process, RustyFiles.ProcessName, StringComparison.OrdinalIgnoreCase))
            return false;
        var title = NativeMethods.WindowTextOf(hwnd);
        var exStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
        if (!NativeMethods.GetWindowRect(hwnd, out var rect))
            return false;
        var monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (monitor == 0)
            return false;
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(monitor, ref info))
            return false;
        return LooksLikeDesktopCover(process, title, exStyle, rect.Width, rect.Height, info.rcMonitor.Width, info.rcMonitor.Height);
    }

    internal static bool LooksLikeDesktopCover(string? processName, string title, int exStyle, int width, int height, int monitorWidth, int monitorHeight) =>
        string.Equals(processName, RustyFiles.ProcessName, StringComparison.OrdinalIgnoreCase)
        && string.IsNullOrEmpty(title)
        && (exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0
        && monitorWidth > 0 && monitorHeight > 0
        && width >= monitorWidth * 9 / 10
        && height >= monitorHeight * 9 / 10;

    /// <summary>
    /// Reads the files currently selected on RustyFiles' desktop cover while preserving the user's clipboard.
    /// <paramref name="setInjecting"/> brackets the synthetic Ctrl + C so Dilim's own global hook ignores it.
    /// </summary>
    public static IReadOnlyList<string> ReadSelection(nint desktopWindow, Action<bool> setInjecting)
    {
        if (desktopWindow == 0 || NativeMethods.GetForegroundWindow() != desktopWindow)
            return [];
        if (!Gate.Wait(250))
            return [];
        try
        {
            if (NativeMethods.GetForegroundWindow() != desktopWindow)
                return [];
            var snapshot = CaptureClipboard();
            var seqBefore = NativeMethods.GetClipboardSequenceNumber();
            setInjecting(true);
            try
            {
                SendCtrlC();
                Thread.Sleep(25);
            }
            finally
            {
                setInjecting(false);
            }

            // Wait briefly for RustyFiles to write CF_HDROP; if nothing is selected it leaves the clipboard untouched.
            var deadline = Environment.TickCount64 + WaitForCopyMs;
            var changed = false;
            while (Environment.TickCount64 < deadline)
            {
                if (NativeMethods.GetClipboardSequenceNumber() != seqBefore)
                {
                    changed = true;
                    if (NativeMethods.IsClipboardFormatAvailable(NativeMethods.CF_HDROP))
                    {
                        Thread.Sleep(15);
                        break;
                    }
                }
                Thread.Sleep(10);
            }
            if (!changed)
                return [];

            return ReadDropAndRestore(snapshot);
        }
        finally
        {
            Gate.Release();
        }
    }

    internal static bool IsSafeHGlobalFormat(uint format) => format switch
    {
        // Standard HGLOBAL memory formats (CF_TEXT, CF_OEMTEXT, CF_DIB, CF_UNICODETEXT, CF_HDROP, CF_LOCALE, CF_DIBV5).
        1 or 7 or 8 or 13 or 15 or 16 or 17 => true,
        // Registered application formats (>= 0xC000) store HGLOBAL data blocks (HTML, RTF, PNG, Shell formats…).
        >= 0xC000 and <= 0xFFFF => true,
        _ => false,
    };

    private static List<(uint Format, byte[] Data)>? CaptureClipboard()
    {
        if (!TryOpenClipboard())
            return null;
        try
        {
            var entries = new List<(uint Format, byte[] Data)>();
            uint format = 0;
            while ((format = NativeMethods.EnumClipboardFormats(format)) != 0)
            {
                if (!IsSafeHGlobalFormat(format) || IsHistoryControlFormat(format))
                    continue;
                var handle = NativeMethods.GetClipboardData(format);
                if (handle == 0)
                    continue;
                var size = NativeMethods.GlobalSize(handle);
                if (size == 0 || size > MaxSnapshotBytes)
                    continue;
                var pointer = NativeMethods.GlobalLock(handle);
                if (pointer == 0)
                    continue;
                try
                {
                    var copy = new byte[(int)size];
                    Marshal.Copy(pointer, copy, 0, copy.Length);
                    entries.Add((format, copy));
                }
                finally
                {
                    NativeMethods.GlobalUnlock(handle);
                }
            }
            return entries;
        }
        finally
        {
            NativeMethods.CloseClipboard();
        }
    }

    private static IReadOnlyList<string> ReadDropAndRestore(List<(uint Format, byte[] Data)>? snapshot)
    {
        if (!TryOpenClipboard())
            return [];
        try
        {
            var paths = ReadDropPaths();
            if (snapshot is not null)
                RestoreClipboard(snapshot);
            return paths;
        }
        finally
        {
            NativeMethods.CloseClipboard();
        }
    }

    private static List<string> ReadDropPaths()
    {
        var paths = new List<string>();
        var hDrop = NativeMethods.GetClipboardData(NativeMethods.CF_HDROP);
        if (hDrop == 0)
            return paths;
        var count = NativeMethods.DragQueryFile(hDrop, uint.MaxValue, null, 0);
        for (uint i = 0; i < count; i++)
        {
            var length = NativeMethods.DragQueryFile(hDrop, i, null, 0);
            if (length == 0 || length > 32_767)
                continue;
            var buffer = new char[length + 1];
            var copied = NativeMethods.DragQueryFile(hDrop, i, buffer, (uint)buffer.Length);
            if (copied > 0)
            {
                var path = new string(buffer, 0, (int)copied);
                if (File.Exists(path) || Directory.Exists(path))
                    paths.Add(path);
            }
        }
        return paths;
    }

    private static void RestoreClipboard(List<(uint Format, byte[] Data)> snapshot)
    {
        if (!NativeMethods.EmptyClipboard())
            return;
        if (snapshot.Count == 0)
            return;
        foreach (var (format, data) in snapshot)
            PutHGlobal(format, data);
        // Keep the restored entry from creating a duplicate item in Windows Clipboard History.
        byte[] zeroDword = [0, 0, 0, 0];
        if (HistoryFormat.Value != 0) PutHGlobal(HistoryFormat.Value, zeroDword);
        if (CloudFormat.Value != 0) PutHGlobal(CloudFormat.Value, zeroDword);
    }

    private static void PutHGlobal(uint format, byte[] data)
    {
        var handle = NativeMethods.GlobalAlloc(NativeMethods.GMEM_MOVEABLE, (nuint)data.Length);
        if (handle == 0)
            return;
        var pointer = NativeMethods.GlobalLock(handle);
        if (pointer == 0)
        {
            NativeMethods.GlobalFree(handle);
            return;
        }
        try
        {
            Marshal.Copy(data, 0, pointer, data.Length);
        }
        finally
        {
            NativeMethods.GlobalUnlock(handle);
        }
        if (NativeMethods.SetClipboardData(format, handle) == 0)
            NativeMethods.GlobalFree(handle);
    }

    private static bool IsHistoryControlFormat(uint format) =>
        format != 0 && (format == HistoryFormat.Value || format == CloudFormat.Value || format == ExcludeMonitorFormat.Value);

    private static bool TryOpenClipboard()
    {
        for (var i = 0; i < ClipboardOpenAttempts; i++)
        {
            if (NativeMethods.OpenClipboard(0))
                return true;
            Thread.Sleep(10);
        }
        return false;
    }

    private static void SendCtrlC()
    {
        var inputs = new List<NativeMethods.INPUT>(8);
        static NativeMethods.INPUT Key(ushort vk, bool up) => new()
        {
            type = NativeMethods.INPUT_KEYBOARD,
            U = new NativeMethods.INPUTUNION { ki = new NativeMethods.KEYBDINPUT { wVk = vk, dwFlags = up ? NativeMethods.KEYEVENTF_KEYUP : 0 } },
        };

        var ctrlHeld = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0;
        if ((NativeMethods.GetAsyncKeyState(NativeMethods.VK_MENU) & 0x8000) != 0) inputs.Add(Key(NativeMethods.VK_MENU, up: true));
        if ((NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0) inputs.Add(Key(NativeMethods.VK_SHIFT, up: true));
        if ((NativeMethods.GetAsyncKeyState(NativeMethods.VK_LWIN) & 0x8000) != 0) inputs.Add(Key(NativeMethods.VK_LWIN, up: true));
        if ((NativeMethods.GetAsyncKeyState(NativeMethods.VK_RWIN) & 0x8000) != 0) inputs.Add(Key(NativeMethods.VK_RWIN, up: true));

        if (!ctrlHeld) inputs.Add(Key(NativeMethods.VK_CONTROL, up: false));
        inputs.Add(Key(NativeMethods.VK_C, up: false));
        inputs.Add(Key(NativeMethods.VK_C, up: true));
        if (!ctrlHeld) inputs.Add(Key(NativeMethods.VK_CONTROL, up: true));

        var array = inputs.ToArray();
        NativeMethods.SendInput((uint)array.Length, array, Marshal.SizeOf<NativeMethods.INPUT>());
    }
}
