// A card in the bottom-right corner: a shortcut another program uses too (ShortcutClashes), RustyFiles' selection that
// Dilim can't see.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Dilim.App.Services;

namespace Dilim.App.Views;

/// <summary>A notice with a title, a text and, when <c>action</c> is given, one button that closes it and does it.</summary>
public partial class CornerNoticeWindow : Window
{
    private const int ScreenMargin = 12;
    private readonly Action? _act;

    /// <summary>For the XAML previewer.</summary>
    public CornerNoticeWindow() : this("", "", null, null)
    {
    }

    public CornerNoticeWindow(string title, string text, string? action, Action? act)
    {
        _act = act;
        InitializeComponent();
        TitleText.Text = title;
        BodyText.Text = text;
        ActionButton.Content = action;
        Actions.IsVisible = action is not null;
        Motion.Track(this);
        SizeChanged += (_, _) => PlaceBottomRight();
    }

    private void OnAction(object? sender, RoutedEventArgs e)
    {
        Close();
        _act?.Invoke();
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    private void PlaceBottomRight()
    {
        var screen = Screens.Primary;
        if (screen is null)
            return;
        var area = CornerArea.Of(screen);
        var width = (int)Math.Ceiling(Bounds.Width * screen.Scaling);
        var height = (int)Math.Ceiling(Bounds.Height * screen.Scaling);
        Position = new PixelPoint(area.Right - width - ScreenMargin, area.Bottom - height - ScreenMargin);
    }
}
