// Bottom-right card saying another program registered one of Dilim's keyboard shortcuts (ShortcutClashes).

using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Dilim.App.Services;

namespace Dilim.App.Views;

/// <summary>One-time notice for a shared keyboard shortcut. "Change shortcut" opens the Shortcuts page.</summary>
public partial class ShortcutClashNoticeWindow : Window
{
    private const int ScreenMargin = 12;
    private readonly Action? _change;

    /// <summary>For the XAML previewer.</summary>
    public ShortcutClashNoticeWindow() : this("", null)
    {
    }

    public ShortcutClashNoticeWindow(string text, Action? change)
    {
        _change = change;
        InitializeComponent();
        BodyText.Text = text;
        Motion.Track(this);
        SizeChanged += (_, _) => PlaceBottomRight();
    }

    private void OnChange(object? sender, RoutedEventArgs e)
    {
        Close();
        _change?.Invoke();
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    private void PlaceBottomRight()
    {
        var screen = Screens.Primary;
        if (screen is null)
            return;
        var area = screen.WorkingArea;
        var width = (int)Math.Ceiling(Bounds.Width * screen.Scaling);
        var height = (int)Math.Ceiling(Bounds.Height * screen.Scaling);
        Position = new PixelPoint(area.Right - width - ScreenMargin, area.Bottom - height - ScreenMargin);
    }
}
