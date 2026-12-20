using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using Dilim.Platform.Windows;

namespace Dilim.Platform.Tests;

/// <summary>
/// Reading what RustyFiles shows (its folder and selection) through its "Let scripts read the open folders" pipe, so
/// the selection shortcut works in it as in Explorer.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RustyFilesTests
{
    [Theory]
    [InlineData("rustyfiles", true)]
    [InlineData("RustyFiles", true)]
    [InlineData("directlook", true)]   // its preview: Ctrl + Alt + Space is AltGr + Space to RustyFiles and opens it
    [InlineData("explorer", false)]
    [InlineData(null, false)]
    public void Its_preview_counts_as_RustyFiles(string? process, bool owned) =>
        Assert.Equal(owned, RustyFiles.Owns(process));

    [Fact]
    public void The_active_tab_of_the_active_window_is_read()
    {
        const string json = """
            {"version":1,"windows":[
              {"active":false,"active_tab":0,"tabs":[{"path":"C:\\Other","kind":"folder","selection":["C:\\Other\\x.png"]}]},
              {"active":true,"active_tab":1,"tabs":[
                {"path":"C:\\First","kind":"folder","selection":[]},
                {"path":"C:\\Plans","kind":"folder","selection":["C:\\Plans\\a.dwg","C:\\Plans\\b.pdf"],"cursor":"C:\\Plans\\b.pdf",
                 "other_path":"D:\\Right","other_kind":"folder","other_selection":["D:\\Right\\c.txt"]}]}]}
            """;
        var view = RustyFiles.Parse(json);
        Assert.True(view.Readable);
        Assert.Equal(@"C:\Plans", view.Folder);
        Assert.Equal([@"C:\Plans\a.dwg", @"C:\Plans\b.pdf"], view.Selection);   // the active pane, not the other one
        Assert.Equal(@"C:\Plans\b.pdf", view.Cursor);
    }

    [Fact]
    public void Cursor_is_kept_when_Escape_clears_selection()
    {
        const string json = """
            {"version":1,"windows":[{"active":true,"active_tab":0,"tabs":[
              {"path":"C:\\Plans","kind":"folder","selection":[],"cursor":"C:\\Plans\\plan.dwg"}]}]}
            """;
        var view = RustyFiles.Parse(json);
        Assert.True(view.Readable);
        Assert.Empty(view.Selection);
        Assert.Equal(@"C:\Plans\plan.dwg", view.Cursor);

        var none = RustyFiles.Parse("""{"version":1,"windows":[{"active":true,"active_tab":0,"tabs":[{"path":"C:\\Plans","kind":"folder","selection":[],"cursor":null}]}]}""");
        Assert.Null(none.Cursor);
    }

    [Fact]
    public void A_single_window_counts_even_when_another_program_has_the_focus()
    {
        var view = RustyFiles.Parse("""{"version":1,"windows":[{"active":false,"active_tab":0,"tabs":[{"path":"C:\\A","kind":"folder","selection":["C:\\A\\1.jpg"]}]}]}""");
        Assert.Equal(@"C:\A", view.Folder);
        Assert.Equal([@"C:\A\1.jpg"], view.Selection);
    }

    [Fact]
    public void Home_or_the_recycle_bin_has_no_folder_but_may_have_a_selection()
    {
        var view = RustyFiles.Parse("""{"version":1,"windows":[{"active":true,"active_tab":0,"tabs":[{"path":null,"kind":"home","selection":["C:\\Users\\me\\Desktop\\plan.pdf"]}]}]}""");
        Assert.True(view.Readable);
        Assert.Null(view.Folder);
        Assert.Single(view.Selection);
    }

    [Theory]
    [InlineData("""{"version":1,"enabled":false}""")]   // the setting is off
    [InlineData("not json")]
    [InlineData("[]")]
    public void Off_or_unreadable_says_so(string json) =>
        Assert.False(RustyFiles.Parse(json).Readable);

    [Fact]
    public void Busy_is_not_off()
    {
        // RustyFiles' interface didn't answer in time: the setting is on, so no pointing at it.
        var view = RustyFiles.Parse("""{"version":1,"error":"rustyfiles did not answer"}""");
        Assert.True(view.Readable);
        Assert.Empty(view.Selection);
    }

    [Theory]
    [InlineData(0, 1032, 1920, 1032)]      // a self-hiding taskbar inside the 1920 × 1080 working area: cards stop above it
    [InlineData(0, 1080, 1920, null)]      // a taskbar Windows keeps out of the working area
    [InlineData(1920, 1032, 3840, null)]   // the taskbar of the other screen
    public void Cards_stay_above_a_self_hiding_taskbar(int barLeft, int barTop, int barRight, int? expected) =>
        Assert.Equal(expected, Taskbar.Inside(barLeft, barTop, barRight, 0, 0, 1920, 1080));

    [Fact]
    public void The_pipe_is_read_to_its_end()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Skip("RustyFiles' pipe is a Windows named pipe.");
        var name = "dilim-test-rustyfiles-" + Guid.NewGuid().ToString("N")[..8];
        const string answer = """{"version":1,"windows":[{"active":true,"active_tab":0,"tabs":[{"path":"C:\\Ş","kind":"folder","selection":["C:\\Ş\\çizim.dwg"]}]}]}""";
        // Like RustyFiles: one text per connection, then the pipe closes.
        var serving = Task.Run(() =>
        {
            using var server = new NamedPipeServerStream(name, PipeDirection.Out);
            server.WaitForConnection();
            var bytes = Encoding.UTF8.GetBytes(answer);
            server.Write(bytes);
            server.Flush();
            server.WaitForPipeDrain();
        });
        var text = RustyFiles.Ask(name, TimeSpan.FromSeconds(5));
        serving.Wait(TimeSpan.FromSeconds(5));
        Assert.Equal(answer, text);
        Assert.Equal([@"C:\Ş\çizim.dwg"], RustyFiles.Parse(text!).Selection);
    }

    [Fact]
    public void A_pipe_that_isnt_there_answers_nothing_in_time()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Skip("RustyFiles' pipe is a Windows named pipe.");
        var started = DateTime.UtcNow;
        Assert.Null(RustyFiles.Ask("dilim-test-nobody-" + Guid.NewGuid().ToString("N")[..8], TimeSpan.FromMilliseconds(300)));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(3));
    }

    /// <summary>Dilim leaves Space alone in RustyFiles only while its own preview answers it.</summary>
    [Theory]
    [InlineData("directlook_enabled = true", true)]
    [InlineData("a = 1\ndirectlook_enabled=false\nb = 2", false)]
    [InlineData("  directlook_enabled  =  false", false)]
    [InlineData("theme = \"dark\"", true)] // on unless the user turned it off
    [InlineData("", true)]
    public void RustyFiles_own_preview_is_read_from_its_settings(string settings, bool expected) =>
        Assert.Equal(expected, RustyFiles.PreviewsWithSpace(settings));

    [Theory]
    [InlineData("state_api = true", true)]
    [InlineData("  state_api  =  TRUE", true)]
    [InlineData("a = 1\nstate_api=false\nb = 2", false)]
    [InlineData("theme = \"dark\"", false)] // off unless the user turned it on
    [InlineData("", false)]
    public void RustyFiles_state_api_is_read_from_its_settings(string settings, bool expected) =>
        Assert.Equal(expected, RustyFiles.StateApiEnabled(settings));

    [Theory]
    [InlineData("rustyfiles", "", 0x00200080, 1920, 1079, 1920, 1080, true)]                    // desktop cover
    [InlineData("rustyfiles", "402 - 3. juri - rustyfiles", 0x00200080, 1920, 1080, 1920, 1080, false)] // folder window
    [InlineData("rustyfiles", "", 0x00200080, 1305, 101, 1920, 1080, false)]                    // dock
    [InlineData("rustyfiles", "", 0x00200080, 658, 728, 1920, 1080, false)]                     // start menu
    [InlineData("rustyfiles", "", 0x00000000, 1920, 1080, 1920, 1080, false)]                   // not WS_EX_TOOLWINDOW
    [InlineData("explorer", "", 0x00200080, 1920, 1080, 1920, 1080, false)]                     // Explorer
    public void Desktop_cover_window_is_distinguished_from_folders_dock_and_explorer(
        string? process, string title, int exStyle, int w, int h, int monW, int monH, bool expected) =>
        Assert.Equal(expected, RustyFilesDesktop.LooksLikeDesktopCover(process, title, exStyle, w, h, monW, monH));

    [Theory]
    [InlineData(1u, true)]      // CF_TEXT
    [InlineData(8u, true)]      // CF_DIB
    [InlineData(13u, true)]     // CF_UNICODETEXT
    [InlineData(15u, true)]     // CF_HDROP
    [InlineData(17u, true)]     // CF_DIBV5
    [InlineData(0xC001u, true)] // registered format (HTML, PNG, RTF…)
    [InlineData(2u, false)]     // CF_BITMAP (GDI handle)
    [InlineData(3u, false)]     // CF_METAFILEPICT
    [InlineData(9u, false)]     // CF_PALETTE
    [InlineData(14u, false)]    // CF_ENHMETAFILE
    [InlineData(0x80u, false)]  // CF_OWNERDISPLAY
    public void Safe_clipboard_formats_exclude_GDI_handles(uint format, bool expected) =>
        Assert.Equal(expected, RustyFilesDesktop.IsSafeHGlobalFormat(format));
}
