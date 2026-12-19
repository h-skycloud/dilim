// Command line options:
//   Dilim.exe                          open the main window
//   Dilim.exe --background             start in the tray only (used by "start with Windows")
//   Dilim.exe --whats-new              with --background: show this version's "What's new" slides anyway, if they
//                                      are due (the installer after an update the user started)
//   Dilim.exe --settings               open the main window
//   Dilim.exe --convert a b ...        open the donut for these files (Explorer context menu / Send To)
//   Dilim.exe --preview a b ...        show these files in the preview window (for other file managers and scripts)
//   Dilim.exe --convert-list <file>    same, with one path per line in a UTF-8 file (Windows 11 Explorer menu, for
//                                      selections too long for a command line); the app deletes the file afterwards
// Used by the installer (src/Dilim.Setup, Installer.LaunchArguments):
//   Dilim.exe --install-engines=a,b    download these engine packages (EngineDownloads ids) in the engine window;
//                                      an empty list means the user chose none, so the first-run choice is skipped
//   Dilim.exe --start-with-windows=on|off, --context-menu=on|off
//                                      set the matching options on the General page
//   Dilim.exe --language=ko            the language picked in Setup (one of LocalizationService.Languages)
//   Dilim.exe --quit                   ask a running Dilim to exit, and wait until it has (no window otherwise)
//   Dilim.exe --uninstall-cleanup      quit Dilim, then remove what it registered for this user (UninstallCleanup)

using System.Text;

namespace Dilim.App.Services;

/// <summary>Parsed command line.</summary>
/// <param name="ListFile">The <c>--convert-list</c> file, if any (see <see cref="DeleteListFile"/>).</param>
/// <param name="InstallEngines">Engine packages chosen in the installer; null when the option is absent.</param>
/// <param name="StartWithWindows">Value of <c>--start-with-windows</c>; null when absent.</param>
/// <param name="ContextMenu">Value of <c>--context-menu</c>; null when absent.</param>
/// <param name="Language">Value of <c>--language</c>; null when absent.</param>
/// <param name="PreviewFiles">Files after <c>--preview</c>; null when there are none.</param>
/// <param name="WhatsNew"><c>--whats-new</c>: due slides show even when starting in the background.</param>
public sealed record CommandLine(
    bool Background,
    bool ShowSettings,
    IReadOnlyList<string> ConvertFiles,
    string? ListFile = null,
    bool Quit = false,
    bool UninstallCleanup = false,
    IReadOnlyList<string>? InstallEngines = null,
    bool? StartWithWindows = null,
    bool? ContextMenu = null,
    string? Language = null,
    bool WhatsNew = false,
    IReadOnlyList<string>? PreviewFiles = null)
{
    /// <summary>File name prefix of list files written by DilimExplorerMenu.dll (LIST_PREFIX there) into %TEMP%.</summary>
    public const string ListFilePrefix = "Dilim-convert-";

    public static CommandLine Parse(IReadOnlyList<string> args)
    {
        var background = false;
        var settings = false;
        var files = new List<string>();
        string? listFile = null;
        List<string>? collecting = null;
        var previews = new List<string>();
        var expectList = false;
        var quit = false;
        var cleanup = false;
        List<string>? engines = null;
        bool? startWithWindows = null;
        bool? contextMenu = null;
        string? language = null;
        var whatsNew = false;

        foreach (var arg in args)
        {
            if (expectList)
            {
                expectList = false;
                listFile = arg;
                files.AddRange(ReadListFile(arg).Where(Exists).Select(Path.GetFullPath));
                continue;
            }
            var (name, value) = SplitOption(arg);
            switch (name)
            {
                case "--install-engines" when value is not null:
                    engines = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(id => id.ToLowerInvariant()).Distinct().ToList();
                    break;
                case "--start-with-windows" or "--start-with-system" when OnOff(value) is { } on:
                    startWithWindows = on;
                    break;
                case "--context-menu" when OnOff(value) is { } on:
                    contextMenu = on;
                    break;
                case "--language" when !string.IsNullOrWhiteSpace(value):
                    language = value.Trim();
                    break;
                case "--quit":
                    quit = true;
                    break;
                case "--uninstall-cleanup":
                    cleanup = true;
                    break;
                case "--background":
                    background = true;
                    break;
                case "--whats-new":
                    whatsNew = true;
                    break;
                case "--settings":
                    settings = true;
                    break;
                case "--convert":
                    collecting = files;
                    break;
                case "--preview":
                    collecting = previews;
                    break;
                case "--convert-list":
                    expectList = true;
                    break;
                default:
                    // Ignore anything unknown that isn't a file (e.g. options of a newer version).
                    if (collecting is not null && !arg.StartsWith("--", StringComparison.Ordinal) && Exists(arg))
                        collecting.Add(Path.GetFullPath(arg));
                    break;
            }
        }
        return new CommandLine(background, settings, files, listFile, quit, cleanup, engines, startWithWindows, contextMenu, language, whatsNew,
            previews.Count > 0 ? previews : null);
    }

    /// <summary>"--Name=Value" → ("--name", "Value"); "--name" → ("--name", null).</summary>
    private static (string Name, string? Value) SplitOption(string arg)
    {
        var equals = arg.StartsWith("--", StringComparison.Ordinal) ? arg.IndexOf('=') : -1;
        return equals < 0 ? (arg.ToLowerInvariant(), null) : (arg[..equals].ToLowerInvariant(), arg[(equals + 1)..]);
    }

    private static bool? OnOff(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "on" or "1" or "true" or "yes" => true,
        "off" or "0" or "false" or "no" => false,
        _ => null,
    };

    /// <summary>
    /// Deletes the list file once its paths were taken over. Only files the Explorer menu wrote (prefix, temp
    /// folder) are deleted, so a crafted command line cannot make Dilim delete anything else.
    /// </summary>
    public void DeleteListFile()
    {
        if (ListFile is null || !IsOwnListFile(ListFile))
            return;
        try
        {
            File.Delete(ListFile);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>True for <c>%TEMP%\Dilim-convert-*.txt</c>.</summary>
    internal static bool IsOwnListFile(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            return Path.GetFileName(full).StartsWith(ListFilePrefix, StringComparison.OrdinalIgnoreCase)
                   && full.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                   && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(full) ?? ""),
                       Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), Dilim.Core.Platform.FileSystemPaths.Comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>One path per line (UTF-8, with or without BOM); blank lines are skipped. Unreadable → empty.</summary>
    internal static IEnumerable<string> ReadListFile(string path)
    {
        try
        {
            return File.ReadAllLines(path, Encoding.UTF8).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return [];
        }
    }

    private static bool Exists(string path)
    {
        try
        {
            return File.Exists(path) || Directory.Exists(path);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
