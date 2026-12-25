// The codes in file names of digital building permit projects in Türkiye: annex 2 of the regulation on preparing
// architecture and engineering projects digitally (Resmî Gazete 5.8.2026, no. 33331; in force from 1.9.2027). They are
// official terms, so they stay Turkish whatever language the app speaks.

namespace Dilim.Core.Permits;

/// <summary>A code and what it stands for, as the regulation's tables have them.</summary>
public sealed record PermitCode(string Code, string Name)
{
    public override string ToString() => $"{Name} ({Code})";
}

public static class PermitCodes
{
    /// <summary>The element when a sheet isn't about a single one.</summary>
    public const string AnyElement = "XXXX";

    /// <summary>The place of files that belong to no floor.</summary>
    public const string AnyPlace = "NNN";

    /// <summary>The building code when there is only one building.</summary>
    public const string OnlyBuilding = "00";

    /// <summary>The revision number until the authority asks for a revision.</summary>
    public const string NoRevision = "000";

    /// <summary>Table 2.2.</summary>
    public static IReadOnlyList<PermitCode> Disciplines { get; } = Read(
        "MM Mimari|IM İç mimari|ST Statik|EE Elektrik|MK Mekanik|HR Harita|AL Altyapı|PY Peyzaj|ZE Zemin|YN Yangın|GS Güneş enerji sistemi|AK Akustik");

    /// <summary>Table 2.12.</summary>
    public static IReadOnlyList<PermitCode> Kinds { get; } = Read(
        "PL Plan|KS Kesit|GR Görünüş|DT Detay|SM Şema|RP Rapor|HS Hesap|LS Liste|FR Form|DK Doküman|MD Model|GN Genel");

    /// <summary>Tables 2.3 to 2.11: building elements, or parts of a discipline. The general ones come first.</summary>
    public static IReadOnlyList<PermitCode> Elements(string discipline) => ElementTables.GetValueOrDefault(discipline) ?? General;

    /// <summary>Table 2.13: the discipline's own file types first (the usual one leading), then those for all.</summary>
    public static IReadOnlyList<PermitCode> Types(string discipline) => TypeTables.GetValueOrDefault(discipline) ?? CommonTypes;

    /// <summary>
    /// Table 2.14. Its floors go on in both directions; those it doesn't name (mezzanine, plant room…) are "K" and two
    /// characters of the author's choice, for which these are proposals.
    /// </summary>
    public static IReadOnlyList<PermitCode> Places { get; } =
    [
        new(AnyPlace, "Kattan bağımsız"),
        .. Enumerable.Range(1, 5).Reverse().Select(n => new PermitCode($"B{n:00}", $"{n}. bodrum")),
        new("K00", "Zemin kat"),
        new("KAS", "Asma kat"),
        .. Enumerable.Range(1, 40).Select(n => new PermitCode($"K{n:00}", $"{n}. kat")),
        new("KNR", "Normal (tip) kat"),
        new("KTS", "Tesisat katı"),
        new("KCP", "Çatı piyesi"),
    ];

    private static readonly IReadOnlyList<PermitCode> General = Read("XXXX Genel|DIGR Diğer");

    private const string Architecture =
        "XXXX Genel|AKSS Aks|AKSR Aksesuar|ASAN Asansör|ASTV Asma tavan|BACA Baca|BITK Bitki|BORD Bordür|CAMM Cam|CEPH Cephe|CATI Çatı|CKAP Çatı kaplama|" +
        "CKTA Çatı kaplama tahtası|CTAS Çatı taşıyıcı|CVRE Çevre|CORT Çörten|DENZ Denizlik|DOGR Doğrama|DOSM Döşeme|DUVA Duvar|DUVK Duvar kaplama|EMSL Emsal|" +
        "GIYC Giydirme cephe|GNKR Güneş kırıcı|HARP Harpuşta|HATL Hatıl|ISYA Isı yalıtımı|ISLH Islak hacim|KALD Kaldırım|KAPI Kapı|KARP Kartonpiyer|KOLN Kolon|" +
        "KORK Korkuluk|LENT Lento|MERD Merdiven|OLUK Oluk|PENC Pencere|RAMP Rampa|SAPP Şap|SESY Ses yalıtımı|SIVA Sıva|SUYA Su yalıtımı|SUPR Süpürgelik|" +
        "TASI Taşıyıcı|TAVN Tavan|TEML Temel|TEFR Tefriş|TSVY Tesviye betonu|TRET Tretuvar|YIBO Yağmur iniş borusu|YOLL Yol|ZMNK Zemin kaplama|DIGR Diğer";

    private const string Interior =
        "XXXX Genel|PANL Ahşap panel|AKSR Aksesuar|ASAN Asansör|AKUS Akustik panel|ASTV Asma tavan|AYDN Aydınlatma elemanı|BACA Baca|BNYO Banyo elemanı|" +
        "BITK Bitki|BORD Bordür|BOLP Bölücü panel|CAMM Cam|CMBL Cam iç bölme|CEPH Cephe|CATI Çatı|CKAP Çatı kaplama|CKTA Çatı kaplama tahtası|CTAS Çatı taşıyıcı|" +
        "CVRE Çevre|CORT Çörten|DENZ Denizlik|DOGR Doğrama|DOSM Döşeme|DUVA Duvar|DUVK Duvar kaplama|EMSL Emsal|GIYC Giydirme cephe|GNKR Güneş kırıcı|" +
        "HARP Harpuşta|HATL Hatıl|ISYA Isı yalıtımı|ISLH Islak hacim|KALD Kaldırım|KPKN Kapı kanat|KPKS Kapı kasa|KARP Kartonpiyer|KLIM Klima iç ünite|" +
        "KORK Korkuluk|LENT Lento|MNFZ Menfez|MERD Merdiven|MTFK Mutfak elemanı|OLUK Oluk|PNKT Pencere kanat|PNKS Pencere kasa|PRDE Perde|PRIZ Priz/anahtar|" +
        "RAMP Rampa|SAPP Şap|SMOB Sabit mobilya|SESY Ses yalıtımı|SIVA Sıva|SUYA Su yalıtımı|SUPR Süpürgelik|TASI Taşıyıcı|TAVN Tavan|TEML Temel|TEFR Tefriş|" +
        "TSVY Tesviye betonu|TZGH Tezgâh|TRET Tretuvar|YIBO Yağmur iniş borusu|YOLL Yol|ZMNK Zemin kaplama|DIGR Diğer";

    private static readonly Dictionary<string, IReadOnlyList<PermitCode>> ElementTables = new(StringComparer.Ordinal)
    {
        ["MM"] = Read(Architecture),
        ["IM"] = Read(Interior),
        ["ST"] = Read("XXXX Genel|BETO Betonarme|CELK Çelik|YIGM Yığma|AHSP Ahşap|KMPT Kompozit|DIGR Diğer"),
        ["MK"] = Read(
            "XXXX Genel|SHTT Sıhhi tesisat|ISTT Isıtma tesisatı|HVLT Havalandırma tesisatı|SGTT Soğutma tesisatı|TMST Temiz su tesisatı|PIST Pis su tesisatı|" +
            "YAGT Yağmur tesisatı|BSHT Basınçlı hava tesisatı|OTMT Otomatik kontrol tesisatı|MDGZ Medikal gaz|MUTT Mutfak tesisatı|CMTT Çamaşırhane tesisatı|" +
            "DGTT Doğal gaz tesisatı|BHTT Buhar tesisatı|ORTT Müşterek tesisat|BSTT Bahçe sulama tesisatı|HVZT Havuz tesisatı|ASTT Atık su arıtma tesisatı|" +
            "DSDK Klima tesisatı|YNGT Yangın tesisatı|ASNR Asansör|DIGR Diğer"),
        ["EE"] = Read(
            "XXXX Genel|KUVA Kuvvetli akım tesisatı|ZAYA Zayıf akım tesisatı|AYDT Aydınlatma tesisatı|GUDT Güç dağıtım tesisatı, reaktif güç kompanzasyonu|" +
            "DJGT Dizel jeneratör grubu tesisatı|CAYT Çevre aydınlatma tesisatı|TOST Topraklama ve yıldırımdan korunma|OGET Orta gerilim enerji temini (trafo)|" +
            "TBIA Telefon, bilgi iletişim ağı ve TV|MYAS Müzik yayın, anons, saat ve interkom|YAVA Yangın algılama, acil anons ve yönlendirme|" +
            "CTVS CCTV, kartlı geçiş ve güvenlik|DIGR Diğer"),
        ["HR"] = Read(
            "XXXX Genel|PKBL Proje koordinat bilgisi|KORD Koordinatlar|DOSB Dönüşüm bilgisi|LJNT Lejant|PLGN Poligon|ADPL Ada parsel|PZKT Parsel zemin kotu|" +
            "BZKT Bina zemin kotu|BLKA Blok adı|KMPL Komşu parseller|CKMS Çekme mesafesi|DIGR Diğer"),
        ["AL"] = Read("XXXX Genel|YAGS Yağmur suyu|ATIS Atık su|ICMS İçme suyu|DIGR Diğer"),
        ["PY"] = Read("XXXX Genel|YAPS Yapısal|BITS Bitkisel|DIGR Diğer"),
        // Printed with three letters, although the field has four characters.
        ["ZE"] = Read("XXXX Genel|IKS İksa|KZK Kazık|ZTE Zemin ve temel|DIGR Diğer"),
    };

    private static readonly IReadOnlyList<PermitCode> CommonTypes = Read(
        "DIC Diğer çizim|DGR Diğer raporlar|MLZ Malzeme listesi|MHL Mahal listesi|MKF Model kontrol formu|XXX Tip yok");

    private static readonly Dictionary<string, IReadOnlyList<PermitCode>> TypeTables = new(StringComparer.Ordinal)
    {
        ["MM"] = [.. Read("MMC Mimari çizim|VAZ Vaziyet planı|CAT Çatı planı ve detayları|YKG Yangın kaçış ve güvenlik planları|ERP Erişilebilirlik çizimi|MAP Mimari açıklama raporu|MIR Mimari hesap raporu"), .. CommonTypes],
        ["ST"] = [.. Read("STC Statik çizim|SHR Statik hesap raporu|ISC İskele çizimi|IHR İskele hesap raporu"), .. CommonTypes],
        ["MK"] = [.. Read("MKC Mekanik çizim|ITH Isıtma tesisatı hesap raporu|IYP Isı yalıtım projesi hesap raporu|IKR Isı kaybı, ısı kazancı hesapları raporu|EKB Enerji kimlik belgesi ön hesap raporu|ASN Asansör trafik hesabı|MTS Mekanik özel teknik şartname"), .. CommonTypes],
        ["EE"] = [.. Read("ELC Elektrik çizim|AGH Akım kontrolü ve gerilim düşümü hesabı|TGH Trafo güç hesabı|AHR Aydınlatma hesap raporu|ETS Elektrik özel teknik şartname"), .. CommonTypes],
        ["HR"] = [.. Read("YAP Yapı aplikasyon projesi"), .. CommonTypes],
    };

    private static IReadOnlyList<PermitCode> Read(string table) =>
        [.. table.Split('|').Select(row => new PermitCode(row[..row.IndexOf(' ')], row[(row.IndexOf(' ') + 1)..]))];
}
