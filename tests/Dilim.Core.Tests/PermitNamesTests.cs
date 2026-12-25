// File names of digital building permit projects: the regulation's own example, the running number, and what the title
// of a sheet tells about its name.

using Dilim.Core.Permits;

namespace Dilim.Core.Tests;

public class PermitNamesTests
{
    private static readonly PermitProject Project = new("270123", "00", "MM", "000");

    [Fact]
    public void BuildsTheNameTheRegulationGivesAsItsExample()
    {
        var name = Assert.Single(PermitNames.Build(Project, [new PermitSheet("XXXX", "PL", "MMC", "K00")]));
        Assert.Equal("270123_00_MM_XXXX_PL_MMC_K00_01_000", name);
        Assert.True(PermitNames.IsComplete(name));
    }

    [Fact]
    public void NumbersSheetsThatShareAName()
    {
        var plan = new PermitSheet("XXXX", "PL", "MMC", "K00");
        var section = new PermitSheet("XXXX", "KS", "MMC", "0AA");
        Assert.Equal(
            ["270123_00_MM_XXXX_PL_MMC_K00_01_000", "270123_00_MM_XXXX_KS_MMC_0AA_01_000", "270123_00_MM_XXXX_PL_MMC_K00_02_000"],
            PermitNames.Build(Project, [plan, section, plan]));
    }

    [Fact]
    public void ShowsWhatIsStillMissing()
    {
        var name = Assert.Single(PermitNames.Build(Project with { Project = "" }, [new PermitSheet("XXXX", "PL", "MMC", "")]));
        Assert.Equal("??????_00_MM_XXXX_PL_MMC_???_01_000", name);
        Assert.False(PermitNames.IsComplete(name));
    }

    [Fact]
    public void ReadsANameBack()
    {
        Assert.True(PermitNames.TryRead("270123_00_ST_BETO_PL_STC_B01_03_002.pdf", out var project, out var sheet));
        Assert.Equal(new PermitProject("270123", "00", "ST", "002"), project);
        Assert.Equal(new PermitSheet("BETO", "PL", "STC", "B01"), sheet);
        Assert.False(PermitNames.TryRead("270123_00_QQ_BETO_PL_STC_B01_03_002", out _, out _));
        Assert.False(PermitNames.TryRead("zemin kat planı", out _, out _));
    }

    [Theory]
    [InlineData(" 27-0123 ", "270123")]
    [InlineData("çatı", "CATI")]
    [InlineData(null, "")]
    public void CleansTypedCodes(string? typed, string code) => Assert.Equal(code, PermitNames.Code(typed));

    /// <summary>Every code has the length its field needs, and no table names a code twice.</summary>
    [Fact]
    public void TablesFitTheFields()
    {
        Check(PermitCodes.Disciplines, 2, 2);
        Check(PermitCodes.Kinds, 2, 2);
        Check(PermitCodes.Places, 3, 3);
        Assert.Equal(12, PermitCodes.Disciplines.Count);
        foreach (var discipline in PermitCodes.Disciplines)
        {
            // The regulation prints the codes of ground works with three letters.
            Check(PermitCodes.Elements(discipline.Code), 3, 4);
            Check(PermitCodes.Types(discipline.Code), 3, 3);
            Assert.Equal(PermitCodes.AnyElement, PermitCodes.Elements(discipline.Code)[0].Code);
        }
        Assert.Equal(53, PermitCodes.Elements("MM").Count);
        Assert.Equal(66, PermitCodes.Elements("IM").Count);
        Assert.Equal(23, PermitCodes.Elements("MK").Count);
        Assert.Equal(14, PermitCodes.Elements("EE").Count);
        Assert.Equal(13, PermitCodes.Elements("HR").Count);

        static void Check(IReadOnlyList<PermitCode> table, int shortest, int longest)
        {
            Assert.All(table, c => Assert.InRange(c.Code.Length, shortest, longest));
            Assert.All(table, c => Assert.Equal(c.Code, PermitNames.Code(c.Code)));
            Assert.Equal(table.Count, table.Select(c => c.Code).Distinct().Count());
        }
    }

    [Theory]
    [InlineData("ZEMİN KAT PLANI", "XXXX PL MMC K00")]
    [InlineData("Zemin Kat Planı Ö:1/50", "XXXX PL MMC K00")]
    [InlineData("1. KAT PLANI 1/100", "XXXX PL MMC K01")]
    [InlineData("II. NORMAL KAT PLANI", "XXXX PL MMC K02")]
    [InlineData("Üçüncü kat planı", "XXXX PL MMC K03")]
    [InlineData("KAT 12 PLANI", "XXXX PL MMC K12")]
    [InlineData("BODRUM KAT PLANI", "XXXX PL MMC B01")]
    [InlineData("2.BODRUM KAT PLANI", "XXXX PL MMC B02")]
    [InlineData("BODRUM KAT 3 PLANI", "XXXX PL MMC B03")]
    [InlineData("NORMAL KAT PLANI", "XXXX PL MMC KNR")]
    [InlineData("1-5. KAT PLANI", "XXXX PL MMC KNR")]
    [InlineData("Rezidans tip kat planı", "XXXX PL MMC KNR")]
    [InlineData("ASMA KAT PLANI", "XXXX PL MMC KAS")]
    [InlineData("ÇATI PİYESİ PLANI", "XXXX PL MMC KCP")]
    [InlineData("ÇATI PLANI", "XXXX PL CAT NNN")]
    [InlineData("ÇATI PLANI VE DETAYLARI", "XXXX PL CAT NNN")]
    [InlineData("VAZİYET PLANI 1/500", "XXXX PL VAZ NNN")]
    [InlineData("ZEMİN KAT YANGIN KAÇIŞ PLANI", "XXXX PL YKG K00")]
    [InlineData("A-A KESİTİ", "XXXX KS MMC 0AA")]
    [InlineData("AA KESİTİ", "XXXX KS MMC 0AA")]
    [InlineData("KESİT B-B ÖLÇEK 1/50", "XXXX KS MMC 0BB")]
    [InlineData("1-1 KESİTİ", "XXXX KS MMC 011")]
    [InlineData("A-A VE B-B KESİTLERİ", "XXXX KS MMC NNN")]
    [InlineData("ÖN GÖRÜNÜŞ", "XXXX GR MMC 0ON")]
    [InlineData("Kuzeydoğu cephesi", "XXXX GR MMC KZD")]
    [InlineData("GÜNEY CEPHESİ", "XXXX GR MMC GUN")]
    [InlineData("ÖN VE ARKA GÖRÜNÜŞ", "XXXX GR MMC NNN")]
    [InlineData("MERDİVEN PLAN VE KESİT DETAYLARI", "MERD DT MMC NNN")]
    [InlineData("KAPI DETAYI", "KAPI DT MMC NNN")]
    [InlineData("ISLAK HACİM DETAYLARI 1/20", "ISLH DT MMC NNN")]
    [InlineData("MİMARİ AÇIKLAMA RAPORU", "XXXX RP MAP NNN")]
    [InlineData("Emsal hesabı", "XXXX HS MIR NNN")]
    [InlineData("MAHAL LİSTESİ", "XXXX LS MHL NNN")]
    [InlineData("KAT PLANI", "XXXX PL MMC ")]
    [InlineData("Layout1", "   ")]
    [InlineData("Model", "   ")]
    [InlineData("PLANLAMA MÜDÜRLÜĞÜ", "   ")]
    public void ReadsArchitectureTitles(string title, string expected) => Assert.Equal(expected, Text("MM", title));

    [Theory]
    [InlineData("ST", "TEMEL KALIP PLANI", "XXXX PL STC NNN")]
    [InlineData("ST", "1. KAT BETONARME KALIP PLANI", "BETO PL STC K01")]
    [InlineData("ST", "STATİK HESAP RAPORU", "XXXX RP SHR NNN")]
    [InlineData("ST", "İskele planı 1. kat", "XXXX PL ISC K01")]
    [InlineData("EE", "ZEMİN KAT AYDINLATMA PLANI", "AYDT PL ELC K00")]
    [InlineData("EE", "ZEMİN KAT ZAYIF AKIM PLANI", "ZAYA PL ELC K00")]
    [InlineData("EE", "GERİLİM DÜŞÜMÜ HESABI", "XXXX HS AGH NNN")]
    [InlineData("MK", "SIHHİ TESİSAT KOLON ŞEMASI", "SHTT SM MKC NNN")]
    [InlineData("MK", "BODRUM KAT HAVALANDIRMA PLANI", "HVLT PL MKC B01")]
    [InlineData("MK", "ISI KAYBI HESAP RAPORU", "XXXX RP IKR NNN")]
    [InlineData("HR", "YAPI APLİKASYON PROJESİ", "XXXX PL YAP NNN")]
    [InlineData("PY", "BİTKİSEL PEYZAJ PLANI", "BITS PL DIC NNN")]
    [InlineData("ZE", "ZEMİN ETÜDÜ RAPORU", "ZTE RP DGR NNN")]
    [InlineData("ZE", "İKSA PLANI", "IKS PL DIC ")]
    public void ReadsTitlesOfOtherDisciplines(string discipline, string title, string expected) => Assert.Equal(expected, Text(discipline, title));

    [Fact]
    public void TakesTheLargestTitleOnASheet()
    {
        var (sheet, title) = PermitTitles.Read("MM", [("A-A kesitine bakınız", 6), ("ZEMİN KAT PLANI", 24), ("SALON", 30), ("PAFTA ADI: PLANLAR", 9)]);
        Assert.Equal(new PermitSheet("XXXX", "PL", "MMC", "K00"), sheet);
        Assert.Equal("ZEMİN KAT PLANI", title);
    }

    [Fact]
    public void KeepsWhatSeveralDrawingsHaveInCommon()
    {
        Assert.Equal(new PermitSheet("XXXX", "KS", "MMC", "NNN"), PermitTitles.Read("MM", [("A-A KESİTİ", 20), ("B-B KESİTİ", 19)]).Sheet);
        Assert.Equal(new PermitSheet("XXXX", "KS", "MMC", "0AA"), PermitTitles.Read("MM", [("A-A KESİTİ", 20), ("KESİT A-A", 18)]).Sheet);
        Assert.Equal(PermitSheet.Unknown, PermitTitles.Read("MM", [("A-A KESİTİ", 20), ("ÖN GÖRÜNÜŞ", 20)]).Sheet);
        Assert.Equal(PermitSheet.Unknown, PermitTitles.Read("MM", [("SALON", 20)]).Sheet);
    }

    [Fact]
    public void AddsWhatTheNameOfTheSheetLeavesOpen()
    {
        (string, double)[] texts = [("A-A KESİTİ", 20)];
        Assert.Equal((new PermitSheet("XXXX", "KS", "MMC", "0AA"), "A-A KESİTİ"), PermitTitles.Suggest("MM", ["Model", "kesit"], texts));
        // What the bookmark says counts more than the drawing.
        Assert.Equal((new PermitSheet("XXXX", "PL", "MMC", "K00"), "ZEMİN KAT PLANI"), PermitTitles.Suggest("MM", ["ZEMİN KAT PLANI", "kesit"], texts));
        Assert.Equal((new PermitSheet("XXXX", "PL", "VAZ", "NNN"), "Vaziyet planı"), PermitTitles.Suggest("MM", ["Vaziyet planı"], [("1. KAT PLANI", 20)]));
        Assert.Equal((new PermitSheet("XXXX", "PL", "MMC", "K01"), "1. KAT PLANI"), PermitTitles.Suggest("MM", ["Plan"], [("1. KAT PLANI", 20)]));
        Assert.Equal((PermitSheet.Unknown, ""), PermitTitles.Suggest("MM", ["Layout1", "A-101"], []));
    }

    /// <summary>What a title tells is always a code of the tables, whatever the discipline.</summary>
    [Fact]
    public void NeverInventsACode()
    {
        string[] titles =
        [
            "ZEMİN KAT PLANI", "ÇATI PLANI", "A-A KESİTİ", "ÖN GÖRÜNÜŞ", "SİSTEM DETAYI", "KOLON ŞEMASI", "RAPOR", "HESAPLAR", "MALZEME LİSTESİ", "KONTROL FORMU",
            "TEKNİK ŞARTNAME", "YANGIN TESİSATI PLANI", "PERSPEKTİF", "ASANSÖR HESABI", "ENERJİ KİMLİK BELGESİ RAPORU",
        ];
        foreach (var discipline in PermitCodes.Disciplines.Select(d => d.Code))
            foreach (var title in titles)
            {
                var sheet = PermitTitles.Read(discipline, title);
                Assert.Contains(PermitCodes.Kinds, k => k.Code == sheet.Kind);
                Assert.Contains(PermitCodes.Types(discipline), t => t.Code == sheet.Type);
                Assert.Contains(PermitCodes.Elements(discipline), e => e.Code == sheet.Element);
                Assert.True(sheet.Place.Length == 0 || PermitNames.IsPlace(sheet.Place), $"{discipline} {title}: {sheet.Place}");
            }
    }

    private static string Text(string discipline, string title)
    {
        var sheet = PermitTitles.Read(discipline, title);
        return $"{sheet.Element} {sheet.Kind} {sheet.Type} {sheet.Place}";
    }
}
