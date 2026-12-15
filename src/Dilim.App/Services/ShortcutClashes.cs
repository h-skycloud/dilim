// Keyboard shortcuts of Dilim that another program has registered too (Orbit takes Ctrl + Alt + Space and Ctrl + Alt + T),
// and a free one to use instead. Pressing a shared shortcut works in both programs: Dilim's hook only listens.

using Dilim.Core.Settings;

namespace Dilim.App.Services;

/// <summary>Finds clashing keyboard shortcuts and suggests free ones.</summary>
public static class ShortcutClashes
{
    /// <summary>
    /// The modifier sets tried, in order, for another shortcut with the same key. Each holds Ctrl or Alt, so the key
    /// alone never types a character in the program the user works in.
    /// </summary>
    private static readonly ModifierKeys[] Alternatives =
    [
        ModifierKeys.Ctrl | ModifierKeys.Alt | ModifierKeys.Shift,
        ModifierKeys.Ctrl | ModifierKeys.Shift,
        ModifierKeys.Alt | ModifierKeys.Shift,
        ModifierKeys.Ctrl | ModifierKeys.Alt,
        ModifierKeys.Ctrl | ModifierKeys.Meta,
    ];

    /// <summary>
    /// True for an enabled keyboard shortcut that <paramref name="taken"/> says another program holds (null, "can't
    /// tell", counts as free).
    /// </summary>
    public static bool Clashes(TriggerGesture gesture, Func<ModifierKeys, string, bool?> taken) =>
        gesture is { Enabled: true, Kind: TriggerKind.KeyChord, Key: { Length: > 0 } key } && taken(gesture.Modifiers, key) == true;

    /// <summary>The enabled keyboard shortcuts among <paramref name="gestures"/> that clash.</summary>
    public static IReadOnlyList<TriggerGesture> Find(IEnumerable<TriggerGesture> gestures, Func<ModifierKeys, string, bool?> taken) =>
        [.. gestures.Where(g => Clashes(g, taken))];

    /// <summary>
    /// Modifiers that make <paramref name="gesture"/>'s key free: not held by another program (<paramref name="taken"/>
    /// answers false) and not one of Dilim's other keyboard shortcuts. Null when none is.
    /// </summary>
    public static ModifierKeys? Suggest(TriggerGesture gesture, IEnumerable<TriggerGesture> all, Func<ModifierKeys, string, bool?> taken)
    {
        if (gesture.Key is not { Length: > 0 } key)
            return null;
        var own = all.Where(g => !ReferenceEquals(g, gesture) && g.Kind == TriggerKind.KeyChord && g.Enabled)
            .Where(g => string.Equals(g.Key, key, StringComparison.OrdinalIgnoreCase))
            .Select(g => g.Modifiers)
            .ToHashSet();
        foreach (var modifiers in Alternatives)
        {
            if (modifiers == gesture.Modifiers || own.Contains(modifiers))
                continue;
            if (OperatingSystem.IsMacOS() && modifiers.HasFlag(ModifierKeys.Meta))
                continue;
            if (taken(modifiers, key) == false)
                return modifiers;
        }
        return null;
    }

    /// <summary>"Ctrl + Alt + Space" for a keyboard shortcut.</summary>
    public static string Describe(ModifierKeys modifiers, string key) =>
        modifiers == ModifierKeys.None ? KeyNames.Display(key) : $"{GestureText.Modifiers(modifiers)} + {KeyNames.Display(key)}";
}
