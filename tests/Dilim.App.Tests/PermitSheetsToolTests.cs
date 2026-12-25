// Building permit sheets: what each sheet is, is read from its bookmark or the drawing, the rest is chosen for one or
// several sheets, and every sheet is saved under the name the regulation gives it.

using System.Globalization;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dilim.App.Services;
using Dilim.App.Views.Tools;
using Dilim.Core.Localization;
using Dilim.Core.Permits;
using Dilim.Core.Presets;
using Dilim.Core.Settings;
using Dilim.Engines.Pdf.PdfA;

namespace Dilim.App.Tests;

public sealed class PermitSheetsToolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dilim-permit", Guid.NewGuid().ToString("N")[..8]);

    public PermitSheetsToolTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    /// <summary>A set of sheets as CAD programs write them: a frame, some walls, a large title, and perhaps a bookmark.</summary>
    private string Plans(string name, params (int Width, int Height, string Title, string Bookmark)[] sheets)
    {
        var objects = new List<string> { "", "", "<</Type /Font /Subtype /TrueType /BaseFont /ArialMT /Encoding /WinAnsiEncoding>>" };
        var pages = new List<int>();
        var bookmarks = new List<(string Text, int Page)>();
        foreach (var (width, height, title, bookmark) in sheets)
        {
            var (w, h) = (width / 25.4 * 72, height / 25.4 * 72);
            var content = new StringBuilder();
            Add($"2 w 30 30 {w - 60} {h - 60} re S 6 w");
            Add($"{w * 0.2} {h * 0.35} {w * 0.5} {h * 0.45} re S {w * 0.42} {h * 0.35} m {w * 0.42} {h * 0.8} l S {w * 0.42} {h * 0.55} m {w * 0.7} {h * 0.55} l S");
            Add($"0.5 w {w * 0.75} 30 m {w * 0.75} {h * 0.2} l {w - 30} {h * 0.2} l S");
            Add($"BT /F1 {h / 60} Tf {w * 0.25} {h * 0.6} Td (SALON) Tj ET");
            if (title.Length > 0) Add($"BT /F1 {h / 28} Tf {w * 0.2} {h * 0.22} Td ({title}) Tj ET");
            objects.Add($"<</Length {content.Length}>>\nstream\n{content}\nendstream");
            objects.Add(string.Create(CultureInfo.InvariantCulture, $"<</Type /Page /Parent 2 0 R /MediaBox [0 0 {w} {h}] /Resources <</Font <</F1 3 0 R>>>> /Contents {objects.Count} 0 R>>"));
            pages.Add(objects.Count);
            if (bookmark.Length > 0) bookmarks.Add((bookmark, objects.Count));

            void Add(FormattableString text) => content.Append(text.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }
        objects.Add("");
        var outline = objects.Count;
        for (var i = 0; i < bookmarks.Count; i++)
            objects.Add($"<</Title <FEFF{System.Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(bookmarks[i].Text))}> /Parent {outline} 0 R /Dest [{bookmarks[i].Page} 0 R /Fit]{(i + 1 < bookmarks.Count ? $" /Next {outline + i + 2} 0 R" : "")}>>");
        objects[outline - 1] = bookmarks.Count == 0 ? "<</Type /Outlines>>" : $"<</Type /Outlines /First {outline + 1} 0 R /Last {outline + bookmarks.Count} 0 R>>";
        objects[0] = $"<</Type /Catalog /Pages 2 0 R /Outlines {outline} 0 R>>";
        objects[1] = $"<</Type /Pages /Count {pages.Count} /Kids [{string.Join(' ', pages.Select(p => $"{p} 0 R"))}]>>";

        var file = new StringBuilder("%PDF-1.6\n");
        var places = new List<int>();
        for (var i = 0; i < objects.Count; i++)
        {
            places.Add(file.Length);
            file.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var table = file.Length;
        file.Append($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n").AppendJoin("", places.Select(p => $"{p:0000000000} 00000 n \n"));
        file.Append($"trailer\n<</Size {objects.Count + 1} /Root 1 0 R>>\nstartxref\n{table}\n%%EOF\n");
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, Encoding.Latin1.GetBytes(file.ToString()));
        return path;
    }

    // ───────── Using the window ─────────

    private static void Wait(Func<bool> until, int tries = 400)
    {
        for (var i = 0; i < tries && !until(); i++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(20); }
        Assert.True(until());
        RenderTests.Pump();
    }

    private static PermitSheetsTool Open(params string[] files)
    {
        PermitSheetsTool.Forget();
        var tool = new PermitSheetsTool(files, AppHost.Get<ILocalizer>());
        tool.Show();
        Wait(() => tool.Loading.IsCompleted);
        Assert.True(tool.Loading.IsCompletedSuccessfully);
        return tool;
    }

    private static T Find<T>(Window tool, string name) where T : Control => tool.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private static void Type(Window tool, string box, string text)
    {
        Find<TextBox>(tool, box).Text = text;
        Dispatcher.UIThread.RunJobs();
    }

    private static void Pick(Window tool, string box, string code)
    {
        var choice = Find<ComboBox>(tool, box);
        choice.SelectedItem = choice.Items.OfType<PermitCode>().Single(c => c.Code == code);
        Dispatcher.UIThread.RunJobs();
    }

    private static Button Primary(Window tool) => tool.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("accent"));

    private static bool Says(Window tool, string text) => tool.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == text);

    [AvaloniaTheory]
    [InlineData("tr", false)]
    [InlineData("tr", true)]
    [InlineData("en", false)]
    public void Sheets_are_read_named_and_saved(string language, bool dark)
    {
        Assert.SkipUnless(File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf")), "Arial is not installed");
        TestServices.EnsureInitialized(language);
        var loc = AppHost.Get<ILocalizer>();
        var theme = AppHost.Get<ThemeService>();
        try
        {
            if (dark) theme.Apply(new ThemeSettings { Mode = ThemeMode.Dark, CornerRadius = 16 }, language);
            var file = Plans("Ruhsat projesi.pdf", (841, 594, "", "ZEMİN KAT PLANI"), (841, 594, "", "1. KAT PLANI"), (841, 594, "", "A-A KESİTİ"),
                (420, 297, "VAZIYET PLANI 1/500", ""), (1200, 594, "", "Layout1"), (841, 594, "ON GORUNUS", ""));
            var tool = Open(file);
            var list = Find<ListBox>(tool, "Sheets");
            Assert.Equal(6, list.ItemCount);

            // Without the project code there is nothing to save, and one sheet doesn't say what it is.
            Assert.False(Primary(tool).IsEnabled);
            Assert.True(Says(tool, loc["tool.permit.need_project"]));
            Type(tool, "Project", "27-0123");
            Assert.True(Says(tool, loc.Format("tool.permit.need_names", 1)));
            Assert.Equal(
                [
                    "270123_00_MM_XXXX_PL_MMC_K00_01_000", "270123_00_MM_XXXX_PL_MMC_K01_01_000", "270123_00_MM_XXXX_KS_MMC_0AA_01_000",
                    "270123_00_MM_XXXX_PL_VAZ_NNN_01_000", "270123_00_MM_XXXX_??_MMC_???_01_000", "270123_00_MM_XXXX_GR_MMC_0ON_01_000",
                ], tool.Names);
            Wait(() => tool.IsPictureShown && tool.GetVisualDescendants().OfType<Image>().Count(i => i.Source is not null) >= 6);
            RenderTests.Save(tool, $"tool-permit-{language}{(dark ? "-dark" : "")}.png");

            list.SelectedIndex = 4;
            Pick(tool, "Kind", "DT");
            Pick(tool, "Element", "MERD");
            Assert.Equal("270123_00_MM_MERD_DT_MMC_NNN_01_000", tool.Names[4]);
            Assert.True(Primary(tool).IsEnabled);

            Primary(tool).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var folder = Path.Combine(_root, "Dilim", "270123_00_MM");
            Wait(() => Says(tool, loc.Format("tool.shell.saved_many", 6)));
            Assert.Equal(tool.Names.Order().Select(n => n + ".pdf"), Directory.EnumerateFiles(folder).Select(f => Path.GetFileName(f)!).Order());
            foreach (var saved in Directory.EnumerateFiles(folder))
            {
                using var sheet = PdfSheets.Open(saved);
                Assert.Single(sheet.Pages);
                Assert.Contains("<pdfaid:part>2</pdfaid:part>", Encoding.UTF8.GetString(File.ReadAllBytes(saved)));
            }
            Assert.True(Says(tool, loc.Format("tool.permit.fonts_added", "ArialMT")));
            RenderTests.Save(tool, $"tool-permit-saved-{language}{(dark ? "-dark" : "")}.png");
            tool.Close();
        }
        finally
        {
            theme.Apply(new ThemeSettings(), language);
        }
    }

    [AvaloniaFact]
    public void Several_sheets_are_named_at_once()
    {
        TestServices.EnsureInitialized("tr");
        var loc = AppHost.Get<ILocalizer>();
        var tool = Open(Plans("Paftalar.pdf", (841, 594, "", ""), (841, 594, "", ""), (841, 594, "", "B-B KESITI"), (841, 594, "", "")));
        Type(tool, "Project", "270123");
        var list = Find<ListBox>(tool, "Sheets");
        list.SelectedIndex = 0;
        list.SelectedItems!.Add(list.Items[1]);
        list.SelectedItems!.Add(list.Items[2]);
        Dispatcher.UIThread.RunJobs();
        Assert.True(Says(tool, loc.Format("tool.permit.several", 3)));
        Assert.Null(Find<ComboBox>(tool, "Kind").SelectedItem);
        Assert.Equal(loc["tool.permit.mixed"], Find<ComboBox>(tool, "Kind").PlaceholderText);

        // Two details of the same kind get numbers, and the place takes what is typed.
        Pick(tool, "Kind", "DT");
        Pick(tool, "Element", "MERD");
        Find<ComboBox>(tool, "Place").Text = "d-1a";
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(["270123_00_MM_MERD_DT_MMC_D1A_01_000", "270123_00_MM_MERD_DT_MMC_D1A_02_000", "270123_00_MM_MERD_DT_MMC_D1A_03_000"], tool.Names.Take(3));

        // A sheet that is left out has no name, and the numbers close up. All but the last can be saved then.
        Assert.False(Primary(tool).IsEnabled);
        list.SelectedIndex = 1;
        Dispatcher.UIThread.RunJobs();
        Tick(tool, 1);
        Tick(tool, 3);
        Assert.Equal(["270123_00_MM_MERD_DT_MMC_D1A_01_000", "", "270123_00_MM_MERD_DT_MMC_D1A_02_000", ""], tool.Names);
        Assert.True(Primary(tool).IsEnabled);
        Find<ComboBox>(tool, "Place").Text = "D1";
        Dispatcher.UIThread.RunJobs();
        Tick(tool, 1);
        Assert.Equal("270123_00_MM_MERD_DT_MMC_D1?_01_000", tool.Names[1]);
        Assert.False(Primary(tool).IsEnabled);
        tool.Close();

        static void Tick(Window tool, int row)
        {
            var box = tool.GetVisualDescendants().OfType<ListBoxItem>().ElementAt(row).GetVisualDescendants().OfType<CheckBox>().Single();
            box.IsChecked = !box.IsChecked;
            box.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void A_sheet_that_cannot_be_converted_says_why_and_the_others_are_saved()
    {
        TestServices.EnsureInitialized("tr");
        var loc = AppHost.Get<ILocalizer>();
        var good = Plans("2. Kesit.pdf", (841, 594, "", "A-A KESITI"));
        var bad = Plans("10. Plan.pdf", (841, 594, "", "ZEMIN KAT PLANI"));
        File.WriteAllBytes(bad, Encoding.Latin1.GetBytes(Encoding.Latin1.GetString(File.ReadAllBytes(bad)).Replace("/ArialMT", "/YokBu1a")));
        var broken = Path.Combine(_root, "Bozuk.pdf");
        File.WriteAllText(broken, "bu bir PDF degil");
        var tool = Open(bad, broken, good);
        Type(tool, "Project", "270123");

        // In the order of their names, whatever order they came in.
        Assert.Equal(["270123_00_MM_XXXX_KS_MMC_0AA_01_000", "270123_00_MM_XXXX_PL_MMC_K00_01_000"], tool.Names);
        Assert.True(Says(tool, loc.Format("tool.permit.unreadable", "Bozuk.pdf")));
        Primary(tool).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Wait(() => Says(tool, loc.Format("tool.permit.font_missing", "YokBu1a")));
        var saved = loc.Format("tool.shell.saved_one", "270123_00_MM_XXXX_KS_MMC_0AA_01_000.pdf") + " · " + loc.Format("tool.permit.left_out", 1);
        Assert.True(Says(tool, saved));
        Assert.Equal("270123_00_MM_XXXX_KS_MMC_0AA_01_000.pdf", Path.GetFileName(Assert.Single(Directory.EnumerateFiles(Path.Combine(_root, "Dilim", "270123_00_MM")))));
        Wait(() => tool.IsPictureShown);
        RenderTests.Save(tool, "tool-permit-problem-tr.png");

        // Another try doesn't overwrite the first.
        Primary(tool).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Wait(() => Directory.Exists(Path.Combine(_root, "Dilim", "270123_00_MM (2)")) && Says(tool, saved));
        tool.Close();
    }

    [AvaloniaFact]
    public void A_sheet_that_comes_back_keeps_its_codes_and_another_discipline_reads_titles_its_own_way()
    {
        TestServices.EnsureInitialized("tr");
        var tool = Open(Plans("260042_A1_ST_BETO_PL_STC_B01_03_000.pdf", (841, 594, "", "")));
        Assert.Equal("260042", Find<TextBox>(tool, "Project").Text);
        Assert.Equal("260042_A1_ST_BETO_PL_STC_B01_01_000", Assert.Single(tool.Names));
        Type(tool, "Revision", "001");
        Assert.Equal("260042_A1_ST_BETO_PL_STC_B01_01_001", Assert.Single(tool.Names));

        // Codes that the other discipline doesn't have give way to what is usual there.
        Pick(tool, "Discipline", "MK");
        Assert.Equal("260042_A1_MK_XXXX_PL_" + PermitCodes.Types("MK")[0].Code + "_B01_01_001", Assert.Single(tool.Names));
        tool.Close();

        // The next PDFs are usually of the same project.
        var next = new PermitSheetsTool([Plans("Tesisat.pdf", (841, 594, "", "1. KAT SIHHI TESISAT PLANI"))], AppHost.Get<ILocalizer>());
        next.Show();
        Wait(() => next.Loading.IsCompleted);
        Assert.Equal("260042_A1_MK_SHTT_PL_" + PermitCodes.Types("MK")[0].Code + "_K01_01_001", Assert.Single(next.Names));
        next.Close();
    }

    [Fact]
    public void The_tool_is_offered_where_the_regulation_applies()
    {
        IReadOnlyList<Dilim.Core.Formats.FileFormat> pdf = [Dilim.Core.Formats.FormatRegistry.FindById("pdf")!], png = [Dilim.Core.Formats.FormatRegistry.FindById("png")!];
        Assert.Contains("permitSheets", DilimTools.All);
        foreach (var count in new[] { 1, 2 })
        {
            // Last, so the number keys of the other tools stay the same.
            Assert.Equal("permitSheets", DilimTools.For(pdf, count, inTurkey: true)[^1].ToolId);
            Assert.DoesNotContain(DilimTools.For(pdf, count), p => p.ToolId == "permitSheets");
            Assert.DoesNotContain(DilimTools.For(png, count, inTurkey: true), p => p.ToolId == "permitSheets");
        }
    }

    [AvaloniaFact]
    public void Its_slice_opens_the_window()
    {
        TestServices.EnsureInitialized("tr");
        PermitSheetsTool.Forget();
        PermitSheetsTool? tool = null;
        using (Window.WindowOpenedEvent.AddClassHandler<PermitSheetsTool>((window, _) => tool = window))
            AppHost.Get<DilimService>().Show("permitSheets", [Plans("Mimari.pdf", (841, 594, "ZEMIN KAT PLANI", ""))]);
        Assert.NotNull(tool);
        Wait(() => tool.Loading.IsCompleted);
        Assert.EndsWith("_00_MM_XXXX_PL_MMC_K00_01_000", Assert.Single(tool.Names));
        tool.Close();
    }

    [Theory]
    [InlineData(841, 594, "A1")]
    [InlineData(297, 210, "A4")]
    [InlineData(1189, 841, "A0")]
    [InlineData(210, 148, "A5")]
    [InlineData(1200, 594, "1200 × 594 mm")]
    public void Paper_is_called_by_its_usual_name(double width, double height, string name) =>
        Assert.Equal(name, PermitSheetsTool.PaperName(new PdfSheetPage(width, height, "")));
}
