// Where the Windows taskbar lies when it hides itself. Windows then leaves it in the screen's working area, so a card
// placed in the working area's bottom-right corner goes under the taskbar whenever it shows. RustyFiles' dock puts the
// taskbar in this mode.

using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Dilim.Platform.Windows;

[SupportedOSPlatform("windows")]
public static partial class Taskbar
{
    private const uint ABM_GETTASKBARPOS = 5;
    private const uint ABE_BOTTOM = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AppBarData
    {
        public uint cbSize;
        public nint hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public Rect rc;
        public nint lParam;
    }

    [LibraryImport("shell32.dll")]
    private static partial nuint SHAppBarMessage(uint message, ref AppBarData data);

    /// <summary>
    /// The top of the taskbar, in screen pixels, when it lies along the bottom of the area from (left, top) to
    /// (right, bottom) and inside it, as a self-hiding taskbar does; null when it is elsewhere or outside the area.
    /// </summary>
    public static int? TopInside(int left, int top, int right, int bottom)
    {
        var data = new AppBarData { cbSize = (uint)Marshal.SizeOf<AppBarData>() };
        if (SHAppBarMessage(ABM_GETTASKBARPOS, ref data) == 0 || data.uEdge != ABE_BOTTOM)
            return null;
        return Inside(data.rc.Left, data.rc.Top, data.rc.Right, left, top, right, bottom);
    }

    /// <summary>The taskbar's top when its span overlaps the area and its top lies strictly inside the area.</summary>
    internal static int? Inside(int barLeft, int barTop, int barRight, int left, int top, int right, int bottom) =>
        barRight > left && barLeft < right && barTop > top && barTop < bottom ? barTop : null;
}
