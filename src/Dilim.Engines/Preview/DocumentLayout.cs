// Sets the text of a document (Word, PowerPoint, e-book, Markdown…) into lines, tables and pages. Not Word's layout to
// the last point, but the same paper, fonts, tables, pictures and order.

using Dilim.Engines.Hwp.Hwpx;
using SkiaSharp;

namespace Dilim.Engines.Preview;

/// <summary>A page: its paper and what is on it.</summary>
internal sealed class LaidPage(float width, float height)
{
    public float Width { get; } = width;
    public float Height { get; } = height;

    /// <summary>Under the text (pictures "behind text").</summary>
    public List<Mark> Behind { get; } = [];
    public List<Mark> Marks { get; } = [];
    public List<Mark> Front { get; } = [];
}

internal sealed class DocumentLayout : IDisposable
{
    private const float Unit = 0.01f; // a HWPUNIT in points
    private const int MaxDepth = 12;
    private const int MostPages = 3000;

    private static readonly SKColor Ink = new(0x1A, 0x1A, 0x1A), LinkInk = new(0x0B, 0x57, 0xD0);

    private readonly PageFonts _fonts = new();
    private readonly Dictionary<string, PagePicture> _pictures = [];
    private readonly Dictionary<HNumbering, int[]> _counters = [];
    private readonly CancellationToken _ct;
    private readonly List<(int Number, HNote Note)> _endnotes = [];
    private int _notes;

    private DocumentLayout(CancellationToken ct) => _ct = ct;

    public List<LaidPage> Pages { get; } = [];

    /// <summary>The document was longer than the preview shows.</summary>
    public bool Cut { get; private set; }

    public static DocumentLayout Build(HDocument document, CancellationToken ct)
    {
        var layout = new DocumentLayout(ct);
        try
        {
            layout.Run(document);
            return layout;
        }
        catch
        {
            layout.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _fonts.Dispose();
        foreach (var picture in _pictures.Values)
            picture.Dispose();
    }

    // ───────── Strips: what a page can't break inside ─────────

    private sealed class Strip
    {
        public float Height;
        public float Before;              // room above, dropped at the top of a page
        public bool KeepNext, NewPage, NewColumn;
        public HColumns? Columns;
        public readonly List<Mark> Marks = [];
        public List<Floating>? Floats;
        public List<(int Number, HNote Note)>? Notes;
        public List<Strip>? Head;         // the header rows of the table it belongs to
    }

    /// <summary>A picture or box with a place of its own.</summary>
    private sealed record Floating(HAnchor Anchor, float Width, float Height, List<Mark> Marks);

    // ───────── Pages ─────────

    private sealed record Frame(float Width, float Height, float Left, float Right, float Top, float Bottom, float HeaderTop, float FooterBottom)
    {
        public float TextWidth => Width - Left - Right;
    }

    private static Frame FrameOf(HPage? page) => page is null
        ? new Frame(595.3f, 841.9f, 62, 62, 62, 62, 36, 36)
        : new Frame(Math.Max(50, page.Width * Unit), Math.Max(50, page.Height * Unit), (page.Left + page.Gutter) * Unit, page.Right * Unit,
            (page.Top + page.Header) * Unit, (page.Bottom + page.Footer) * Unit, page.Top * Unit, page.Bottom * Unit);

    private Frame _frame = FrameOf(null);
    private LaidPage _page = null!;
    private float _y, _notesHeight, _columnWidth, _columnGap, _columnsTop, _deepest;
    private int _column, _columns = 1;
    private bool _used;
    private List<Strip> _pageNotes = [];

    private void Run(HDocument document)
    {
        var ranges = new List<(HSection Section, int First, Frame Frame)>();
        foreach (var section in document.Sections)
        {
            if (Cut)
                break;
            _frame = FrameOf(section.Page);
            MakeRoom(section);
            SetColumns(section.Columns);
            ranges.Add((section, Pages.Count, _frame));
            NewPage();
            var strips = Lay(section.Blocks, _columnWidth, 0);
            Place(strips);
            if (section == document.Sections[^1] && _endnotes.Count > 0)
            {
                Place([new Strip { Height = 14, Marks = { new LineMark(0, 8, 150, 8, 0.5f, SKColors.Gray) } }]);
                Place(NoteStrips(_endnotes));
            }
            FinishPage();
        }
        for (var i = 0; i < ranges.Count; i++)
            HeadAndFoot(ranges[i].Section, ranges[i].Frame, ranges[i].First, i + 1 < ranges.Count ? ranges[i + 1].First : Pages.Count);
    }

    /// <summary>A header higher than the top margin pushes the text down, a footer pushes it up.</summary>
    private void MakeRoom(HSection section)
    {
        float Needed(List<HHeaderFooter> list) => list.Count == 0 ? 0 : list.Max(item =>
        {
            float y = 0, deepest = 0;
            foreach (var strip in Lay(item.Blocks, _frame.TextWidth, 1))
            {
                y += strip.Before;
                foreach (var floating in strip.Floats ?? [])
                    if (floating.Anchor.VerticalRelativeTo == "PARA" && floating.Height < 160) // not a watermark
                        deepest = Math.Max(deepest, y + floating.Anchor.VerticalOffset * Unit + floating.Height);
                y += strip.Height;
            }
            return Math.Max(y, deepest);
        });
        var most = _frame.Height * 0.35f;
        var top = Math.Min(Needed(section.Headers), most) + Math.Min(_frame.HeaderTop, _frame.Top);
        var bottom = Math.Min(Needed(section.Footers), most) + Math.Min(_frame.FooterBottom, _frame.Bottom);
        _frame = _frame with { Top = Math.Max(_frame.Top, top), Bottom = Math.Max(_frame.Bottom, bottom) };
    }

    private void SetColumns(HColumns columns)
    {
        _columns = Math.Clamp(columns.Count, 1, 8);
        _columnGap = _columns > 1 ? columns.Gap * Unit : 0;
        _columnWidth = Math.Max(20, (_frame.TextWidth - _columnGap * (_columns - 1)) / _columns);
    }

    private void NewPage()
    {
        if (Pages.Count > 0)
            FinishPage();
        _page = new LaidPage(_frame.Width, _frame.Height);
        Pages.Add(_page);
        (_y, _column, _notesHeight, _used) = (_frame.Top, 0, 0, false);
        (_columnsTop, _deepest) = (_frame.Top, _frame.Top);
        _pageNotes = [];
    }

    private void FinishPage()
    {
        if (_pageNotes.Count == 0)
            return;
        var y = _frame.Height - _frame.Bottom - _notesHeight;
        _page.Marks.Add(new LineMark(_frame.Left, y + 5, _frame.Left + 150, y + 5, 0.5f, SKColors.Gray));
        y += 9;
        foreach (var strip in _pageNotes)
        {
            Put(strip.Marks, _page.Marks, _frame.Left, y);
            y += strip.Height;
        }
        _pageNotes = [];
        _notesHeight = 0;
    }

    private float Floor => _frame.Height - _frame.Bottom - _notesHeight;
    private float ColumnLeft => _frame.Left + _column * (_columnWidth + _columnGap);

    private void Advance()
    {
        if (_column + 1 < _columns)
        {
            _deepest = Math.Max(_deepest, _y);
            _column++;
            _y = _columnsTop;
            _used = false;
        }
        else
            NewPage();
    }

    private static void Put(List<Mark> marks, List<Mark> onto, float x, float y)
    {
        foreach (var mark in marks)
        {
            mark.Move(x, y);
            onto.Add(mark);
        }
    }

    private void Place(List<Strip> strips)
    {
        for (var i = 0; i < strips.Count; i++)
        {
            if ((i & 63) == 0)
                _ct.ThrowIfCancellationRequested();
            if (Pages.Count > MostPages)
            {
                Cut = true;
                return;
            }
            var strip = strips[i];
            if (strip.Columns is { } columns)
            {
                _y = Math.Max(_y, _deepest);
                SetColumns(columns);
                (_column, _columnsTop, _deepest) = (0, _y, _y);
            }
            if (strip.NewPage && (_used || _column > 0))
                NewPage();
            else if (strip.NewColumn && _used)
                Advance();

            var notes = strip.Notes is null ? null : NoteStrips(strip.Notes);
            var notesHeight = notes is null ? 0 : notes.Sum(n => n.Height) + (_notesHeight == 0 ? 9 : 0);
            // A heading stays with the first lines after it.
            var needed = strip.Height + notesHeight;
            for (var j = i; strips[j].KeepNext && j + 1 < strips.Count && j < i + 6; j++)
                needed += strips[j + 1].Before + strips[j + 1].Height;
            var room = _frame.Height - _frame.Top - _frame.Bottom;
            if (needed > room * 0.6f)
                needed = strip.Height + notesHeight;
            if (_used && _y + strip.Before + needed > Floor + 0.5f)
            {
                Advance();
                if (strip.Head is not null)
                    foreach (var row in strip.Head)
                    {
                        Put(Copies(row.Marks), _page.Marks, ColumnLeft, _y);
                        _y += row.Height;
                    }
            }
            if (_used)
                _y += strip.Before;
            if (notes is not null)
            {
                _pageNotes.AddRange(notes);
                _notesHeight += notesHeight;
            }
            // A table row higher than a page goes on, on the next one.
            while (strip.Height > Floor - _y + 0.5f && strip.Height > 20 && Floor - _y > 20)
            {
                var (above, below) = Divide(strip, Floor - _y);
                if (above is null)
                    break;
                Put(above.Marks, _page.Marks, ColumnLeft, _y);
                Float(above);
                strip = below;
                _used = true;
                Advance();
                if (Pages.Count > MostPages)
                    break;
            }
            Put(strip.Marks, _page.Marks, ColumnLeft, _y);
            Float(strip);
            _y += strip.Height;
            _deepest = Math.Max(_deepest, _y);
            _used = true;
        }
    }

    private static List<Mark> Copies(List<Mark> marks)
    {
        // Header rows appear on every page: a mark has one place, so each page gets a wrapper with its own.
        return [.. marks.Select(m => new MovedMark(m))];
    }

    private sealed class MovedMark(Mark mark) : Mark
    {
        private float _x, _y;

        public override float Top => mark.Top + _y;
        public override float Bottom => mark.Bottom + _y;
        public override void Move(float dx, float dy) => (_x, _y) = (_x + dx, _y + dy);

        public override void Draw(SKCanvas canvas)
        {
            canvas.Save();
            canvas.Translate(_x, _y);
            mark.Draw(canvas);
            canvas.Restore();
        }
    }

    private static (Strip? Above, Strip Below) Divide(Strip strip, float height)
    {
        // The lowest place above the page's end that no line of text and no picture crosses.
        var cut = height;
        var moved = true;
        for (var round = 0; moved && round < 200; round++)
        {
            moved = false;
            foreach (var mark in strip.Marks)
            {
                if (!mark.Divisible && mark.Top < cut && mark.Bottom > cut)
                {
                    cut = mark.Top;
                    moved = true;
                }
            }
        }
        if (cut < 10)
            cut = height; // a picture larger than the page: through it
        var above = new Strip { Height = cut, Floats = strip.Floats };
        var below = new Strip { Height = strip.Height - cut, Head = strip.Head };
        foreach (var mark in strip.Marks)
        {
            if (mark.Bottom <= cut || !mark.Divisible && mark.Top < cut)
                above.Marks.Add(mark);
            else if (mark.Top >= cut)
                below.Marks.Add(mark);
            else
            {
                var (first, second) = mark.Divide(cut);
                above.Marks.Add(first);
                below.Marks.Add(second);
            }
        }
        foreach (var mark in below.Marks)
            mark.Move(0, -cut);
        return (above, below);
    }

    private void Float(Strip strip)
    {
        foreach (var item in strip.Floats ?? [])
        {
            var (x, y) = PlaceOf(item, ColumnLeft, _columnWidth, _y);
            Put(item.Marks, item.Anchor.Wrap == "BEHIND_TEXT" ? _page.Behind : item.Anchor.Wrap == "IN_FRONT_OF_TEXT" ? _page.Front : _page.Marks, x, y);
        }
    }

    private (float X, float Y) PlaceOf(Floating item, float left, float width, float top)
    {
        var a = item.Anchor;
        var (from, across) = a.HorizontalRelativeTo switch { "PAPER" => (0, _frame.Width), "PAGE" => (_frame.Left, _frame.TextWidth), _ => (left, width) };
        var x = a.HorizontalAlign switch
        {
            "CENTER" => from + (across - item.Width) / 2 + a.HorizontalOffset * Unit,
            "RIGHT" or "OUTSIDE" => from + across - item.Width - a.HorizontalOffset * Unit,
            _ => from + a.HorizontalOffset * Unit,
        };
        var (start, down) = a.VerticalRelativeTo switch { "PAPER" => (0, _frame.Height), "PAGE" => (_frame.Top, _frame.Height - _frame.Top - _frame.Bottom), _ => (top, 0) };
        var y = a.VerticalRelativeTo is "PAPER" or "PAGE" ? a.VerticalAlign switch
        {
            "CENTER" => start + (down - item.Height) / 2 + a.VerticalOffset * Unit,
            "BOTTOM" or "OUTSIDE" => start + down - item.Height - a.VerticalOffset * Unit,
            _ => start + a.VerticalOffset * Unit,
        } : start + a.VerticalOffset * Unit;
        return (x, y);
    }

    private int _pageNumber = 1;

    private void HeadAndFoot(HSection section, Frame frame, int first, int end)
    {
        if (section.Headers.Count == 0 && section.Footers.Count == 0)
            return;
        _frame = frame;
        for (var i = first; i < end; i++)
        {
            _ct.ThrowIfCancellationRequested();
            _pageNumber = (section.StartPageNumber ?? first + 1) + i - first;
            var page = Pages[i];
            var even = _pageNumber % 2 == 0;
            HHeaderFooter? Pick(List<HHeaderFooter> list) =>
                list.FirstOrDefault(h => h.Pages == (even ? HPageType.Even : HPageType.Odd)) ?? list.FirstOrDefault(h => h.Pages == HPageType.Both);
            if (Pick(section.Headers) is { } header && !(i == first && section.HideFirstHeader))
                PutAt(Lay(header.Blocks, frame.TextWidth, 1), page, _ => Math.Min(frame.HeaderTop, frame.Top));
            if (Pick(section.Footers) is { } footer && !(i == first && section.HideFirstFooter))
                PutAt(Lay(footer.Blocks, frame.TextWidth, 1), page, height => frame.Height - Math.Min(frame.FooterBottom, frame.Bottom) - height);
        }

        void PutAt(List<Strip> strips, LaidPage page, Func<float, float> top)
        {
            var y = top(strips.Sum(s => s.Before + s.Height));
            foreach (var strip in strips)
            {
                y += strip.Before;
                Put(strip.Marks, page.Behind, frame.Left, y);
                foreach (var item in strip.Floats ?? [])
                {
                    var (x, at) = PlaceOf(item, frame.Left, frame.TextWidth, y);
                    Put(item.Marks, page.Behind, x, at);
                }
                y += strip.Height;
            }
        }
    }

    private List<Strip> NoteStrips(List<(int Number, HNote Note)> notes)
    {
        var strips = new List<Strip>();
        foreach (var (number, note) in notes)
        {
            var lines = Lay(note.Blocks, _frame.TextWidth - 14, 2);
            var look = new TextLook("", "", 7, false, false, Ink, null, false, false, 0, 0);
            for (var i = 0; i < lines.Count; i++)
            {
                foreach (var mark in lines[i].Marks)
                    mark.Move(14, 0);
                if (i == 0)
                    AddText(lines[i].Marks, _fonts.Set(number.ToString(), look), look, 0, 8);
                lines[i].Height += lines[i].Before;
                if (lines[i].Before > 0)
                    foreach (var mark in lines[i].Marks)
                        mark.Move(0, lines[i].Before);
                strips.Add(lines[i]);
            }
        }
        return strips;
    }

    // ───────── Blocks ─────────

    /// <summary>Places text may not go: x from, x to, y from, y to.</summary>
    private sealed class Obstacles
    {
        public readonly List<(float Left, float Right, float Top, float Bottom)> Boxes = [];
    }

    private List<Strip> Lay(IReadOnlyList<HBlock> blocks, float width, int depth)
    {
        var strips = new List<Strip>();
        if (depth > MaxDepth)
            return strips;
        var obstacles = new Obstacles();
        float y = 0;
        foreach (var block in blocks)
        {
            _ct.ThrowIfCancellationRequested();
            var first = strips.Count;
            if (block is HParagraph paragraph)
                Paragraph(paragraph, width, strips, obstacles, y, depth);
            else if (block is HTable table)
                Table(table, width, strips, depth);
            for (var i = first; i < strips.Count; i++)
                y += strips[i].Before + strips[i].Height;
        }
        return strips;
    }

    private static float HeadingSize(int level) => level switch { 1 => 20, 2 => 16, 3 => 13.5f, 4 => 12, _ => 11 };

    private static SKColor? ColorOf(string? text) => text is { Length: > 0 } && SKColor.TryParse(text, out var color) ? color.WithAlpha(255) : null;

    private static TextLook LookOf(HCharFormat f, int heading)
    {
        var size = f.Size is > 0 and var given ? given * Unit : heading > 0 ? HeadingSize(heading) : 10.5f;
        var small = f.Superscript == true || f.Subscript == true;
        return new TextLook(f.Font ?? f.EastAsianFont ?? "", f.EastAsianFont ?? "", small ? size * 0.62f : size, f.Bold ?? heading > 0, f.Italic == true,
            ColorOf(f.Color) ?? Ink, ColorOf(f.Shade), f.Underline == true, f.Strike == true,
            f.Superscript == true ? size * 0.36f : f.Subscript == true ? -size * 0.14f : 0, (f.Spacing ?? 0) * size / 100f);
    }

    /// <summary>A piece of a line: a word, a gap, a tab, a break or a picture.</summary>
    private sealed class Atom
    {
        public SetText? Text;
        public TextLook Look;
        public float Width, Height;       // Height: of a picture
        public bool Space, Tab, Break;
        public List<Mark>? Marks;         // a picture or box standing in the line
        public (int, HNote)? Note;
    }

    private void Paragraph(HParagraph paragraph, float width, List<Strip> strips, Obstacles obstacles, float flowY, int depth)
    {
        var f = paragraph.Format;
        var heading = paragraph.HeadingLevel;
        var atoms = new List<Atom>();
        var floats = new List<Floating>();
        Atoms(paragraph.Inlines, width, atoms, floats, heading, null, depth);

        float left = (f.Left ?? 0) * Unit, right = (f.Right ?? 0) * Unit, firstLine = (f.FirstLine ?? 0) * Unit;
        // Room between paragraphs only where the file leaves it to the reader.
        var before = f.Before is { } b ? b * Unit : heading > 0 ? HeadingSize(heading) * 0.8f : 0;
        var after = f.After is { } a ? a * Unit : heading > 0 ? 5 : paragraph.List is null && f.LineSpacing is null ? 6 : 2;
        var rightToLeft = f.RightToLeft == true;
        var align = f.Align ?? HAlign.Left;
        if (rightToLeft)
            (left, right, align) = (right, left, align switch { HAlign.Left => HAlign.Right, HAlign.Right => HAlign.Left, _ => align });
        if (width - left - right < 24)
            (left, right) = (Math.Max(0, Math.Min(left, width - 24)), 0);

        Atom? label = null;
        if (paragraph.List is { } list)
        {
            if (f.Left is null)
                (left, firstLine) = ((list.Level + 1) * 20, -14);
            if (list.Numbered && Label(list) is { Length: > 0 } text)
            {
                var look = LookOf(paragraph.MarkFormat, heading);
                if (atoms.FirstOrDefault(x => x.Text is not null) is { } near)
                    look = look with { Size = near.Look.Size, Color = paragraph.MarkFormat.Color is null ? near.Look.Color : look.Color, Family = look.Family.Length > 0 ? look.Family : near.Look.Family };
                label = new Atom { Text = _fonts.Set(text, look), Look = look with { Underline = false, Strike = false } };
                label.Width = label.Text.Width;
            }
        }

        var strip = new Strip { Before = before, NewPage = paragraph.PageBreakBefore, NewColumn = paragraph.ColumnBreakBefore, Columns = paragraph.ColumnsChange };
        float y = flowY + before;
        Reserve(floats, strip, obstacles, width, y);

        var line = new List<Atom>();
        var start = 0;
        var isFirst = true;
        var lines = new List<Strip>();
        var mark = LookOf(paragraph.MarkFormat, heading);
        do
        {
            // Where this line may run: between the indents, beside pictures the text flows around.
            float from = left + (isFirst ? firstLine : 0), to = width - right;
            var indent = from;
            var guess = atoms.Count > start ? Math.Max(atoms[start].Look.Size, 8) * 1.3f : 12;
            for (var round = 0; round < 40; round++)
            {
                var (l, r) = (from, to);
                float skip = 0;
                foreach (var box in obstacles.Boxes)
                {
                    if (box.Bottom <= y || box.Top >= y + guess || box.Right <= l || box.Left >= r)
                        continue;
                    if (box.Left - l < 60 && r - box.Right < 60)
                        skip = Math.Max(skip, box.Bottom - y);
                    else if (box.Left - l < r - box.Right)
                        l = box.Right;
                    else
                        r = box.Left;
                }
                if (skip <= 0)
                {
                    (from, to) = (l, r);
                    break;
                }
                strip.Before += lines.Count == 0 ? skip : 0;
                if (lines.Count > 0)
                    lines[^1].Height += skip;
                y += skip;
            }
            if (label is not null && isFirst)
            {
                // The number stands in the hanging indent, the text at its edge.
                from = Math.Max(firstLine < 0 ? left : from, from + label.Width + 4);
            }
            start = Break(atoms, start, Math.Max(10, to - from), line, from - left, f.Tabs, width - left - right);
            var end = start >= atoms.Count || line.Count > 0 && line[^1].Break;
            var row = isFirst ? strip : new Strip();
            Line(row, line, from, to, end && align == HAlign.Justify ? (rightToLeft ? HAlign.Right : HAlign.Left) : align, f, mark, rightToLeft);
            if (label is not null && isFirst)
            {
                var baseline = row.Marks.OfType<TextMark>().FirstOrDefault() is { } text ? text.Top + (line.FirstOrDefault(x => x.Text is not null)?.Look.Size ?? label.Look.Size) : row.Height * 0.75f;
                AddText(row.Marks, label.Text!, label.Look, rightToLeft ? width - indent - label.Width : indent, baseline);
            }
            foreach (var atom in line)
            {
                if (atom.Note is not { } note)
                    continue;
                if (note.Item2.Endnote || depth > 0)
                    _endnotes.Add(note);
                else
                    (row.Notes ??= []).Add(note);
            }
            y += row.Height;
            lines.Add(row);
            isFirst = false;
        }
        while (start < atoms.Count);

        lines[^1].Height += after;
        if (heading > 0 || f.KeepWithNext == true)
            foreach (var row in lines)
                row.KeepNext = true;
        else if (lines.Count > 2)
            lines[0].KeepNext = lines[^2].KeepNext = true; // no single line alone on a page
        strips.AddRange(lines);
    }

    private void Reserve(List<Floating> floats, Strip strip, Obstacles obstacles, float width, float y)
    {
        foreach (var item in floats)
        {
            (strip.Floats ??= []).Add(item);
            if (item.Anchor.Wrap is "BEHIND_TEXT" or "IN_FRONT_OF_TEXT" || item.Anchor.VerticalRelativeTo is "PAPER" or "PAGE")
                continue;
            var (x, top) = PlaceOf(item, 0, width, y);
            if (item.Anchor.HorizontalRelativeTo is "PAPER" or "PAGE")
                x -= _frame.Left;
            obstacles.Boxes.Add(item.Anchor.Wrap == "TOP_AND_BOTTOM" ? (-1e5f, 1e5f, top, top + item.Height) : (x - 7, x + item.Width + 7, top, top + item.Height));
        }
    }

    // ───────── Pieces of a line ─────────

    private void Atoms(IReadOnlyList<HInline> inlines, float width, List<Atom> atoms, List<Floating> floats, int heading, SKColor? link, int depth)
    {
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case HText text:
                {
                    var look = LookOf(text.Format, heading);
                    Words(text.Text, link is { } blue && text.Format.Color is null ? look with { Color = blue } : look, atoms);
                    break;
                }
                case HLineBreak br:
                    atoms.Add(new Atom { Break = true, Look = LookOf(br.Format, heading) });
                    break;
                case HTab tab:
                    atoms.Add(new Atom { Tab = true, Look = LookOf(tab.Format, heading) });
                    break;
                case HLink inner:
                    Atoms(inner.Content, width, atoms, floats, heading, LinkInk, depth);
                    break;
                case HField field:
                    Words(field.Kind == HFieldKind.PageNumber ? _pageNumber.ToString() : Pages.Count.ToString(), LookOf(field.Format, heading), atoms);
                    break;
                case HNote note:
                {
                    var number = ++_notes;
                    var look = LookOf(new HCharFormat(Superscript: true), heading);
                    var set = _fonts.Set(number.ToString(), look);
                    atoms.Add(new Atom { Text = set, Look = look, Width = set.Width, Note = (number, note) });
                    break;
                }
                case HImage image:
                {
                    var (w, h, marks) = Picture(image, width);
                    Object(w, h, marks, image.Anchor);
                    break;
                }
                case HTextBox box:
                    Object(box.Width * Unit, box.Height * Unit, Box(box, depth), box.Anchor);
                    break;
                case HShape shape:
                    Object(shape.Width * Unit, shape.Height * Unit, Drawn(shape), shape.Anchor);
                    break;
            }
        }

        void Object(float w, float h, List<Mark> marks, HAnchor? anchor)
        {
            if (anchor is null)
                atoms.Add(new Atom { Width = w, Height = Math.Max(h, 0.1f), Marks = marks });
            else
                floats.Add(new Floating(anchor, w, h, marks));
        }
    }

    private void Words(string text, TextLook look, List<Atom> atoms)
    {
        var from = 0;
        void Flush(int to)
        {
            if (to <= from)
                return;
            var set = _fonts.Set(text[from..to], look);
            atoms.Add(new Atom { Text = set, Look = look, Width = set.Width });
            from = to;
        }
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\t')
            {
                Flush(i);
                atoms.Add(new Atom { Tab = true, Look = look });
                from = i + 1;
            }
            else if (c == '\n')
            {
                Flush(i);
                atoms.Add(new Atom { Break = true, Look = look });
                from = i + 1;
            }
            else if (c is ' ' or '\u3000')
            {
                Flush(i);
                var end = i + 1;
                while (end < text.Length && text[end] == c)
                    end++;
                var set = _fonts.Set(text[i..end], look);
                atoms.Add(new Atom { Text = set, Look = look, Width = set.Width, Space = true });
                from = end;
                i = end - 1;
            }
            else if (c is '-' or '\u2013' or '\u2014' or '/' or '\u200B' && i > from && i + 1 < text.Length && !char.IsDigit(text[i + 1]))
                Flush(i + 1);
            else if (c is >= '\u2E80' and <= '\uD7FF' or >= '\uF900' and <= '\uFAFF' or >= '\uFF00' and <= '\uFFEF')
            {
                // Chinese and Japanese break anywhere, but no line starts with a full stop.
                if (c is not ('\u3001' or '\u3002' or '\uFF0C' or '\uFF0E' or '\uFF01' or '\uFF1F' or '\u300D' or '\uFF09'))
                    Flush(i);
            }
        }
        Flush(text.Length);
    }

    /// <summary>Fills a line from <paramref name="start"/>; returns where the next one begins.</summary>
    private int Break(List<Atom> atoms, int start, float room, List<Atom> line, float offset, IReadOnlyList<HTabStop>? tabs, float textWidth)
    {
        line.Clear();
        float x = 0;
        var i = start;
        // Back to the last place between two words: pieces that touch belong together.
        var lastGap = -1;
        while (i < atoms.Count)
        {
            var atom = atoms[i];
            if (atom.Break)
            {
                line.Add(atom);
                return i + 1;
            }
            if (atom.Tab)
            {
                atom.Width = TabWidth(atoms, i, x + offset, tabs, textWidth, out atom.Marks);
                if (x + atom.Width > room + 0.01f && line.Count > 0 && atom.Width > 1)
                    atom.Width = Math.Max(1, room - x);
            }
            else if (!atom.Space && x + atom.Width > room + 0.05f)
            {
                if (line.Count == 0 || lastGap < 0)
                {
                    if (line.Count > 0)
                        return i;
                    if (atom.Text is null || atom.Width <= room || atom.Text.Pieces.Count != 1 || atom.Text.Pieces[0].Text.Length < 2 || atom.Text.Pieces[0].Glyphs is not null)
                    {
                        line.Add(atom); // too wide, and nothing to do about it
                        return i + 1;
                    }
                    // A word longer than the line: as many letters as fit.
                    var text = atom.Text.Pieces[0].Text;
                    var fits = Math.Clamp((int)(text.Length * room / atom.Width), 1, text.Length - 1);
                    while (fits > 1 && _fonts.Set(text[..fits], atom.Look).Width > room)
                        fits--;
                    if (char.IsHighSurrogate(text[fits - 1]))
                        fits = fits > 1 ? fits - 1 : Math.Min(text.Length, fits + 1);
                    if (fits >= text.Length)
                    {
                        line.Add(atom);
                        return i + 1;
                    }
                    SetText head = _fonts.Set(text[..fits], atom.Look), tail = _fonts.Set(text[fits..], atom.Look);
                    atoms[i] = new Atom { Text = tail, Look = atom.Look, Width = tail.Width };
                    line.Add(new Atom { Text = head, Look = atom.Look, Width = head.Width });
                    return i;
                }
                var keep = lastGap - start + 1;
                line.RemoveRange(keep, line.Count - keep);
                return lastGap + 1;
            }
            // Between this piece and the next a line may end, unless they form one word ("kalın"+"laştırma").
            line.Add(atom);
            x += atom.Width;
            if (atom.Space || atom.Tab || atom.Marks is not null || atom.Text is { Pieces: [.., var last] } && (last.Text[^1] is '-' or '/' or '\u2013' or '\u2014' or '\u200B' or >= '\u2E80')
                || i + 1 < atoms.Count && (atoms[i + 1].Space || atoms[i + 1].Marks is not null && !atoms[i + 1].Tab))
                lastGap = i;
            i++;
        }
        return i;
    }

    private static float TabWidth(List<Atom> atoms, int at, float x, IReadOnlyList<HTabStop>? tabs, float textWidth, out List<Mark>? leader)
    {
        leader = null;
        foreach (var stop in tabs ?? [])
        {
            var place = stop.Position * Unit;
            if (place <= x + 0.5f)
                continue;
            float following = 0;
            for (var i = at + 1; i < atoms.Count && !atoms[i].Tab && !atoms[i].Break; i++)
                following += atoms[i].Width;
            var width = stop.Kind switch { HTabKind.Right or HTabKind.Decimal => place - x - following, HTabKind.Center => place - x - following / 2, _ => place - x };
            width = Math.Max(width, 2);
            if (stop.Leader is not ("NONE" or "" or null) && width > 8)
                leader = [new LineMark(3, 0, width - 3, 0, 0.7f, SKColors.Gray, stop.Leader == "SOLID" ? null : [0.8f, 2.4f])];
            return width;
        }
        const float Step = 35.4f;
        return Math.Max(2, (MathF.Floor((x + 0.5f) / Step) + 1) * Step - x);
    }

    /// <summary>Puts the pieces of a line in their places.</summary>
    private void Line(Strip strip, List<Atom> line, float from, float to, HAlign align, HParaFormat format, TextLook mark, bool rightToLeft)
    {
        var last = line.Count - 1;
        while (last >= 0 && (line[last].Space || line[last].Break))
            last--;
        var shown = line.Take(last + 1).ToList();

        float ascent = 0, descent = 0, size = 0, box = 0;
        foreach (var atom in shown.Count > 0 ? shown : line)
        {
            if (atom.Marks is not null && !atom.Tab)
            {
                box = Math.Max(box, atom.Height);
                continue;
            }
            if (atom.Text is null && !atom.Break && !atom.Tab)
                continue;
            var (up, down) = _fonts.Metrics(atom.Look);
            (ascent, descent, size) = (Math.Max(ascent, up + atom.Look.Rise), Math.Max(descent, down - atom.Look.Rise), Math.Max(size, atom.Look.Size));
        }
        if (size == 0 && box == 0)
        {
            (ascent, descent) = _fonts.Metrics(mark);
            size = mark.Size;
        }
        var natural = ascent + descent;
        var height = format.LineSpacing switch
        {
            { Kind: HLineSpacingKind.Percent, Value: var percent } => size * percent / 100f,
            { Kind: HLineSpacingKind.Fixed, Value: var exact } => exact * Unit,
            { Kind: HLineSpacingKind.AtLeast, Value: var least } => Math.Max(natural, least * Unit),
            _ => size * 1.42f,
        };
        var baseline = (height - natural) / 2 + ascent;
        if (box > 0 && box + 1 > baseline)
        {
            // A picture stands on the line and pushes it down.
            height += box + 1 - baseline;
            baseline = box + 1;
        }

        var used = shown.Sum(a => a.Width);
        var free = to - from - used;
        var gaps = align is HAlign.Justify or HAlign.Distribute && free > 0 && !shown.Any(a => a.Tab) ? shown.Count(a => a.Space) : 0;
        var stretch = gaps > 0 ? free / gaps : 0;
        var x = from + (align switch { HAlign.Center => Math.Max(0, free / 2), HAlign.Right => Math.Max(0, free), _ => 0 });
        if (rightToLeft || shown.Any(a => a.Text?.RightToLeft == true))
            shown = Reorder(shown, rightToLeft);
        foreach (var atom in shown)
        {
            var wide = atom.Width + (atom.Space ? stretch : 0);
            if (atom.Tab && atom.Marks is { } leader)
                Put(leader, strip.Marks, x, baseline - 1);
            else if (atom.Marks is { } marks)
                Put(marks, strip.Marks, x, baseline - atom.Height);
            else if (atom.Text is { } text)
                AddText(strip.Marks, text, atom.Look, x, baseline, wide, atom.Space);
            x += wide;
        }
        strip.Height = Math.Max(height, 0.1f);
    }

    /// <summary>Arabic and Hebrew words run from the right, numbers and Latin words between them from the left.</summary>
    private static List<Atom> Reorder(List<Atom> line, bool rightToLeft)
    {
        var right = new bool[line.Count];
        for (var i = 0; i < line.Count; i++)
        {
            if (line[i].Text is { } text && !line[i].Space)
                right[i] = text.RightToLeft;
            else
            {
                var before = i > 0 ? right[i - 1] : rightToLeft;
                var next = line.Skip(i + 1).FirstOrDefault(a => a.Text is not null && !a.Space)?.Text?.RightToLeft ?? rightToLeft;
                right[i] = before == next ? before : rightToLeft;
            }
        }
        var result = new List<Atom>();
        for (var i = 0; i < line.Count;)
        {
            var j = i;
            while (j < line.Count && right[j] == right[i])
                j++;
            var run = line.GetRange(i, j - i);
            if (right[i])
                run.Reverse();
            if (rightToLeft)
                result.InsertRange(0, run);
            else
                result.AddRange(run);
            i = j;
        }
        return result;
    }

    private static void AddText(List<Mark> marks, SetText text, TextLook look, float x, float baseline, float? width = null, bool space = false)
    {
        var wide = width ?? text.Width;
        if (look.Shade is { } shade)
            marks.Add(new BoxMark(new SKRect(x, baseline - look.Size * 0.95f, x + wide, baseline + look.Size * 0.28f)) { Fill = shade });
        if (!space)
            foreach (var (part, glyphs, font, at) in text.Pieces)
                marks.Add(new TextMark(part, glyphs, font, look.Color, x + at, baseline - look.Rise));
        if (look.Underline)
            marks.Add(new LineMark(x, baseline + look.Size * 0.13f, x + wide, baseline + look.Size * 0.13f, look.Size * 0.06f, look.Color));
        if (look.Strike)
            marks.Add(new LineMark(x, baseline - look.Size * 0.28f, x + wide, baseline - look.Size * 0.28f, look.Size * 0.06f, look.Color));
    }

    // ───────── Pictures and boxes ─────────

    private (float Width, float Height, List<Mark> Marks) Picture(HImage image, float width)
    {
        if (!_pictures.TryGetValue(image.Path, out var picture))
            _pictures[image.Path] = picture = new PagePicture(image.Path);
        float w = (image.Width ?? 0) * Unit, h = (image.Height ?? 0) * Unit;
        if (w <= 0 && h <= 0)
            (w, h) = (picture.Width * 0.75f, picture.Height * 0.75f);
        else if (w <= 0)
            w = picture.Height > 0 ? h * picture.Width / picture.Height : h;
        else if (h <= 0)
            h = picture.Width > 0 ? w * picture.Height / picture.Width : w;
        // One that stands in the text stays on the page.
        if (image.Anchor is null)
        {
            var most = _frame.Height - _frame.Top - _frame.Bottom - 12;
            var k = Math.Min(1, Math.Min(width / Math.Max(w, 1), most / Math.Max(h, 1)));
            (w, h) = (w * k, h * k);
        }
        return (w, h, [new PictureMark(picture, new SKRect(0, 0, w, h))]);
    }

    private static float[]? Dashes(HBorderStyle style, float width) => style switch
    {
        HBorderStyle.Dash => [width * 4, width * 3],
        HBorderStyle.Dot => [width, width * 2],
        HBorderStyle.DashDot => [width * 4, width * 2, width, width * 2],
        _ => null,
    };

    private static BoxMark Outline(float width, float height, string? fill, HGradient? gradient, HBorder line, bool ellipse, int corner)
    {
        var thick = line.Style == HBorderStyle.None ? 0 : Math.Max(0.4f, (float)line.WidthMm * 2.8346f);
        return new BoxMark(new SKRect(0, 0, width, height))
        {
            Fill = ColorOf(fill), Gradient = gradient?.Colors.Select(c => ColorOf(c) ?? SKColors.White).ToArray(), GradientAngle = gradient?.Angle ?? 0,
            Line = thick > 0 ? ColorOf(line.Color) ?? Ink : null, LineWidth = thick, Dashes = Dashes(line.Style, thick), Ellipse = ellipse,
            Radius = ellipse ? 0 : Math.Min(width, height) * Math.Clamp(corner, 0, 100) / 200f,
        };
    }

    private static List<Mark> Drawn(HShape shape)
    {
        float w = shape.Width * Unit, h = shape.Height * Unit;
        if (shape.Kind != HShapeKind.Line)
            return [Outline(w, h, shape.Fill, shape.Gradient, shape.Line, shape.Kind == HShapeKind.Ellipse, shape.CornerRatio)];
        var thick = Math.Max(0.4f, (float)shape.Line.WidthMm * 2.8346f);
        var (x1, x2) = shape.FlipHorizontal ? (w, 0) : (0f, w);
        var (y1, y2) = shape.FlipVertical ? (h, 0) : (0f, h);
        return shape.Line.Style == HBorderStyle.None ? [] : [new LineMark(x1, y1, x2, y2, thick, ColorOf(shape.Line.Color) ?? Ink, Dashes(shape.Line.Style, thick))];
    }

    private List<Mark> Box(HTextBox box, int depth)
    {
        float w = box.Width * Unit, h = box.Height * Unit;
        var marks = new List<Mark> { Outline(w, h, box.Fill, box.Gradient, box.Line, box.Shape == HShapeKind.Ellipse, box.CornerRatio) };
        float left = box.Padding.Left * Unit, right = box.Padding.Right * Unit, top = box.Padding.Top * Unit, bottom = box.Padding.Bottom * Unit;
        var strips = Lay(box.Blocks, Math.Max(8, w - left - right), depth + 1);
        Stack(strips, marks, left, top, Math.Max(0, h - top - bottom), box.VerticalAlign);
        return marks;
    }

    /// <summary>Strips one under another in a box or cell. Returns their height.</summary>
    private float Stack(List<Strip> strips, List<Mark> marks, float x, float y, float height, HVerticalAlign align)
    {
        var total = strips.Select((s, i) => (i > 0 ? s.Before : 0) + s.Height).Sum();
        var at = y + align switch { HVerticalAlign.Center => (height - total) / 2, HVerticalAlign.Bottom => height - total, _ => 0 };
        if (at < y && align != HVerticalAlign.Center)
            at = y;
        for (var i = 0; i < strips.Count; i++)
        {
            if (i > 0)
                at += strips[i].Before;
            Put(strips[i].Marks, marks, x, at);
            foreach (var item in strips[i].Floats ?? [])
                Put(item.Marks, marks, x + (item.Anchor.HorizontalRelativeTo is "PAPER" or "PAGE" ? 0 : item.Anchor.HorizontalOffset * Unit), at + (item.Anchor.VerticalRelativeTo is "PAPER" or "PAGE" ? 0 : item.Anchor.VerticalOffset * Unit));
            at += strips[i].Height;
        }
        return total;
    }

    // ───────── Lists ─────────

    private string Label(HListRef list)
    {
        var levels = list.Numbering.Levels;
        if (levels.Count == 0)
            return "•";
        var index = Math.Clamp(list.Level, 0, levels.Count - 1);
        var level = levels[index];
        if (!_counters.TryGetValue(list.Numbering, out var counters))
            _counters[list.Numbering] = counters = [.. levels.Select(l => l.Start - 1)];
        if (level.Bullet)
            return level.Text.Length == 0 ? "•" : Bullet(level.Text);
        counters[index]++;
        for (var i = index + 1; i < counters.Length; i++)
            counters[i] = levels[i].Start - 1;
        var text = level.Text;
        for (var i = levels.Count; i >= 1; i--)
            text = text.Replace("^" + i, Number(i - 1 == index ? counters[index] : Math.Max(counters[i - 1], levels[i - 1].Start), levels[i - 1].Format), StringComparison.Ordinal);
        return text;
    }

    /// <summary>Word's bullets come from symbol fonts, whose characters mean nothing elsewhere.</summary>
    private static string Bullet(string text) => text[0] switch
    {
        '\uF0B7' or '\u00B7' => "•",
        '\uF0A7' or '\uF06E' => "▪",
        '\uF0D8' => "➢",
        '\uF0FC' => "✓",
        '\uF076' => "❖",
        'o' when text.Length == 1 => "○",
        >= '\uE000' and <= '\uF8FF' => "•",
        _ => text,
    };

    private static string Number(int value, string format)
    {
        switch (format)
        {
            case "LATIN_SMALL" or "LATIN_CAPITAL":
            {
                var text = "";
                for (var n = value; n > 0; n = (n - 1) / 26)
                    text = (char)('A' + (n - 1) % 26) + text;
                return format == "LATIN_SMALL" ? text.ToLowerInvariant() : text;
            }
            case "ROMAN_SMALL" or "ROMAN_CAPITAL":
            {
                var text = "";
                var rest = Math.Clamp(value, 0, 3999);
                foreach (var (size, letters) in new[] { (1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"), (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I") })
                    for (; rest >= size; rest -= size)
                        text += letters;
                return format == "ROMAN_SMALL" ? text.ToLowerInvariant() : text;
            }
            case "HANGUL_SYLLABLE" when value is >= 1 and <= 14:
                return "가나다라마바사아자차카타파하"[value - 1].ToString();
            case "CIRCLED_DIGIT" when value is >= 1 and <= 20:
                return ((char)('\u2460' + value - 1)).ToString();
            default:
                return value.ToString();
        }
    }

    // ───────── Tables ─────────

    private void Table(HTable table, float width, List<Strip> strips, int depth)
    {
        // Every cell gets its column; cells from rows above reach down into later rows.
        var taken = new HashSet<(int, int)>();
        var cells = new List<(HCell Cell, int Row, int Column, int Rows, int Columns)>();
        var count = Math.Max(1, table.ColumnCount);
        for (var r = 0; r < table.Rows.Count; r++)
        {
            var c = 0;
            foreach (var cell in table.Rows[r].Cells)
            {
                if (cell.Column >= 0)
                    c = cell.Column;
                while (taken.Contains((r, c)))
                    c++;
                int down = Math.Clamp(cell.RowSpan, 1, table.Rows.Count - r), across = Math.Clamp(cell.ColSpan, 1, 1000);
                for (var i = 0; i < down; i++)
                    for (var j = 0; j < across; j++)
                        taken.Add((r + i, c + j));
                cells.Add((cell, r, c, down, across));
                c += across;
                count = Math.Max(count, c);
            }
        }
        if (cells.Count == 0)
            return;

        var pad = table.CellMargin ?? new HInsets(540, 540, 200, 200);
        var widths = Widths(table, cells, count, width, pad, depth);
        var edges = new float[count + 1];
        for (var i = 0; i < count; i++)
            edges[i + 1] = edges[i] + widths[i];
        var left = table.Align switch { HAlign.Center => (width - edges[^1]) / 2, HAlign.Right => width - edges[^1], _ => table.Indent * Unit };

        foreach (var caption in Lay(table.Caption, width, depth + 1))
            strips.Add(caption);

        var contents = new (List<Strip> Strips, float Height, HInsets Pad)[cells.Count];
        var heights = new float[table.Rows.Count];
        for (var r = 0; r < heights.Length; r++)
            heights[r] = (table.Rows[r].Height ?? 0) * Unit;
        for (var i = 0; i < cells.Count; i++)
        {
            var (cell, _, column, _, across) = cells[i];
            var own = cell.CellMargin ?? pad;
            var inner = Math.Max(6, edges[column + across] - edges[column] - (own.Left + own.Right) * Unit);
            var laid = Lay(cell.Blocks, inner, depth + 1);
            // The room under the last paragraph is not for cells without a layout of their own.
            var tall = laid.Select((s, n) => (n > 0 ? s.Before : 0) + s.Height).Sum() + (own.Top + own.Bottom) * Unit;
            contents[i] = (laid, tall, own);
        }
        foreach (var rows in new[] { 1, 2 }) // single rows first: what spans several only adds what is missing
        {
            for (var i = 0; i < cells.Count; i++)
            {
                var (_, row, _, down, _) = cells[i];
                if (down == 1 != (rows == 1))
                    continue;
                var have = 0f;
                for (var r = row; r < row + down; r++)
                    have += heights[r];
                if (contents[i].Height > have)
                    heights[row + down - 1] += contents[i].Height - have;
            }
        }

        var rowStrips = new Strip[table.Rows.Count];
        for (var r = 0; r < rowStrips.Length; r++)
            rowStrips[r] = new Strip { Height = Math.Max(heights[r], 1) };
        for (var i = 0; i < cells.Count; i++)
        {
            var (cell, row, column, down, across) = cells[i];
            float x = left + edges[column], w = edges[column + across] - edges[column], h = 0;
            for (var r = row; r < row + down; r++)
                h += rowStrips[r].Height;
            for (var r = row; r < row + down - 1; r++)
                rowStrips[r].KeepNext = true;
            var marks = rowStrips[row].Marks;
            if (ColorOf(cell.Fill) is { } fill)
                marks.Add(new BoxMark(new SKRect(x, 0, x + w, h)) { Fill = fill });
            var (laid, _, own) = contents[i];
            Stack(laid, marks, x + own.Left * Unit, own.Top * Unit, h - (own.Top + own.Bottom) * Unit, cell.VerticalAlign);
            var borders = cell.Borders ?? table.Borders ?? HBorders.Grid;
            Side(borders.Left, x, 0, x, h);
            Side(borders.Right, x + w, 0, x + w, h);
            Side(borders.Top, x, 0, x + w, 0);
            Side(borders.Bottom, x, h, x + w, h);

            void Side(HBorder border, float x1, float y1, float x2, float y2)
            {
                if (border.Style == HBorderStyle.None || border.WidthMm <= 0)
                    return;
                var thick = Math.Max(0.35f, (float)border.WidthMm * 2.8346f);
                marks.Add(new LineMark(x1, y1, x2, y2, thick, ColorOf(border.Color) ?? Ink, Dashes(border.Style, thick)));
            }
        }
        var head = table.Rows.TakeWhile(r => r.Header).Count();
        if (head > 0 && head < rowStrips.Length && head <= 4)
        {
            var top = rowStrips.Take(head).ToList();
            for (var r = 0; r < head; r++)
                rowStrips[r].KeepNext = true;
            // Copies of the marks as they are now, before the first page moves them.
            var copy = top.Select(s =>
            {
                var kept = new Strip { Height = s.Height };
                kept.Marks.AddRange(s.Marks);
                return kept;
            }).ToList();
            for (var r = 0; r < head; r++)
            {
                var own = rowStrips[r].Marks.ToList();
                rowStrips[r].Marks.Clear();
                rowStrips[r].Marks.AddRange(Copies(own));
            }
            for (var r = head; r < rowStrips.Length; r++)
                rowStrips[r].Head = copy;
        }
        rowStrips[0].NewPage = table.PageBreakBefore;
        rowStrips[0].Before = table.Tight ? 0 : 2;
        rowStrips[^1].Height += table.Tight ? 0 : 6;
        strips.AddRange(rowStrips);
    }

    private float[] Widths(HTable table, List<(HCell Cell, int Row, int Column, int Rows, int Columns)> cells, int count, float width, HInsets pad, int depth)
    {
        var widths = new float[count];
        if (table.ColumnWidths is { Length: > 0 } given)
        {
            for (var i = 0; i < count; i++)
                widths[i] = i < given.Length ? Math.Max(2, given[i] * Unit) : 20;
            var total = widths.Sum();
            // Wider than the page allows: smaller, but not for a table that merely reaches into the margin.
            var most = depth > 0 ? width : width + _frame.Right * 0.8f;
            if (total > most)
                for (var i = 0; i < count; i++)
                    widths[i] *= most / total;
            return widths;
        }
        if (table.RelativeWidths is { Length: > 0 } shares && shares.Any(s => s > 0))
        {
            var open = Math.Max(0, 1 - shares.Sum());
            var empty = Math.Max(1, shares.Count(s => s <= 0) + Math.Max(0, count - shares.Length));
            for (var i = 0; i < count; i++)
                widths[i] = width * (float)(i < shares.Length && shares[i] > 0 ? shares[i] : Math.Max(open / empty, 0.02));
            return widths;
        }
        // As wide as the contents want, and at least as wide as their longest word.
        var least = new float[count];
        foreach (var (cell, _, column, _, across) in cells)
        {
            if (across > 1)
                continue;
            float line = 0, word = 0;
            foreach (var paragraph in cell.Blocks.OfType<HParagraph>())
            {
                var atoms = new List<Atom>();
                Atoms([.. paragraph.Inlines.Where(i => i is HText or HLink or HImage or HLineBreak)], width, atoms, [], 0, null, depth);
                float sum = 0;
                foreach (var atom in atoms)
                {
                    sum = atom.Break ? 0 : sum + atom.Width;
                    line = Math.Max(line, sum);
                    word = Math.Max(word, atom.Space ? 0 : atom.Width);
                }
            }
            var room = (pad.Left + pad.Right) * Unit + 1;
            widths[column] = Math.Max(widths[column], line + room);
            least[column] = Math.Max(least[column], Math.Min(word + room, width * 0.5f));
        }
        for (var i = 0; i < count; i++)
            widths[i] = Math.Max(widths[i], 14);
        var sumAll = widths.Sum();
        if (sumAll <= width)
            return widths;
        var fixedWidth = least.Sum();
        if (fixedWidth >= width)
        {
            for (var i = 0; i < count; i++)
                widths[i] = width * Math.Max(least[i], 4) / Math.Max(fixedWidth, 1);
            return widths;
        }
        var extra = widths.Select((w, i) => Math.Max(0, w - least[i])).ToArray();
        var share = (width - fixedWidth) / Math.Max(extra.Sum(), 1);
        for (var i = 0; i < count; i++)
            widths[i] = least[i] + extra[i] * share;
        return widths;
    }
}
