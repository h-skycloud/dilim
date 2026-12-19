// The card for anything without a viewer (a program, an unknown format, a file that can't be read) and for folders:
// the system's own icon, the size, and the dates.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Dilim.Core.Localization;

namespace Dilim.App.Views.Preview;

internal sealed class InfoPane : PreviewPane
{
    private readonly CancellationTokenSource _closed = new();

    /// <param name="path">The file or folder.</param>
    /// <param name="loc">Texts.</param>
    /// <param name="problem">Why there is no viewer.</param>
    /// <param name="action">Text of a button that helps, with <paramref name="act"/>.</param>
    /// <param name="act">What the button does.</param>
    public InfoPane(string path, ILocalizer loc, string? problem = null, string? action = null, Action? act = null)
    {
        Wanted = new Size(520, 300);
        var isFolder = Directory.Exists(path);
        var rows = new StackPanel { Spacing = 6 };
        void Row(string label, string value) => rows.Children.Add(new TextBlock { Text = $"{label}: {value}", TextWrapping = TextWrapping.Wrap, Classes = { "muted" } });

        FileSystemInfo info = isFolder ? new DirectoryInfo(path) : new FileInfo(path);
        TextBlock? contents = null;
        if (isFolder)
        {
            contents = new TextBlock { Text = loc["preview.counting"], Classes = { "muted" } };
            rows.Children.Add(contents);
        }
        if (info.Exists)
        {
            Row(loc["preview.modified"], info.LastWriteTime.ToString("f"));
            Row(loc["preview.created"], info.CreationTime.ToString("f"));
        }
        if (problem is not null)
            rows.Children.Add(new TextBlock { Text = problem, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Classes = { "caption" } });
        if (action is not null)
        {
            var button = new Button { Content = action, Margin = new Thickness(0, 10, 0, 0) };
            button.Click += (_, _) => act?.Invoke();
            rows.Children.Add(button);
        }

        var icon = new PathIcon { Data = Icon(isFolder ? "Folder" : "FileOutline"), Width = 72, Height = 72, VerticalAlignment = VerticalAlignment.Top };
        icon.Classes.Add("preview-big-icon");
        var name = new TextBlock { Text = Path.GetFileName(path) is { Length: > 0 } n ? n : path, TextWrapping = TextWrapping.Wrap, FontSize = 17, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 10) };
        var text = new StackPanel { Children = { name, rows }, VerticalAlignment = VerticalAlignment.Center };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,24,*"), Margin = new Thickness(32, 20), VerticalAlignment = VerticalAlignment.Center };
        grid.Children.Add(icon);
        Grid.SetColumn(text, 2);
        grid.Children.Add(text);
        Children.Add(grid);
        if (contents is not null)
            _ = CountAsync(path, contents, loc);
    }

    /// <summary>Files, folders and bytes, shown while they are counted: a large folder takes a while.</summary>
    private async Task CountAsync(string path, TextBlock target, ILocalizer loc)
    {
        var token = _closed.Token;
        long files = 0, folders = 0, bytes = 0;
        void Show() => target.Text = loc.Format("preview.folder_contents", files.ToString("N0"), folders.ToString("N0"), PreviewText.Size(bytes));
        var counting = Task.Run(() =>
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos("*", options))
            {
                if (token.IsCancellationRequested)
                    return;
                if (entry is FileInfo file)
                {
                    Interlocked.Increment(ref files);
                    Interlocked.Add(ref bytes, file.Length);
                }
                else
                    Interlocked.Increment(ref folders);
            }
        }, token);
        try
        {
            while (await Task.WhenAny(counting, Task.Delay(200, token)) != counting)
            {
                token.ThrowIfCancellationRequested();
                Show();
            }
            await counting;
            Show();
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException)
        {
        }
    }

    public override void Dispose()
    {
        _closed.Cancel();
        base.Dispose();
    }
}

internal static class PreviewText
{
    /// <summary>Why a file can't be shown, in words that help.</summary>
    public static string Problem(Exception problem, ILocalizer loc) => problem switch
    {
        _ when problem.Message.StartsWith("preview.", StringComparison.Ordinal) => loc[problem.Message],
        FileNotFoundException or DirectoryNotFoundException => loc["preview.gone"],
        EndOfStreamException => loc["preview.damaged"],
        UnauthorizedAccessException or IOException => loc["preview.no_access"],
        NotSupportedException or InvalidOperationException => loc.Format("preview.cant_open", problem.Message),
        _ => loc["preview.damaged"],
    };

    /// <summary>"8.2 MB" in the user's number format.</summary>
    public static string Size(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return value.ToString(unit == 0 || value >= 100 ? "N0" : "N1") + " " + units[unit];
    }
}
