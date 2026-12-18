// Bottom-right card saying Dilim runs as administrator, with the restart that fixes it (ElevationService).

using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Dilim.App.Services;

namespace Dilim.App.Views;

/// <summary>One-time notice for an elevated Dilim. "Restart" starts it again through Explorer and quits this one.</summary>
public partial class ElevationNoticeWindow : Window
{
    private const int ScreenMargin = 12;
    private readonly ElevationService? _elevation;

    /// <summary>For the XAML previewer.</summary>
    public ElevationNoticeWindow() : this(null)
    {
    }

    public ElevationNoticeWindow(ElevationService? elevation)
    {
        _elevation = elevation;
        InitializeComponent();
        Motion.Track(this);
        SizeChanged += (_, _) => PlaceBottomRight();
    }

    private void OnRestart(object? sender, RoutedEventArgs e)
    {
        if (_elevation is null)
            return;
        if (_elevation.RestartWithoutAdministratorRights())
            Close();
        else
            FailedText.IsVisible = true;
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
