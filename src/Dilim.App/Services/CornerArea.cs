// The part of a screen that bottom-right cards and toasts are placed in.

using Avalonia;
using Avalonia.Platform;

namespace Dilim.App.Services;

internal static class CornerArea
{
    /// <summary>
    /// The screen's working area, less a taskbar along its bottom that hides itself: Windows leaves such a taskbar in the
    /// working area, and it would show over the bottom of a card. RustyFiles' dock puts the taskbar in this mode.
    /// </summary>
    public static PixelRect Of(Screen screen)
    {
        var area = screen.WorkingArea;
        if (OperatingSystem.IsWindows()
            && Dilim.Platform.Windows.Taskbar.TopInside(area.X, area.Y, area.Right, area.Bottom) is { } top)
            return area.WithHeight(top - area.Y);
        return area;
    }
}
