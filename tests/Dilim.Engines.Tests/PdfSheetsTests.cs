// Sheets as PDF/A files: what the format demands is put right, the drawing stays what it was, and what can't be put
// right is said instead of being changed. The PDFs are written object by object, because the libraries that write PDFs
// don't make the mistakes real ones have.

using System.Globalization;
using System.Text;
using Dilim.Engines.Pdf.PdfA;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using PDFtoImage;
using SkiaSharp;

namespace Dilim.Engines.Tests;

public sealed class PdfSheetsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dilim-sheets", Guid.NewGuid().ToString("N")[..8]);

    public PdfSheetsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    // ───────── PDFs by hand ─────────

    private const string Size = "/MediaBox [0 0 400 300]";

    private static string Stream(string data, string dictionary = "") => $"<<{dictionary} /Length {data.Length}>>\nstream\n{data}\nendstream";

    /// <summary>One page: the catalog is object 1, the page 3, its instructions 4, and <paramref name="more"/> begins at 5.</summary>
    private static byte[] Sheet(string content, string resources = "", string page = Size, string catalog = "", params string[] more) =>
        Write([$"<</Type /Catalog /Pages 2 0 R {catalog}>>", "<</Type /Pages /Kids [3 0 R] /Count 1>>",
            $"<</Type /Page /Parent 2 0 R /Contents 4 0 R /Resources <<{resources}>> {page}>>", Stream(content), .. more]);

    private static byte[] Write(params string[] objects)
    {
        var text = new StringBuilder("%PDF-1.6\n");
        var places = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            places.Add(text.Length);
            text.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var table = text.Length;
        text.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var place in places)
            text.Append(CultureInfo.InvariantCulture, $"{place:0000000000} 00000 n \n");
        text.Append(CultureInfo.InvariantCulture, $"trailer\n<</Size {objects.Length + 1} /Root 1 0 R>>\nstartxref\n{table}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(text.ToString());
    }

    private const string Helvetica = "<</Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding>>";

    // ───────── What became of them ─────────

    private static PdfDocument Read(byte[] pdf) => PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);

    private static PdfASheetFile Convert(byte[] pdf)
    {
        using var source = Read(pdf);
        return PdfASheet.Make(source, 0, new PdfAInfo("Zemin <kat>", "AutoCAD", new DateTimeOffset(2026, 12, 25, 9, 30, 0, TimeSpan.FromHours(3))), new PdfInstalledFonts(), CancellationToken.None);
    }

    /// <summary>The converted file, which has to be what PDF/A-2b asks of every file.</summary>
    private static (PdfDocument Pdf, PdfDictionary Resources, string Content) Archive(byte[] pdf)
    {
        var made = Convert(pdf);
        Assert.Empty(made.Problems);
        var file = made.File!;
        Assert.Equal("%PDF-1.7\n%"u8.ToArray(), file[..10]);
        Assert.All(file[10..14], b => Assert.True(b > 127));
        var result = Read(file);
        var catalog = result.Internals.Catalog;
        var packet = Encoding.UTF8.GetString(PdfStreamData.Plain(catalog.Dict("/Metadata")!));
        Assert.Contains("<pdfaid:part>2</pdfaid:part>", packet);
        Assert.Contains("<pdfaid:conformance>B</pdfaid:conformance>", packet);
        Assert.Contains("Zemin &lt;kat&gt;", packet);
        Assert.Contains("2026-12-25T09:30:00+03:00", packet);
        var intent = Assert.IsType<PdfDictionary>(catalog.Array("/OutputIntents")!.At(0), exactMatch: false);
        Assert.Equal("/GTS_PDFA1", intent.NameOf("/S"));
        Assert.Equal(3, intent.Dict("/DestOutputProfile")!.NumberOf("/N"));
        Assert.Equal(1, result.PageCount);
        var page = result.Pages[0];
        Assert.Null(page.Elements["/Annots"]);
        var streams = page.Get("/Contents") is PdfArray several ? Enumerable.Range(0, several.Elements.Count).Select(several.At).Cast<PdfDictionary>() : [page.Dict("/Contents")!];
        return (result, page.Dict("/Resources")!, string.Join('\n', streams.Select(s => Encoding.Latin1.GetString(PdfStreamData.Plain(s)))));
    }

    private static PdfAProblem Problem(byte[] pdf)
    {
        var made = Convert(pdf);
        Assert.Null(made.File);
        return Assert.Single(made.Problems);
    }

    /// <summary>The share of points that look clearly different in the two PDFs.</summary>
    private static double Difference(byte[] before, byte[] after)
    {
        var options = new RenderOptions(Width: 800, WithAspectRatio: true, WithAnnotations: true, BackgroundColor: SKColors.White);
#pragma warning disable CA1416
        using var a = Conversion.ToImage(before, page: 0, password: null, options: options);
        using var b = Conversion.ToImage(after, page: 0, password: null, options: options);
#pragma warning restore CA1416
        Assert.Equal((a.Width, a.Height), (b.Width, b.Height));
        var (one, two) = (a.Pixels, b.Pixels);
        Assert.Contains(one, p => p != SKColors.White);
        return one.Zip(two).Count(p => Math.Abs(p.First.Red - p.Second.Red) + Math.Abs(p.First.Green - p.Second.Green) + Math.Abs(p.First.Blue - p.Second.Blue) > 48) / (double)one.Length;
    }

    [Fact]
    public void Keeps_the_drawing_and_leaves_out_what_it_does_not_use()
    {
        var pdf = Sheet("q 1 0 0 RG 2 w 20 20 m 380 280 l S Q /F1 12 Tf q 40 0 0 40 50 200 cm /Used Do Q",
            "/Font <</F1 5 0 R>> /XObject <</Used 6 0 R /Unused 7 0 R>>", more:
            [Helvetica, Stream("0 0 1 rg 0 0 1 1 re f", "/Type /XObject /Subtype /Form /BBox [0 0 1 1]"), Stream("0 g", "/Type /XObject /Subtype /Form /BBox [0 0 1 1]")]);
        var (result, resources, content) = Archive(pdf);
        Assert.Contains("20 20 m 380 280 l S", content);
        // Nothing is written with the font, so the file neither needs nor names it.
        Assert.Null(resources.Dict("/Font"));
        Assert.DoesNotContain("Tf", content);
        Assert.Equal(["/Used"], resources.Dict("/XObject")!.Elements.Keys);
        Assert.Equal((400, 300), (result.Pages[0].Width.Point, result.Pages[0].Height.Point));
        Assert.Equal(0, Difference(pdf, Convert(pdf).File!));
    }

    [Fact]
    public void A_converted_sheet_can_be_converted_again()
    {
        var pdf = Sheet("0 0 0 1 k 50 50 100 80 re f BT /F1 24 Tf 60 180 Td (KESIT) Tj ET", "/Font <</F1 5 0 R>>", more: [Helvetica]);
        Assert.SkipWhen(new PdfInstalledFonts().Find("Helvetica") is null, "Arial is not installed");
        var once = Convert(pdf).File!;
        var twice = Convert(once);
        Assert.Empty(twice.Problems);
        Assert.Empty(twice.AddedFonts);
        Assert.Equal(0, Difference(once, twice.File!));
    }

    // ───────── Fonts ─────────

    [Fact]
    public void Takes_fonts_the_pdf_only_names_from_windows()
    {
        Assert.SkipWhen(new PdfInstalledFonts().Find("Helvetica") is null, "Arial is not installed");
        var pdf = Sheet("BT /F1 24 Tf 40 150 Td (ZEM\\335N KAT PLANI) Tj ET", "/Font <</F1 5 0 R>>",
            more: ["<</Type /Font /Subtype /TrueType /BaseFont /ArialMT /Encoding <</BaseEncoding /WinAnsiEncoding /Differences [221 /Idotaccent]>> /FirstChar 32 /LastChar 32 /Widths [278]>>"]);
        Assert.Equal(["ArialMT"], Convert(pdf).AddedFonts);
        var (_, resources, _) = Archive(pdf);
        var font = resources.Dict("/Font")!.Dict("/F1")!;
        Assert.NotNull(font.Dict("/FontDescriptor")!.Dict("/FontFile2")!.Stream);
        Assert.True(PdfStreamData.Plain(font.Dict("/FontDescriptor")!.Dict("/FontFile2")!).Length < 200_000, "only the letters that are used");
        Assert.Equal("ZEMİN KAT PLANI", Text(Convert(pdf).File!));
        Assert.True(Difference(pdf, Convert(pdf).File!) < 0.01);
    }

    private static string Text(byte[] pdf)
    {
        using var reader = UglyToad.PdfPig.PdfDocument.Open(pdf);
        return string.Concat(reader.GetPage(1).Letters.Select(l => l.Value));
    }

    [Fact]
    public void Says_which_font_is_nowhere_to_be_found() =>
        Assert.Equal(new PdfAProblem(PdfAProblemKind.FontMissing, "NoSuchFont-Regular"),
            Problem(Sheet("BT /F1 24 Tf 40 150 Td (KAT) Tj ET", "/Font <</F1 5 0 R>>", more: [Helvetica.Replace("/Helvetica", "/NoSuchFont-Regular")])));

    /// <summary>The text layer of a scan is written invisibly; its font needn't be there.</summary>
    [Fact]
    public void Invisible_text_needs_no_font()
    {
        var (_, _, content) = Archive(Sheet("BT 3 Tr /F1 24 Tf 40 150 Td (KAT) Tj ET", "/Font <</F1 5 0 R>>", more: [Helvetica.Replace("/Helvetica", "/NoSuchFont-Regular")]));
        Assert.Contains("(KAT) Tj", content);
    }

    [Fact]
    public void Corrects_the_widths_of_a_font_in_the_file()
    {
        var file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fonts", "DilimTest-TrueType.ttf"));
        var program = TrueTypeProgram.Read(file)!;
        var pdf = Sheet("BT /F1 24 Tf 40 150 Td (00) Tj ET", "/Font <</F1 5 0 R>>", more:
        [
            "<</Type /Font /Subtype /TrueType /BaseFont /ABCDEF+DilimTest /Encoding /WinAnsiEncoding /FirstChar 48 /LastChar 48 /Widths [777] /FontDescriptor 6 0 R>>",
            "<</Type /FontDescriptor /FontName /ABCDEF+DilimTest /Flags 32 /FontBBox [0 -200 1000 900] /ItalicAngle 0 /Ascent 900 /Descent -200 /CapHeight 700 /StemV 80 /FontFile2 7 0 R>>",
            Stream(Encoding.Latin1.GetString(file), $"/Length1 {file.Length}"),
        ]);
        Assert.NotEqual(777, program.Width(program.Letter('0')), 1.0);
        var (_, resources, _) = Archive(pdf);
        var font = resources.Dict("/Font")!.Dict("/F1")!;
        var changed = TrueTypeProgram.Read(PdfStreamData.Plain(font.Dict("/FontDescriptor")!.Dict("/FontFile2")!))!;
        // The letters stay where the drawing has them: the font follows its widths, not the other way round.
        Assert.Equal(777, font.Array("/Widths")!.NumberAt(48 - (int)font.NumberOf("/FirstChar")!)!.Value, 1.0);
        Assert.Equal(777, changed.Width(changed.Letter('0')), 1.0);
        Assert.True(Difference(pdf, Convert(pdf).File!) < 0.002);
    }

    /// <summary>A font with many characters: <paramref name="numbers"/> are the glyphs of its first character numbers.</summary>
    private static string[] ManyCharacters(byte[] file, params int[] numbers) =>
    [
        "<</Type /Font /Subtype /Type0 /BaseFont /ABCDEF+DilimTest /Encoding /Identity-H /DescendantFonts [6 0 R]>>",
        "<</Type /Font /Subtype /CIDFontType2 /BaseFont /ABCDEF+DilimTest /CIDSystemInfo <</Registry (Adobe) /Ordering (Identity) /Supplement 0>> /DW 600 /FontDescriptor 7 0 R /CIDToGIDMap 9 0 R>>",
        "<</Type /FontDescriptor /FontName /ABCDEF+DilimTest /Flags 4 /FontBBox [0 -200 1000 900] /ItalicAngle 0 /Ascent 900 /Descent -200 /CapHeight 700 /StemV 80 /FontFile2 8 0 R>>",
        Stream(Encoding.Latin1.GetString(file), $"/Length1 {file.Length}"),
        Stream(string.Concat(numbers.Select(n => $"{(char)(n >> 8)}{(char)(n & 0xFF)}"))),
    ];

    private static byte[] TestFont => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fonts", "DilimTest-TrueType.ttf"));

    /// <summary>Number 0 means "no such character" to PDF/A, also where a program has numbered a letter so.</summary>
    [Fact]
    public void A_letter_with_the_number_zero_gets_another()
    {
        var program = TrueTypeProgram.Read(TestFont)!;
        var (zero, other) = (program.Letter('0'), program.Letter('1') is > 0 and var one ? one : program.Letter('0'));
        var pdf = Sheet("BT /F1 48 Tf 40 150 Td <000000010000> Tj ET", "/Font <</F1 5 0 R>>", more: ManyCharacters(TestFont, zero, other));
        var (_, resources, content) = Archive(pdf);
        Assert.Contains("<000000010000> Tj", content);
        var font = resources.Dict("/Font")!.Dict("/F1")!;
        var map = PdfCMap.Read(font.Dict("/Encoding")!);
        var characters = new bool[65536];
        map.Mark([0, 0, 0, 1], characters);
        Assert.Equal([1, 2], Enumerable.Range(0, characters.Length).Where(c => characters[c]));
        var inner = (PdfDictionary)font.Array("/DescendantFonts")!.At(0)!;
        var glyphs = PdfStreamData.Plain(inner.Dict("/CIDToGIDMap")!);
        Assert.Equal((zero, other), (glyphs[4] << 8 | glyphs[5], glyphs[2] << 8 | glyphs[3]));
        Assert.True(Difference(pdf, Convert(pdf).File!) < 0.002);
    }

    /// <summary>Text recognition writes its invisible text with a font that has no characters.</summary>
    [Fact]
    public void Invisible_text_loses_a_font_without_its_characters()
    {
        var (_, resources, content) = Archive(Sheet("BT 3 Tr /F1 24 Tf 40 150 Td <00010002> Tj ET", "/Font <</F1 5 0 R>>", more: ManyCharacters(TestFont, 0, 0, 0)));
        Assert.Contains("<00010002> Tj", content);
        var inner = (PdfDictionary)resources.Dict("/Font")!.Dict("/F1")!.Array("/DescendantFonts")!.At(0)!;
        Assert.Null(inner.Dict("/CIDToGIDMap"));
        Assert.Null(inner.Dict("/FontDescriptor")!.Dict("/FontFile2"));
        // Text that shows needs its characters.
        Assert.Equal(PdfAProblemKind.FontUnusable, Problem(Sheet("BT /F1 24 Tf 40 150 Td <0001> Tj ET", "/Font <</F1 5 0 R>>", more: ManyCharacters(TestFont, 0, 0, 0))).Kind);
    }

    /// <summary>A small font with PostScript outlines: a space and a box named A, which has the codes of A and of B.</summary>
    private static byte[] BoxFont()
    {
        static byte[] Index(params byte[][] items)
        {
            var offsets = items.Aggregate(new List<int> { 1 }, (all, item) => [.. all, all[^1] + item.Length]);
            return [0, (byte)items.Length, 1, .. offsets.Select(o => (byte)o), .. items.SelectMany(i => i)];
        }
        static byte[] Number(int n) => [28, (byte)(n >> 8), (byte)n];

        byte[] codes = [0x80, 2, 32, 65, 1, 66, 0, 34]; // 34 is A among the standard names
        byte[] names = [0, 0, 1, 0, 34];
        byte[] end = [14];
        var glyphs = Index([.. Number(500), .. end], [.. Number(300), .. end],
            [.. Number(700), .. Number(100), .. Number(0), 21, .. Number(500), 6, .. Number(600), 7, .. Number(-500), 6, .. end]);
        byte[] Start(int at) => [1, 0, 4, 1, .. Index("DilimBox"u8.ToArray()),
            .. Index([.. Number(at), 16, .. Number(at + codes.Length), 15, .. Number(at + codes.Length + names.Length), 17, .. Number(0), .. Number(at), 18]), 0, 0, 0, 0];
        return [.. Start(Start(0).Length), .. codes, .. names, .. glyphs];
    }

    /// <summary>Not every program reads the further codes a font of this kind lists, so the PDF has to name them.</summary>
    [Fact]
    public void Names_the_codes_of_a_font_that_gives_a_character_several()
    {
        var pdf = Sheet("BT /F1 48 Tf 40 150 Td (AB) Tj ET", "/Font <</F1 5 0 R>>", more:
        [
            "<</Type /Font /Subtype /Type1 /BaseFont /ABCDEF+DilimBox /FirstChar 65 /LastChar 66 /Widths [700 700] /FontDescriptor 6 0 R>>",
            "<</Type /FontDescriptor /FontName /ABCDEF+DilimBox /Flags 4 /FontBBox [0 0 700 600] /ItalicAngle 0 /Ascent 600 /Descent 0 /CapHeight 600 /StemV 80 /FontFile3 7 0 R>>",
            Stream(Encoding.Latin1.GetString(BoxFont()), "/Subtype /Type1C"),
        ]);
        var (_, resources, _) = Archive(pdf);
        var names = resources.Dict("/Font")!.Dict("/F1")!.Dict("/Encoding")!.Array("/Differences")!;
        Assert.Equal((65.0, "/A", 66.0, "/A"), (names.NumberAt(0), ((PdfName)names.At(1)!).Value, names.NumberAt(2), ((PdfName)names.At(3)!).Value));
        Assert.True(Difference(pdf, Convert(pdf).File!) < 0.002);
    }

    // ───────── Colours, layers, comments ─────────

    [Fact]
    public void Print_colours_get_a_profile()
    {
        var (_, resources, _) = Archive(Sheet("0 0 0 1 k 10 10 50 50 re f"));
        Assert.Equal("/ICCBased", resources.Dict("/ColorSpace")!.Array("/DefaultCMYK")!.At(0) is PdfName name ? name.Value : null);
        Assert.Null(Archive(Sheet("0 g 10 10 50 50 re f")).Resources.Dict("/ColorSpace"));
    }

    [Fact]
    public void Layers_stay_shown_or_hidden()
    {
        var pdf = Sheet("/OC /L1 BDC 10 10 50 50 re f EMC /OC /L2 BDC 1 0 0 rg 100 10 50 50 re f EMC", "/Properties <</L1 5 0 R /L2 6 0 R>>",
            catalog: "/OCProperties <</OCGs [5 0 R 6 0 R 7 0 R] /D <</Order [5 0 R] /OFF [6 0 R] /AS [<</Event /View /Category [/View] /OCGs [6 0 R]>>]>>>>",
            more: ["<</Type /OCG /Name (Duvar)>>", "<</Type /OCG /Name (Tefris)>>", "<</Type /OCG /Name (Baska pafta)>>"]);
        var (result, _, _) = Archive(pdf);
        var layers = result.Internals.Catalog.Dict("/OCProperties")!;
        Assert.Equal(["Duvar", "Tefris"], Names(layers.Array("/OCGs")!));
        var settings = layers.Dict("/D")!;
        Assert.NotNull(settings.Get("/Name"));
        Assert.Equal(["Duvar", "Tefris"], Names(settings.Array("/Order")!));
        Assert.Equal(["Tefris"], Names(settings.Array("/OFF")!));
        Assert.Null(settings.Get("/AS"));
        Assert.Equal(0, Difference(pdf, Convert(pdf).File!));

        static IEnumerable<string> Names(PdfArray list) => Enumerable.Range(0, list.Elements.Count).Select(i => ((PdfDictionary)list.At(i)!).Get("/Name") switch
        {
            PdfString text => text.Value,
            PdfStringObject text => text.Value,
            _ => "",
        });
    }

    [Fact]
    public void Comments_become_part_of_the_drawing()
    {
        var pdf = Sheet("0 g 10 10 50 50 re f", page: Size + " /Annots [5 0 R 7 0 R 8 0 R]", more:
        [
            "<</Type /Annot /Subtype /Stamp /Rect [200 100 300 150] /F 4 /AP <</N 6 0 R>>>>",
            Stream("1 0 0 rg 0 0 10 10 re f", "/Type /XObject /Subtype /Form /BBox [0 0 10 10]"),
            "<</Type /Annot /Subtype /Link /Rect [0 0 400 300] /Border [0 0 0] /A <</S /URI /URI (https://example.com)>>>>",
            "<</Type /Annot /Subtype /Square /Rect [10 200 200 230] /Border [0 0 0] /F 64 /T (AutoCAD SHX Text) /Contents (KESIT)>>",
        ]);
        var (_, resources, content) = Archive(pdf);
        Assert.Single(resources.Dict("/XObject")!.Elements.Keys);
        Assert.Contains("10 0 0 5 200 100 cm", content);
        Assert.Equal(0, Difference(pdf, Convert(pdf).File!));
    }

    [Fact]
    public void Pictures_lose_only_what_pdfa_forbids()
    {
        var (_, resources, _) = Archive(Sheet("q 100 0 0 100 50 50 cm /P Do Q", "/XObject <</P 5 0 R>>",
            more: [Stream("\xFF\x00\x00\x00\xFF\x00", "/Type /XObject /Subtype /Image /Width 2 /Height 1 /BitsPerComponent 8 /ColorSpace /DeviceRGB /Interpolate true /Alternates []")]));
        var picture = resources.Dict("/XObject")!.Dict("/P")!;
        Assert.False(picture.Flag("/Interpolate"));
        Assert.Null(picture.Get("/Alternates"));
        Assert.Equal([0xFF, 0, 0, 0, 0xFF, 0], PdfStreamData.Plain(picture));
    }

    [Theory]
    [InlineData("[0 0 20000 300]")]
    [InlineData("[0 0 400 2]")]
    public void Sizes_outside_the_limits_are_refused(string box) =>
        Assert.Equal(PdfAProblemKind.PageSize, Problem(Sheet("0 g 0 0 1 1 re f", page: "/MediaBox " + box)).Kind);

    [Fact]
    public void Instructions_nobody_knows_are_removed()
    {
        var (_, _, content) = Archive(Sheet("10 10 50 50 re f 1 2 bogus Q 0 0 m 5 5 l S"));
        Assert.DoesNotContain("bogus", content);
        Assert.DoesNotContain("Q", content);
        Assert.Contains("0 0 m 5 5 l S", content);
    }

    // ───────── A PDF with several sheets ─────────

    private string Save(string name, byte[] pdf)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, pdf);
        return path;
    }

    private static string Page(string settings, int content) => $"<</Type /Page /Parent 2 0 R /Contents {content} 0 R /Resources <<>> {settings}>>";

    [Fact]
    public void Tells_the_size_and_the_name_of_each_sheet()
    {
        var path = Save("set.pdf", Write(
            "<</Type /Catalog /Pages 2 0 R /Outlines 8 0 R /Names <</Dests <</Names [(uc) [5 0 R /Fit]]>>>>>>",
            "<</Type /Pages /Kids [3 0 R 4 0 R 5 0 R 6 0 R] /Count 4>>",
            Page("/MediaBox [0 0 2384 1684]", 7), Page("/MediaBox [0 0 595 842] /Rotate 90", 7), Page("/MediaBox [0 0 1000 1000] /CropBox [0 0 595 842]", 7), Page("/MediaBox [0 0 720 360] /UserUnit 2", 7),
            Stream("0 g 0 0 9 9 re f"),
            "<</Type /Outlines /First 9 0 R /Last 9 0 R>>",
            "<</Title (Proje) /First 10 0 R /Last 12 0 R>>",
            "<</Title <FEFF005A0065006D0069006E0020006B0061007400200070006C0061006E0131> /Dest [3 0 R /Fit] /Next 11 0 R>>",
            "<</Title (A-A) /A <</S /GoTo /D [4 0 R /Fit]>> /Next 12 0 R>>",
            "<</Title (Ucuncu) /Dest (uc)>>"));
        using var sheets = PdfSheets.Open(path);
        Assert.Equal(["Zemin kat planı", "A-A", "Ucuncu", ""], sheets.Pages.Select(p => p.Label));
        Assert.Equal([(841, 594), (297, 210), (210, 297), (508, 254)], sheets.Pages.Select(p => ((int)Math.Round(p.Width), (int)Math.Round(p.Height))));
    }

    [Fact]
    public void Reads_the_texts_of_a_sheet_the_largest_first()
    {
        // A title in two pieces, a small note, a title that runs upwards, and one in AutoCAD's line fonts.
        var path = Save("texts.pdf", Sheet(
            "BT /F1 20 Tf 40 150 Td (A-A ) Tj (KES) Tj [(I) -10 (TI)] TJ ET BT /F1 8 Tf 40 100 Td (SALON) Tj ET BT /F1 12 Tf 0 1 -1 0 350 40 Tm (YAN GORUNUS) Tj ET",
            "/Font <</F1 5 0 R>>", Size + " /Annots [6 0 R]", more: [Helvetica, "<</Type /Annot /Subtype /Square /Rect [10 200 200 216] /T (AutoCAD SHX Text) /Contents (B-B KESITI)>>"]));
        using var sheets = PdfSheets.Open(path);
        var texts = sheets.Texts(0, CancellationToken.None);
        Assert.Equal(["A-A KESITI", "B-B KESITI", "YAN GORUNUS", "SALON"], texts.Select(t => t.Text));
        Assert.Equal(20, texts[0].Size, 0.5);
        Assert.Equal(16, texts[1].Size, 0.5);
    }

    [Fact]
    public void Saves_a_sheet_or_says_why_not()
    {
        using var sheets = PdfSheets.Open(Save("one.pdf", Sheet("0 g 10 10 50 50 re f")));
        var path = Path.Combine(_root, "270123_00_MM_XXXX_PL_MMC_K00_01_000.pdf");
        Assert.Empty(sheets.Save(0, path, "Zemin kat planı", CancellationToken.None).Problems);
        using (var saved = Read(File.ReadAllBytes(path)))
            Assert.Equal("Zemin kat planı", saved.Info.Title);

        using var broken = PdfSheets.Open(Save("two.pdf", Sheet("BT /F1 24 Tf (KAT) Tj ET")));
        var none = Path.Combine(_root, "none.pdf");
        Assert.Equal(PdfAProblemKind.FontMissing, Assert.Single(broken.Save(0, none, "", CancellationToken.None).Problems).Kind);
        Assert.False(File.Exists(none));
    }

    [Fact]
    public void Files_that_are_no_pdf_are_refused() =>
        Assert.Equal("tool.organize.unreadable", Assert.Throws<InvalidDataException>(() => PdfSheets.Open(Save("no.pdf", "not a pdf"u8.ToArray()))).Message);
}
