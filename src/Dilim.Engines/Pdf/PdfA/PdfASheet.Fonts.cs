// The fonts of a sheet. PDF/A wants every font in the file, with every character the sheet uses, the same widths in
// the font and in the PDF, and one clear way from a character code to its picture. What programs write differs a lot;
// Dilim puts right what doesn't show (widths inside the font, character maps, flags), adds fonts that the PDF takes from
// Windows, and refuses the rest.

using Dilim.Engines.Fonts;
using PdfSharp.Pdf;
using UglyToad.PdfPig.Fonts;
using Encodings = UglyToad.PdfPig.Fonts.Encodings;

namespace Dilim.Engines.Pdf.PdfA;

internal sealed partial class PdfASheet
{
    private const int SymbolicFlag = 4, NonsymbolicFlag = 32;

    private readonly Dictionary<PdfDictionary, FontUse> _fonts = new(ReferenceEqualityComparer.Instance);
    private readonly SortedSet<string> _addedFonts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A font and the characters drawn with it.</summary>
    private sealed class FontUse(PdfDictionary source, string name, bool isComposite, PdfCMap? map)
    {
        public PdfDictionary Source => source;

        public string Name => name;

        /// <summary>By code (one byte), or by character number (CID) for fonts with many characters.</summary>
        public bool[] Shown { get; } = new bool[isComposite ? 65536 : 256];

        /// <summary>Drawn invisibly: the text behind a scanned page.</summary>
        public bool[] Hidden { get; } = new bool[isComposite ? 65536 : 256];

        /// <summary>The codes can't be told apart: they follow a character map that isn't in the file.</summary>
        public bool IsUnclear { get; init; }

        /// <summary>Something is written with it.</summary>
        public bool IsUsed { get; private set; }

        /// <summary>Something that shows is written with it.</summary>
        public bool IsShown { get; private set; }

        public void Show(ReadOnlySpan<byte> text, bool hidden)
        {
            IsUsed = true;
            IsShown |= !hidden;
            var characters = hidden ? Hidden : Shown;
            if (!isComposite)
                foreach (var code in text)
                    characters[code] = true;
            else if (map is not null)
                map.Mark(text, characters);
            else if (!IsUnclear)
                for (var i = 0; i + 1 < text.Length; i += 2)
                    characters[text[i] << 8 | text[i + 1]] = true;
        }

        /// <summary>The codes or characters used, and whether they show.</summary>
        public IEnumerable<(int Code, bool Shows)> Used()
        {
            for (var code = 0; code < Shown.Length; code++)
                if (Shown[code] || Hidden[code])
                    yield return (code, Shown[code]);
        }
    }

    private FontUse Font(PdfDictionary font, Scope scope)
    {
        if (_fonts.TryGetValue(font, out var known))
            return known;
        var isComposite = font.NameOf("/Subtype") == "/Type0";
        var name = font.NameOf("/BaseFont")?[1..] ?? "";
        if (name.Length > 7 && name[6] == '+')
            name = name[7..]; // "ABCDEF+" marks a font with only the characters needed
        PdfCMap? map = null;
        var isUnclear = false;
        if (isComposite)
        {
            if (font.Get("/Encoding") is PdfDictionary { Stream: not null } own)
            {
                map = PdfCMap.Read(own);
                isUnclear = map.Base is not null;
            }
            else
            {
                isUnclear = font.NameOf("/Encoding") is not ("/Identity-H" or "/Identity-V");
            }
        }
        var use = _fonts[font] = new FontUse(font, name, isComposite, isUnclear ? null : map) { IsUnclear = isUnclear };
        if (font.NameOf("/Subtype") == "/Type3")
            DrawnFont(font, scope);
        return use;
    }

    /// <summary>Checks the fonts once it is known which characters the sheet uses.</summary>
    private void FinishFonts()
    {
        foreach (var use in _fonts.Values.Where(f => f.IsUsed))
        {
            _cancellation.ThrowIfCancellationRequested();
            switch (use.Source.NameOf("/Subtype"))
            {
                case "/Type3": break; // done when it was found
                case "/Type0": CompositeFont(use); break;
                case "/TrueType": TrueTypeFont(use); break;
                case "/Type1" or "/MMType1": PostScriptFont(use); break;
                default: Problem(PdfAProblemKind.FontUnusable, use.Name); break;
            }
        }
    }

    /// <summary>The font file of a font: its data and the entry it is in.</summary>
    private static (byte[] Data, string Key)? FontFile(PdfDictionary? descriptor)
    {
        foreach (var key in new[] { "/FontFile2", "/FontFile3", "/FontFile" })
            if (descriptor?.Dict(key) is { Stream: not null } file)
                return (PdfStreamData.Plain(file), key);
        return null;
    }

    /// <summary>
    /// The font's description without its lists of characters: they are optional, and wrong in many files. The name
    /// becomes readable text when it isn't.
    /// </summary>
    private static PdfNode Descriptor(PdfDictionary descriptor, string name)
    {
        var node = new PdfNode(descriptor) { Indirect = true };
        node["/Type"] = PdfNode.Name("/FontDescriptor");
        node["/CIDSet"] = null;
        node["/CharSet"] = null;
        node["/FontName"] = PdfNode.Name(name);
        return node;
    }

    private static string FontName(PdfDictionary font, PdfDictionary? descriptor) =>
        Readable(PdfRawName.Of(font.NameOf("/BaseFont") ?? descriptor?.NameOf("/FontName") ?? "/Font"));

    /// <summary>The new version of a font, with what every font needs.</summary>
    private PdfNode Changed(PdfDictionary font, string name)
    {
        var node = _changed[font] = new PdfNode(font) { Indirect = true };
        node["/Type"] = PdfNode.Name("/Font");
        node["/BaseFont"] = PdfNode.Name(name);
        return node;
    }

    private static void SetFile(PdfNode descriptor, byte[] font)
    {
        descriptor["/FontFile"] = descriptor["/FontFile3"] = null;
        descriptor["/FontFile2"] = new PdfNode { Data = font, ["/Length1"] = font.Length };
    }

    // ───────── Fonts with many characters ─────────

    private void CompositeFont(FontUse use)
    {
        var font = use.Source;
        if (font.Array("/DescendantFonts")?.At(0) is not PdfDictionary characters)
        {
            Problem(PdfAProblemKind.FontUnusable, use.Name);
            return;
        }
        var descriptor = characters.Dict("/FontDescriptor");
        var name = FontName(characters, descriptor);
        var inner = new PdfNode(characters) { Indirect = true };
        inner["/Type"] = PdfNode.Name("/Font");
        inner["/BaseFont"] = PdfNode.Name(name);
        var node = Changed(font, FontName(font, descriptor));
        node["/DescendantFonts"] = new object?[] { inner };
        if (FontFile(descriptor) is not var (data, key))
        {
            if (use.IsShown) // invisible text needs no font in the file
                InstalledCharacters(use, characters, node, inner, name);
            return;
        }
        var description = Descriptor(descriptor!, name);
        inner["/FontDescriptor"] = description;

        var trueType = key == "/FontFile" ? null : TrueTypeProgram.Read(data);
        var outlines = trueType is { Cff: { } cff } ? CffProgram.Read(cff) : trueType is null ? CffProgram.Read(data) : null;
        if (trueType is null && outlines is null)
        {
            Problem(PdfAProblemKind.FontUnusable, use.Name);
            return;
        }
        var isTrueType = characters.NameOf("/Subtype") == "/CIDFontType2";
        var toGlyph = characters.Dict("/CIDToGIDMap") is { Stream: not null } stream ? PdfStreamData.Plain(stream) : null;
        if (isTrueType && toGlyph is null)
            inner["/CIDToGIDMap"] = PdfNode.Name("/Identity");
        if (use.IsUnclear)
            return;

        if (!use.IsShown && use.Used().Any(c => Glyph(c.Code) <= 0))
        {
            // Programs that recognise text bring a font without characters for it. Invisible text does better with none.
            description["/FontFile"] = description["/FontFile2"] = description["/FontFile3"] = null;
            inner["/CIDToGIDMap"] = null;
            return;
        }
        var widths = CharacterWidths(characters);
        var corrected = new Dictionary<int, double>();
        foreach (var (character, shows) in use.Used())
        {
            var glyph = Glyph(character);
            if (glyph <= 0)
                Problem(PdfAProblemKind.FontUnusable, use.Name);
            else if (shows)
                Check(use, glyph, widths(character), trueType, outlines, corrected);
        }
        if (corrected.Count > 0)
            SetFile(description, trueType!.Changed(corrected));
        if (isTrueType && toGlyph is not null)
            NumberFirst(use, node, inner, toGlyph, widths);

        int Glyph(int character) =>
            !isTrueType && outlines is not null ? outlines.Character(character)
            : toGlyph is null ? character
            : character * 2 + 1 < toGlyph.Length ? toGlyph[character * 2] << 8 | toGlyph[character * 2 + 1] : 0;
    }

    /// <summary>
    /// Character number 0 stands for "no such character", which PDF/A doesn't allow in a text. Some programs give it to a
    /// letter all the same; here that letter gets a free number, through a character map of the codes the sheet uses.
    /// </summary>
    private void NumberFirst(FontUse use, PdfNode node, PdfNode inner, byte[] toGlyph, Func<int, double> widths)
    {
        var used = use.Used().Select(c => c.Code).ToList();
        if (used is not [0, ..])
            return;
        var free = Math.Max((toGlyph.Length + 1) / 2, used[^1] + 1);
        if (use.Source.NameOf("/Encoding") is not ("/Identity-H" or "/Identity-V") || free > 0xFFFF)
        {
            Problem(PdfAProblemKind.FontUnusable, use.Name);
            return;
        }
        var numbered = new byte[(free + 1) * 2];
        toGlyph.CopyTo(numbered, 0);
        (numbered[free * 2], numbered[free * 2 + 1]) = (toGlyph[0], toGlyph[1]);
        inner["/CIDToGIDMap"] = new PdfNode { Data = numbered };
        inner["/W"] = used.SelectMany(c => new object?[] { c == 0 ? free : c, new object?[] { widths(c) } }).ToArray();
        var system = new PdfNode { ["/Registry"] = "Adobe", ["/Ordering"] = "Identity", ["/Supplement"] = 0 };
        inner["/CIDSystemInfo"] = system;
        var isVertical = use.Source.NameOf("/Encoding") == "/Identity-V";
        node["/Encoding"] = new PdfNode
        {
            Data = PdfCMap.WriteNumbers(used.Select(c => (c, c == 0 ? free : c)), isVertical),
            ["/Type"] = PdfNode.Name("/CMap"),
            ["/CMapName"] = PdfNode.Name("/Dilim-Identity"),
            ["/CIDSystemInfo"] = system,
            ["/WMode"] = isVertical ? 1 : 0,
        };
    }

    /// <summary>
    /// Puts the font of that name from Windows into the file. The numbers of its characters may differ from those the PDF
    /// was written with, so they are found by the letters the PDF gives for them.
    /// </summary>
    private void InstalledCharacters(FontUse use, PdfDictionary characters, PdfNode node, PdfNode inner, string name)
    {
        if (characters.NameOf("/Subtype") != "/CIDFontType2" || use.Source.NameOf("/Encoding") != "/Identity-H"
            || use.Source.Dict("/ToUnicode") is not { Stream: not null } map || _installed.Find(use.Name) is not { } program)
        {
            Problem(PdfAProblemKind.FontMissing, use.Name);
            return;
        }
        var letters = PdfCMap.Read(map).Letters;
        var widths = CharacterWidths(characters);
        var corrected = new Dictionary<int, double>();
        var toGlyph = new byte[(use.Used().Max(c => c.Code) + 1) * 2];
        var glyphs = new List<int>();
        foreach (var (character, shows) in use.Used())
        {
            var glyph = letters.TryGetValue(character, out var letter) ? program.Letter(letter) : 0;
            if (glyph == 0)
            {
                Problem(PdfAProblemKind.FontMissing, use.Name);
                return;
            }
            glyphs.Add(glyph);
            (toGlyph[character * 2], toGlyph[character * 2 + 1]) = ((byte)(glyph >> 8), (byte)glyph);
            if (shows)
                Check(use, glyph, widths(character), program, null, corrected);
        }
        _addedFonts.Add(use.Name);
        var description = characters.Dict("/FontDescriptor") is { } descriptor ? Descriptor(descriptor, name) : program.Description(name);
        if (characters.Dict("/FontDescriptor") is null)
            description["/Flags"] = (int)description["/Flags"]! | SymbolicFlag;
        inner["/FontDescriptor"] = description;
        inner["/CIDToGIDMap"] = new PdfNode { Data = toGlyph };
        SetFile(description, program.Changed(corrected, [], glyphs));
        NumberFirst(use, node, inner, toGlyph, widths);
    }

    /// <summary>
    /// Compares the width a character has in the PDF, which viewers go by, with the one in the font. A TrueType font
    /// gets the PDF's width when they differ.
    /// </summary>
    private void Check(FontUse use, int glyph, double width, TrueTypeProgram? trueType, CffProgram? outlines, Dictionary<int, double> corrected)
    {
        if (glyph < 0 || glyph >= (outlines?.GlyphCount ?? trueType!.GlyphCount))
        {
            Problem(PdfAProblemKind.FontUnusable, use.Name);
            return;
        }
        var own = outlines is not null ? outlines.Width(glyph) : trueType!.Width(glyph);
        if (own is null)
        {
            Problem(PdfAProblemKind.FontUnusable, use.Name);
            return;
        }
        if (Math.Abs(own.Value - width) <= 1)
        {
            if (corrected.TryGetValue(glyph, out var set) && Math.Abs(set - width) > 1)
                Problem(PdfAProblemKind.FontUnusable, use.Name);
            return;
        }
        if (outlines is not null || corrected.TryGetValue(glyph, out var other) && Math.Abs(other - width) > 1)
        {
            Problem(PdfAProblemKind.FontUnusable, use.Name);
            return;
        }
        corrected[glyph] = width;
    }

    /// <summary>The widths of characters (/W: "first [w w w]" or "first last w"), and the one of all others (/DW).</summary>
    private static Func<int, double> CharacterWidths(PdfDictionary characters)
    {
        var other = characters.NumberOf("/DW") ?? 1000;
        var single = new Dictionary<int, double>();
        var ranges = new List<(int First, int Last, double Width)>();
        if (characters.Array("/W") is { } list)
        {
            for (var i = 0; i + 1 < list.Elements.Count;)
            {
                var first = (int)(list.NumberAt(i) ?? 0);
                if (list.At(i + 1) is PdfArray widths)
                {
                    for (var n = 0; n < widths.Elements.Count; n++)
                        single[first + n] = widths.NumberAt(n) ?? 0;
                    i += 2;
                    continue;
                }
                if (i + 2 < list.Elements.Count)
                    ranges.Add((first, (int)(list.NumberAt(i + 1) ?? 0), list.NumberAt(i + 2) ?? 0));
                i += 3;
            }
        }
        return character =>
        {
            if (single.TryGetValue(character, out var width))
                return width;
            foreach (var range in ranges)
                if (character >= range.First && character <= range.Last)
                    return range.Width;
            return other;
        };
    }

    // ───────── Fonts with up to 256 characters ─────────

    /// <summary>The character names of a font's codes: a known encoding, with the differences the PDF lists.</summary>
    private static string?[] Names(PdfDictionary font, string?[]? own)
    {
        var encoding = font.Get("/Encoding");
        var known = (encoding as PdfName)?.Value ?? (encoding as PdfDictionary)?.NameOf("/BaseEncoding");
        var names = known switch
        {
            "/WinAnsiEncoding" => Table(Encodings.WinAnsiEncoding.Instance),
            "/MacRomanEncoding" => Table(Encodings.MacRomanEncoding.Instance),
            "/StandardEncoding" => Table(Encodings.StandardEncoding.Instance),
            _ => own is null ? Table(Encodings.StandardEncoding.Instance) : (string?[])own.Clone(),
        };
        if ((encoding as PdfDictionary)?.Array("/Differences") is { } differences)
        {
            var code = 0;
            for (var i = 0; i < differences.Elements.Count; i++)
            {
                if (differences.At(i) is PdfName name)
                {
                    if (code is >= 0 and < 256)
                        names[code] = name.Value[1..];
                    code++;
                }
                else if (differences.NumberAt(i) is { } next)
                {
                    code = (int)next;
                }
            }
        }
        return names;

        static string?[] Table(Encodings.Encoding encoding)
        {
            var names = new string?[256];
            foreach (var (code, name) in encoding.CodeToNameMap)
                if (code is >= 0 and < 256 && name != ".notdef")
                    names[code] = name;
            // ISO 32000-1, D.2: codes without a letter in Windows' code page are bullets.
            if (encoding is Encodings.WinAnsiEncoding)
                for (var code = 127; code < 256; code++)
                    names[code] ??= "bullet";
            return names;
        }
    }

    /// <summary>The widths of a font's codes; null where the PDF gives none.</summary>
    private static double?[] CodeWidths(PdfDictionary font)
    {
        var widths = new double?[256];
        var first = (int)(font.NumberOf("/FirstChar") ?? 0);
        if (font.Array("/Widths") is { } list)
            for (var i = 0; i < list.Elements.Count; i++)
                if (first + i is >= 0 and < 256)
                    widths[first + i] = list.NumberAt(i);
        return widths;
    }

    /// <summary>PDF/A wants the first and the last code, and exactly as many widths as there are codes between them.</summary>
    private static void CompleteWidths(PdfNode node, PdfDictionary font, double?[] widths, Func<int, double?> own)
    {
        if (font.NumberOf("/FirstChar") is { } first && font.NumberOf("/LastChar") is { } last && font.Array("/Widths")?.Elements.Count == last - first + 1)
            return;
        node["/FirstChar"] = 0;
        node["/LastChar"] = 255;
        node["/Widths"] = Enumerable.Range(0, 256).Select(code => (object?)(widths[code] ?? own(code) ?? 0)).ToArray();
    }

    private void TrueTypeFont(FontUse use)
    {
        var font = use.Source;
        var descriptor = font.Dict("/FontDescriptor");
        var name = FontName(font, descriptor);
        var node = Changed(font, name);
        if (FontFile(descriptor) is not var (data, _))
            InstalledFont(use, node, name);
        else if (TrueTypeProgram.Read(data) is { Cff: null } program)
            Letters(use, node, program, Descriptor(descriptor!, name), (int)(descriptor!.NumberOf("/Flags") ?? 0), isInstalled: false);
        else
            Problem(PdfAProblemKind.FontUnusable, use.Name);
    }

    /// <summary>Puts the font of that name from Windows into the file.</summary>
    private void InstalledFont(FontUse use, PdfNode node, string name)
    {
        if (_installed.Find(use.Name) is not { } program)
        {
            // Invisible text (behind a scanned page) needs no font in the file.
            if (use.IsShown)
                Problem(PdfAProblemKind.FontMissing, use.Name);
            else
                CompleteWidths(node, use.Source, CodeWidths(use.Source), _ => null);
        }
        else if (use.Source.Dict("/FontDescriptor") is { } descriptor)
        {
            Letters(use, node, program, Descriptor(descriptor, name), (int)(descriptor.NumberOf("/Flags") ?? 0), isInstalled: true);
        }
        else
        {
            var description = program.Description(name);
            Letters(use, node, program, description, (int)description["/Flags"]! | (program.Maps.Any(m => m.IsSymbol) ? SymbolicFlag : NonsymbolicFlag), isInstalled: true);
        }
    }

    /// <summary>Brings a TrueType font with up to 256 characters into one of the two forms PDF/A allows.</summary>
    private void Letters(FontUse use, PdfNode node, TrueTypeProgram program, PdfNode description, int flags, bool isInstalled)
    {
        var font = use.Source;
        var isSymbolic = (flags & SymbolicFlag) != 0;
        var encoding = font.Get("/Encoding");
        var names = Names(font, null);
        // PostScript fonts always go by names, except those with signs of their own.
        var hasNames = encoding is not null || font.NameOf("/Subtype") != "/TrueType" && !isSymbolic;
        var used = use.Used().ToList();
        var glyphs = new int[256];
        foreach (var (code, _) in used)
            glyphs[code] = Glyph(program, code, hasNames ? names[code] : null, isSymbolic);
        var widths = CodeWidths(font);
        if (isInstalled && !use.IsShown && used.Any(c => glyphs[c.Code] == 0))
        {
            CompleteWidths(node, font, widths, _ => null); // better no font than one that lacks letters of invisible text
            return;
        }
        if (isInstalled)
            node["/Subtype"] = PdfNode.Name("/TrueType");
        if (isInstalled && use.IsShown)
            _addedFonts.Add(use.Name);
        node["/FontDescriptor"] = description;

        List<CharacterMap>? maps = null;
        if (used.All(c => glyphs[c.Code] == PlainGlyph(program, names[c.Code])) && IsPlainEncoding(encoding, program))
        {
            // Letters by their names: the usual case.
            description["/Flags"] = flags & ~SymbolicFlag | NonsymbolicFlag;
            if (isInstalled)
                maps = [new CharacterMap(3, 1, UnicodeMap())];
        }
        else
        {
            description["/Flags"] = flags & ~NonsymbolicFlag | SymbolicFlag;
            node["/Encoding"] = null;
            // Codes may go straight to the font's own map. Anything else gets a map of exactly the characters used.
            if (isInstalled || !used.All(c => glyphs[c.Code] == SymbolGlyph(program, c.Code)) || program.Maps.Count != 1 && !program.Maps.Any(m => m.IsSymbol))
                maps = [new CharacterMap(3, 0, used.Where(c => glyphs[c.Code] != 0).ToDictionary(c => 0xF000 + c.Code, c => glyphs[c.Code]))];
            // Without names, searching for text needs to be told the letters.
            if (hasNames && font.Get("/ToUnicode") is null)
                node["/ToUnicode"] = new PdfNode { Data = PdfCMap.Write(used.Select(c => (c.Code, Unicode(names[c.Code]))).Where(l => l.Item2 > 0), 1) };
        }

        var others = font.Array("/Widths") is null ? (double?)null : font.Dict("/FontDescriptor")?.NumberOf("/MissingWidth") ?? 0;
        var corrected = new Dictionary<int, double>();
        foreach (var (code, shows) in used)
        {
            if (glyphs[code] == 0)
                Problem(PdfAProblemKind.FontUnusable, use.Name);
            else if (shows)
                Check(use, glyphs[code], widths[code] ?? others ?? program.Width(glyphs[code]), program, null, corrected);
        }
        CompleteWidths(node, font, widths, code => glyphs[code] > 0 ? program.Width(glyphs[code]) : null);
        if (corrected.Count > 0 || maps is not null)
            SetFile(description, program.Changed(corrected, maps, isInstalled ? [.. used.Select(c => glyphs[c.Code])] : null));

        Dictionary<int, int> UnicodeMap()
        {
            var map = new Dictionary<int, int>();
            foreach (var (code, _) in used)
            {
                if (Unicode(names[code]) is > 0 and var letter)
                    map[letter] = glyphs[code];
                // Windows' own code page calls these two "no-break space" and "soft hyphen", PDF "space" and "hyphen".
                if (code is 0xA0 or 0xAD)
                    map[code] = glyphs[code];
            }
            return map;
        }
    }

    /// <summary>True when PDF/A accepts looking letters up by their names in this font.</summary>
    private static bool IsPlainEncoding(PdfItem? encoding, TrueTypeProgram program)
    {
        var known = (encoding as PdfName)?.Value ?? (encoding as PdfDictionary)?.NameOf("/BaseEncoding");
        if (known is not ("/WinAnsiEncoding" or "/MacRomanEncoding") || !program.Maps.Any(m => !m.IsSymbol))
            return false;
        if ((encoding as PdfDictionary)?.Array("/Differences") is not { } differences)
            return true;
        return program.Maps.Any(m => m is { Platform: 3, Encoding: 1 })
            && Enumerable.Range(0, differences.Elements.Count).Select(differences.At).OfType<PdfName>().All(n => Unicode(n.Value[1..]) >= 0);
    }

    /// <summary>The Unicode number of a character name, or -1.</summary>
    private static int Unicode(string? name) =>
        name is null || GlyphList.AdobeGlyphList.NameToUnicode(name) is not { Length: > 0 } text ? -1 : char.ConvertToUtf32(text, 0);

    /// <summary>The code of a character name in the Mac's own encoding, or -1.</summary>
    private static int MacCode(string name) =>
        Encodings.MacOsRomanEncoding.Instance.NameToCodeMap.TryGetValue(name, out var code) ? code : -1;

    /// <summary>A glyph found the way PDF/A describes for letters: by Unicode, or by the Mac's encoding.</summary>
    private static int PlainGlyph(TrueTypeProgram program, string? name)
    {
        if (name is null)
            return 0;
        if (program.Maps.FirstOrDefault(m => m is { Platform: 3, Encoding: 1 }) is { } unicode && unicode.Glyphs.GetValueOrDefault(Unicode(name)) is > 0 and var glyph)
            return glyph;
        return program.Maps.FirstOrDefault(m => m.IsMacRoman)?.Glyphs.GetValueOrDefault(MacCode(name)) ?? 0;
    }

    /// <summary>A glyph found the way PDF/A describes for symbols: straight by the code.</summary>
    private static int SymbolGlyph(TrueTypeProgram program, int code)
    {
        if (program.Maps.FirstOrDefault(m => m.IsSymbol) is { } symbols)
            foreach (var page in new[] { 0xF000, 0, 0xF100, 0xF200 })
                if (symbols.Glyphs.GetValueOrDefault(page + code) is > 0 and var glyph)
                    return glyph;
        return program.Maps.FirstOrDefault(m => m.IsMacRoman)?.Glyphs.GetValueOrDefault(code) ?? 0;
    }

    /// <summary>The glyph viewers draw for a code: they try every way a font offers.</summary>
    private static int Glyph(TrueTypeProgram program, int code, string? name, bool isSymbolic)
    {
        if (isSymbolic && SymbolGlyph(program, code) is > 0 and var symbol && (name is null || program.Maps.Any(m => m.IsSymbol)))
            return symbol;
        if (name is not null)
        {
            if (PlainGlyph(program, name) is > 0 and var plain)
                return plain;
            if (Unicode(name) is > 0 and var unicode)
                foreach (var map in program.Maps.Where(m => m.IsUnicode))
                    if (map.Glyphs.GetValueOrDefault(unicode) is > 0 and var other)
                        return other;
            if (program.Named(name) is > 0 and var named)
                return named;
        }
        if (SymbolGlyph(program, code) is > 0 and var direct)
            return direct;
        foreach (var map in program.Maps)
            if (map.Glyphs.GetValueOrDefault(code) is > 0 and var last)
                return last;
        return program.Maps.Count == 0 && code < program.GlyphCount ? code : 0;
    }

    private void PostScriptFont(FontUse use)
    {
        var font = use.Source;
        var descriptor = font.Dict("/FontDescriptor");
        var name = FontName(font, descriptor);
        var node = Changed(font, name);
        if (FontFile(descriptor) is not var (data, key))
        {
            InstalledFont(use, node, name);
            return;
        }
        var description = Descriptor(descriptor!, name);
        node["/FontDescriptor"] = description;
        var widths = CodeWidths(font);
        var missing = descriptor!.NumberOf("/MissingWidth") ?? 0;

        if (key == "/FontFile")
        {
            if (Type1Program.Read(data) is not { } program)
            {
                Problem(PdfAProblemKind.FontUnusable, use.Name);
                return;
            }
            var names = Names(font, program.Encoding);
            foreach (var (code, shows) in use.Used())
            {
                if (names[code] is not { } character || character == ".notdef" || !program.Widths.TryGetValue(character, out var own))
                    Problem(PdfAProblemKind.FontUnusable, use.Name);
                else if (shows && Math.Abs(own - (widths[code] ?? missing)) > 1)
                    Problem(PdfAProblemKind.FontUnusable, use.Name);
            }
            CompleteWidths(node, font, widths, code => names[code] is { } character && program.Widths.TryGetValue(character, out var own) ? own : null);
            return;
        }

        var outlines = TrueTypeProgram.Read(data) is { Cff: { } cff } ? CffProgram.Read(cff) : CffProgram.Read(data);
        if (outlines is null)
        {
            Problem(PdfAProblemKind.FontUnusable, use.Name);
            return;
        }
        var glyphs = Enumerable.Range(0, 256).ToArray();
        var builtIn = glyphs.Select(code => outlines.Encoding[code] is > 0 and var glyph ? outlines.NameOf(glyph) : null).ToArray();
        var letters = Names(font, builtIn);
        for (var code = 0; code < 256; code++)
            glyphs[code] = letters[code] is { } letter ? outlines.Named(letter) : -1;
        foreach (var (code, shows) in use.Used())
        {
            if (glyphs[code] <= 0)
                Problem(PdfAProblemKind.FontUnusable, use.Name);
            else if (shows)
                Check(use, glyphs[code], widths[code] ?? missing, null, outlines, []);
        }
        CompleteWidths(node, font, widths, code => glyphs[code] > 0 ? outlines.Width(glyphs[code]) : null);

        // A font may give one character several codes. Not every program reads those lists alike, so the PDF names them.
        var used = use.Used().Select(c => c.Code).ToList();
        if (outlines.Encoding.Where(g => g > 0).GroupBy(g => g).Any(g => g.Skip(1).Any()) && used.All(c => letters[c]?.All(char.IsAscii) == true))
            node["/Encoding"] = new PdfNode
            {
                ["/Type"] = PdfNode.Name("/Encoding"),
                ["/Differences"] = used.SelectMany(c => new object?[] { c, PdfNode.Name("/" + letters[c]) }).ToArray(),
            };
    }

    // ───────── Fonts drawn by the PDF itself (Type 3) ─────────

    private void DrawnFont(PdfDictionary font, Scope outer)
    {
        var node = _changed[font] = new PdfNode(font) { Indirect = true };
        node["/Type"] = PdfNode.Name("/Font");
        var scope = new Scope(font.Dict("/Resources") ?? outer.Source);
        var names = Names(font, new string?[256]);
        var widths = CodeWidths(font);
        var drawings = new PdfNode();
        if (font.Dict("/CharProcs") is { } characters)
        {
            foreach (var key in characters.Elements.Keys)
            {
                if (characters.Dict(key) is not { Stream: not null } drawing)
                    continue;
                var code = Array.IndexOf(names, key[1..]);
                var walked = Walk(PdfStreamData.Plain(drawing), scope, default,
                    own => code >= 0 && widths[code] is { } width && Math.Abs(own - width) > 1 ? width : null);
                drawings[PdfRawName.Of(key)] = walked.Edited is null ? drawing : new PdfNode { Data = walked.Edited };
            }
        }
        node["/CharProcs"] = drawings;
        node["/Resources"] = Resources(scope);
        CompleteWidths(node, font, widths, _ => null);
    }
}
