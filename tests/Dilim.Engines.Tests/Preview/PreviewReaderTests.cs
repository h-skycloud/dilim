// What the preview reads by itself: file kinds, RTF, old Word files, archives, and the layout of documents in pages.

using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Dilim.Engines.Hwp.Hwpx;
using Dilim.Engines.Preview;
using OpenMcdf;

namespace Dilim.Engines.Tests.Preview;

public sealed class PreviewReaderTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("dilim-preview-test").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Make(string name, byte[] content)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    private static string TextOf(IEnumerable<HBlock> blocks) => string.Join("\n", blocks.Select(b => b switch
    {
        HParagraph p => string.Concat(p.Inlines.Select(i => i switch { HText t => t.Text, HTab => "\t", HLineBreak => "\v", _ => "" })),
        HTable t => string.Join("\n", t.Rows.Select(r => string.Join("|", r.Cells.Select(c => TextOf(c.Blocks))))),
        _ => "",
    }));

    // ───────── Kinds ─────────

    [Theory]
    [InlineData("a.dwg", PreviewKind.Drawing)]
    [InlineData("a.dxf", PreviewKind.Drawing)]
    [InlineData("a.SKP", PreviewKind.Model)]
    [InlineData("a.ifc", PreviewKind.Model)]
    [InlineData("a.dae", PreviewKind.Model)]
    [InlineData("a.fbx", PreviewKind.Model)]
    [InlineData("a.svg", PreviewKind.Svg)]
    [InlineData("a.pdf", PreviewKind.Pdf)]
    [InlineData("a.psd", PreviewKind.Picture)]
    [InlineData("a.mkv", PreviewKind.Video)]
    [InlineData("a.flac", PreviewKind.Audio)]
    [InlineData("a.ttf", PreviewKind.Font)]
    [InlineData("a.7z", PreviewKind.Archive)]
    [InlineData("a.cbz", PreviewKind.Archive)]
    [InlineData("a.xlsx", PreviewKind.Sheet)]
    [InlineData("a.doc", PreviewKind.Document)]
    [InlineData("a.rtf", PreviewKind.Document)]
    [InlineData("a.pptx", PreviewKind.Document)]
    [InlineData("a.md", PreviewKind.Markdown)]
    [InlineData("a.py", PreviewKind.Text)]
    [InlineData(".gitignore", PreviewKind.Text)]
    [InlineData("a.unknown", PreviewKind.Text)]
    public void Every_type_has_its_viewer(string name, PreviewKind kind) => Assert.Equal(kind, PreviewKinds.Of(Make(name, "some text\n"u8.ToArray())));

    [Fact]
    public void Contents_decide_where_the_extension_can_not()
    {
        Assert.Equal(PreviewKind.Text, PreviewKinds.Of(Make("module.ts", "export const a = 1;"u8.ToArray())));
        var stream = new byte[188 * 4];
        for (var i = 0; i < stream.Length; i += 188)
            stream[i] = 0x47;
        Assert.Equal(PreviewKind.Video, PreviewKinds.Of(Make("film.ts", stream)));
        Assert.Equal(PreviewKind.Info, PreviewKinds.Of(Make("data.unknown", [1, 2, 0, 3, 4, 0, 0, 9])));
        Assert.Equal(PreviewKind.Pdf, PreviewKinds.Of(Make("logo.ai", "%PDF-1.5 …"u8.ToArray())));
        Assert.Equal(PreviewKind.Converted, PreviewKinds.Of(Make("old.ai", "%!PS-Adobe-3.0"u8.ToArray())));
        Assert.Equal(PreviewKind.Folder, PreviewKinds.Of(_folder));
    }

    // ───────── RTF ─────────

    private HSection Rtf(string text) => RtfReader.Read(Make(Guid.NewGuid() + ".rtf", Encoding.Latin1.GetBytes(text)), Path.Combine(_folder, "media")).Sections[0];

    [Fact]
    public void Rtf_text_keeps_letters_fonts_and_colours()
    {
        var section = Rtf(@"{\rtf1\ansi\ansicpg1254{\fonttbl{\f0\fnil\fcharset162 Arial;}{\f1 Georgia;}}{\colortbl;\red255\green0\blue0;}{\*\generator Word;}{\info{\title Gizli}}"
                          + @"\paperw11906\paperh16838\margl1000\pard\qc\f0\fs28 \'de\'fdk {\b kal\'fdn} \u305?\u351?\line son\par\pard\f1\cf1 k\'fdrm\'fdz\par}");
        Assert.Equal("Şık kalın ış\vson\nkırmız", TextOf(section.Blocks));
        var first = (HParagraph)section.Blocks[0];
        Assert.Equal(HAlign.Center, first.Format.Align);
        Assert.Contains(first.Inlines.OfType<HText>(), t => t is { Text: "kalın", Format: { Bold: true, Size: 1400, Font: "Arial" } });
        Assert.Equal("#FF0000", ((HParagraph)section.Blocks[1]).Inlines.OfType<HText>().First().Format.Color);
        Assert.Equal(1000 * 5, section.Page!.Left);
    }

    [Fact]
    public void Rtf_tables_fields_and_pictures_are_read()
    {
        var png = Convert.ToHexString(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="));
        var section = Rtf(@"{\rtf1\ansi\trowd\cellx2000\cellx5000\pard\intbl a\cell b\cell\row\trowd\cellx2000\cellx5000\pard\intbl c\cell d\cell\row\pard "
                          + @"{\field{\*\fldinst HYPERLINK ""http://x""}{\fldrslt link}}{\pict\pngblip\picwgoal1500\pichgoal750 " + png + @"}\par}");
        var table = Assert.IsType<HTable>(section.Blocks[0]);
        Assert.Equal("a|b\nc|d", TextOf([table]));
        Assert.Equal([2000 * 5, 3000 * 5], table.ColumnWidths!);
        Assert.Equal("link", TextOf([section.Blocks[1]]));
        var picture = ((HParagraph)section.Blocks[1]).Inlines.OfType<HImage>().Single();
        Assert.Equal((1500 * 5, 750 * 5), (picture.Width, picture.Height));
        Assert.True(File.Exists(picture.Path));
    }

    [Theory]
    [InlineData(@"{\rtf1 a\'4")]
    [InlineData(@"{\rtf1 {{{{ b\")]
    [InlineData(@"{\rtf1 }}}}}} c\par")]
    [InlineData(@"{\rtf1\bin99999999999 x")]
    public void Broken_rtf_is_read_as_far_as_it_goes(string text) => Assert.NotNull(Rtf(text));

    // ───────── Word 97–2003 ─────────

    /// <summary>The least that is a Word file: a header, the text in two pieces (one and two bytes a letter) and nothing else.</summary>
    private string Doc(string narrow, string wide, bool encrypted = false)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var main = new byte[0x800 + narrow.Length + wide.Length * 2];
        void Put(int at, int value) => BitConverter.TryWriteBytes(main.AsSpan(at), value);
        BitConverter.TryWriteBytes(main.AsSpan(0), (ushort)0xA5EC);
        BitConverter.TryWriteBytes(main.AsSpan(0x0A), (ushort)(0x0200 | (encrypted ? 0x0100 : 0)));
        Put(0x4C, narrow.Length + wide.Length);
        Encoding.GetEncoding(1252).GetBytes(narrow, main.AsSpan(0x800));
        Encoding.Unicode.GetBytes(wide, main.AsSpan(0x800 + narrow.Length));
        using var table = new MemoryStream();
        using (var w = new BinaryWriter(table, Encoding.UTF8, leaveOpen: true))
        {
            w.Write((byte)2);
            w.Write(3 * 4 + 2 * 8);
            w.Write(0);
            w.Write(narrow.Length);
            w.Write(narrow.Length + wide.Length);
            w.Write((ushort)0);
            w.Write(0x800 * 2 | 0x40000000);
            w.Write((ushort)0);
            w.Write((ushort)0);
            w.Write(0x800 + narrow.Length);
            w.Write((ushort)0);
        }
        Put(0x1A2, 0);
        Put(0x1A6, (int)table.Length);
        var path = Path.Combine(_folder, Guid.NewGuid() + ".doc");
        using var root = RootStorage.Create(path);
        using (var stream = root.CreateStream("WordDocument"))
            stream.Write(main);
        using (var stream = root.CreateStream("1Table"))
            stream.Write(table.ToArray());
        root.Flush();
        return path;
    }

    [Fact]
    public void Old_word_text_is_put_together_from_its_pieces()
    {
        var section = WordBinaryReader.Read(Doc("Caf\u00e9\rA \x13 HYPERLINK x \x14link\x15.\r", "ğüşİ\tson\r"), _folder).Sections[0];
        Assert.Equal("Café\nA link.\nğüşİ\tson", TextOf(section.Blocks));
    }

    [Fact]
    public void A_protected_or_foreign_doc_says_so()
    {
        var encrypted = Doc("a\r", "b\r", encrypted: true);
        Assert.Equal("preview.protected", Assert.Throws<InvalidDataException>(() => WordBinaryReader.Read(encrypted, _folder)).Message);
        Assert.ThrowsAny<Exception>(() => WordBinaryReader.Read(Make("x.doc", "<html>"u8.ToArray()), _folder));
    }

    // ───────── Archives ─────────

    [Fact]
    public async Task A_zip_is_shown_as_folders_with_their_sizes()
    {
        var path = Path.Combine(_folder, "a.zip");
        await using (var zip = await ZipFile.OpenAsync(path, ZipArchiveMode.Create, Ct))
            foreach (var (name, size) in new[] { ("plan/b10.txt", 10), ("plan/b9.txt", 20), ("plan/derin/c.txt", 5), ("oku.txt", 1) })
            {
                await using var stream = await zip.CreateEntry(name).OpenAsync(Ct);
                await stream.WriteAsync(new byte[size], Ct);
            }
        var tree = await ArchiveTree.ReadAsync(path, "zip", Ct);
        Assert.Equal((4, 2, 36L, false), (tree.Files, tree.Folders, tree.Size, tree.Encrypted));
        Assert.Equal(["plan", "oku.txt"], tree.Root.Children.Select(c => c.Name));
        Assert.Equal(["derin", "b9.txt", "b10.txt"], tree.Root.Children[0].Children.Select(c => c.Name)); // as people number them
        Assert.Equal(35, tree.Root.Children[0].Size);
    }

    [Fact]
    public async Task A_compressed_tar_is_listed_without_unpacking_it_to_the_disk()
    {
        var path = Path.Combine(_folder, "a.tgz");
        await using (var file = File.Create(path))
        await using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
        await using (var tar = new TarWriter(gzip))
            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, "src/Türkçe adlı ve yüz karakterden uzun bir dosya adı: " + new string('x', 120) + ".c") { DataStream = new MemoryStream(new byte[700]) }, Ct);
        var tree = await ArchiveTree.ReadAsync(path, "tgz", Ct);
        Assert.Equal(["src"], tree.Root.Children.Select(c => c.Name));
        Assert.StartsWith("Türkçe adlı", Assert.Single(tree.Root.Children[0].Children).Name);
        Assert.Equal((1, 1, 700L), (tree.Files, tree.Folders, tree.Size));
    }

    [Theory]
    [InlineData("tar", null)]
    [InlineData("tbz2", "QlpoOTFBWSZTWc")]
    public async Task Other_tars_are_listed_too(string format, string? start)
    {
        using var plain = new MemoryStream();
        await using (var tar = new TarWriter(plain, leaveOpen: true))
            foreach (var name in new[] { "çizim/a.dwg", "oku.txt" })
                await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(new byte[300]) }, Ct);
        var bytes = plain.ToArray();
        if (start is not null)
        {
            using var packed = new MemoryStream();
            using (var bzip = new SharpCompress.Compressors.BZip2.BZip2Stream(packed, SharpCompress.Compressors.CompressionMode.Compress, false))
                await bzip.WriteAsync(bytes, Ct);
            bytes = packed.ToArray();
            Assert.StartsWith(start[..4], Convert.ToBase64String(bytes));
        }
        var tree = await ArchiveTree.ReadAsync(Make("a." + format, bytes), format, Ct);
        Assert.Equal(["çizim", "oku.txt"], tree.Root.Children.Select(c => c.Name));
    }

    // ───────── Pages ─────────

    private static HParagraph P(string text, HAlign align = HAlign.Left, bool newPage = false) => new()
    {
        Format = new HParaFormat(align, LineSpacing: new HLineSpacing(HLineSpacingKind.Percent, 130)), PageBreakBefore = newPage, Inlines = { new HText(text, new HCharFormat(Size: 1100, Font: "Arial")) },
    };

    private static List<LaidPage> Lay(params HBlock[] blocks)
    {
        var document = new HDocument();
        var section = new HSection();
        section.Blocks.AddRange(blocks);
        document.Sections.Add(section);
        return DocumentLayout.Build(document, Ct).Pages;
    }

    [Fact]
    public void Text_runs_over_pages_and_stays_between_the_margins()
    {
        var pages = Lay([.. Enumerable.Range(1, 60).Select(i => P(string.Concat(Enumerable.Repeat($"kelime{i} ", 60)), i % 2 == 0 ? HAlign.Justify : HAlign.Left))]);
        Assert.True(pages.Count > 4, pages.Count.ToString());
        foreach (var page in pages)
        {
            Assert.NotEmpty(page.Marks);
            Assert.True(page.Marks.Min(m => m.Top) >= 55, "above the top margin");
            Assert.True(page.Marks.Max(m => m.Bottom) <= page.Height - 50, "below the bottom margin");
        }
    }

    [Fact]
    public void A_page_break_starts_a_page()
    {
        Assert.Equal(3, Lay(P("bir"), P("iki", newPage: true), P("üç", newPage: true)).Count);
        Assert.Single(Lay(P("bir", newPage: true), P("iki"))); // no empty page before the first
    }

    [Fact]
    public void A_table_row_higher_than_a_page_goes_on_and_heads_repeat()
    {
        var table = new HTable { ColumnCount = 2 };
        HRow Row(string text, bool head = false, int lines = 1)
        {
            var row = new HRow { Header = head };
            for (var c = 0; c < 2; c++)
            {
                var cell = new HCell();
                for (var i = 0; i < lines; i++)
                    cell.Blocks.Add(P(text));
                row.Cells.Add(cell);
            }
            return row;
        }
        table.Rows.Add(Row("başlık", head: true));
        table.Rows.Add(Row("uzun", lines: 120));
        for (var i = 0; i < 100; i++)
            table.Rows.Add(Row("satır " + i));
        var pages = Lay(table);
        Assert.True(pages.Count >= 4, pages.Count.ToString());
        Assert.All(pages, p => Assert.True(p.Marks.Max(m => m.Bottom) <= p.Height - 50));
    }

    [Fact]
    public void A_word_longer_than_the_line_and_hostile_tables_end()
    {
        Assert.NotEmpty(Lay(P(new string('w', 5000))));
        HTable inner = new() { ColumnCount = 1 };
        HBlock nested = inner;
        for (var i = 0; i < 40; i++)
        {
            var outer = new HTable { ColumnCount = 1, ColumnWidths = [100] };
            var cell = new HCell { RowSpan = 1000, ColSpan = 1000 };
            cell.Blocks.Add(nested);
            outer.Rows.Add(new HRow { Cells = { cell } });
            nested = outer;
        }
        Assert.NotEmpty(Lay(nested, P("son")));
    }

    // ───────── .doc sniffing, code pages, CAD & STL sharing ─────────

    [Fact]
    public void Doc_files_saved_in_other_formats_are_sniffed_by_content()
    {
        var ole = Make("real.doc", [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0, 0, 0]);
        var rtf = Make("rtf.doc", Encoding.ASCII.GetBytes(@"{\rtf1\ansi Merhaba}"));
        var docx = Make("zip.doc", [0x50, 0x4B, 0x03, 0x04, 0, 0, 0, 0]);
        var html = Make("html.doc", Encoding.UTF8.GetBytes("  <!DOCTYPE html><html><body>Hi</body></html>"));
        var mhtml = Make("mhtml.doc", Encoding.ASCII.GetBytes("MIME-Version: 1.0\r\nContent-Type: multipart/related;"));
        var unknown = Make("unknown.doc", [1, 2, 3, 4]);

        Assert.Equal("doc", DocumentPages.SniffDocFormat(ole));
        Assert.Equal("rtf", DocumentPages.SniffDocFormat(rtf));
        Assert.Equal("docx", DocumentPages.SniffDocFormat(docx));
        Assert.Equal("html", DocumentPages.SniffDocFormat(html));
        Assert.Equal("mhtml", DocumentPages.SniffDocFormat(mhtml));
        Assert.Equal("doc", DocumentPages.SniffDocFormat(unknown));
    }

    [Theory]
    [InlineData(0x041F, 1254)] // Turkish
    [InlineData(0x0419, 1251)] // Russian
    [InlineData(0x0409, 1252)] // English (US)
    [InlineData(0x0415, 1250)] // Polish
    [InlineData(0x0408, 1253)] // Greek
    public void Word_language_ids_map_to_expected_ansi_code_pages(int lid, int expectedCodePage) =>
        Assert.Equal(expectedCodePage, WordBinaryReader.CodePageForLanguage(lid));

    [Fact]
    public void Cad_and_stl_files_open_even_while_held_for_writing()
    {
        var doc = new ACadSharp.CadDocument();
        doc.Entities.Add(new ACadSharp.Entities.Line(new CSMath.XYZ(0, 0, 0), new CSMath.XYZ(10, 5, 0)));
        var dwg = Path.Combine(_folder, "locked.dwg");
        var dxf = Path.Combine(_folder, "locked.dxf");
        Dilim.Engines.Cad.CadFile.Write(doc, dwg, "dwg");
        Dilim.Engines.Cad.CadFile.Write(doc, dxf, "dxf");

        using (var holder = new FileStream(dwg, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            Assert.NotEmpty(Dilim.Engines.Cad.CadFile.Read(dwg, "dwg").Entities);
            _ = Dilim.Engines.Cad.CadFile.ReadThumbnail(dwg);
        }
        using (var holder = new FileStream(dxf, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            Assert.NotEmpty(Dilim.Engines.Cad.CadFile.Read(dxf, "dxf").Entities);

        var stl = Make("locked.stl", Encoding.ASCII.GetBytes("""
            solid cube
              facet normal 0 0 1
                outer loop
                  vertex 0 0 0
                  vertex 10 0 0
                  vertex 0 10 0
                endloop
              endfacet
            endsolid cube
            """));
        using (var holder = new FileStream(stl, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            Assert.Equal(1, PreviewModels.Read(stl, Ct).Model.TriangleCount);
    }

    [Fact]
    public void Cad_scene_falls_back_to_additional_paper_space_blocks()
    {
        var doc = new ACadSharp.CadDocument();
        var extra = new ACadSharp.Tables.BlockRecord("*Paper_Space0");
        extra.Entities.Add(new ACadSharp.Entities.Line(new CSMath.XYZ(0, 0, 0), new CSMath.XYZ(20, 0, 0)));
        doc.BlockRecords.Add(extra);

        var scene = Dilim.Engines.Cad.CadSceneBuilder.Build(doc, Ct);

        Assert.NotEmpty(scene.Items);
        Assert.Equal("*Paper_Space0", scene.Space);
    }
}
