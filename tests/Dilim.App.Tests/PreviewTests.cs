// The preview: Space in the file manager, the window's size, and every viewer on a small file of its kind.

using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dilim.App.Services;
using Dilim.App.Services.Triggers;
using Dilim.App.ViewModels.Pages;
using Dilim.App.Views.Pages;
using Dilim.App.Views.Preview;
using Dilim.Core.Localization;
using Dilim.Core.Platform;
using Dilim.Core.Settings;

namespace Dilim.App.Tests;

public class PreviewTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "dilim-preview", Guid.NewGuid().ToString("N")[..8]);

    static PreviewTests() { PreviewFactory.Silent = true; ModelPane.NoCard = true; }

    private static string Temp(string name)
    {
        Directory.CreateDirectory(Root);
        return Path.Combine(Root, name);
    }

    // ───────── Space ─────────

    private static (PreviewKeyDetector Keys, List<PreviewKeyAction> Seen) Detector(bool open = false)
    {
        var keys = new PreviewKeyDetector { PreviewOpen = open };
        var seen = new List<PreviewKeyAction>();
        keys.Triggered += seen.Add;
        return (keys, seen);
    }

    [Fact]
    public void Space_toggles_once_however_long_the_key_repeats()
    {
        var (keys, seen) = Detector();
        keys.Down("Space", ModifierKeys.None, 10_000);
        keys.Down("Space", ModifierKeys.None, 10_500);
        keys.Up("Space", 10_550);
        Assert.Equal([PreviewKeyAction.Toggle], seen);
    }

    [Fact]
    public void Space_held_is_a_peek_that_ends_with_the_key()
    {
        var (keys, seen) = Detector();
        keys.Down("Space", ModifierKeys.None, 10_000);
        keys.PreviewOpen = true; // the service opened the window
        keys.Up("Space", 10_000 + PreviewKeyDetector.PeekTime);
        Assert.Equal([PreviewKeyAction.Toggle, PreviewKeyAction.PeekEnded], seen);
    }

    [Fact]
    public void Space_inside_a_typed_name_or_with_a_modifier_is_left_alone()
    {
        var (keys, seen) = Detector();
        keys.Down("N", ModifierKeys.None, 10_000);
        keys.Down("Space", ModifierKeys.None, 10_300);
        keys.Up("Space", 10_350);
        keys.Down("Space", ModifierKeys.Ctrl, 20_000);
        keys.Up("Space", 20_050);
        Assert.Empty(seen);

        keys.Down("Space", ModifierKeys.None, 30_000);
        Assert.Equal([PreviewKeyAction.Toggle], seen);
    }

    [Fact]
    public void Other_keys_count_only_while_a_preview_is_open()
    {
        var (keys, seen) = Detector();
        keys.Down("Down", ModifierKeys.None, 1);
        keys.Down("Escape", ModifierKeys.None, 2);
        keys.Clicked();
        Assert.Empty(seen);

        keys.PreviewOpen = true;
        keys.Down("Down", ModifierKeys.None, 3);
        keys.Clicked();
        keys.Down("C", ModifierKeys.Ctrl, 4); // Ctrl+C is a command, not typing a file name
        keys.Down("Enter", ModifierKeys.None, 5);
        keys.Down("Escape", ModifierKeys.None, 6);
        Assert.Equal([PreviewKeyAction.SelectionMoved, PreviewKeyAction.SelectionMoved, PreviewKeyAction.FileOpened, PreviewKeyAction.Close], seen);
    }

    [Fact]
    public void Space_turned_off_still_closes_an_open_preview()
    {
        var (keys, seen) = Detector();
        keys.SpaceEnabled = false;
        keys.Down("Space", ModifierKeys.None, 10_000);
        keys.Up("Space", 10_050);
        Assert.Empty(seen);
        keys.PreviewOpen = true;
        keys.Down("Space", ModifierKeys.None, 20_000);
        Assert.Equal([PreviewKeyAction.Toggle], seen);
    }

    [Fact]
    public void Missed_space_release_does_not_block_later_space_presses()
    {
        var (keys, seen) = Detector();
        keys.Down("Space", ModifierKeys.None, 10_000);
        // Genuine key repeats arrive quickly and stay ignored.
        keys.Down("Space", ModifierKeys.None, 10_400);
        keys.Down("Space", ModifierKeys.None, 10_800);
        Assert.Equal([PreviewKeyAction.Toggle], seen);

        // No KeyUp arrived, and after a long gap the user presses Space again.
        keys.Down("Space", ModifierKeys.None, 10_800 + PreviewKeyDetector.StaleSpaceHold + 100);
        Assert.Equal([PreviewKeyAction.Toggle, PreviewKeyAction.Toggle], seen);
    }

    [Fact]
    public void Hook_health_watchdog_reinstalls_after_missed_keys_and_ignores_elevated_windows()
    {
        var dog = new HookHealthWatchdog();
        dog.Reset(10_000);

        // Healthy keyboard hook: no restart.
        Assert.Null(dog.Evaluate(15_000, hookThreadAlive: true, hookStartedAt: 10_000, lastHookEventAt: 14_000, lastKeyHookEventAt: 14_000,
            msSinceLastOsInput: 1_000, cursorMoved: false, anyKeyStruck: true, foregroundElevated: false));

        // Elevated foreground window (UIPI): must not trigger a false restart even if keys were struck.
        Assert.Null(dog.Evaluate(20_000, true, 10_000, 14_000, 14_000, 500, false, anyKeyStruck: true, foregroundElevated: true));
        Assert.Null(dog.Evaluate(25_000, true, 10_000, 14_000, 14_000, 500, false, anyKeyStruck: true, foregroundElevated: false));

        // Two consecutive non-elevated intervals where keys were struck while WH_KEYBOARD_LL stayed silent (mouse still alive).
        Assert.Null(dog.Evaluate(30_000, true, 10_000, 29_500, 14_000, 500, false, anyKeyStruck: true, foregroundElevated: false));
        var reason = dog.Evaluate(35_000, true, 10_000, 34_500, 14_000, 500, false, anyKeyStruck: true, foregroundElevated: false);
        Assert.NotNull(reason);

        // Cooldown prevents immediate repeat restart.
        Assert.Null(dog.Evaluate(40_000, hookThreadAlive: false, 35_000, 35_000, 35_000, 100, false, true, false));
        // After cooldown, a dead hook thread restarts immediately.
        Assert.NotNull(dog.Evaluate(55_000, hookThreadAlive: false, 35_000, 35_000, 35_000, 100, false, false, false));
    }

    [Fact]
    public void Hook_health_watchdog_wants_a_moving_cursor_before_it_calls_the_mouse_hook_dead()
    {
        // Two-finger scrolling on a precision touchpad: Windows reports input for minutes and shows the hook none of it.
        var dog = new HookHealthWatchdog();
        dog.Reset(10_000);
        for (var now = 15_000; now <= 200_000; now += 5_000)
            Assert.Null(dog.Evaluate(now, true, 10_000, 14_000, 14_000, 200, cursorMoved: false, anyKeyStruck: false, foregroundElevated: false));

        // The cursor moves now and then between the scrolling, and the hook sees that: healthy as well.
        for (var now = 205_000; now <= 300_000; now += 5_000)
            Assert.Null(dog.Evaluate(now, true, 10_000, now - 4_500, 14_000, 200, cursorMoved: true, anyKeyStruck: false, foregroundElevated: false));

        // The cursor moves over two whole intervals and the hook sees nothing: it is gone.
        Assert.Null(dog.Evaluate(305_000, true, 10_000, 299_000, 14_000, 200, cursorMoved: true, anyKeyStruck: false, foregroundElevated: false));
        Assert.NotNull(dog.Evaluate(310_000, true, 10_000, 299_000, 14_000, 200, cursorMoved: true, anyKeyStruck: false, foregroundElevated: false));
    }

    // ───────── The window ─────────

    [Fact]
    public void The_window_keeps_a_pictures_proportions_within_the_screen()
    {
        var screen = new Size(1920, 1040);
        var size = PreviewWindow.SizeFor(new Size(6000, 4000), keepsProportions: true, screen);
        Assert.True(size.Width <= screen.Width * 0.83 && size.Height <= screen.Height * 0.87, size.ToString());
        // 20 units of shadow around the card, 50 of header.
        Assert.Equal(1.5, (size.Width - 20) / (size.Height - 70), 2);

        // A small icon gets a window that still fits the header.
        size = PreviewWindow.SizeFor(new Size(32, 32), keepsProportions: true, screen);
        Assert.True(size.Width >= 560 && size.Height >= 260, size.ToString());
    }

    [AvaloniaFact]
    public void Closing_or_restoring_from_full_screen_brings_back_the_card_frame()
    {
        TestServices.EnsureInitialized("tr");
        var window = new PreviewWindow(AppHost.Get<ILocalizer>());
        try
        {
            window.Show();
            window.ToggleFullScreen();
            Assert.Equal(Avalonia.Controls.WindowState.Maximized, window.WindowState);
            Assert.Equal(new Thickness(0), window.Card.Margin);
            Assert.Equal(new CornerRadius(0), window.Card.CornerRadius);

            window.Clear();
            Assert.Equal(Avalonia.Controls.WindowState.Normal, window.WindowState);
            Assert.Equal(new Thickness(10), window.Card.Margin);
            Assert.Equal(new CornerRadius(22), window.Card.CornerRadius);

            // External restore (e.g. Win+Down) restores the card frame too.
            window.ToggleFullScreen();
            Assert.Equal(new Thickness(0), window.Card.Margin);
            window.WindowState = Avalonia.Controls.WindowState.Normal;
            Assert.Equal(new Thickness(10), window.Card.Margin);
            Assert.Equal(new CornerRadius(22), window.Card.CornerRadius);
        }
        finally
        {
            window.Close();
        }
    }

    // ───────── Every viewer ─────────

    /// <summary>Opens a file the way the window does and runs the interface until it is ready.</summary>
    internal static PreviewPane Open(string path, int seconds = 60)
    {
        TestServices.EnsureInitialized("tr");
        var watch = Stopwatch.StartNew();
        var opening = PreviewFactory.OpenAsync(path, 1, AppHost.Get<ILocalizer>(), CancellationToken.None);
        LongestTurn = 0;
        while (!opening.IsCompleted && watch.Elapsed.TotalSeconds < seconds)
        {
            var before = watch.Elapsed.TotalMilliseconds;
            Dispatcher.UIThread.RunJobs();
            LongestTurn = Math.Max(LongestTurn, watch.Elapsed.TotalMilliseconds - before);
            Thread.Sleep(2);
        }
        OpeningTime = watch.Elapsed.TotalMilliseconds;
        Assert.True(opening.IsCompleted, $"{Path.GetFileName(path)} did not open in {seconds} s");
        return opening.GetAwaiter().GetResult();
    }

    /// <summary>The longest the interface was busy at a stretch while the last file opened, in milliseconds.</summary>
    internal static double LongestTurn { get; private set; }

    internal static double OpeningTime { get; private set; }

    internal static PreviewWindow Show(PreviewPane pane, string path, double milliseconds = 400)
    {
        var window = new PreviewWindow(AppHost.Get<ILocalizer>());
        window.Describe(path, 0, 1);
        window.Display(pane, 0, 1);
        var size = PreviewWindow.SizeFor(pane.Wanted, pane.KeepsProportions, new Size(1920, 1040));
        (window.Width, window.Height) = (size.Width, size.Height);
        window.Show();
        Run(milliseconds);
        return window;
    }

    internal static void Run(double milliseconds)
    {
        var watch = Stopwatch.StartNew();
        do
        {
            // Without a job of its own a turn doesn't look at the timers.
            Dispatcher.UIThread.Post(() => { }, DispatcherPriority.Background);
            Dispatcher.UIThread.RunJobs();
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(5);
        }
        while (watch.Elapsed.TotalMilliseconds < milliseconds);
    }

    [AvaloniaFact]
    public void Text_is_shown_with_its_letters_whatever_the_encoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        (string Name, Encoding Encoding)[] kinds = [("a.txt", new UTF8Encoding(false)), ("b.txt", new UTF8Encoding(true)), ("c.txt", new UnicodeEncoding(false, true)), ("d.txt", new UnicodeEncoding(true, true))];
        foreach (var (name, encoding) in kinds)
        {
            File.WriteAllText(Temp(name), "çğış\nikinci", encoding);
            using var pane = Assert.IsType<TextPane>(Open(Temp(name)));
            Assert.Equal("çğış\nikinci", pane.Editor.Text);
            Assert.True(pane.Editor.IsReadOnly);
        }
        // One long line of JSON is laid out; a cut never goes through a letter.
        File.WriteAllText(Temp("e.json"), "{\"a\":[1,2],\"ş\":\"ğ\"}");
        using var json = Assert.IsType<TextPane>(Open(Temp("e.json")));
        Assert.True(json.Editor.LineCount > 4);
        Assert.Contains("\"ş\": \"ğ\"", json.Editor.Text);
        File.WriteAllText(Temp("f.log"), "x" + new string('ş', 2_200_000));
        var (text, cut, name8) = TextPane.Read(Temp("f.log"));
        Assert.Equal((true, "UTF-8"), (cut, name8));
        Assert.DoesNotContain('\uFFFD', text);
    }

    [AvaloniaTheory]
    [InlineData("a.cs")]
    [InlineData("a.go")]
    [InlineData("a.yml")]
    [InlineData("a.axaml")]
    [InlineData("a.sql")]
    public void Every_language_definition_loads(string name)
    {
        File.WriteAllText(Temp(name), "# x\n// y\nkey: \"value\"\nfunc main() { return 12 }\n<a b='c'/>");
        using var pane = Assert.IsType<TextPane>(Open(Temp(name)));
        Assert.Contains(pane.Editor.TextArea.TextView.LineTransformers, t => t is AvaloniaEdit.Highlighting.HighlightingColorizer);
        var window = Show(pane, Temp(name), 60); // colours are applied while it is drawn
        window.Close();
    }

    [AvaloniaFact]
    public void A_table_scrolls_selects_and_copies()
    {
        File.WriteAllText(Temp("t.csv"), "Ad,Sayı\n" + string.Join("\n", Enumerable.Range(1, 5000).Select(i => $"satır {i},{i}")));
        using var pane = Assert.IsType<SheetPane>(Open(Temp("t.csv")));
        var window = Show(pane, Temp("t.csv"), 60);
        Assert.True(pane.HandleKey(Key.End, KeyModifiers.None));
        Assert.True(pane.HandleKey(Key.A, KeyModifiers.Control));
        Run(30);
        var copied = pane.Grid.SelectedText().Split('\n');
        Assert.Equal((5001, "Ad\tSayı", "satır 5000\t5000"), (copied.Length, copied[0], copied[^1]));
        window.Close();
    }

    [AvaloniaFact]
    public void Folders_of_an_archive_open_and_close_with_the_arrows()
    {
        using (var zip = ZipFile.Open(Temp("z.zip"), ZipArchiveMode.Create))
            foreach (var entry in (string[])["a/1.txt", "a/2.txt", "b.txt"])
                zip.CreateEntry(entry);
        using var pane = Assert.IsType<ArchivePane>(Open(Temp("z.zip")));
        Assert.Equal(2, pane.RowCount);
        pane.HandleKey(Key.Down, KeyModifiers.None);
        Assert.True(pane.HandleKey(Key.Right, KeyModifiers.None));
        Assert.Equal(4, pane.RowCount);
        Assert.True(pane.HandleKey(Key.Left, KeyModifiers.None));
        Assert.Equal(2, pane.RowCount);
        Assert.False(pane.HandleKey(Key.Left, KeyModifiers.None));
    }

    [Fact]
    public void Files_to_preview_can_come_from_the_command_line()
    {
        File.WriteAllText(Temp("a b.txt"), "x");
        var options = CommandLine.Parse(["--preview", Temp("a b.txt"), Temp("missing.txt")]);
        Assert.Equal([Temp("a b.txt")], options.PreviewFiles!);
        Assert.Empty(options.ConvertFiles);
        Assert.Null(CommandLine.Parse(["--convert", Temp("a b.txt")]).PreviewFiles);
        Assert.Null(CommandLine.Parse(["--preview"]).PreviewFiles);
    }

    [AvaloniaFact]
    public void The_pie_has_a_preview_slice_with_a_name_in_every_language()
    {
        Assert.Contains("preview", Dilim.Core.Presets.DilimTools.Actions);
        TestServices.EnsureInitialized("tr");
        Assert.Equal("Önizle", AppHost.Get<ILocalizer>()["tool.preview.short"]);
    }

    [AvaloniaFact]
    public void Office_doc_stl_and_dxf_open_in_their_viewers()
    {
        var docPath = Temp("sample.doc");
        File.WriteAllText(docPath, @"{\rtf1\ansi Merhaba d\'fcnya\par}");
        using (var docPane = Open(docPath))
            Assert.IsType<PagePane>(docPane);

        var stlPath = Temp("sample.stl");
        File.WriteAllText(stlPath, """
            solid tri
              facet normal 0 0 1
                outer loop
                  vertex 0 0 0
                  vertex 10 0 0
                  vertex 0 10 0
                endloop
              endfacet
            endsolid tri
            """);
        using (var modelPane = Open(stlPath))
            Assert.IsType<ModelPane>(modelPane);

        var dxfPath = Temp("sample.dxf");
        File.WriteAllText(dxfPath, """
            0
            SECTION
            2
            ENTITIES
            0
            LINE
            8
            0
            10
            0.0
            20
            0.0
            11
            100.0
            21
            50.0
            0
            ENDSEC
            0
            EOF
            """);
        using (var drawingPane = Open(dxfPath))
            Assert.IsType<DrawingPane>(drawingPane);
    }

    [AvaloniaFact]
    public void Shortcuts_page_explains_when_RustyFiles_or_another_previewer_takes_Space()
    {
        TestServices.EnsureInitialized("tr");
        var store = new UserDataStore(Temp("preview-notice-settings"));
        store.Settings.PreviewWithSpace = true;
        var issue = new SpacePreviewIssue(SpacePreviewIssueKind.RustyFilesDirectLook, NeedsRustyFilesPipe: true);
        var platform = new SpacePreviewPlatform(() => issue);
        var loc = AppHost.Get<ILocalizer>();

        using var page = new TriggersPageViewModel(store, loc, platform);
        Assert.True(page.Flip.HasPreviewNotice);
        Assert.Equal(loc["triggers.preview_rustyfiles_directlook_and_pipe"], page.Flip.PreviewNotice);

        var window = new Window { Content = new TriggersPage { DataContext = page }, Width = 900, Height = 1600 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var notice = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "PreviewNotice");
            Assert.True(notice.IsVisible);
            Assert.Equal(loc["triggers.preview_rustyfiles_directlook_and_pipe"], notice.Text);

            // Turning Space preview off hides the notice.
            page.Flip.PreviewWithSpace = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(page.Flip.HasPreviewNotice);
            Assert.False(notice.IsVisible);

            // Turning it back on reflects each issue state.
            issue = new SpacePreviewIssue(SpacePreviewIssueKind.RustyFilesDirectLook, NeedsRustyFilesPipe: false);
            page.Flip.PreviewWithSpace = true;
            Assert.Equal(loc["triggers.preview_rustyfiles_directlook"], page.Flip.PreviewNotice);

            issue = new SpacePreviewIssue(SpacePreviewIssueKind.RustyFilesPipeOff);
            page.Flip.RefreshPreviewNotice();
            Assert.Equal(loc["triggers.preview_rustyfiles_pipe"], page.Flip.PreviewNotice);

            issue = new SpacePreviewIssue(SpacePreviewIssueKind.OtherPreviewer, Program: "QuickLook");
            page.Flip.RefreshPreviewNotice();
            Assert.Equal(loc.Format("triggers.preview_other", "QuickLook"), page.Flip.PreviewNotice);

            issue = null;
            page.Flip.RefreshPreviewNotice();
            Assert.False(page.Flip.HasPreviewNotice);
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class SpacePreviewPlatform(Func<SpacePreviewIssue?> issue) : IPlatformServices
    {
        public SpacePreviewIssue? SpacePreviewIssue => issue();
        public bool IsFileManagerAt(int x, int y) => false;
        public string? ProcessNameAt(int x, int y) => null;
        public IReadOnlyList<string> GetFileManagerSelection() => [];
        public int SystemDragThreshold => 4;
        public bool PrefersReducedMotion => false;
        public void SetStartWithSystem(bool enabled, string executablePath) { }
        public void SetContextMenu(bool enabled, string executablePath, string label) { }
        public ModernContextMenuState GetModernContextMenuState(string executablePath) => ModernContextMenuState.Unsupported;
        public Task<ModernContextMenuResult> SetModernContextMenuAsync(bool enabled, string executablePath) =>
            Task.FromResult(new ModernContextMenuResult(false));
        public void RevealInFileManager(string path) { }
        public void RaiseTopmost(nint windowHandle) { }
    }

    /// <summary>
    /// Not a check but a look: opens each file named in the text file DILIM_PREVIEW_LIST, says how long that took and saves
    /// a picture of the window to DILIM_PREVIEW_OUT.
    /// </summary>
    [AvaloniaFact]
    public void Previews_of_real_files()
    {
        if (Environment.GetEnvironmentVariable("DILIM_PREVIEW_LIST") is not { Length: > 0 } list)
            return;
        var output = Environment.GetEnvironmentVariable("DILIM_PREVIEW_OUT") ?? TestServices.ScreenshotDirectory;
        Directory.CreateDirectory(output);
        var report = new List<string>();
        var number = 0;
        foreach (var path in File.ReadAllLines(list).Where(line => line.Trim().Length > 0))
        {
            number++;
            var name = $"{number:00}-{Path.GetExtension(path).TrimStart('.').ToLowerInvariant()}";
            try
            {
                var pane = Open(path, 120);
                var window = Show(pane, path, double.Parse(Environment.GetEnvironmentVariable("DILIM_PREVIEW_WAIT") ?? "900"));
                // Not finished yet (a large drawing): as long as it takes, up to a minute.
                var settling = Stopwatch.StartNew();
                if (!pane.Settled.IsCompleted && pane is DrawingPane)
                    RenderTests.Save(window, Path.Combine(output, name + "-a.png"));
                while (!pane.Settled.IsCompleted && settling.Elapsed.TotalSeconds < 60)
                    Run(30);
                Run(60);
                RenderTests.Save(window, Path.Combine(output, name + ".png"));
                report.Add($"{name}\t{OpeningTime:0} ms\t+{settling.ElapsedMilliseconds} ms\tUI {LongestTurn:0} ms\t{new FileInfo(path).Length / 1024} KB\t{pane.GetType().Name}\t{pane.Details}");
                window.Clear();
                window.Close();
            }
            catch (Exception ex)
            {
                report.Add($"{name}\tFAILED\t{ex.GetType().Name}: {ex.Message}\n{ex.StackTrace?.Split('\n').FirstOrDefault(l => l.Contains("Dilim"))}");
            }
            File.WriteAllLines(Path.Combine(output, "report.txt"), report);
        }
    }
}
