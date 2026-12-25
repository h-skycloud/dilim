// The character maps ("CMaps") a PDF brings along: which bytes of a text make a code, and the character number (CID) or
// the Unicode letter each code stands for.

using PdfSharp.Pdf;

namespace Dilim.Engines.Pdf.PdfA;

internal sealed class PdfCMap
{
    private readonly record struct Range(int Bytes, uint First, uint Last, int Character);

    private readonly List<Range> _codes = [];
    private readonly List<Range> _characters = [];
    private readonly Dictionary<(int, uint), int> _single = [];

    /// <summary>The letters of the codes, for maps that tell those (/ToUnicode). Codes of several letters, such as "fi", aren't here.</summary>
    public Dictionary<int, int> Letters { get; } = [];

    /// <summary>Another map this one builds on, which isn't in the file.</summary>
    public string? Base { get; private set; }

    public static PdfCMap Read(PdfDictionary stream)
    {
        var map = new PdfCMap();
        var data = PdfStreamData.Plain(stream);
        var reader = new PdfContentReader(data);
        // PostScript, but written so regularly that "operands operator" reads it.
        while (reader.Next())
        {
            var word = data.AsSpan(reader.OperatorStart, reader.End - reader.OperatorStart);
            var operands = reader.Operands;
            if (word.SequenceEqual("usecmap"u8))
            {
                map.Base = reader.NameAt(operands.Count - 1);
            }
            else if (word.SequenceEqual("endcodespacerange"u8))
            {
                for (var i = 0; i + 1 < operands.Count; i += 2)
                    map._codes.Add(Code(reader, operands[i]) with { Last = Code(reader, operands[i + 1]).First });
            }
            else if (word.SequenceEqual("endcidrange"u8))
            {
                for (var i = 0; i + 2 < operands.Count; i += 3)
                    map._characters.Add(Code(reader, operands[i]) with { Last = Code(reader, operands[i + 1]).First, Character = (int)(reader.NumberAt(i + 2) ?? 0) });
            }
            else if (word.SequenceEqual("endcidchar"u8))
            {
                for (var i = 0; i + 1 < operands.Count; i += 2)
                    if (Code(reader, operands[i]) is var code)
                        map._single[(code.Bytes, code.First)] = (int)(reader.NumberAt(i + 1) ?? 0);
            }
            else if (word.SequenceEqual("endbfchar"u8))
            {
                for (var i = 0; i + 1 < operands.Count; i += 2)
                    if (Letter(reader, operands[i + 1]) is var letter and > 0)
                        map.Letters[(int)Code(reader, operands[i]).First] = letter;
            }
            else if (word.SequenceEqual("endbfrange"u8))
            {
                map.LetterRanges(reader);
            }
        }
        return map;
    }

    /// <summary>"first last letter" or "first last [letter letter …]".</summary>
    private void LetterRanges(PdfContentReader reader)
    {
        var operands = reader.Operands;
        for (var i = 0; i + 2 < operands.Count; i++)
        {
            var (first, last) = ((int)Code(reader, operands[i]).First, (int)Code(reader, operands[i + 1]).First);
            i += 2;
            if (operands[i].Kind != PdfOperandKind.ArrayStart)
            {
                if (Letter(reader, operands[i]) is var letter and > 0)
                    for (var code = first; code <= Math.Min(last, first + 0xFFFF); code++)
                        Letters[code] = letter + code - first;
                continue;
            }
            for (var code = first; ++i < operands.Count && operands[i].Kind != PdfOperandKind.ArrayEnd; code++)
                if (Letter(reader, operands[i]) is var letter and > 0)
                    Letters[code] = letter;
        }
    }

    /// <summary>The one letter of a text in UTF-16, or 0.</summary>
    private static int Letter(PdfContentReader reader, PdfOperand operand)
    {
        if (operand.Kind is not (PdfOperandKind.Hex or PdfOperandKind.Text))
            return 0;
        var text = System.Text.Encoding.BigEndianUnicode.GetString(reader.Text(operand));
        return text.Length == 1 && !char.IsSurrogate(text[0]) ? text[0] : text.Length == 2 && char.IsSurrogatePair(text, 0) ? char.ConvertToUtf32(text, 0) : 0;
    }

    /// <summary>A map from codes of one or two bytes to letters, for searching and copying text.</summary>
    public static byte[] Write(IEnumerable<(int Code, int Letter)> letters, int bytes)
    {
        var digits = bytes * 2;
        var text = new System.Text.StringBuilder()
            .Append("/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n")
            .Append("/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def\n/CMapName /Adobe-Identity-UCS def\n/CMapType 2 def\n")
            .Append("1 begincodespacerange\n<").Append('0', digits).Append("> <").Append('F', digits).Append(">\nendcodespacerange\n");
        foreach (var part in letters.Chunk(100)) // at most so many in one list
        {
            text.Append(part.Length).Append(" beginbfchar\n");
            foreach (var (code, letter) in part)
                text.Append('<').Append(code.ToString("X" + digits, System.Globalization.CultureInfo.InvariantCulture)).Append("> <")
                    .Append(Convert.ToHexString(System.Text.Encoding.BigEndianUnicode.GetBytes(char.ConvertFromUtf32(letter)))).Append(">\n");
            text.Append("endbfchar\n");
        }
        text.Append("endcmap\nCMapName currentdict /CMap defineresource pop\nend\nend\n");
        return System.Text.Encoding.ASCII.GetBytes(text.ToString());
    }

    /// <summary>A map from codes of two bytes to character numbers (CIDs).</summary>
    public static byte[] WriteNumbers(IEnumerable<(int Code, int Character)> numbers, bool isVertical)
    {
        var text = new System.Text.StringBuilder()
            .Append("%!PS-Adobe-3.0 Resource-CMap\n/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n")
            .Append("/CIDSystemInfo 3 dict dup begin\n/Registry (Adobe) def\n/Ordering (Identity) def\n/Supplement 0 def\nend def\n")
            .Append("/CMapName /Dilim-Identity def\n/CMapType 1 def\n/WMode ").Append(isVertical ? 1 : 0).Append(" def\n")
            .Append("1 begincodespacerange\n<0000> <FFFF>\nendcodespacerange\n");
        foreach (var part in numbers.Chunk(100)) // at most so many in one list
        {
            text.Append(part.Length).Append(" begincidchar\n");
            foreach (var (code, character) in part)
                text.Append('<').Append(code.ToString("X4", System.Globalization.CultureInfo.InvariantCulture)).Append("> ").Append(character).Append('\n');
            text.Append("endcidchar\n");
        }
        text.Append("endcmap\nCMapName currentdict /CMap defineresource pop\nend\nend\n");
        return System.Text.Encoding.ASCII.GetBytes(text.ToString());
    }

    private static Range Code(PdfContentReader reader, PdfOperand operand)
    {
        if (operand.Kind is not (PdfOperandKind.Hex or PdfOperandKind.Text))
            return default;
        var bytes = reader.Text(operand);
        uint value = 0;
        foreach (var b in bytes)
            value = value << 8 | b;
        return new Range(bytes.Length, value, value, 0);
    }

    /// <summary>Marks the character numbers of a text.</summary>
    public void Mark(ReadOnlySpan<byte> text, bool[] characters)
    {
        for (var at = 0; at < text.Length;)
        {
            uint code = 0;
            var length = 0;
            var isFound = false;
            while (!isFound && length < 4 && at + length < text.Length)
            {
                code = code << 8 | text[at + length++];
                foreach (var range in _codes)
                    isFound |= range.Bytes == length && IsWithin(code, range);
            }
            if (!isFound)
                length = Math.Max(1, _codes.Count == 0 ? 2 : _codes.Min(r => r.Bytes));
            at += length;
            var character = isFound ? Character(length, code) : 0;
            if (character < characters.Length)
                characters[character] = true;
        }
    }

    /// <summary>A code lies in a range when each of its bytes does.</summary>
    private static bool IsWithin(uint code, Range range)
    {
        for (var shift = 0; shift < range.Bytes * 8; shift += 8)
            if ((code >> shift & 0xFF) is var b && (b < (range.First >> shift & 0xFF) || b > (range.Last >> shift & 0xFF)))
                return false;
        return true;
    }

    private int Character(int bytes, uint code)
    {
        if (_single.TryGetValue((bytes, code), out var single))
            return single;
        foreach (var range in _characters)
            if (range.Bytes == bytes && code >= range.First && code <= range.Last)
                return range.Character + (int)(code - range.First);
        return 0;
    }
}
