// Reads the drawing instructions of a page (its "content stream") one operator at a time, with the places of its
// operands in the data. A sheet from a CAD program holds megabytes of lines, so numbers aren't even looked at unless
// an operator needs them. PDFsharp has a reader of its own, but it builds objects for everything and stops at
// operators it doesn't know, which PDF/A wants found and removed.

namespace Dilim.Engines.Pdf.PdfA;

internal enum PdfOperandKind : byte { Number, Name, Text, Hex, ArrayStart, ArrayEnd, DictionaryStart, DictionaryEnd, Word }

/// <summary>An operand: data[Start..End], with its delimiters.</summary>
internal readonly record struct PdfOperand(PdfOperandKind Kind, int Start, int End);

/// <summary>Operators as numbers: their letters, the first one lowest.</summary>
internal static class PdfOperators
{
    public const int SaveState = 'q', RestoreState = 'Q', Draw = 'D' | 'o' << 8, State = 'g' | 's' << 8,
        Font = 'T' | 'f' << 8, RenderMode = 'T' | 'r' << 8,
        ShowText = 'T' | 'j' << 8, ShowTexts = 'T' | 'J' << 8, ShowOnNextLine = '\'', ShowSpaced = '"',
        StrokeSpace = 'C' | 'S' << 8, FillSpace = 'c' | 's' << 8,
        StrokeColorN = 'S' | 'C' << 8 | 'N' << 16, FillColorN = 's' | 'c' << 8 | 'n' << 16,
        StrokeCmyk = 'K', FillCmyk = 'k', Shade = 's' | 'h' << 8, Intent = 'r' | 'i' << 8,
        BeginMarkedWith = 'B' | 'D' << 8 | 'C' << 16, MarkPointWith = 'D' | 'P' << 8,
        BeginPicture = 'B' | 'I' << 8, PictureData = 'I' | 'D' << 8,
        GlyphWidth = 'd' | '0' << 8, GlyphWidthAndBox = 'd' | '1' << 8;

    /// <summary>Every operator PDF knows (ISO 32000-1, table A.1). PDF/A allows no others.</summary>
    private static readonly HashSet<int> Known = [.. (
        "b B b* B* BDC BI BMC BT BX c cm CS cs d d0 d1 Do DP EI EMC ET EX f F f* G g gs h i ID j J K k l m M MP n q Q re RG rg " +
        "ri s S SC sc SCN scn sh T* Tc Td TD Tf Tj TJ TL Tm Tr Ts Tw Tz v w W W* y ' \"").Split(' ').Select(Code)];

    public static bool IsKnown(int code) => Known.Contains(code);

    public static int Code(string text)
    {
        var code = 0;
        for (var i = 0; i < text.Length; i++)
            code |= text[i] << 8 * i;
        return code;
    }
}

internal sealed class PdfContentReader(byte[] data)
{
    private const byte Space = 1, Delimiter = 2;

    /// <summary>What each byte is: white space, a delimiter or (0) part of a word.</summary>
    private static readonly byte[] Classes = BuildClasses();

    private int _at;
    private byte[] _text = new byte[256];

    /// <summary>The operands of the current operator, arrays and dictionaries as their parts.</summary>
    public List<PdfOperand> Operands { get; } = new(16);

    /// <summary>The current operator (<see cref="PdfOperators"/>); -1 for words of more than four letters.</summary>
    public int Operator { get; private set; }

    /// <summary>Where the current instruction starts (its first operand) and where it ends.</summary>
    public int Start { get; private set; }
    public int End { get; private set; }

    /// <summary>Where the operator itself starts.</summary>
    public int OperatorStart { get; private set; }

    private static byte[] BuildClasses()
    {
        var classes = new byte[256];
        foreach (var c in "\0\t\n\f\r ")
            classes[c] = Space;
        foreach (var c in "()<>[]{}/%")
            classes[c] = Delimiter;
        return classes;
    }

    /// <summary>Goes to the next operator; false at the end.</summary>
    public bool Next()
    {
        Operands.Clear();
        Start = -1;
        while (_at < data.Length)
        {
            var from = _at;
            var c = data[_at];
            var kind = Classes[c];
            if (kind == Space)
            {
                _at++;
                continue;
            }
            if (c == '%')
            {
                while (_at < data.Length && data[_at] is not ((byte)'\n' or (byte)'\r'))
                    _at++;
                continue;
            }
            if (Start < 0)
                Start = from;
            if (kind == 0)
            {
                Word();
                if (c is >= (byte)'0' and <= (byte)'9' or (byte)'-' or (byte)'.' or (byte)'+')
                {
                    Operands.Add(new(PdfOperandKind.Number, from, _at));
                    continue;
                }
                var word = data.AsSpan(from, _at - from);
                if (word.SequenceEqual("true"u8) || word.SequenceEqual("false"u8) || word.SequenceEqual("null"u8))
                {
                    Operands.Add(new(PdfOperandKind.Word, from, _at));
                    continue;
                }
                OperatorStart = from;
                End = _at;
                Operator = 0;
                if (word.Length > 4)
                    Operator = -1;
                else
                    for (var i = 0; i < word.Length; i++)
                        Operator |= word[i] << 8 * i;
                return true;
            }
            _at++;
            switch (c)
            {
                case (byte)'/':
                    Word();
                    Operands.Add(new(PdfOperandKind.Name, from, _at));
                    break;
                case (byte)'(':
                    SkipText();
                    Operands.Add(new(PdfOperandKind.Text, from, _at));
                    break;
                case (byte)'<' when _at < data.Length && data[_at] == '<':
                    _at++;
                    Operands.Add(new(PdfOperandKind.DictionaryStart, from, _at));
                    break;
                case (byte)'<':
                    var end = data.AsSpan(_at).IndexOf((byte)'>');
                    _at = end < 0 ? data.Length : _at + end + 1;
                    Operands.Add(new(PdfOperandKind.Hex, from, _at));
                    break;
                case (byte)'>' when _at < data.Length && data[_at] == '>':
                    _at++;
                    Operands.Add(new(PdfOperandKind.DictionaryEnd, from, _at));
                    break;
                case (byte)'[':
                    Operands.Add(new(PdfOperandKind.ArrayStart, from, _at));
                    break;
                case (byte)']':
                    Operands.Add(new(PdfOperandKind.ArrayEnd, from, _at));
                    break;
                // Anything else here is a stray bracket: viewers skip it.
            }
        }
        return false;
    }

    private void Word()
    {
        while (_at < data.Length && Classes[data[_at]] == 0)
            _at++;
    }

    private void SkipText()
    {
        for (var depth = 1; _at < data.Length; _at++)
        {
            switch (data[_at])
            {
                case (byte)'\\':
                    _at++;
                    break;
                case (byte)'(':
                    depth++;
                    break;
                case (byte)')' when --depth == 0:
                    _at++;
                    return;
            }
        }
        _at = Math.Min(_at, data.Length);
    }

    // ───────── Operands ─────────

    /// <summary>A name with its slash, #xx written out as bytes.</summary>
    public string Name(PdfOperand operand)
    {
        var raw = data.AsSpan(operand.Start, operand.End - operand.Start);
        if (raw.IndexOf((byte)'#') < 0)
            return System.Text.Encoding.Latin1.GetString(raw);
        var text = new System.Text.StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '#' && i + 2 < raw.Length && PdfStreamData.HexDigit(raw[i + 1]) is >= 0 and var high && PdfStreamData.HexDigit(raw[i + 2]) is >= 0 and var low)
            {
                text.Append((char)(high << 4 | low));
                i += 2;
            }
            else
            {
                text.Append((char)raw[i]);
            }
        }
        return text.ToString();
    }

    /// <summary>The name an operand is, or null for anything else.</summary>
    public string? NameAt(int index) => index >= 0 && index < Operands.Count && Operands[index].Kind == PdfOperandKind.Name ? Name(Operands[index]) : null;

    public double? NumberAt(int index) =>
        index >= 0 && index < Operands.Count && Operands[index] is { Kind: PdfOperandKind.Number } n
        && double.TryParse(data.AsSpan(n.Start, n.End - n.Start), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value : null;

    public bool IsTrue(PdfOperand operand) => data.AsSpan(operand.Start, operand.End - operand.Start).SequenceEqual("true"u8);

    /// <summary>The bytes of a text operand. They are only good until the next call.</summary>
    public ReadOnlySpan<byte> Text(PdfOperand operand)
    {
        var raw = data.AsSpan(operand.Start + 1, Math.Max(0, operand.End - operand.Start - 2));
        if (operand.Kind == PdfOperandKind.Text && raw.IndexOfAny((byte)'\\', (byte)'\r') < 0)
            return raw;
        if (_text.Length < raw.Length)
            _text = new byte[raw.Length * 2];
        var count = operand.Kind == PdfOperandKind.Hex ? Hex(raw) : Escaped(raw);
        return _text.AsSpan(0, count);
    }

    private int Hex(ReadOnlySpan<byte> raw)
    {
        var (count, high) = (0, -1);
        foreach (var b in raw)
        {
            var digit = PdfStreamData.HexDigit(b);
            if (digit < 0)
                continue;
            if (high < 0)
            {
                high = digit;
                continue;
            }
            _text[count++] = (byte)(high << 4 | digit);
            high = -1;
        }
        if (high >= 0)
            _text[count++] = (byte)(high << 4);
        return count;
    }

    private int Escaped(ReadOnlySpan<byte> raw)
    {
        var count = 0;
        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            if (c == '\r')
            {
                if (i + 1 < raw.Length && raw[i + 1] == '\n')
                    i++;
                _text[count++] = (byte)'\n';
                continue;
            }
            if (c != '\\' || ++i >= raw.Length)
            {
                if (c != '\\')
                    _text[count++] = c;
                continue;
            }
            c = raw[i];
            switch (c)
            {
                case (byte)'n': _text[count++] = (byte)'\n'; break;
                case (byte)'r': _text[count++] = (byte)'\r'; break;
                case (byte)'t': _text[count++] = (byte)'\t'; break;
                case (byte)'b': _text[count++] = (byte)'\b'; break;
                case (byte)'f': _text[count++] = (byte)'\f'; break;
                case (byte)'\n': break; // a line broken only in the file
                case (byte)'\r':
                    if (i + 1 < raw.Length && raw[i + 1] == '\n')
                        i++;
                    break;
                case >= (byte)'0' and <= (byte)'7':
                    var value = c - '0';
                    for (var n = 0; n < 2 && i + 1 < raw.Length && raw[i + 1] is >= (byte)'0' and <= (byte)'7'; n++)
                        value = value * 8 + raw[++i] - '0';
                    _text[count++] = (byte)value;
                    break;
                default: _text[count++] = c; break;
            }
        }
        return count;
    }

    // ───────── Inline pictures ─────────

    /// <summary>
    /// The data of an inline picture, called at its ID operator; the reader goes on after EI. The data has no length:
    /// it ends at an EI between white space that is followed by something readable.
    /// </summary>
    public (int Start, int End) InlinePictureData()
    {
        var start = _at < data.Length && Classes[data[_at]] == Space ? _at + 1 : _at;
        for (var i = start; i + 1 < data.Length; i++)
        {
            if (data[i] != 'E' || data[i + 1] != 'I' || i > start && Classes[data[i - 1]] != Space
                || i + 2 < data.Length && Classes[data[i + 2]] != Space)
                continue;
            var readable = true;
            for (var next = i + 2; next < Math.Min(data.Length, i + 18) && readable; next++)
                readable = data[next] is >= 32 and < 127 || Classes[data[next]] == Space && data[next] != 0;
            if (!readable)
                continue;
            End = _at = i + 2;
            return (start, i > start ? i - 1 : i);
        }
        End = _at = data.Length;
        return (start, data.Length);
    }
}
