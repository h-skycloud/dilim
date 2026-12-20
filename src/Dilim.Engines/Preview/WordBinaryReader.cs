// Reads the .doc files of Word 97–2003 into the document model for the preview: text, fonts, colours, paragraphs,
// lists, tables and JPEG / PNG pictures. Written from Microsoft's published description of the format ([MS-DOC]).

using System.Buffers.Binary;
using System.Text;
using Dilim.Engines.Hwp.Hwpx;
using OpenMcdf;

namespace Dilim.Engines.Preview;

internal sealed class WordBinaryReader
{
    private const int Twip = 5; // in HWPUNIT
    private const int MostCharacters = 3_000_000;

    /// <summary>The 16 colours of old Word documents, by their number.</summary>
    private static readonly string?[] Palette =
    [
        null, "#000000", "#0000FF", "#00FFFF", "#00FF00", "#FF00FF", "#FF0000", "#FFFF00", "#FFFFFF", "#000080", "#008080", "#008000", "#800080", "#800000", "#808000",
        "#808080", "#C0C0C0",
    ];

    private readonly byte[] _main, _table, _data;
    private readonly string _media;
    private readonly List<string> _fonts = [];
    private readonly Dictionary<int, Style> _styles = [];
    private readonly List<HNumbering?> _lists = [];
    private readonly Encoding _latin;

    private sealed record Style(int Kind, int Base, int Heading, byte[] Paragraph, byte[] Character);

    /// <summary>Text at <paramref name="Offset"/> of the main stream, one or two bytes a character.</summary>
    private readonly record struct Piece(int From, int To, int Offset, bool Narrow);

    /// <summary>Formatting of a stretch of the main stream.</summary>
    private readonly record struct Stretch(int From, int To, int Style, byte[] Sprms);

    /// <summary>Windows ANSI code page matching a Word FIB language ID (<c>lid</c> at offset 0x06).</summary>
    internal static int CodePageForLanguage(int lid) => (lid & 0x3FF) switch
    {
        0x1F => 1254,                                                   // Turkish
        0x05 or 0x0E or 0x15 or 0x18 or 0x1A or 0x1B or 0x24 => 1250,   // Central European
        0x02 or 0x19 or 0x22 or 0x23 or 0x2F or 0x3F or 0x40 => 1251,   // Cyrillic
        0x08 => 1253,                                                   // Greek
        0x0D => 1255,                                                   // Hebrew
        0x01 or 0x29 => 1256,                                           // Arabic / Farsi
        0x25 or 0x26 or 0x27 => 1257,                                   // Baltic
        0x2A => 1258,                                                   // Vietnamese
        0x1E => 874,                                                    // Thai
        _ => 1252,
    };

    private WordBinaryReader(byte[] main, byte[] table, byte[] data, string media)
    {
        (_main, _table, _data, _media) = (main, table, data, media);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        _latin = Encoding.GetEncoding(CodePageForLanguage(U16(main, 0x06)));
    }

    /// <param name="media">Folder for the pictures; made when there is one.</param>
    public static HDocument Read(string path, string media)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen);
        var main = Stream(root, "WordDocument");
        if (main.Length < 0x200 || U16(main, 0) != 0xA5EC)
            throw new InvalidDataException("Not a Word 97–2003 document.");
        var flags = U16(main, 0x0A);
        if ((flags & 0x0100) != 0)
            throw new InvalidDataException("preview.protected");
        return new WordBinaryReader(main, Stream(root, (flags & 0x0200) != 0 ? "1Table" : "0Table"), Stream(root, "Data"), media).Read();
    }

    private static byte[] Stream(RootStorage root, string name)
    {
        if (!root.TryOpenStream(name, out var stream))
            return [];
        using (stream)
        {
            var bytes = new byte[(int)Math.Min(stream.Length, 400_000_000)];
            stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            return bytes;
        }
    }

    // Out of range reads give zero: a damaged file shows what is left of it.
    private static int U16(ReadOnlySpan<byte> b, int at) => at >= 0 && at + 2 <= b.Length ? BinaryPrimitives.ReadUInt16LittleEndian(b[at..]) : 0;
    private static int I16(ReadOnlySpan<byte> b, int at) => (short)U16(b, at);
    private static int I32(ReadOnlySpan<byte> b, int at) => at >= 0 && at + 4 <= b.Length ? BinaryPrimitives.ReadInt32LittleEndian(b[at..]) : 0;

    private static byte[] Part(byte[] from, int at, int count) =>
        at < 0 || count <= 0 || at >= from.Length ? [] : from.AsSpan(at, Math.Min(count, from.Length - at)).ToArray();

    /// <summary>A part of the table stream that the header points to.</summary>
    private byte[] Table(int pair) => Part(_table, I32(_main, pair), I32(_main, pair + 4));

    private HDocument Read()
    {
        ReadFonts(Table(0x112));
        ReadStyles(Table(0xA2));
        ReadLists();
        var pieces = Pieces(Table(0x1A2));
        var characters = Stretches(Table(0xFA), paragraphs: false);
        var paragraphs = Stretches(Table(0x102), paragraphs: true);
        var end = Math.Min(I32(_main, 0x4C), MostCharacters); // the main text; notes and headers follow it

        var section = new HSection { Page = Page(Table(0xCA)) };
        Build(pieces, characters, paragraphs, end, section.Blocks);
        var document = new HDocument();
        document.Sections.Add(section);
        return document;
    }

    // ───────── Tables of the file ─────────

    private List<Piece> Pieces(byte[] clx)
    {
        var pieces = new List<Piece>();
        var at = 0;
        while (at < clx.Length && clx[at] == 1)
            at += 3 + U16(clx, at + 1);
        if (at >= clx.Length || clx[at] != 2)
        {
            // Saved without pieces: the text lies in one run.
            var from = I32(_main, 0x18);
            return [new Piece(0, Math.Max(0, I32(_main, 0x1C) - from), from, true)];
        }
        var length = I32(clx, at + 1);
        at += 5;
        var count = (length - 4) / 12;
        for (var i = 0; i < count; i++)
        {
            var fc = I32(clx, at + (count + 1) * 4 + i * 8 + 2);
            var narrow = (fc & 0x40000000) != 0;
            var offset = fc & 0x3FFFFFFF;
            pieces.Add(new Piece(I32(clx, at + i * 4), I32(clx, at + i * 4 + 4), narrow ? offset / 2 : offset, narrow));
        }
        return pieces;
    }

    private List<Stretch> Stretches(byte[] plc, bool paragraphs)
    {
        var list = new List<Stretch>();
        var count = (plc.Length - 4) / 8;
        for (var i = 0; i < count; i++)
        {
            var page = Part(_main, (I32(plc, (count + 1) * 4 + i * 4) & 0x3FFFFF) * 512, 512);
            if (page.Length < 512)
                continue;
            int runs = page[511], size = paragraphs ? 13 : 1;
            for (var r = 0; r < runs && (runs + 1) * 4 + r * size < 511; r++)
            {
                int at = page[(runs + 1) * 4 + r * size] * 2, style = 0;
                byte[] sprms = [];
                if (at > 0 && !paragraphs)
                    sprms = Part(page, at + 1, page[at]);
                else if (at > 0)
                {
                    var length = page[at] * 2 - 1;
                    if (page[at] == 0)
                        (at, length) = (at + 1, page[Math.Min(at + 1, 511)] * 2);
                    style = U16(page, at + 1);
                    sprms = Part(page, at + 3, length - 2);
                }
                list.Add(new Stretch(I32(page, r * 4), I32(page, r * 4 + 4), style, sprms));
            }
        }
        list.Sort((a, b) => a.From.CompareTo(b.From));
        return list;
    }

    private static Stretch Find(List<Stretch> list, int offset)
    {
        int low = 0, high = list.Count - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (list[middle].To <= offset)
                low = middle + 1;
            else if (list[middle].From > offset)
                high = middle - 1;
            else
                return list[middle];
        }
        return new Stretch(offset, offset + 1, 0, []);
    }

    private void ReadFonts(byte[] table)
    {
        var count = U16(table, 0);
        for (int i = 0, at = 4; i < count && at < table.Length; i++)
        {
            var length = table[at];
            var name = new StringBuilder();
            for (var p = at + 40; p + 1 < at + 1 + length && U16(table, p) is > 0 and var c; p += 2)
                name.Append((char)c);
            _fonts.Add(name.ToString());
            at += 1 + length;
        }
    }

    private void ReadStyles(byte[] sheet)
    {
        int head = U16(sheet, 0), count = U16(sheet, 2), fixedSize = U16(sheet, 4), at = 2 + head;
        for (var i = 0; i < count && at + 2 <= sheet.Length; i++)
        {
            var length = U16(sheet, at);
            at += 2;
            if (length > 0)
            {
                var std = Part(sheet, at, length);
                int id = U16(std, 0) & 0xFFF, kind = U16(std, 2) & 15, parts = U16(std, 4) & 15;
                var p = fixedSize + 2 + (U16(std, fixedSize) + 1) * 2; // after the name
                byte[] Next()
                {
                    var size = U16(std, p);
                    var data = Part(std, p + 2, size);
                    p += 2 + size + (size & 1);
                    return data;
                }
                byte[] paragraph = [], character = [];
                if (kind == 1 && parts > 0)
                {
                    paragraph = Next();
                    paragraph = Part(paragraph, 2, paragraph.Length - 2);
                    character = parts > 1 ? Next() : [];
                }
                else if (kind == 2 && parts > 0)
                    character = Next();
                _styles[i] = new Style(kind, U16(std, 2) >> 4, id is >= 1 and <= 9 ? id : 0, paragraph, character);
            }
            at += length + (length & 1);
        }
    }

    private void ReadLists()
    {
        int start = I32(_main, 0x2E2), size = I32(_main, 0x2E6);
        var byId = new Dictionary<int, HNumbering>();
        var count = size > 0 ? U16(_table, start) : 0;
        var at = start + size; // the levels follow the list of lists
        for (var i = 0; i < count; i++)
        {
            var entry = start + 2 + i * 28;
            var numbering = new HNumbering();
            var levels = entry + 26 < _table.Length && (_table[entry + 26] & 1) != 0 ? 1 : 9;
            for (var level = 0; level < levels && at + 28 <= _table.Length; level++)
            {
                int first = I32(_table, at), format = _table[at + 4], character = _table[at + 24], paragraph = _table[at + 25];
                at += 28 + character + paragraph;
                var length = U16(_table, at);
                var text = new StringBuilder();
                for (var c = 0; c < length; c++)
                {
                    var value = (char)U16(_table, at + 2 + c * 2);
                    text.Append(value < 9 ? "^" + (value + 1) : value.ToString());
                }
                at += 2 + length * 2;
                numbering.Levels.Add(new HNumberingLevel(format switch { 1 => "ROMAN_CAPITAL", 2 => "ROMAN_SMALL", 3 => "LATIN_CAPITAL", 4 => "LATIN_SMALL", _ => "DIGIT" },
                    text.ToString(), first, format == 23));
            }
            byId[I32(_table, entry)] = numbering;
        }
        var overrides = Table(0x2EA);
        for (var i = 0; i < I32(overrides, 0) && 4 + i * 16 + 4 <= overrides.Length; i++)
            _lists.Add(byId.GetValueOrDefault(I32(overrides, 4 + i * 16)));
    }

    private HPage? Page(byte[] sections)
    {
        var count = (sections.Length - 4) / 16;
        if (count < 1)
            return null;
        var at = I32(sections, (count + 1) * 4 + 2);
        // What Word takes when the file says nothing.
        int width = 12240, height = 15840, left = 1800, right = 1800, top = 1440, bottom = 1440, header = 720, footer = 720;
        if (at > 0)
        {
            foreach (var (code, value) in Sprms(Part(_main, at + 2, U16(_main, at))))
            {
                var number = U16(value, 0);
                switch (code)
                {
                    case 0xB01F: width = number; break;
                    case 0xB020: height = number; break;
                    case 0xB021: left = number; break;
                    case 0xB022: right = number; break;
                    case 0x9023: top = Math.Abs((short)number); break;
                    case 0x9024: bottom = Math.Abs((short)number); break;
                    case 0xB017: header = number; break;
                    case 0xB018: footer = number; break;
                }
            }
        }
        if (width < 1000 || height < 1000 || left + right > width - 500 || top + bottom > height - 500)
            return null;
        (header, footer) = (Math.Min(header, top), Math.Min(footer, bottom));
        return new HPage(width * Twip, height * Twip, left * Twip, right * Twip, header * Twip, footer * Twip, (top - header) * Twip, (bottom - footer) * Twip, 0);
    }

    /// <summary>The changes of formatting in a list of them: code and value.</summary>
    private static IEnumerable<(int Code, byte[] Value)> Sprms(byte[] list)
    {
        for (var at = 0; at + 2 < list.Length;)
        {
            var code = U16(list, at);
            at += 2;
            int length;
            switch (code >> 13)
            {
                case 0 or 1: length = 1; break;
                case 3: length = 4; break;
                case 7: length = 3; break;
                case 6 when code == 0xD608: // a table's columns
                    length = U16(list, at) - 1;
                    at += 2;
                    break;
                case 6:
                    length = list[at++];
                    if (code == 0xC615 && length == 255)
                        yield break;
                    break;
                default: length = 2; break;
            }
            if (length < 0 || at + length > list.Length)
                yield break;
            yield return (code, list[at..(at + length)]);
            at += length;
        }
    }

    // ───────── Formatting ─────────

    private struct Letters
    {
        public bool Bold, Italic, Strike, Underline, Hidden, Caps, Special;
        public int Size, Font, EastFont, Script, Picture;
        public string? Color, Shade;

        public readonly HCharFormat Format(List<string> fonts) => new(Bold ? true : null, Italic ? true : null, Underline ? true : null, Strike ? true : null,
            Script == 1 ? true : null, Script == 2 ? true : null, Size * 50, Font >= 0 && Font < fonts.Count ? fonts[Font] : "Times New Roman",
            EastFont >= 0 && EastFont < fonts.Count ? fonts[EastFont] : null, Color, Shade);
    }

    private void Apply(ref Letters letters, byte[] sprms, in Letters style, int depth = 0)
    {
        foreach (var (code, value) in Sprms(sprms))
        {
            int one = value.Length > 0 ? value[0] : 0, two = U16(value, 0);
            switch (code)
            {
                case 0x0835: letters.Bold = Toggle(one, style.Bold); break;
                case 0x0836: letters.Italic = Toggle(one, style.Italic); break;
                case 0x0837: letters.Strike = Toggle(one, style.Strike); break;
                case 0x083B: letters.Caps = Toggle(one, style.Caps); break;
                case 0x083C: letters.Hidden = Toggle(one, style.Hidden); break;
                case 0x0855: letters.Special = one != 0; break;
                case 0x2A3E: letters.Underline = one is not (0 or 5); break;
                case 0x4A43: letters.Size = Math.Clamp(two, 2, 1600); break;
                case 0x2A42: letters.Color = one < Palette.Length ? Palette[one] : null; break;
                case 0x6870: letters.Color = Color(value, 0); break;
                case 0x2A0C: letters.Shade = one < Palette.Length ? Palette[one] : null; break;
                case 0xCA71: letters.Shade = Color(value, 4); break;
                case 0x4A4F: letters.Font = two; break;
                case 0x4A50: letters.EastFont = two; break;
                case 0x2A48: letters.Script = one; break;
                case 0x6A03: letters.Picture = I32(value, 0); break;
                case 0x4A30 when depth < 8 && _styles.TryGetValue(two, out var named) && named.Kind == 2:
                    Apply(ref letters, named.Character, style, depth + 1);
                    break;
            }
        }

        static bool Toggle(int value, bool style) => value switch { 0 => false, 0x80 => style, 0x81 => !style, _ => true };
    }

    /// <summary>Red, green, blue and a fourth byte that says "automatic".</summary>
    private static string? Color(byte[] b, int at) => at + 4 > b.Length || b[at + 3] != 0 ? null : $"#{b[at]:X2}{b[at + 1]:X2}{b[at + 2]:X2}";

    private struct Lines
    {
        public int Align, Left, Right, First, Before, After, Spacing, List, Level, Outline;
        public bool Multiple, InTable, RowEnd, NewPage, KeepNext;
        public byte[]? Columns, Shades;
    }

    private static void Apply(ref Lines lines, byte[] sprms)
    {
        foreach (var (code, value) in Sprms(sprms))
        {
            int one = value.Length > 0 ? value[0] : 0, two = I16(value, 0);
            switch (code)
            {
                case 0x2403 or 0x2461: lines.Align = one; break;
                case 0x840F or 0x845E: lines.Left = two; break;
                case 0x840E or 0x845D: lines.Right = two; break;
                case 0x8411 or 0x8460: lines.First = two; break;
                case 0xA413: lines.Before = two; break;
                case 0xA414: lines.After = two; break;
                case 0x6412: (lines.Spacing, lines.Multiple) = (two, I16(value, 2) != 0); break;
                case 0x2416: lines.InTable = one != 0; break;
                case 0x2417: lines.RowEnd = one != 0; break;
                case 0x2407: lines.NewPage = one != 0; break;
                case 0x2406: lines.KeepNext = one != 0; break;
                case 0x260A: lines.Level = one; break;
                case 0x460B: lines.List = two; break;
                case 0x2640: lines.Outline = one; break;
                case 0xD608: lines.Columns = value; break;
                case 0xD612: lines.Shades = value; break;
            }
        }
    }

    private readonly Dictionary<int, (Letters Letters, Lines Lines, int Heading)> _resolved = [];

    /// <summary>A paragraph style with everything it inherits.</summary>
    private (Letters Letters, Lines Lines, int Heading) Resolve(int number, int depth = 0)
    {
        if (_resolved.TryGetValue(number, out var known))
            return known;
        var found = (Letters: new Letters { Size = 20, EastFont = -1 }, Lines: new Lines { Outline = 9 }, Heading: 0);
        if (depth < 12 && _styles.TryGetValue(number, out var style))
        {
            if (style.Base != 0xFFF && style.Base != number)
                found = Resolve(style.Base, depth + 1);
            Apply(ref found.Letters, style.Character, found.Letters);
            Apply(ref found.Lines, style.Paragraph);
            found.Heading = style.Heading > 0 ? style.Heading : found.Heading;
        }
        return _resolved[number] = found;
    }

    // ───────── Text ─────────

    private void Build(List<Piece> pieces, List<Stretch> characters, List<Stretch> paragraphs, int end, List<HBlock> blocks)
    {
        var paragraph = new HParagraph();
        var text = new StringBuilder();
        var rows = new List<(List<List<HBlock>> Cells, byte[]? Columns, byte[]? Shades)>();
        var cells = new List<List<HBlock>>();
        var cell = new List<HBlock>();
        var fields = new Stack<bool>(); // true: in the part of a field that isn't shown
        var newPage = false;
        Letters now = default;
        var style = -1;
        Stretch run = default, around = default;

        foreach (var piece in pieces)
        {
            var size = piece.Narrow ? 1 : 2;
            for (var cp = piece.From; cp < piece.To && cp < end; cp++)
            {
                var offset = piece.Offset + (cp - piece.From) * size;
                if (offset + size > _main.Length)
                    break;
                if (offset < around.From || offset >= around.To)
                    around = Find(paragraphs, offset);
                if (offset < run.From || offset >= run.To || style != around.Style)
                {
                    Flush();
                    run = Find(characters, offset);
                    style = around.Style;
                    var basis = Resolve(style).Letters;
                    now = basis;
                    Apply(ref now, run.Sprms, basis);
                }
                var c = piece.Narrow ? Narrow(_main[offset]) : (char)U16(_main, offset);
                switch (c)
                {
                    case '\x13': Flush(); fields.Push(true); continue;
                    case '\x14': Flush(); if (fields.Count > 0) { fields.Pop(); fields.Push(false); } continue;
                    case '\x15': Flush(); if (fields.Count > 0) fields.Pop(); continue;
                }
                var shown = !now.Hidden && !fields.Contains(true);
                switch (c)
                {
                    case '\r' or '\x07' or '\f':
                        Flush();
                        EndParagraph(c);
                        break;
                    case '\x0B' when shown: Flush(); paragraph.Inlines.Add(new HLineBreak(now.Format(_fonts))); break;
                    case '\t' when shown: Flush(); paragraph.Inlines.Add(new HTab(now.Format(_fonts))); break;
                    case '\x01' when shown && now.Special: Flush(); Picture(now.Picture, paragraph); break;
                    case '\x1E' when shown: text.Append('‑'); break;
                    case '\x28' when shown && now.Special: text.Append('•'); break; // a symbol of another font
                    case >= ' ' when shown: text.Append(c); break;
                }
            }
        }
        Flush();
        if (paragraph.Inlines.Count > 0)
            EndParagraph('\r');
        EndTable();

        char Narrow(byte b) => b < 0x80 ? (char)b : _latin.GetString([b])[0];

        void Flush()
        {
            if (text.Length == 0)
                return;
            paragraph.Inlines.Add(new HText(now.Caps ? text.ToString().ToUpper(System.Globalization.CultureInfo.CurrentCulture) : text.ToString(), now.Format(_fonts)));
            text.Clear();
        }

        void EndParagraph(char mark)
        {
            var (letters, lines, heading) = Resolve(around.Style);
            Apply(ref lines, around.Sprms);
            if (lines.RowEnd)
            {
                rows.Add((cells, lines.Columns, lines.Shades));
                (cells, cell, paragraph) = ([], [], new HParagraph());
                return;
            }
            Apply(ref letters, run.Sprms, letters);
            paragraph.HeadingLevel = heading > 0 ? heading : lines.Outline < 9 ? lines.Outline + 1 : 0;
            paragraph.MarkFormat = letters.Format(_fonts);
            paragraph.PageBreakBefore = newPage || lines.NewPage;
            newPage = false;
            paragraph.Format = new HParaFormat(lines.Align switch { 1 => HAlign.Center, 2 => HAlign.Right, 3 => HAlign.Justify, 4 => HAlign.Distribute, _ => HAlign.Left },
                lines.Left * Twip, lines.Right * Twip, lines.First * Twip, Math.Max(0, lines.Before) * Twip, Math.Max(0, lines.After) * Twip,
                lines.Spacing switch
                {
                    0 => new HLineSpacing(HLineSpacingKind.Percent, 118),
                    _ when lines.Multiple => new HLineSpacing(HLineSpacingKind.Percent, Math.Clamp(lines.Spacing * 118 / 240, 40, 600)),
                    < 0 => new HLineSpacing(HLineSpacingKind.Fixed, -lines.Spacing * Twip),
                    _ => new HLineSpacing(HLineSpacingKind.AtLeast, lines.Spacing * Twip),
                }, lines.KeepNext ? true : null);
            if (lines.List > 0 && lines.List <= _lists.Count && _lists[lines.List - 1] is { Levels.Count: > 0 } numbering)
                paragraph.List = new HListRef(numbering, Math.Min(lines.Level, numbering.Levels.Count - 1), true);
            if (lines.InTable)
            {
                cell.Add(paragraph);
                if (mark == '\x07')
                {
                    cells.Add(cell);
                    cell = [];
                }
            }
            else
            {
                EndTable();
                blocks.Add(paragraph);
                newPage = mark == '\f';
            }
            paragraph = new HParagraph();
        }

        void EndTable()
        {
            if (rows.Count > 0)
                blocks.Add(TableOf(rows));
            rows.Clear();
        }
    }

    // ───────── Tables ─────────

    private static HTable TableOf(List<(List<List<HBlock>> Cells, byte[]? Columns, byte[]? Shades)> rows)
    {
        // Rows may have different columns: the table's columns are all their edges together.
        var edges = new SortedSet<int>();
        var places = rows.Select(r =>
        {
            var count = r.Columns is { Length: > 0 } given ? given[0] : r.Cells.Count;
            return Enumerable.Range(0, count + 1).Select(i => r.Columns is { } set ? I16(set, 1 + i * 2) : i * 2000).ToArray();
        }).ToList();
        foreach (var edge in places.SelectMany(p => p))
            if (!edges.Any(e => Math.Abs(e - edge) < 12))
                edges.Add(edge);
        var grid = edges.ToArray();
        int Column(int edge) => Math.Max(0, Array.FindIndex(grid, e => Math.Abs(e - edge) < 12));

        var table = new HTable
        {
            ColumnCount = Math.Max(1, grid.Length - 1), ColumnWidths = grid.Zip(grid.Skip(1), (a, b) => (b - a) * Twip).ToArray(),
            Indent = grid.Length > 0 ? (grid[0] + 108) * Twip : 0, CellMargin = new HInsets(540, 540, 0, 0), Tight = true,
        };
        var above = new Dictionary<int, HCell>(); // cells that may go on downwards
        for (var r = 0; r < rows.Count; r++)
        {
            var (cells, columns, shades) = rows[r];
            var row = new HRow();
            table.Rows.Add(row);
            var count = places[r].Length - 1;
            for (var i = 0; i < count && i < cells.Count; i++)
            {
                var at = 1 + (count + 1) * 2 + i * 20;
                var flags = columns is null ? 0 : U16(columns, at);
                int from = Column(places[r][i]), last = i;
                while ((flags & 1) != 0 && last + 1 < count && columns is not null && (U16(columns, 1 + (count + 1) * 2 + (last + 1) * 20) & 3) == 2)
                    last++; // merged with the cells to its right
                var to = Column(places[r][last + 1]);
                if ((flags & 0x60) == 0x20 && above.TryGetValue(from, out var upper))
                    upper.RowSpan++;
                else if (to > from)
                {
                    var cell = new HCell
                    {
                        Column = from, ColSpan = to - from, VerticalAlign = ((flags >> 7) & 3) switch { 1 => HVerticalAlign.Center, 2 => HVerticalAlign.Bottom, _ => HVerticalAlign.Top },
                        Fill = shades is null ? null : Color(shades, i * 10 + 4),
                        Borders = columns is null || at + 20 > columns.Length ? null : new HBorders(Border(columns, at + 8), Border(columns, at + 16), Border(columns, at + 4), Border(columns, at + 12)),
                    };
                    cell.Blocks.AddRange(cells[i]);
                    row.Cells.Add(cell);
                    above[from] = cell;
                }
                i = last;
            }
        }
        return table;
    }

    private static HBorder Border(byte[] b, int at)
    {
        int width = b[at], kind = b[at + 1], color = b[at + 2];
        if (width == 255 && kind == 255)
            return HBorder.Thin; // left to the table
        if (kind == 0 || width == 0)
            return HBorder.None;
        return new HBorder(kind switch { 6 => HBorderStyle.Dot, 7 or 22 => HBorderStyle.Dash, 8 or 9 => HBorderStyle.DashDot, _ => HBorderStyle.Solid },
            Math.Clamp(width / 8.0 * 0.3528, 0.1, 3), color < Palette.Length ? Palette[color] ?? "#000000" : "#000000");
    }

    // ───────── Pictures ─────────

    private int _pictures;

    private void Picture(int at, HParagraph paragraph)
    {
        int length = I32(_data, at), head = U16(_data, at + 4);
        if (length < 68 || at < 0 || at + length > _data.Length)
            return;
        // Size in twips, and how much larger or smaller it is shown (in thousandths).
        int width = U16(_data, at + 28) * Math.Max(1, U16(_data, at + 32)) / 1000, height = U16(_data, at + 30) * Math.Max(1, U16(_data, at + 34)) / 1000;
        var start = at + head + (U16(_data, at + 6) == 0x66 && at + head < _data.Length ? 1 + _data[at + head] : 0);
        if (width <= 0 || height <= 0 || Blip(start, at + length, 0) is not { } picture)
            return;
        Directory.CreateDirectory(_media);
        var path = System.IO.Path.Combine(_media, $"{++_pictures}.{picture.Extension}");
        File.WriteAllBytes(path, picture.Bytes);
        paragraph.Inlines.Add(new HImage(path) { Width = width * Twip, Height = height * Twip });
    }

    /// <summary>The first JPEG, PNG or bitmap among the drawing records between two places.</summary>
    private (string Extension, byte[] Bytes)? Blip(int at, int end, int depth)
    {
        while (at + 8 <= end)
        {
            int version = U16(_data, at), type = U16(_data, at + 2), length = I32(_data, at + 4), body = at + 8;
            if (length < 0 || body + length > end)
                length = end - body;
            if (type is 0xF01D or 0xF02A or 0xF01E or 0xF01F)
            {
                // One or two 16-byte fingerprints and a tag stand before the picture itself.
                var two = (version >> 4) is 0x46B or 0x6E3 or 0x6E1 or 0x7A9;
                var skip = (two ? 32 : 16) + 1;
                return (type switch { 0xF01E => "png", 0xF01F => "dib", _ => "jpg" }, Part(_data, body + skip, length - skip));
            }
            if (type == 0xF007 && Blip(body + 36 + (body + 33 < end ? _data[body + 33] : 0), body + length, depth + 1) is { } inside)
                return inside;
            if ((version & 15) == 15 && type != 0xF007 && depth < 6 && Blip(body, body + length, depth + 1) is { } nested)
                return nested;
            at = body + length;
        }
        return null;
    }
}
