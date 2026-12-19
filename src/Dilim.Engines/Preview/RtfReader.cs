// Reads RTF files into the document model for the preview: text, fonts, colours, paragraphs, tables and JPEG / PNG
// pictures. Without another program, so it opens at once.

using System.Globalization;
using System.Text;
using Dilim.Engines.Hwp.Hwpx;

namespace Dilim.Engines.Preview;

internal sealed class RtfReader
{
    private const int Twip = 5; // in HWPUNIT
    private const int MostDepth = 400;

    private enum Part
    {
        Text,
        Skip,
        Fonts,
        Colors,
        Picture,
    }

    /// <summary>What a group changes ends with the group.</summary>
    private struct State
    {
        public Part Part;
        public bool Bold, Italic, Underline, Strike, Hidden, Caps, InTable;
        public int Size, Font, Color, Shade, Script, Skip, Align, Left, Right, First, Before, After, Spacing;
        public bool Multiple;
    }

    private readonly byte[] _file;
    private readonly string _media;
    private readonly Dictionary<int, (string Name, Encoding? Encoding)> _fonts = [];
    private readonly List<string?> _colors = [];
    private readonly Stack<State> _groups = new();
    private readonly List<HBlock> _blocks = [];
    private readonly StringBuilder _text = new();
    private readonly List<byte> _bytes = []; // characters of an old code page that wait for their second byte

    private State _now = new() { Size = 24 };
    private Encoding _encoding;
    private HParagraph _paragraph = new();
    private int _at, _skipped, _pictures;
    private int? _red, _green, _blue;
    private int _width = 11906, _height = 16838, _marginLeft = 1800, _marginRight = 1800, _marginTop = 1440, _marginBottom = 1440;
    private bool _newPage, _landscape;

    // The picture and the font being read.
    private StringBuilder? _hex;
    private string _kind = "";
    private int _goalWidth, _goalHeight, _scaleX = 100, _scaleY = 100, _font;
    private readonly StringBuilder _fontName = new();

    // The table being read.
    private HTable? _table;
    private readonly List<int> _edges = [];
    private readonly List<int> _fills = [];
    private int _rowLeft;
    private List<HCell> _cells = [];
    private List<HBlock> _cell = [];

    private RtfReader(byte[] file, string media)
    {
        (_file, _media) = (file, media);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        _encoding = Encoding.GetEncoding(1252);
    }

    /// <param name="media">Folder for the pictures; made when there is one.</param>
    public static HDocument Read(string path, string media)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[(int)Math.Min(stream.Length, 300_000_000)];
        stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        if (!bytes.AsSpan().TrimStart(" \r\n\t"u8).StartsWith("{\\rtf"u8))
            throw new InvalidDataException("Not an RTF document.");
        return new RtfReader(bytes, media).Read();
    }

    private HDocument Read()
    {
        while (_at < _file.Length)
        {
            var b = _file[_at++];
            switch (b)
            {
                case (byte)'{':
                    Flush();
                    if (_groups.Count < MostDepth)
                        _groups.Push(_now);
                    break;
                case (byte)'}':
                    Close();
                    break;
                case (byte)'\\':
                    Command();
                    break;
                case (byte)'\r' or (byte)'\n':
                    break;
                default:
                    Character(b);
                    break;
            }
        }
        Flush();
        if (_paragraph.Inlines.Count > 0)
            EndParagraph();
        EndTable();

        if (_landscape && _width < _height)
            (_width, _height) = (_height, _width);
        var section = new HSection();
        if (_width > 1500 && _height > 1500 && _marginLeft + _marginRight < _width - 500 && _marginTop + _marginBottom < _height - 500)
            section.Page = new HPage(_width * Twip, _height * Twip, _marginLeft * Twip, _marginRight * Twip, _marginTop * Twip, _marginBottom * Twip, 0, 0, 0);
        section.Blocks.AddRange(_blocks);
        var document = new HDocument();
        document.Sections.Add(section);
        return document;
    }

    private void Close()
    {
        Flush();
        if (_now.Part == Part.Picture && (_groups.Count == 0 || _groups.Peek().Part != Part.Picture))
            Picture();
        if (_now.Part == Part.Fonts && _fontName.Length > 0)
            EndFont();
        if (_groups.Count > 0)
            _now = _groups.Pop();
    }

    // ───────── Characters ─────────

    private void Character(byte b)
    {
        if (_skipped > 0)
        {
            _skipped--;
            return;
        }
        switch (_now.Part)
        {
            case Part.Picture:
                _hex?.Append((char)b);
                break;
            case Part.Colors when b == ';':
                _colors.Add(_red is null && _green is null && _blue is null ? null : $"#{_red ?? 0:X2}{_green ?? 0:X2}{_blue ?? 0:X2}");
                (_red, _green, _blue) = (null, null, null);
                break;
            case Part.Fonts when b == ';':
                EndFont();
                break;
            case Part.Fonts:
                _fontName.Append((char)b);
                break;
            case Part.Text when !_now.Hidden:
                _bytes.Add(b);
                break;
        }
    }

    private void Letter(string text)
    {
        if (_now.Part == Part.Text && !_now.Hidden)
        {
            Decode();
            _text.Append(text);
        }
    }

    /// <summary>Bytes of the font's code page (Turkish, Japanese…) become characters.</summary>
    private void Decode()
    {
        if (_bytes.Count == 0)
            return;
        var encoding = _fonts.TryGetValue(_now.Font, out var font) && font.Encoding is { } own ? own : _encoding;
        _text.Append(encoding.GetString([.. _bytes]));
        _bytes.Clear();
    }

    private HCharFormat Format => new(_now.Bold ? true : null, _now.Italic ? true : null, _now.Underline ? true : null, _now.Strike ? true : null,
        _now.Script == 1 ? true : null, _now.Script == 2 ? true : null, _now.Size * 50, _fonts.TryGetValue(_now.Font, out var font) ? font.Name : "Times New Roman", null,
        ColorAt(_now.Color), ColorAt(_now.Shade));

    private string? ColorAt(int index) => index > 0 && index < _colors.Count ? _colors[index] : null;

    private void Flush()
    {
        Decode();
        if (_text.Length == 0)
            return;
        _paragraph.Inlines.Add(new HText(_now.Caps ? _text.ToString().ToUpper(CultureInfo.CurrentCulture) : _text.ToString(), Format));
        _text.Clear();
    }

    private void EndFont()
    {
        var name = _fontName.ToString().Trim();
        if (name.Length > 0)
            _fonts[_font] = (name, _fonts.GetValueOrDefault(_font).Encoding);
        _fontName.Clear();
    }

    private static Encoding? CharsetEncoding(int charset)
    {
        var page = charset switch
        {
            0 => 1252, 128 => 932, 129 => 949, 134 => 936, 136 => 950, 161 => 1253, 162 => 1254, 163 => 1258, 177 => 1255, 178 => 1256, 186 => 1257, 204 => 1251, 222 => 874, 238 => 1250, 77 => 10000,
            _ => 0,
        };
        return page == 0 ? null : Encoding.GetEncoding(page);
    }

    // ───────── Commands ─────────

    private void Command()
    {
        if (_at >= _file.Length)
            return;
        var first = (char)_file[_at];
        if (!char.IsAsciiLetter(first))
        {
            _at++;
            switch (first)
            {
                case '\'':
                    if (_at + 2 <= _file.Length && byte.TryParse(Encoding.ASCII.GetString(_file, _at, 2), NumberStyles.HexNumber, null, out var value))
                        Character(value);
                    _at += 2;
                    break;
                case '*':
                    // A part that readers may leave out, unless it is one of those known here.
                    if (!Follows("\\shppict"u8) && _now.Part == Part.Text)
                        _now.Part = Part.Skip;
                    break;
                case '~': Letter("\u00A0"); break;
                case '_': Letter("\u2011"); break;
                case '\\' or '{' or '}': Character((byte)first); break;
                case '\r' or '\n': Paragraph(); break;
            }
            return;
        }
        var start = _at;
        while (_at < _file.Length && char.IsAsciiLetter((char)_file[_at]))
            _at++;
        var word = Encoding.ASCII.GetString(_file, start, Math.Min(_at - start, 32));
        start = _at;
        if (_at < _file.Length && _file[_at] == '-')
            _at++;
        while (_at < _file.Length && char.IsAsciiDigit((char)_file[_at]))
            _at++;
        int? number = int.TryParse(Encoding.ASCII.GetString(_file, start, _at - start), out var parsed) ? parsed : null;
        if (_at < _file.Length && _file[_at] == ' ')
            _at++;
        Run(word, number);
    }

    private bool Follows(ReadOnlySpan<byte> text) => _file.AsSpan(_at).StartsWith(text);

    private void Run(string word, int? number)
    {
        var n = number ?? 0;
        var on = number != 0;
        switch (word)
        {
            // Parts that aren't text.
            case "fonttbl": _now.Part = Part.Fonts; return;
            case "colortbl": _now.Part = Part.Colors; return;
            case "pict" when _now.Part is Part.Text:
                (_now.Part, _hex, _kind, _goalWidth, _goalHeight, _scaleX, _scaleY) = (Part.Picture, new StringBuilder(), "", 0, 0, 100, 100);
                return;
            case "stylesheet" or "info" or "header" or "headerl" or "headerr" or "headerf" or "footer" or "footerl" or "footerr" or "footerf" or "footnote" or "fldinst" or "nonshppict"
                or "listtable" or "listoverridetable" or "generator" or "themedata" or "colorschememapping" or "datastore" or "latentstyles" or "object" or "shpinst" or "rsidtbl" or "xmlnstbl"
                or "annotation" or "atnid" or "atnauthor" or "bkmkstart" or "bkmkend" or "pntext" or "pntxta" or "pntxtb" or "operator" or "author" or "title" or "filetbl" or "revtbl":
                if (word == "pntext" && _now.Part == Part.Text)
                    return; // the number of a list, as text
                if (_now.Part == Part.Text)
                    _now.Part = Part.Skip;
                return;
            case "red": _red = n; return;
            case "green": _green = n; return;
            case "blue": _blue = n; return;
            case "bin": _at = (int)Math.Min(_file.Length, _at + (long)Math.Max(0, n)); return;
            case "ansicpg":
                if (n > 0)
                    try
                    {
                        _encoding = Encoding.GetEncoding(n);
                    }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                    {
                    }
                return;
            case "mac": _encoding = Encoding.GetEncoding(10000); return;
            case "fcharset" when _now.Part == Part.Fonts: _fonts[_font] = (_fonts.GetValueOrDefault(_font).Name ?? "", CharsetEncoding(n)); return;
            case "f" when _now.Part == Part.Fonts:
                _font = n;
                return;
            // Pictures.
            case "pngblip": _kind = "png"; return;
            case "jpegblip": _kind = "jpg"; return;
            case "picwgoal": _goalWidth = n; return;
            case "pichgoal": _goalHeight = n; return;
            case "picscalex": _scaleX = n; return;
            case "picscaley": _scaleY = n; return;
            // The paper.
            case "paperw": _width = n; return;
            case "paperh": _height = n; return;
            case "margl": _marginLeft = n; return;
            case "margr": _marginRight = n; return;
            case "margt": _marginTop = Math.Abs(n); return;
            case "margb": _marginBottom = Math.Abs(n); return;
            case "landscape": _landscape = true; return;
        }
        if (_now.Part != Part.Text)
            return;
        switch (word)
        {
            case "par": Paragraph(); break;
            case "line": Flush(); _paragraph.Inlines.Add(new HLineBreak(Format)); break;
            case "tab": Flush(); _paragraph.Inlines.Add(new HTab(Format)); break;
            case "page": Flush(); if (_paragraph.Inlines.Count > 0) EndParagraph(); _newPage = true; break;
            case "sect": Paragraph(); _newPage = true; break;
            case "u":
                Letter(((char)(ushort)(short)n).ToString());
                _skipped = _now.Skip == 0 ? 1 : _now.Skip - 1 < 0 ? 0 : _now.Skip - 1; // what old readers show instead
                break;
            case "uc": _now.Skip = n + 1; break; // 0 = not said
            case "emdash": Letter("—"); break;
            case "endash": Letter("–"); break;
            case "bullet": Letter("•"); break;
            case "lquote": Letter("‘"); break;
            case "rquote": Letter("’"); break;
            case "ldblquote": Letter("“"); break;
            case "rdblquote": Letter("”"); break;
            case "emspace" or "enspace" or "qmspace": Letter(" "); break;

            case "plain": Flush(); (_now.Bold, _now.Italic, _now.Underline, _now.Strike, _now.Hidden, _now.Caps, _now.Size, _now.Color, _now.Shade, _now.Script) = (false, false, false, false, false, false, 24, 0, 0, 0); break;
            case "b": Flush(); _now.Bold = on; break;
            case "i": Flush(); _now.Italic = on; break;
            case "ul" or "uld" or "uldb" or "uldash" or "ulw" or "ulwave" or "ulth": Flush(); _now.Underline = on; break;
            case "ulnone": Flush(); _now.Underline = false; break;
            case "strike" or "striked": Flush(); _now.Strike = on; break;
            case "v": Flush(); _now.Hidden = on; break;
            case "caps": Flush(); _now.Caps = on; break;
            case "super": Flush(); _now.Script = on ? 1 : 0; break;
            case "sub": Flush(); _now.Script = on ? 2 : 0; break;
            case "nosupersub": Flush(); _now.Script = 0; break;
            case "fs": Flush(); _now.Size = Math.Clamp(number ?? 24, 2, 1600); break;
            case "f": Flush(); _now.Font = n; break;
            case "cf": Flush(); _now.Color = n; break;
            case "highlight" or "cb" or "chcbpat": Flush(); _now.Shade = n; break;

            case "pard": (_now.Align, _now.Left, _now.Right, _now.First, _now.Before, _now.After, _now.Spacing, _now.Multiple, _now.InTable) = (0, 0, 0, 0, 0, 0, 0, false, false); break;
            case "ql": _now.Align = 0; break;
            case "qc": _now.Align = 1; break;
            case "qr": _now.Align = 2; break;
            case "qj": _now.Align = 3; break;
            case "li": _now.Left = n; break;
            case "ri": _now.Right = n; break;
            case "fi": _now.First = n; break;
            case "sb": _now.Before = n; break;
            case "sa": _now.After = n; break;
            case "sl": _now.Spacing = n; break;
            case "slmult": _now.Multiple = n == 1; break;
            case "pagebb": _newPage = true; break;
            case "intbl": _now.InTable = true; break;

            case "trowd": _rowLeft = 0; _edges.Clear(); _fills.Clear(); break;
            case "trleft": _rowLeft = n; break;
            case "clcbpat": while (_fills.Count < _edges.Count) _fills.Add(0); _fills.Add(n); break;
            case "cellx": _edges.Add(n); break;
            case "cell" or "nestcell":
                Flush();
                _now.InTable = true;
                EndParagraph();
                if (word == "cell")
                {
                    var cell = new HCell();
                    cell.Blocks.AddRange(_cell);
                    _cells.Add(cell);
                    _cell = [];
                }
                break;
            case "row": EndRow(); break;
        }
    }

    // ───────── Paragraphs and tables ─────────

    private void Paragraph()
    {
        if (_now.Part != Part.Text)
            return;
        Flush();
        EndParagraph();
    }

    private void EndParagraph()
    {
        _paragraph.MarkFormat = Format;
        _paragraph.PageBreakBefore = _newPage;
        _newPage = false;
        _paragraph.Format = new HParaFormat(_now.Align switch { 1 => HAlign.Center, 2 => HAlign.Right, 3 => HAlign.Justify, _ => HAlign.Left },
            _now.Left * Twip, _now.Right * Twip, _now.First * Twip, Math.Max(0, _now.Before) * Twip, Math.Max(0, _now.After) * Twip,
            _now.Spacing switch
            {
                0 => new HLineSpacing(HLineSpacingKind.Percent, 118),
                _ when _now.Multiple => new HLineSpacing(HLineSpacingKind.Percent, Math.Clamp(_now.Spacing * 118 / 240, 40, 600)),
                < 0 => new HLineSpacing(HLineSpacingKind.Fixed, -_now.Spacing * Twip),
                _ => new HLineSpacing(HLineSpacingKind.AtLeast, _now.Spacing * Twip),
            });
        if (_now.InTable)
            _cell.Add(_paragraph);
        else
        {
            EndTable();
            _blocks.Add(_paragraph);
        }
        _paragraph = new HParagraph();
    }

    private void EndRow()
    {
        if (_cells.Count == 0)
            return;
        var widths = _edges.Select((edge, i) => Math.Max(60, edge - (i > 0 ? _edges[i - 1] : _rowLeft)) * Twip).ToArray();
        // Another set of columns begins another table, right under this one.
        if (_table is not null && !(_table.ColumnWidths ?? []).SequenceEqual(widths))
            EndTable();
        _table ??= new HTable { ColumnCount = Math.Max(widths.Length, _cells.Count), ColumnWidths = widths.Length > 0 ? widths : null, Indent = (_rowLeft + 108) * Twip, Tight = true };
        var row = new HRow();
        for (var i = 0; i < _cells.Count; i++)
        {
            _cells[i].Fill = i < _fills.Count ? ColorAt(_fills[i]) : null;
            row.Cells.Add(_cells[i]);
        }
        _table.Rows.Add(row);
        _cells = [];
    }

    private void EndTable()
    {
        if (_cells.Count > 0)
            EndRow();
        if (_table is not null)
            _blocks.Add(_table);
        _table = null;
    }

    private void Picture()
    {
        var hex = _hex;
        _hex = null;
        if (hex is null || _kind.Length == 0 || hex.Length < 32)
            return;
        var digits = new char[hex.Length];
        var count = 0;
        foreach (var chunk in hex.GetChunks())
            foreach (var c in chunk.Span)
                if (char.IsAsciiHexDigit(c))
                    digits[count++] = c;
        Directory.CreateDirectory(_media);
        var path = Path.Combine(_media, $"{++_pictures}.{_kind}");
        File.WriteAllBytes(path, Convert.FromHexString(digits.AsSpan(0, count & ~1)));
        _paragraph.Inlines.Add(new HImage(path)
        {
            Width = _goalWidth > 0 ? _goalWidth * Math.Max(1, _scaleX) / 100 * Twip : null, Height = _goalHeight > 0 ? _goalHeight * Math.Max(1, _scaleY) / 100 * Twip : null,
        });
    }
}
