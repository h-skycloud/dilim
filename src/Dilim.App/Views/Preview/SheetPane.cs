// The viewer of spreadsheets: the cells as Excel shows them, on white like there, with column letters, row numbers,
// frozen rows and the sheets as tabs. Only what is visible is ever set into text.

using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Dilim.Core.Localization;
using Dilim.Engines.Office;
using Dilim.Engines.Office.Sheets;

namespace Dilim.App.Views.Preview;

internal sealed class SheetPane : PreviewPane
{
    private readonly SheetGrid _grid = new();
    private readonly ILocalizer _loc;

    private SheetPane(Workbook book, ILocalizer loc)
    {
        _loc = loc;
        Wanted = new Size(1180, 780);
        var sheets = book.Sheets.Where(s => s.UsedRange() is not null).ToList();
        if (sheets.Count == 0)
            sheets = [.. book.Sheets.Take(1)];
        var layout = new DockPanel();
        if (sheets.Count > 1)
        {
            var tabs = new ListBox
            {
                ItemsSource = sheets.Select(s => s.Name).ToList(), SelectedIndex = 0, Background = Brushes.Transparent, Padding = new Thickness(8, 3),
                ItemsPanel = new Avalonia.Controls.Templates.FuncTemplate<Panel?>(() => new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 }),
            };
            tabs.Classes.Add("preview-tabs");
            ScrollViewer.SetHorizontalScrollBarVisibility(tabs, ScrollBarVisibility.Hidden);
            tabs.SelectionChanged += (_, _) =>
            {
                if (tabs.SelectedIndex >= 0)
                    Show(sheets[tabs.SelectedIndex]);
            };
            DockPanel.SetDock(tabs, Dock.Bottom);
            layout.Children.Add(tabs);
        }
        layout.Children.Add(_grid);
        Children.Add(layout);
        if (sheets.Count > 0)
            Show(sheets[0]);
    }

    internal SheetGrid Grid => _grid;

    public static async Task<PreviewPane> OpenAsync(string path, string format, ILocalizer loc, CancellationToken ct)
    {
        var book = await Task.Run(() => SpreadsheetConverter.Read(path, format), ct);
        return new SheetPane(book, loc);
    }

    private void Show(Worksheet sheet)
    {
        _grid.Sheet = sheet;
        var used = sheet.UsedRange();
        Details = used is { } range ? _loc.Format("preview.rows_columns", (range.Bottom + 1).ToString("N0"), (range.Right + 1).ToString("N0")) : "";
    }

    public override bool HandleKey(Key key, KeyModifiers modifiers) => _grid.HandleKey(key, modifiers);
}

/// <summary>A sheet of cells with scrolling, zoom and a selection.</summary>
internal sealed class SheetGrid : Panel
{
    private const double HeadHeight = 22, Bar = 12;

    private static readonly IBrush Paper = Brushes.White;
    private static readonly IBrush HeadPaper = new SolidColorBrush(Color.FromRgb(0xF3, 0xF3, 0xF1)).ToImmutable();
    private static readonly IBrush HeadInk = new SolidColorBrush(Color.FromRgb(0x6B, 0x6B, 0x66)).ToImmutable();
    private static readonly IBrush Ink = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)).ToImmutable();
    private static readonly IBrush Chosen = new SolidColorBrush(Color.FromArgb(0x2C, 0xFF, 0x5A, 0x1F)).ToImmutable();
    private static readonly IPen ChosenEdge = new Pen(new SolidColorBrush(Color.FromRgb(0xFF, 0x5A, 0x1F)), 1.6).ToImmutable();
    private static readonly IPen GridLine = new Pen(new SolidColorBrush(Color.FromRgb(0xE2, 0xE2, 0xDE)), 1).ToImmutable();
    private static readonly IPen HeadLine = new Pen(new SolidColorBrush(Color.FromRgb(0xCF, 0xCF, 0xCA)), 1).ToImmutable();
    private static readonly Typeface Face = new("Calibri, Carlito, Segoe UI, Inter, sans-serif");

    private readonly ScrollBar _down = new() { Orientation = Orientation.Vertical, HorizontalAlignment = HorizontalAlignment.Right, Width = Bar, Margin = new Thickness(0, HeadHeight, 0, Bar), AllowAutoHide = false };
    private readonly ScrollBar _across = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom, Height = Bar, Margin = new Thickness(0, 0, Bar, 0), AllowAutoHide = false };
    private readonly Dictionary<(int, int), FormattedText> _texts = [];
    private readonly Surface _surface;
    private Worksheet? _sheet;
    private double[] _tops = [0], _lefts = [0];
    private Dictionary<(int, int), CellRange> _merged = [];
    private double _zoom = 1, _x, _y;
    private int _frozen;
    private CellRange? _selected;
    private (int Row, int Column)? _from;

    public SheetGrid()
    {
        ClipToBounds = true;
        Focusable = true;
        _surface = new Surface(this) { IsHitTestVisible = false };
        Background = Paper;
        Children.Add(_surface);
        Children.Add(_down);
        Children.Add(_across);
        _down.ValueChanged += (_, e) => ScrollTo(_x, e.NewValue);
        _across.ValueChanged += (_, e) => ScrollTo(e.NewValue, _y);
    }

    public Worksheet? Sheet
    {
        get => _sheet;
        set
        {
            _sheet = value;
            Measure();
            (_x, _y, _selected) = (0, 0, null);
            UpdateBars();
            _surface.InvalidateVisual();
        }
    }

    private int Rows => _tops.Length - 1;
    private int Columns => _lefts.Length - 1;
    private double HeadWidth => Math.Max(34, 16 + 7.4 * Math.Max(2, Rows.ToString().Length)) * Math.Min(_zoom, 1.3);

    /// <summary>The places of all rows and columns, at the current zoom.</summary>
    private void Measure()
    {
        _texts.Clear();
        _merged = [];
        if (_sheet is not { } sheet)
        {
            (_tops, _lefts) = ([0], [0]);
            return;
        }
        var used = sheet.UsedRange() ?? new CellRange(0, 0, 0, 0);
        // A few empty ones around, as in Excel.
        int rows = Math.Max(used.Bottom + 1, 0) + 12, columns = Math.Max(used.Right + 1, 0) + 4;
        _tops = new double[rows + 1];
        for (var r = 0; r < rows; r++)
            _tops[r + 1] = _tops[r] + (sheet.HiddenRows.Contains(r) ? 0 : Math.Round((sheet.RowHeights.TryGetValue(r, out var points) ? points * 96 / 72 : RowHeight(sheet, r)) * _zoom));
        _lefts = new double[columns + 1];
        for (var c = 0; c < columns; c++)
            _lefts[c + 1] = _lefts[c] + (sheet.HiddenColumns.Contains(c) ? 0 : Math.Round((sheet.ColumnWidth(c) * 7 + 5) * _zoom));
        foreach (var range in sheet.Merges)
            for (var r = range.Top; r <= Math.Min(range.Bottom, rows); r++)
                for (var c = range.Left; c <= Math.Min(range.Right, columns) && _merged.Count < 500_000; c++)
                    _merged[(r, c)] = range;
        _frozen = Math.Clamp(sheet.FrozenRows, 0, Math.Min(rows, 12));
    }

    /// <summary>Rows without a height of their own grow with the largest letters in them.</summary>
    private static double RowHeight(Worksheet sheet, int row)
    {
        if (!sheet.Rows.TryGetValue(row, out var cells))
            return 20;
        double size = 11;
        var lines = 1;
        foreach (var cell in cells.Values)
        {
            size = Math.Max(size, cell.Style.FontSize ?? 11);
            if (cell.Style.Wrap && cell.Text.Contains('\n'))
                lines = Math.Max(lines, cell.Text.AsSpan().Count('\n') + 1);
        }
        return Math.Max(20, size * 96 / 72 * 1.32 * lines);
    }

    // ───────── Moving ─────────

    private Size View => new(Math.Max(1, Bounds.Width - HeadWidth - Bar), Math.Max(1, Bounds.Height - HeadHeight - Bar));

    private bool _updating;

    private void ScrollTo(double x, double y)
    {
        if (_updating)
            return;
        x = Math.Clamp(x, 0, Math.Max(0, _lefts[^1] - View.Width));
        y = Math.Clamp(y, 0, Math.Max(0, _tops[^1] - View.Height));
        if (x == _x && y == _y)
            return;
        (_x, _y) = (Math.Round(x), Math.Round(y));
        UpdateBars();
        _surface.InvalidateVisual();
    }

    private void UpdateBars()
    {
        _updating = true;
        var view = View;
        (_down.Maximum, _down.ViewportSize, _down.LargeChange, _down.SmallChange) = (Math.Max(0, _tops[^1] - view.Height), view.Height, view.Height * 0.9, 60);
        (_across.Maximum, _across.ViewportSize, _across.LargeChange, _across.SmallChange) = (Math.Max(0, _lefts[^1] - view.Width), view.Width, view.Width * 0.9, 60);
        (_down.Value, _across.Value) = (_y, _x);
        _down.IsVisible = _down.Maximum > 0;
        _across.IsVisible = _across.Maximum > 0;
        _updating = false;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        _x = Math.Clamp(_x, 0, Math.Max(0, _lefts[^1] - View.Width));
        _y = Math.Clamp(_y, 0, Math.Max(0, _tops[^1] - View.Height));
        UpdateBars();
        _surface.InvalidateVisual();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        e.Handled = true;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
            Zoom(e.Delta.Y > 0 ? 1.1 : 1 / 1.1);
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            ScrollTo(_x - (e.Delta.Y + e.Delta.X) * 90, _y);
        else
            ScrollTo(_x - e.Delta.X * 90, _y - e.Delta.Y * 60);
    }

    private void Zoom(double factor)
    {
        var zoom = Math.Clamp(_zoom * factor, 0.4, 3);
        var k = zoom / _zoom;
        _zoom = zoom;
        Measure();
        (_x, _y) = (Math.Clamp(Math.Round(_x * k), 0, Math.Max(0, _lefts[^1] - View.Width)), Math.Clamp(Math.Round(_y * k), 0, Math.Max(0, _tops[^1] - View.Height)));
        UpdateBars();
        _surface.InvalidateVisual();
    }

    public bool HandleKey(Key key, KeyModifiers modifiers)
    {
        var command = modifiers.HasFlag(KeyModifiers.Control) || modifiers.HasFlag(KeyModifiers.Meta);
        switch (key)
        {
            case Key.Down: ScrollTo(_x, _y + 60); return true;
            case Key.Up: ScrollTo(_x, _y - 60); return true;
            case Key.Right: ScrollTo(_x + 90, _y); return true;
            case Key.Left: ScrollTo(_x - 90, _y); return true;
            case Key.PageDown: ScrollTo(_x, _y + View.Height * 0.9); return true;
            case Key.PageUp: ScrollTo(_x, _y - View.Height * 0.9); return true;
            case Key.Home: ScrollTo(0, 0); return true;
            case Key.End: ScrollTo(_x, _tops[^1]); return true;
            case Key.OemPlus or Key.Add when command: Zoom(1.1); return true;
            case Key.OemMinus or Key.Subtract when command: Zoom(1 / 1.1); return true;
            case Key.A when command:
                _selected = new CellRange(0, 0, Rows - 1, Columns - 1);
                _surface.InvalidateVisual();
                return true;
            case Key.C when command && _selected is not null:
                _ = TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(SelectedText());
                return true;
            default: return false;
        }
    }

    /// <summary>The selected cells, with tabs between them, as Excel puts them on the clipboard.</summary>
    internal string SelectedText()
    {
        if (_selected is not { } range || _sheet is not { } sheet || sheet.UsedRange() is not { } used)
            return "";
        var text = new StringBuilder();
        for (var r = range.Top; r <= Math.Min(range.Bottom, used.Bottom); r++)
        {
            if (r > range.Top)
                text.Append('\n');
            for (var c = range.Left; c <= Math.Min(range.Right, used.Right); c++)
                text.Append(c > range.Left ? "\t" : "").Append(sheet.Get(r, c)?.Text);
        }
        return text.ToString();
    }

    // ───────── Selecting ─────────

    private static int IndexOf(double[] places, double at)
    {
        var i = Array.BinarySearch(places, at);
        if (i >= 0)
            while (i + 1 < places.Length && places[i + 1] == places[i]) // past hidden ones
                i++;
        return Math.Clamp(i >= 0 ? i : ~i - 1, 0, Math.Max(0, places.Length - 2));
    }

    private (int Row, int Column)? CellAt(Point p)
    {
        double x = p.X - HeadWidth, y = p.Y - HeadHeight;
        if (x < 0 || y < 0 || p.X > Bounds.Width - (_down.IsVisible ? Bar : 0) || p.Y > Bounds.Height - (_across.IsVisible ? Bar : 0))
            return null;
        return (IndexOf(_tops, y < _tops[_frozen] ? y : y + _y), IndexOf(_lefts, x + _x));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (CellAt(e.GetPosition(this)) is not { } cell || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        Focus();
        _from = e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _from is { } kept ? kept : cell;
        Select(cell);
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (ReferenceEquals(e.Pointer.Captured, this) && CellAt(e.GetPosition(this)) is { } cell)
            Select(cell);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        e.Pointer.Capture(null);
    }

    private void Select((int Row, int Column) to)
    {
        var from = _from ?? to;
        var range = new CellRange(Math.Min(from.Row, to.Row), Math.Min(from.Column, to.Column), Math.Max(from.Row, to.Row), Math.Max(from.Column, to.Column));
        if (from == to && _merged.TryGetValue(to, out var merge))
            range = merge;
        if (_selected == range)
            return;
        _selected = range;
        _surface.InvalidateVisual();
    }

    // ───────── Drawing ─────────

    /// <summary>A panel can't draw itself: this child under the scroll bars does it.</summary>
    private sealed class Surface(SheetGrid grid) : Control
    {
        public override void Render(DrawingContext context) => grid.Paint(context);
    }

    private void Paint(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        context.FillRectangle(Paper, bounds);
        if (_sheet is not { } sheet)
            return;
        double left = HeadWidth, frozen = _tops[_frozen];
        var body = new Rect(left, HeadHeight, Math.Max(0, bounds.Width - left), Math.Max(0, bounds.Height - HeadHeight));
        int firstColumn = IndexOf(_lefts, _x), lastColumn = IndexOf(_lefts, _x + body.Width);
        int firstRow = IndexOf(_tops, _y + frozen), lastRow = IndexOf(_tops, _y + body.Height);
        using (context.PushClip(new Rect(left, HeadHeight + frozen, body.Width, Math.Max(0, body.Height - frozen))))
            Cells(context, sheet, firstRow, lastRow, firstColumn, lastColumn, left - _x, HeadHeight - _y);
        if (_frozen > 0)
        {
            using (context.PushClip(new Rect(left, HeadHeight, body.Width, frozen)))
            {
                context.FillRectangle(Paper, new Rect(left, HeadHeight, body.Width, frozen));
                Cells(context, sheet, 0, _frozen - 1, firstColumn, lastColumn, left - _x, HeadHeight);
            }
            context.DrawLine(HeadLine, new Point(left, HeadHeight + frozen + 0.5), new Point(bounds.Width, HeadHeight + frozen + 0.5));
        }

        // Letters above, numbers at the side.
        context.FillRectangle(HeadPaper, new Rect(0, 0, bounds.Width, HeadHeight));
        context.FillRectangle(HeadPaper, new Rect(0, HeadHeight, left, bounds.Height));
        for (var c = firstColumn; c <= lastColumn; c++)
            Head(context, ColumnName(c), new Rect(left + _lefts[c] - _x, 0, _lefts[c + 1] - _lefts[c], HeadHeight), new Rect(left, 0, body.Width, HeadHeight), _selected is { } s && c >= s.Left && c <= s.Right);
        for (var r = 0; r < _frozen; r++)
            Head(context, (r + 1).ToString(), new Rect(0, HeadHeight + _tops[r], left, _tops[r + 1] - _tops[r]), new Rect(0, HeadHeight, left, frozen), _selected is { } s && r >= s.Top && r <= s.Bottom);
        for (var r = firstRow; r <= lastRow; r++)
            Head(context, (r + 1).ToString(), new Rect(0, HeadHeight + _tops[r] - _y, left, _tops[r + 1] - _tops[r]), new Rect(0, HeadHeight + frozen, left, Math.Max(0, body.Height - frozen)), _selected is { } s && r >= s.Top && r <= s.Bottom);
        context.DrawLine(HeadLine, new Point(0, HeadHeight - 0.5), new Point(bounds.Width, HeadHeight - 0.5));
        context.DrawLine(HeadLine, new Point(left - 0.5, 0), new Point(left - 0.5, bounds.Height));
    }

    private static string ColumnName(int column)
    {
        var name = "";
        for (var n = column + 1; n > 0; n = (n - 1) / 26)
            name = (char)('A' + (n - 1) % 26) + name;
        return name;
    }

    private static void Head(DrawingContext context, string text, Rect place, Rect clip, bool chosen)
    {
        if (place.Width <= 0 || place.Height <= 0)
            return;
        using var _ = context.PushClip(clip);
        if (chosen)
            context.FillRectangle(Chosen, place);
        var set = new FormattedText(text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Face, 12, HeadInk);
        if (set.Width <= place.Width && set.Height <= place.Height + 4)
            context.DrawText(set, new Point(place.X + (place.Width - set.Width) / 2, place.Y + (place.Height - set.Height) / 2));
        context.DrawLine(GridLine, new Point(place.Right - 0.5, place.Y), new Point(place.Right - 0.5, place.Bottom));
        context.DrawLine(GridLine, new Point(place.X, place.Bottom - 0.5), new Point(place.Right, place.Bottom - 0.5));
    }

    private void Cells(DrawingContext context, Worksheet sheet, int top, int bottom, int left, int right, double dx, double dy)
    {
        Rect Place(int r1, int c1, int r2, int c2) => new(dx + _lefts[c1], dy + _tops[r1],
            Math.Max(0, _lefts[Math.Min(c2 + 1, Columns)] - _lefts[c1]), Math.Max(0, _tops[Math.Min(r2 + 1, Rows)] - _tops[r1]));

        var whole = Place(top, left, bottom, right);
        for (var c = left; c <= right; c++)
            context.DrawLine(GridLine, new Point(dx + _lefts[c + 1] - 0.5, whole.Top), new Point(dx + _lefts[c + 1] - 0.5, whole.Bottom));
        for (var r = top; r <= bottom; r++)
            context.DrawLine(GridLine, new Point(whole.Left, dy + _tops[r + 1] - 0.5), new Point(whole.Right, dy + _tops[r + 1] - 0.5));

        var seen = new HashSet<CellRange>();
        var texts = new List<(SheetCell Cell, int Row, int Column, Rect Place, bool Merged)>();
        for (var r = top; r <= bottom; r++)
        {
            if (_tops[r + 1] == _tops[r])
                continue;
            sheet.Rows.TryGetValue(r, out var cells);
            // Text of a cell left of the view may reach into it.
            for (var c = Math.Max(0, left - 12); c <= right; c++)
            {
                if (_merged.TryGetValue((r, c), out var range))
                {
                    if (c < left || !seen.Add(range))
                        continue;
                    var place = Place(range.Top, range.Left, range.Bottom, range.Right);
                    context.FillRectangle(Paper, place.Deflate(new Thickness(0, 0, 1, 1)));
                    if (sheet.Get(range.Top, range.Left) is { } head)
                    {
                        Fill(head, place);
                        texts.Add((head, range.Top, range.Left, place, true));
                        Borders(context, head.Style, place);
                    }
                    continue;
                }
                if (cells is null || !cells.TryGetValue(c, out var cell) || _lefts[c + 1] == _lefts[c])
                    continue;
                var own = Place(r, c, r, c);
                if (c >= left)
                {
                    Fill(cell, own);
                    Borders(context, cell.Style, own);
                }
                if (cell.Text.Length > 0)
                    texts.Add((cell, r, c, own, false));
            }
        }
        foreach (var (cell, row, column, place, merged) in texts)
            Text(context, sheet, cell, row, column, place, merged);

        if (_selected is { } chosen && chosen.Bottom >= top && chosen.Top <= bottom && chosen.Right >= left && chosen.Left <= right)
        {
            var place = Place(Math.Min(chosen.Top, Rows - 1), Math.Min(chosen.Left, Columns - 1), chosen.Bottom, chosen.Right);
            if (chosen.Top != chosen.Bottom || chosen.Left != chosen.Right)
                context.FillRectangle(Chosen, place);
            context.DrawRectangle(ChosenEdge, place.Deflate(0.5));
        }

        void Fill(SheetCell cell, Rect place)
        {
            if (BrushOf(cell.Style.Fill) is { } fill)
                context.FillRectangle(fill, place.Deflate(new Thickness(-1, -1, 0, 0)));
        }
    }

    private static readonly Dictionary<string, IBrush?> Brushes2 = [];

    private static IBrush? BrushOf(string? color)
    {
        if (color is null)
            return null;
        if (!Brushes2.TryGetValue(color, out var brush))
            Brushes2[color] = brush = Color.TryParse(color, out var value) ? new SolidColorBrush(Color.FromRgb(value.R, value.G, value.B)).ToImmutable() : null;
        return brush;
    }

    private static void Borders(DrawingContext context, CellStyle style, Rect p)
    {
        if (!style.HasBorders)
            return;
        Side(style.Left, p.TopLeft, p.BottomLeft);
        Side(style.Right, p.TopRight, p.BottomRight);
        Side(style.Top, p.TopLeft, p.TopRight);
        Side(style.Bottom, p.BottomLeft, p.BottomRight);

        void Side(CellBorder border, Point a, Point b)
        {
            if (!border.IsVisible)
                return;
            var width = border.Style switch { "thick" => 2.5, "medium" or "mediumDashed" or "mediumDashDot" => 1.8, "hair" => 0.6, _ => 1 };
            var dashes = border.Style.Contains("ash", StringComparison.Ordinal) ? new DashStyle([4, 2], 0) : border.Style is "dotted" or "hair" ? new DashStyle([1, 2], 0) : null;
            context.DrawLine(new Pen(BrushOf(border.Color) ?? Ink, width, dashes), a - new Point(0.5, 0.5), b - new Point(0.5, 0.5));
        }
    }

    private void Text(DrawingContext context, Worksheet sheet, SheetCell cell, int row, int column, Rect place, bool merged)
    {
        if (place.Width < 2 || place.Height < 2 || cell.Text.Length == 0)
            return;
        var style = cell.Style;
        var pad = 3 * _zoom;
        if (!_texts.TryGetValue((row, column), out var text))
        {
            if (_texts.Count > 6000)
                _texts.Clear();
            var shown = cell.Text.Length > 2000 ? cell.Text[..2000] : cell.Text;
            if (!style.Wrap)
                shown = shown.ReplaceLineEndings(" ");
            text = new FormattedText(shown, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(Face.FontFamily, style.Italic ? FontStyle.Italic : FontStyle.Normal, style.Bold ? FontWeight.Bold : FontWeight.Normal),
                Math.Max(1, (style.FontSize ?? 11) * 96 / 72 * _zoom), BrushOf(style.Color) ?? Ink);
            if (style.Underline || style.Strike)
                text.SetTextDecorations([.. style.Underline ? TextDecorations.Underline : [], .. style.Strike ? TextDecorations.Strikethrough : []]);
            if (style.Wrap)
                text.MaxTextWidth = Math.Max(4, place.Width - 2 * pad);
            _texts[(row, column)] = text;
        }
        var align = style.Align == CellAlign.General ? (cell.IsBoolean ? CellAlign.Center : cell.IsNumber ? CellAlign.Right : CellAlign.Left) : style.Align;
        var clip = place;
        if (!style.Wrap && !merged && text.Width + 2 * pad > place.Width)
        {
            if (cell.IsNumber && cell.Value is not null)
            {
                // A number that doesn't fit would be misread: Excel shows this instead.
                var signs = new FormattedText(new string('#', Math.Max(1, (int)(place.Width / (8 * _zoom)))), System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, 14 * _zoom, Ink);
                using (context.PushClip(place))
                    context.DrawText(signs, new Point(place.X + pad, place.Bottom - signs.Height - _zoom));
                return;
            }
            // Over the empty cells beside it.
            sheet.Rows.TryGetValue(row, out var cells);
            bool Free(int c) => c >= 0 && c < Columns && !_merged.ContainsKey((row, c)) && (cells is null || !cells.TryGetValue(c, out var other) || other.Text.Length == 0);
            double more = text.Width + 2 * pad - place.Width, l = place.Left, r = place.Right;
            if (align is CellAlign.Left or CellAlign.Center)
                for (int c = column + 1, n = 0; r - place.Right < more && Free(c) && n < 60; c++, n++)
                    r += _lefts[c + 1] - _lefts[c];
            if (align is CellAlign.Right or CellAlign.Center)
                for (int c = column - 1, n = 0; place.Left - l < more && Free(c) && n < 60; c--, n++)
                    l -= _lefts[c + 1] - _lefts[c];
            clip = new Rect(l, place.Top, r - l, place.Height);
        }
        var x = align switch
        {
            CellAlign.Right => place.Right - pad - text.Width,
            CellAlign.Center => place.X + (place.Width - text.Width) / 2,
            _ => place.X + pad,
        };
        var y = style.VerticalAlign switch
        {
            CellVerticalAlign.Top => place.Y + _zoom,
            CellVerticalAlign.Center => place.Y + (place.Height - text.Height) / 2,
            _ => Math.Max(place.Y + (text.Height > place.Height ? place.Height - text.Height : 0), place.Bottom - text.Height - _zoom),
        };
        using (context.PushClip(clip))
            context.DrawText(text, new Point(x, y));
    }
}
