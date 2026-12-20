// RustyFiles (github.com/gelenmedya/rustyfiles), a file manager that can stand in for Explorer: it can catch Explorer's
// folder windows, cover the desktop and run a dock. Its windows don't answer Shell.Application, so the selection
// shortcut can't read them the Explorer way. With its Settings › Advanced › "Let scripts read the open folders" on, it
// answers a named pipe with its open windows, their tabs, each tab's folder and selection (JSON, read-only, only for
// the same user), and that is how Dilim reads them. Dragging files out of it reaches the donut like a drag from Explorer.

using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;

namespace Dilim.Platform.Windows;

/// <summary>What the foreground RustyFiles window shows, as far as the selection shortcut needs it.</summary>
/// <param name="Readable">False when RustyFiles doesn't answer: the setting is off, or it is too old to have it.</param>
/// <param name="Folder">The folder open in the active tab (its active pane), or null for Home, the Recycle Bin, a tag…</param>
/// <param name="Selection">The selected items of that pane.</param>
/// <param name="Cursor">The focused (cursor) item of that pane, even when Escape cleared <paramref name="Selection"/>.</param>
public sealed record RustyFilesView(bool Readable, string? Folder, IReadOnlyList<string> Selection, string? Cursor = null)
{
    public static readonly RustyFilesView Unreadable = new(false, null, []);
}

[SupportedOSPlatform("windows")]
public static class RustyFiles
{
    /// <summary>The process of every RustyFiles window: folders, the dock, the desktop it covers.</summary>
    public const string ProcessName = "rustyfiles";

    /// <summary>
    /// RustyFiles' preview of the selected item. RustyFiles takes Ctrl + Alt for AltGr (Turkish Q: AltGr + Q is @), so
    /// Ctrl + Alt + Space is Space to it and opens this preview, which comes to the front before Dilim looks.
    /// </summary>
    public const string PreviewProcessName = "directlook";

    /// <summary>True for a window of RustyFiles or of its preview.</summary>
    public static bool Owns(string? processName) =>
        string.Equals(processName, ProcessName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(processName, PreviewProcessName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True while Space in RustyFiles opens its own preview (Settings › DirectLook, on unless the user turned it off):
    /// Dilim leaves the key to it then. Read from its settings file, which is small and changes rarely.
    /// </summary>
    public static bool PreviewsWithSpace() =>
        ReadSettingsText() is not { } settings || PreviewsWithSpace(settings);

    internal static bool PreviewsWithSpace(string settings) =>
        PreviewKeys.DirectLookSetting().Match(settings) is not { Success: true } match
        || match.Groups[1].Value.Equals("true", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when RustyFiles' "Let scripts read the open folders" (<c>state_api</c>) setting is on.</summary>
    internal static bool StateApiEnabled(string settings) =>
        PreviewKeys.StateApiSetting().Match(settings) is { Success: true } match
        && match.Groups[1].Value.Equals("true", StringComparison.OrdinalIgnoreCase);

    /// <summary>Contents of RustyFiles' <c>settings.toml</c>, or null when missing or unreadable.</summary>
    internal static string? ReadSettingsText()
    {
        try
        {
            var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "rustyfiles", "settings.toml");
            return File.Exists(file) ? File.ReadAllText(file) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// RustyFiles' answer waits for its interface thread (at most 2 s on its side); a file manager that takes longer
    /// than this is treated as not answering, so the shortcut never hangs.
    /// </summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(1500);

    /// <summary>What the RustyFiles window in front shows; <see cref="RustyFilesView.Unreadable"/> when it doesn't say.</summary>
    public static RustyFilesView Read()
    {
        if (FindPipe() is not { } pipe)
            return RustyFilesView.Unreadable;
        return Ask(pipe, Timeout) is { } answer ? Parse(answer) : RustyFilesView.Unreadable;
    }

    /// <summary>
    /// RustyFiles' pipe for this user and session: "rustyfiles-state-{user name in lower case}-{session}". Looked up
    /// among the open pipes, as its lower case of a name with İ or other letters outside ASCII may not be ours.
    /// </summary>
    internal static string? FindPipe()
    {
        var session = Process.GetCurrentProcess().SessionId;
        var user = (Environment.GetEnvironmentVariable("USERNAME") ?? Environment.UserName).ToLowerInvariant();
        var expected = $"rustyfiles-state-{user}-{session}";
        string? other = null;
        try
        {
            foreach (var path in Directory.EnumerateFiles(@"\\.\pipe\"))
            {
                var name = Path.GetFileName(path);
                if (name.Equals(expected, StringComparison.OrdinalIgnoreCase))
                    return name;
                if (name.StartsWith("rustyfiles-state-", StringComparison.OrdinalIgnoreCase) && name.EndsWith("-" + session, StringComparison.Ordinal))
                    other ??= name;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
        return other;
    }

    /// <summary>
    /// Connects to <paramref name="pipeName"/> and reads what it writes before closing (RustyFiles writes one JSON text
    /// per connection and reads nothing). Null when it can't be reached or doesn't finish within <paramref name="timeout"/>.
    /// </summary>
    internal static string? Ask(string pipeName, TimeSpan timeout)
    {
        var reading = Task.Run(() =>
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.In);
            client.Connect((int)timeout.TotalMilliseconds);
            using var reader = new StreamReader(client, Encoding.UTF8);
            return reader.ReadToEnd();
        });
        try
        {
            return reading.Wait(timeout) ? reading.Result : null;
        }
        catch (AggregateException ex) when (ex.InnerException is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The active tab of the active window in RustyFiles' answer:
    /// <c>{"version":1,"windows":[{"active":true,"active_tab":0,"tabs":[{"path":"C:\\x","kind":"folder","selection":["C:\\x\\a.txt"]}]}]}</c>.
    /// A tab in two panes gives its active one as <c>path</c> / <c>selection</c>. <c>{"version":1,"enabled":false}</c>
    /// is the answer while the setting is off.
    /// </summary>
    internal static RustyFilesView Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            // {"version":1,"error":"rustyfiles did not answer"}: on, but busy or closing; not a reason to point at the setting.
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out _))
                return new RustyFilesView(true, null, []);
            if (root.ValueKind != JsonValueKind.Object
                || root.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False
                || !root.TryGetProperty("windows", out var windows) || windows.ValueKind != JsonValueKind.Array)
                return RustyFilesView.Unreadable;

            // The window in front; with a single window, that one (focus may have moved to Dilim's own).
            JsonElement? window = null;
            foreach (var candidate in windows.EnumerateArray())
                if (candidate.TryGetProperty("active", out var active) && active.ValueKind == JsonValueKind.True)
                    window = candidate;
            if (window is null && windows.GetArrayLength() == 1)
                window = windows[0];
            if (window is not { } shown
                || !shown.TryGetProperty("tabs", out var tabs) || tabs.ValueKind != JsonValueKind.Array || tabs.GetArrayLength() == 0)
                return new RustyFilesView(true, null, []);

            var index = shown.TryGetProperty("active_tab", out var at) && at.TryGetInt32(out var i) && i >= 0 && i < tabs.GetArrayLength() ? i : 0;
            var tab = tabs[index];
            var folder = tab.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String && kind.GetString() == "folder"
                         && tab.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String
                ? path.GetString()
                : null;
            var selection = new List<string>();
            if (tab.TryGetProperty("selection", out var selected) && selected.ValueKind == JsonValueKind.Array)
                foreach (var item in selected.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } file)
                        selection.Add(file);
            var cursor = tab.TryGetProperty("cursor", out var focused) && focused.ValueKind == JsonValueKind.String && focused.GetString() is { Length: > 0 } current
                ? current
                : null;
            return new RustyFilesView(true, folder, selection, cursor);
        }
        catch (JsonException)
        {
            return RustyFilesView.Unreadable;
        }
    }
}
