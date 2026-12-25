// What the title of a sheet tells about its file name: "A-A KESİTİ" is a section at "0AA", "2. BODRUM KAT PLANI" a plan
// of floor B02. Titles come from bookmarks, file names and the drawing itself. What a title doesn't tell stays open: a
// wrong guess in the name of an official file would be worse than a question.

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Dilim.Core.Permits;

public static partial class PermitTitles
{
    /// <summary>Capitals without the accents of Turkish letters.</summary>
    internal static string Fold(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var c in text)
            result.Append(c switch
            {
                'ı' or 'i' or 'İ' or 'I' or 'î' or 'Î' => 'I',
                'ş' or 'Ş' => 'S',
                'ğ' or 'Ğ' => 'G',
                'ü' or 'Ü' or 'û' or 'Û' => 'U',
                'ö' or 'Ö' => 'O',
                'ç' or 'Ç' => 'C',
                'â' or 'Â' => 'A',
                _ => char.ToUpperInvariant(c),
            });
        return result.ToString();
    }

    /// <summary>The words and numbers of a title, one space around each.</summary>
    private static string Words(string title)
    {
        var text = Fold(title);
        var number = PermitScale().Replace(text, " ");
        text = " " + string.Join(' ', Word().Matches(number).Select(m => Ordinals.GetValueOrDefault(m.Value) ?? m.Value)) + " ";
        return Roman().Replace(text, m => $" {RomanNumbers[m.Groups[1].Value]} {m.Groups[2].Value}");
    }

    private static readonly Dictionary<string, string> Ordinals = new(StringComparer.Ordinal)
    {
        ["BIRINCI"] = "1", ["IKINCI"] = "2", ["UCUNCU"] = "3", ["DORDUNCU"] = "4", ["BESINCI"] = "5",
        ["ALTINCI"] = "6", ["YEDINCI"] = "7", ["SEKIZINCI"] = "8", ["DOKUZUNCU"] = "9", ["ONUNCU"] = "10",
    };

    private static readonly Dictionary<string, string> RomanNumbers = new(StringComparer.Ordinal)
    {
        ["I"] = "1", ["II"] = "2", ["III"] = "3", ["IV"] = "4", ["V"] = "5", ["VI"] = "6", ["VII"] = "7", ["VIII"] = "8", ["IX"] = "9", ["X"] = "10",
    };

    /// <summary>What a title tells about the sheet in a discipline. Without a word for the kind of drawing it tells nothing.</summary>
    public static PermitSheet Read(string discipline, string title)
    {
        var words = Words(title);
        var kind = Kind(words);
        if (kind.Length == 0)
            return PermitSheet.Unknown;
        return new PermitSheet(Element(discipline, words, kind), kind, Type(discipline, words, kind), Place(words, kind));
    }

    /// <summary>True for texts that name a kind of drawing: of all texts on a sheet, only these can be its title.</summary>
    public static bool IsTitle(string text) => text.Length <= LongestTitle && Kind(Words(text)).Length > 0;

    /// <summary>What sheets of a kind usually have: no single element, the discipline's usual type, and only plans a floor.</summary>
    public static PermitSheet Usual(string discipline, string kind) =>
        new(PermitCodes.AnyElement, kind, Type(discipline, " ", kind), kind is "" or "PL" ? "" : PermitCodes.AnyPlace);

    /// <summary>
    /// What a sheet's bookmark, the name of its file and the texts on it tell about it, and the title that told most. The
    /// first of them that names a kind of drawing decides; the others may only add what it leaves open.
    /// </summary>
    public static (PermitSheet Sheet, string Title) Suggest(string discipline, IEnumerable<string> names, IEnumerable<(string Text, double Size)> texts)
    {
        var (sheet, title) = (PermitSheet.Unknown, "");
        foreach (var (found, text) in names.Select(n => (Read(discipline, n), n)).Append(Read(discipline, texts)))
        {
            if (found.Kind.Length == 0 || sheet.Kind.Length > 0 && found.Kind != sheet.Kind)
                continue;
            var next = sheet.Kind.Length == 0 ? found : sheet with
            {
                Element = sheet.Element == PermitCodes.AnyElement ? found.Element : sheet.Element,
                Type = sheet.Type == PermitCodes.Types(discipline)[0].Code ? found.Type : sheet.Type,
                // "Vaziyet planı" says that there is no floor; "kesit" doesn't say where.
                Place = sheet.Place.Length == 0 || sheet.Kind != "PL" && sheet.Place == PermitCodes.AnyPlace ? found.Place : sheet.Place,
            };
            if (next != sheet)
                (sheet, title) = (next, text);
        }
        return (sheet, title);
    }

    /// <summary>
    /// What the texts on a sheet tell about it, and the title that did. The title of a drawing is larger than the other
    /// texts that sound like one. A sheet with several drawings of a kind gets what they have in common; with drawings of
    /// different kinds only its reader knows what to call it.
    /// </summary>
    public static (PermitSheet Sheet, string Title) Read(string discipline, IEnumerable<(string Text, double Size)> texts)
    {
        var titles = texts.Where(t => t.Text.Length <= LongestTitle)
            .Select(t => (Sheet: Read(discipline, t.Text), t.Text, t.Size)).Where(t => t.Sheet.Kind.Length > 0).ToList();
        if (titles.Count == 0)
            return (PermitSheet.Unknown, "");
        var largest = titles.Max(t => t.Size);
        titles = [.. titles.Where(t => t.Size >= largest * 0.8)];
        var first = titles[0].Sheet;
        if (titles.Any(t => t.Sheet.Kind != first.Kind))
            return (PermitSheet.Unknown, "");
        return (new PermitSheet(
            Common(s => s.Element, PermitCodes.AnyElement), first.Kind,
            Common(s => s.Type, PermitCodes.Types(discipline)[0].Code), Common(s => s.Place, PermitCodes.AnyPlace)), titles[0].Text);

        string Common(Func<PermitSheet, string> part, string otherwise) => titles.All(t => part(t.Sheet) == part(first)) ? part(first) : otherwise;
    }

    /// <summary>Longer texts are notes that happen to speak of a plan or section.</summary>
    private const int LongestTitle = 80;

    private static bool Has(string words, string pattern) => Regex.IsMatch(words, $"\\b(?:{pattern})", RegexOptions.CultureInvariant);

    private static string Kind(string words)
    {
        if (Has(words, "RAPOR")) return "RP";
        if (Has(words, "HESA[PB]")) return "HS";
        if (Has(words, "LISTE|METRAJ")) return "LS";
        if (Has(words, "FORMU?\\b")) return "FR";
        if (Has(words, "SARTNAME|TUTANA|DILEKCE|BELGE")) return "DK";
        // "Çatı planı ve detayları" is a plan with details; "merdiven plan kesit detayları" is details.
        if (Has(words, "DETAY|DETAIL") && !Has(words, "PLANI VE DETAY")) return "DT";
        if (Has(words, "SEMA(?:SI|LAR|LARI)?\\b")) return "SM";
        var first = Drawing().Match(words);
        if (first.Success)
            return first.Value[1] switch
            {
                'P' or 'V' or 'A' => "PL",
                'K' or 'S' => "KS",
                _ => "GR",
            };
        return Has(words, "PERSPEKTIF|KAPAK\\b|LEJANT") ? "GN" : "";
    }

    private static string Type(string discipline, string words, string kind)
    {
        if (kind == "LS")
            return Has(words, "MAHAL") ? "MHL" : Has(words, "MALZEME|METRAJ") ? "MLZ" : "XXX";
        var isWritten = kind is "RP" or "HS";
        switch (discipline)
        {
            case "MM":
                if (isWritten) return kind == "HS" || Has(words, "HESA[PB]") ? "MIR" : "MAP";
                if (Has(words, "VAZIYET|SITE PLAN")) return "VAZ";
                if (Has(words, "YANGIN")) return "YKG";
                if (Has(words, "ERISILEB|ENGELLI")) return "ERP";
                if (kind is "PL" or "DT" && Has(words, "CATI(?:SI)?\\b|ROOF") && !Has(words, "CATI (?:PIYES|KAT|ARA)")) return "CAT";
                break;
            case "ST":
                var isScaffold = Has(words, "ISKELE");
                if (isWritten) return isScaffold ? "IHR" : "SHR";
                if (isScaffold) return "ISC";
                break;
            case "MK":
                if (Has(words, "SARTNAME")) return "MTS";
                if (Has(words, "ENERJI KIMLIK")) return "EKB";
                if (isWritten)
                    return Has(words, "YALITIM") ? "IYP" : Has(words, "ISI KAY[IB]|ISI KAZAN") ? "IKR" : Has(words, "ASANSOR") ? "ASN" : Has(words, "ISITMA") ? "ITH" : "DGR";
                break;
            case "EE":
                if (Has(words, "SARTNAME")) return "ETS";
                if (isWritten)
                    return Has(words, "GERILIM DUS|AKIM KONTROL") ? "AGH" : Has(words, "TRAFO") ? "TGH" : Has(words, "AYDINLATMA") ? "AHR" : "DGR";
                break;
            case "HR":
                if (Has(words, "APLIKASYON")) return "YAP";
                break;
        }
        if (isWritten)
            return "DGR";
        return kind is "FR" or "DK" ? "XXX" : discipline is "MM" or "ST" or "MK" or "EE" ? PermitCodes.Types(discipline)[0].Code : "DIC";
    }

    private static string Place(string words, string kind)
    {
        if (kind == "KS")
        {
            // "A-A kesiti", "AA kesiti", "kesit 1-1", "2. kesit": the letters, filled up with zeros in front.
            var lines = SectionLine().Matches(words).Select(m => m.Groups[1].Value).Distinct().ToList();
            return lines.Count == 1 ? $"0{lines[0]}{lines[0]}" : SectionNumber().Match(words) is { Success: true } number ? number.Groups[1].Value.PadLeft(3, '0') : PermitCodes.AnyPlace;
        }
        if (kind == "GR")
        {
            var sides = Sides.Where(s => Has(words, s.Word)).Select(s => s.Code).Distinct().ToList();
            return sides.Count == 1 ? sides[0] : PermitCodes.AnyPlace;
        }
        if (Floor(words) is { } floor)
            return floor;
        // A plan shows a floor, unless it is one of the ground or the roof.
        return kind == "PL" && !Has(words, "VAZIYET|SITE PLAN|CATI|ROOF|APLIKASYON|TEMEL|PLANKOTE|CEVRE|PEYZAJ") ? "" : PermitCodes.AnyPlace;
    }

    private static readonly (string Word, string Code)[] Sides =
    [
        ("KUZEY ?DOGU", "KZD"), ("KUZEY ?BATI", "KZB"), ("GUNEY ?DOGU", "GND"), ("GUNEY ?BATI", "GNB"),
        ("KUZEY(?! ?DOGU| ?BATI)|NORTH", "KUZ"), ("GUNEY(?! ?DOGU| ?BATI)|SOUTH", "GUN"), ("(?<!KUZEY ?|GUNEY ?)DOGU|EAST", "DOG"), ("(?<!KUZEY ?|GUNEY ?)BATI|WEST", "BAT"),
        ("ON\\b|FRONT", "0ON"), ("ARKA|REAR|BACK", "ARK"), ("SAG\\b|RIGHT", "SAG"), ("SOL\\b|LEFT", "SOL"),
    ];

    private static string? Floor(string words)
    {
        if (Has(words, "ASMA KAT")) return "KAS";
        if (Has(words, "TESISAT KAT")) return "KTS";
        if (Has(words, "CATI (?:PIYES|KATI|ARASI)")) return "KCP";
        // "1-5. kat planı", "1. ve 2. kat": one drawing for several floors, as a "normal kat" is.
        if (SeveralFloors().IsMatch(words) || Has(words, "(?:NORMAL|TIP) KAT") && !NumberedFloor().IsMatch(words)) return "KNR";
        if (Basement().Match(words) is { Success: true } basement)
            return basement.Groups[1].Length + basement.Groups[2].Length == 0 ? "B01" : Numbered('B', basement.Groups[1].Value + basement.Groups[2].Value);
        if (Has(words, "BASEMENT")) return "B01";
        if (NumberedFloor().Match(words) is { Success: true } numbered)
            return Numbered('K', numbered.Groups[1].Value + numbered.Groups[2].Value);
        return Has(words, "ZEMIN (?:KAT|PLAN)|GROUND FLOOR") ? "K00" : null;
    }

    private static string Numbered(char letter, string number) => letter + int.Parse(number, CultureInfo.InvariantCulture).ToString("00", CultureInfo.InvariantCulture);

    /// <summary>
    /// The part of the discipline or, for details, the building element a title names. Two different ones make it a
    /// general sheet.
    /// </summary>
    private static string Element(string discipline, string words, string kind)
    {
        if (discipline is "MM" or "IM" && kind != "DT")
            return PermitCodes.AnyElement;
        var found = Aliases.GetValueOrDefault(discipline)?.Where(a => Has(words, a.Words)).Select(a => a.Code).Distinct().ToList() ?? [];
        if (found.Count == 0)
        {
            var named = PermitCodes.Elements(discipline).Where(e => e.Code is not (PermitCodes.AnyElement or "DIGR"))
                .Select(e => (e.Code, Name: Fold(e.Name)))
                .Where(e => Has(words, Regex.Escape(e.Name) + (e.Name.Length < 5 ? "\\b" : ""))).ToList();
            // "Çatı kaplama" is more than "çatı".
            found = [.. named.Where(e => !named.Any(o => o.Name.Length > e.Name.Length && o.Name.Contains(e.Name, StringComparison.Ordinal))).Select(e => e.Code)];
        }
        return found.Count == 1 ? found[0] : PermitCodes.AnyElement;
    }

    /// <summary>How these are called in titles, where the table has longer names.</summary>
    private static readonly Dictionary<string, (string Words, string Code)[]> Aliases = new(StringComparer.Ordinal)
    {
        ["MK"] =
        [
            ("SIHHI", "SHTT"), ("ISITMA|KALORIFER|RADYATOR", "ISTT"), ("HAVALANDIRMA", "HVLT"), ("SOGUTMA", "SGTT"), ("TEMIZ SU", "TMST"), ("PIS ?SU", "PIST"),
            ("YAGMUR", "YAGT"), ("BASINCLI HAVA", "BSHT"), ("DOGAL ?GAZ", "DGTT"), ("BAHCE SULAMA", "BSTT"), ("HAVUZ", "HVZT"), ("ATIK SU", "ASTT"),
            ("KLIMA|IKLIMLENDIRME", "DSDK"), ("YANGIN|SPRINK", "YNGT"), ("ASANSOR", "ASNR"),
        ],
        ["EE"] =
        [
            ("KUVVETLI AKIM", "KUVA"), ("ZAYIF AKIM", "ZAYA"), ("(?<!CEVRE |ACIL )AYDINLATMA", "AYDT"), ("CEVRE AYDINLATMA", "CAYT"), ("JENERATOR", "DJGT"),
            ("TOPRAKLAMA|YILDIRIM|PARATONER", "TOST"), ("TRAFO|ORTA GERILIM", "OGET"), ("TELEFON|DATA\\b|TV\\b|BILGI ILETISIM", "TBIA"), ("ANONS|MUZIK|INTERKOM", "MYAS"),
            ("YANGIN ALGILAMA|YANGIN IHBAR|YANGIN ALARM", "YAVA"), ("CCTV|KAMERA|KARTLI GECIS", "CTVS"),
        ],
        ["ST"] = [("BETONARME", "BETO"), ("CELIK", "CELK"), ("YIGMA", "YIGM"), ("AHSAP", "AHSP"), ("KOMPOZIT", "KMPT")],
        ["AL"] = [("YAGMUR", "YAGS"), ("ATIK SU|PIS ?SU|KANALIZASYON", "ATIS"), ("ICME SUYU|TEMIZ SU", "ICMS")],
        ["PY"] = [("YAPISAL", "YAPS"), ("BITKISEL|BITKILENDIRME", "BITS")],
        ["ZE"] = [("IKSA", "IKS"), ("KAZIK", "KZK"), ("ZEMIN VE TEMEL|ZEMIN ETU[TD]", "ZTE")],
    };

    [GeneratedRegex("[A-Z]+|[0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    /// <summary>"1/50", "1:100": the scale is no floor.</summary>
    [GeneratedRegex(@"\b1\s*[/:]\s*[0-9]+\b", RegexOptions.CultureInvariant)]
    private static partial Regex PermitScale();

    [GeneratedRegex(" (I{1,3}|IV|VI{0,3}|IX|X) ((?:NORMAL )?(?:KAT|BODRUM))", RegexOptions.CultureInvariant)]
    private static partial Regex Roman();

    [GeneratedRegex(" (?:PLAN(?!LAMA)|VAZIYET|APLIKASYON|KESIT|SECTION|GORUNUS|CEPHE|ELEVATION)", RegexOptions.CultureInvariant)]
    private static partial Regex Drawing();

    [GeneratedRegex(@"\b([A-Z0-9]) ?\1\b(?= )", RegexOptions.CultureInvariant)]
    private static partial Regex SectionLine();

    [GeneratedRegex(@"\b([0-9]{1,2}) KESIT|\bKESIT[IU]? ([0-9]{1,2}|[A-Z])\b", RegexOptions.CultureInvariant)]
    private static partial Regex SectionNumber();

    [GeneratedRegex(@"\b[0-9]{1,2} (?:VE )?[0-9]{1,2} (?:NORMAL )?KAT", RegexOptions.CultureInvariant)]
    private static partial Regex SeveralFloors();

    [GeneratedRegex(@"\b(?:([0-9]{1,2}) )?BODRUM(?: KAT[I]?)?(?: ([0-9]{1,2})\b)?", RegexOptions.CultureInvariant)]
    private static partial Regex Basement();

    [GeneratedRegex(@"\b([0-9]{1,2}) (?:NORMAL )?KAT|\bKAT ([0-9]{1,2})\b", RegexOptions.CultureInvariant)]
    private static partial Regex NumberedFloor();
}
