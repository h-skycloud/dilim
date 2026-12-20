// Decides from the global key events what the preview should do: Space opens or closes it, holding Space shows it only
// while the key is down, the arrow keys move to another file, Enter opened the file, Escape closes. Pure logic on the
// hook thread (no UI, no platform calls); whether a list of files has the focus is checked afterwards.

using Dilim.Core.Settings;

namespace Dilim.App.Services.Triggers;

public enum PreviewKeyAction
{
    /// <summary>Space: open the preview of the selected file, or close the open one.</summary>
    Toggle,

    /// <summary>Space was held to peek and is released now: close the preview it opened.</summary>
    PeekEnded,

    /// <summary>The selection in the file manager may have changed: show the selected file.</summary>
    SelectionMoved,

    /// <summary>Enter: the file manager opens the file itself, so the preview closes.</summary>
    FileOpened,

    /// <summary>Escape.</summary>
    Close,
}

public sealed class PreviewKeyDetector
{
    /// <summary>
    /// Typing a name selects the file it starts with, and a name may have a space in it: Space this soon after another
    /// character belongs to the name.
    /// </summary>
    internal const long TypingPause = 900;

    /// <summary>Held at least this long, Space shows the preview only until it is released.</summary>
    internal const long PeekTime = 650;

    /// <summary>
    /// OS key-repeat events arrive far faster than this while Space is actually held. A larger gap means a KeyUp was
    /// missed (e.g. focus moved to an elevated window) and the next Space press must not be dropped as a repeat.
    /// </summary>
    internal const long StaleSpaceHold = 1500;

    private long _lastTyped = long.MinValue / 2;
    private long _spaceSince;
    private long _lastSpaceDown = long.MinValue / 2;
    private bool _spaceDown, _spaceToggled;
    private volatile bool _spaceEnabled = true;
    private volatile bool _previewOpen;

    /// <summary>The setting "Space previews the selected file".</summary>
    public bool SpaceEnabled { get => _spaceEnabled; set => _spaceEnabled = value; }

    /// <summary>A preview is open: the other keys count too.</summary>
    public bool PreviewOpen { get => _previewOpen; set => _previewOpen = value; }

    /// <summary>Raised on the thread that reports the keys.</summary>
    public event Action<PreviewKeyAction>? Triggered;

    /// <summary>A key went down (or repeats). <paramref name="key"/> is its name without "Vc": "Space", "A", "Left".</summary>
    public void Down(string key, ModifierKeys modifiers, long now)
    {
        if (key == "Space")
        {
            if (_spaceDown && now - _lastSpaceDown <= StaleSpaceHold)
            {
                _lastSpaceDown = now;
                return; // a held key repeats
            }
            _spaceDown = true;
            _lastSpaceDown = now;
            _spaceToggled = false;
            if (modifiers != ModifierKeys.None)
                return;
            if (now - _lastTyped < TypingPause)
            {
                _lastTyped = now;
                return;
            }
            if (!SpaceEnabled && !PreviewOpen)
                return;
            _spaceToggled = true;
            _spaceSince = now;
            Triggered?.Invoke(PreviewKeyAction.Toggle);
            return;
        }
        if (IsModifier(key))
            return;
        var typed = key.Length == 1 || key is "Minus" or "Period" or "Comma" or "Underscore";
        if (typed && (modifiers & ~ModifierKeys.Shift) == ModifierKeys.None)
            _lastTyped = now;
        if (!PreviewOpen || (modifiers & (ModifierKeys.Alt | ModifierKeys.Meta)) != ModifierKeys.None)
            return;
        switch (key)
        {
            case "Escape":
                Triggered?.Invoke(PreviewKeyAction.Close);
                break;
            case "Enter" or "NumPadEnter":
                Triggered?.Invoke(PreviewKeyAction.FileOpened);
                break;
            case "Up" or "Down" or "Left" or "Right" or "PageUp" or "PageDown" or "Home" or "End":
                Triggered?.Invoke(PreviewKeyAction.SelectionMoved);
                break;
            default:
                if (typed && (modifiers & ~ModifierKeys.Shift) == ModifierKeys.None)
                    Triggered?.Invoke(PreviewKeyAction.SelectionMoved);
                break;
        }
    }

    public void Up(string key, long now)
    {
        if (key != "Space")
            return;
        _spaceDown = false;
        if (_spaceToggled && PreviewOpen && now - _spaceSince >= PeekTime)
            Triggered?.Invoke(PreviewKeyAction.PeekEnded);
        _spaceToggled = false;
    }

    /// <summary>A mouse button was released: a click may have selected another file.</summary>
    public void Clicked()
    {
        if (PreviewOpen)
            Triggered?.Invoke(PreviewKeyAction.SelectionMoved);
    }

    private static bool IsModifier(string key) => key is "LeftShift" or "RightShift" or "LeftControl" or "RightControl"
        or "LeftAlt" or "RightAlt" or "LeftMeta" or "RightMeta" or "CapsLock";
}
