using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Dilim.App.ViewModels.Pages;

namespace Dilim.App.Views.Pages;

public partial class TriggersPage : UserControl
{
    private Window? _window;

    public TriggersPage() => InitializeComponent();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (TopLevel.GetTopLevel(this) is Window window)
        {
            _window = window;
            window.Activated += OnWindowActivated;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_window is not null)
        {
            _window.Activated -= OnWindowActivated;
            _window = null;
        }
        base.OnDetachedFromVisualTree(e);
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        if (DataContext is TriggersPageViewModel vm)
            vm.Flip.RefreshPreviewNotice();
    }

    /// <summary>While "Record" is on, the next key combination pressed on the button becomes the shortcut.</summary>
    private void OnRecorderKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is ToggleButton { DataContext: TriggerGestureViewModel vm } && vm.IsRecording)
            e.Handled = vm.Record(e.Key, e.KeyModifiers);
    }

    /// <summary>While "Record" is on, the next key pressed on the button flips the donut from now on.</summary>
    private void OnFlipRecorderKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is ToggleButton { DataContext: FlipOptionsViewModel vm } && vm.IsRecording)
            e.Handled = vm.Record(e.Key);
    }
}
