// Asks Windows whether another program holds a keyboard shortcut, so Dilim can say when its own one clashes (Orbit uses
// Ctrl + Alt + Space and Ctrl + Alt + T too). Dilim itself only listens through a low-level hook and never registers a
// shortcut, so a registration that Windows refuses means someone else has it.

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Dilim.Core.Settings;

namespace Dilim.Platform.Windows;

[SupportedOSPlatform("windows")]
internal static partial class ShortcutProbe
{
    private const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8, MOD_NOREPEAT = 0x4000;
    private const int ERROR_HOTKEY_ALREADY_REGISTERED = 1409;
    private const int ProbeId = 0x4449; // any id in 0x0000–0xBFFF; only this thread's own registrations share it

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint virtualKey);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnregisterHotKey(nint hwnd, int id);

    private static readonly object Gate = new();

    /// <summary>
    /// True when another program (or Windows) holds <paramref name="modifiers"/> + <paramref name="key"/>; false when it
    /// is free; null for a key this check doesn't know or an answer Windows didn't give. A program that only listens
    /// through a hook, as Dilim does, is not seen.
    /// </summary>
    public static bool? IsTaken(ModifierKeys modifiers, string key)
    {
        if (VirtualKey(key) is not { } vk)
            return null;
        lock (Gate)
        {
            // Registered for a moment and let go at once: nothing else can notice it.
            if (RegisterHotKey(0, ProbeId, Modifiers(modifiers) | MOD_NOREPEAT, vk))
            {
                UnregisterHotKey(0, ProbeId);
                return false;
            }
            return Marshal.GetLastPInvokeError() == ERROR_HOTKEY_ALREADY_REGISTERED ? true : null;
        }
    }

    internal static uint Modifiers(ModifierKeys modifiers) =>
        (modifiers.HasFlag(ModifierKeys.Ctrl) ? MOD_CONTROL : 0) | (modifiers.HasFlag(ModifierKeys.Alt) ? MOD_ALT : 0) |
        (modifiers.HasFlag(ModifierKeys.Shift) ? MOD_SHIFT : 0) | (modifiers.HasFlag(ModifierKeys.Meta) ? MOD_WIN : 0);

    /// <summary>
    /// The Windows virtual-key code of a key as the settings name it ("Space", "T", "F2", "NumPad3"), or null. Keys whose
    /// place depends on the keyboard layout (punctuation) are left out: their code would be a guess.
    /// </summary>
    internal static uint? VirtualKey(string? key) => key switch
    {
        null or "" => null,
        { Length: 1 } when key[0] is >= 'A' and <= 'Z' => key[0],
        { Length: 1 } when key[0] is >= '0' and <= '9' => key[0],
        _ when key.StartsWith("NumPad", StringComparison.Ordinal) && key.Length == 7 && char.IsAsciiDigit(key[6]) => 0x60u + (uint)(key[6] - '0'),
        _ when key[0] == 'F' && int.TryParse(key.AsSpan(1), out var f) && f is >= 1 and <= 24 => 0x6Fu + (uint)f,
        "Space" => 0x20,
        "Enter" => 0x0D,
        "Tab" => 0x09,
        "Escape" => 0x1B,
        "Backspace" => 0x08,
        "Insert" => 0x2D,
        "Delete" => 0x2E,
        "Home" => 0x24,
        "End" => 0x23,
        "PageUp" => 0x21,
        "PageDown" => 0x22,
        "Left" => 0x25,
        "Up" => 0x26,
        "Right" => 0x27,
        "Down" => 0x28,
        "PrintScreen" => 0x2C,
        "Pause" => 0x13,
        "ScrollLock" => 0x91,
        _ => null,
    };
}
