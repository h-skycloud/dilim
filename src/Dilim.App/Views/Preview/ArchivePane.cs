// The viewer of archives: folders and files with their sizes. Folders open and close with a click or the arrow keys.

using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Dilim.Core.Localization;
using Dilim.Engines.Preview;

namespace Dilim.App.Views.Preview;

internal sealed class ArchivePane : PreviewPane
{
    /// <summary>A visible row: an entry and how deep it lies.</summary>
    private sealed record Row(ArchiveNode Node, int Depth, bool Open);

    private readonly AvaloniaList<Row> _rows = [];
    private readonly ListBox _list;

    private ArchivePane(ArchiveTree tree, ILocalizer loc)
    {
        Wanted = new Size(820, 680);
        _list = new ListBox
        {
            ItemsSource = _rows, Background = Brushes.Transparent, Padding = new Thickness(8),
            ItemTemplate = new FuncDataTemplate<Row>((row, _) => row is null ? null : Build(row)),
        };
        _list.Classes.Add("preview-rows");
        _list.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Left && (e.Source as Control)?.DataContext is Row row)
                Toggle(row);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        Children.Add(_list);
        _rows.AddRange(tree.Root.Children.Select(n => new Row(n, 0, false)));
        // A single folder around everything opens by itself.
        for (var at = 0; at < 8 && _rows.Count - at == 1 && _rows[at].Node.IsFolder; at++)
            Toggle(_rows[at]);
        _list.SelectedIndex = -1;
        Details = string.Join("  ·  ", new[]
        {
            loc.Format("preview.folder_contents", tree.Files.ToString("N0") + (tree.Cut ? "+" : ""), tree.Folders.ToString("N0"), PreviewText.Size(tree.Size)),
            tree.Encrypted ? loc["preview.encrypted"] : "",
        }.Where(p => p.Length > 0));
    }

    internal int RowCount => _rows.Count;

    public static async Task<PreviewPane> OpenAsync(string path, string format, ILocalizer loc, CancellationToken ct) =>
        new ArchivePane(await Task.Run(() => ArchiveTree.ReadAsync(path, format, ct), ct), loc);

    private static Control Build(Row row)
    {
        var node = row.Node;
        var arrow = new PathIcon
        {
            Data = Icon("ChevronRight"), Width = 9, Height = 9, Opacity = node.Children.Count > 0 ? 0.6 : 0,
            RenderTransform = row.Open ? new RotateTransform(90) : null, VerticalAlignment = VerticalAlignment.Center,
        };
        var icon = new PathIcon { Data = Icon(node.IsFolder ? "Folder" : "File"), Width = 15, Height = 15, VerticalAlignment = VerticalAlignment.Center };
        icon.Classes.Add(node.IsFolder ? "accent" : "quiet");
        var name = new TextBlock { Text = node.Name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var date = new TextBlock { Text = node.Modified?.ToString("g") ?? "", VerticalAlignment = VerticalAlignment.Center };
        var size = new TextBlock { Text = PreviewText.Size(node.Size), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        date.Classes.Add("caption");
        size.Classes.Add("caption");
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions($"{row.Depth * 18},16,24,*,130,86"), Height = 28, Background = Brushes.Transparent };
        Control[] cells = [arrow, icon, name, date, size];
        for (var i = 0; i < cells.Length; i++)
        {
            Grid.SetColumn(cells[i], i + 1);
            grid.Children.Add(cells[i]);
        }
        return grid;
    }

    private void Toggle(Row row)
    {
        var at = _rows.IndexOf(row);
        if (at < 0 || row.Node.Children.Count == 0)
            return;
        _rows[at] = row with { Open = !row.Open }; // its arrow turns
        if (row.Open)
        {
            var end = at + 1;
            while (end < _rows.Count && _rows[end].Depth > row.Depth)
                end++;
            _rows.RemoveRange(at + 1, end - at - 1);
        }
        else
            _rows.InsertRange(at + 1, row.Node.Children.Select(n => new Row(n, row.Depth + 1, false)));
        _list.SelectedIndex = at;
    }

    public override bool HandleKey(Key key, KeyModifiers modifiers)
    {
        var at = _list.SelectedIndex;
        var row = at >= 0 && at < _rows.Count ? _rows[at] : null;
        switch (key)
        {
            case Key.Down or Key.Up when _rows.Count > 0:
                _list.SelectedIndex = Math.Clamp(at + (key == Key.Down ? 1 : -1), 0, _rows.Count - 1);
                _list.ScrollIntoView(_list.SelectedIndex);
                return true;
            case Key.Right when row is { Open: false, Node.Children.Count: > 0 }:
            case Key.Left when row is { Open: true }:
                Toggle(row);
                return true;
            default:
                return false;
        }
    }
}
