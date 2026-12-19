// What every viewer of the preview window is: a control that fills the window, with the size it would like, a line of
// details for the header ("24 pages") and the buttons it adds there.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace Dilim.App.Views.Preview;

public abstract class PreviewPane : Panel, IDisposable
{
    private string _details = "";

    /// <summary>The size the content would like to have, in the window's units; the window limits it to the screen.</summary>
    public Size Wanted { get; protected init; } = new(900, 680);

    /// <summary>True when the window should keep the proportions of <see cref="Wanted"/> (a picture, a video).</summary>
    public bool KeepsProportions { get; protected init; }

    /// <summary>What the header says after the size of the file ("6000 × 4000", "24 pages").</summary>
    public string Details
    {
        get => _details;
        protected set
        {
            if (_details == value) return;
            _details = value;
            DetailsChanged?.Invoke();
        }
    }

    public event Action? DetailsChanged;

    /// <summary>Controls for the header, right of the title.</summary>
    public virtual IReadOnlyList<Control> Tools => [];

    /// <summary>A key pressed while the preview itself has the focus. True when the viewer used it.</summary>
    public virtual bool HandleKey(Key key, KeyModifiers modifiers) => false;

    /// <summary>Ends when what the pane shows first is completely on screen (tests).</summary>
    internal virtual Task Settled => Task.CompletedTask;

    /// <summary>The window is going away or shows another file: stop playing, free the file.</summary>
    public virtual void Dispose()
    {
        GC.SuppressFinalize(this);
    }

    protected static Geometry? Icon(string name) =>
        Application.Current?.TryFindResource("Icon." + name, out var value) == true ? value as Geometry : null;

    /// <summary>A round button with an icon for the header or a player.</summary>
    internal static Button IconButton(string icon, string? tip, Action click, double size = 16)
    {
        var button = new Button { Content = new PathIcon { Data = Icon(icon), Width = size, Height = size }, Focusable = false };
        button.Classes.Add("transport");
        if (tip is not null)
        {
            ToolTip.SetTip(button, tip);
            Avalonia.Automation.AutomationProperties.SetName(button, tip); // for screen readers
        }
        button.Click += (_, _) => click();
        return button;
    }
}
