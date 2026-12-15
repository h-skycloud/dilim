// A keyboard shortcut another program registered too (Orbit takes Ctrl + Alt + Space and Ctrl + Alt + T): the Shortcuts
// page says so and offers a free one. And the selection shortcut with nothing selected but a picture on the clipboard.

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dilim.App.Services;
using Dilim.App.ViewModels.Pages;
using Dilim.App.Views.Pages;
using Dilim.Core.Localization;
using Dilim.Core.Settings;
using Dilim.Core.Web;

namespace Dilim.App.Tests;

public class ShortcutClashTests
{
    private const ModifierKeys CtrlAlt = ModifierKeys.Ctrl | ModifierKeys.Alt;

    private static TriggerGesture Keys(ModifierKeys modifiers, string key, PieMode menu = PieMode.Convert) =>
        new() { Kind = TriggerKind.KeyChord, Modifiers = modifiers, Button = TriggerMouseButton.None, Key = key, Menu = menu };

    /// <summary>Another program holds these; everything else is free.</summary>
    private static Func<ModifierKeys, string, bool?> Holding(params (ModifierKeys Modifiers, string Key)[] held) =>
        (modifiers, key) => held.Contains((modifiers, key));

    [Fact]
    public void Only_enabled_keyboard_shortcuts_another_program_holds_clash()
    {
        var convert = Keys(CtrlAlt, "Space");
        var tools = Keys(CtrlAlt, "T", PieMode.Tools);
        var off = Keys(CtrlAlt, "Space");
        off.Enabled = false;
        var drag = new TriggerGesture { Kind = TriggerKind.Drag, Modifiers = CtrlAlt, Key = "Space" };
        var taken = Holding((CtrlAlt, "Space"));

        Assert.Equal([convert], ShortcutClashes.Find([convert, tools, off, drag], taken));
        // "Can't tell" is no clash.
        Assert.Empty(ShortcutClashes.Find([convert], (_, _) => null));
    }

    [Fact]
    public void The_suggestion_is_free_and_not_another_dilim_shortcut()
    {
        var convert = Keys(CtrlAlt, "Space");
        var other = Keys(CtrlAlt | ModifierKeys.Shift, "Space", PieMode.Tools);

        // Ctrl + Alt + Shift + Space is Dilim's own; Ctrl + Shift + Space is taken too; Alt + Shift + Space is free.
        var suggestion = ShortcutClashes.Suggest(convert, [convert, other], Holding((CtrlAlt, "Space"), (ModifierKeys.Ctrl | ModifierKeys.Shift, "Space")));

        Assert.Equal(ModifierKeys.Alt | ModifierKeys.Shift, suggestion);
        Assert.Null(ShortcutClashes.Suggest(convert, [convert], (_, _) => true));
        // Unknown answers aren't offered: the suggestion has to be known to be free.
        Assert.Null(ShortcutClashes.Suggest(convert, [convert], (_, _) => null));
    }

    [Fact]
    public void The_shortcut_card_warns_and_takes_the_free_shortcut()
    {
        var gesture = Keys(CtrlAlt, "Space");
        var saved = 0;
        var card = new TriggerGestureViewModel(gesture, new KeyLocalizer(), () => saved++, Holding((CtrlAlt, "Space")), () => [gesture]);

        Assert.True(card.HasClash);
        Assert.Equal("triggers.clash|Ctrl + Alt + Space", card.ClashText);
        Assert.Equal("triggers.clash_use|Ctrl + Alt + Shift + Space", card.SuggestionText);
        Assert.Equal(0, saved);

        card.UseSuggestionCommand.Execute(null);

        Assert.Equal(CtrlAlt | ModifierKeys.Shift, gesture.Modifiers);
        Assert.Equal(1, saved);
        Assert.False(card.HasClash);
        Assert.Null(card.SuggestionText);
    }

    [AvaloniaFact]
    public void The_warning_is_drawn_in_the_warning_colour()
    {
        // A Foreground set on a TextBlock inside the card's template lost to the caption style's grey.
        TestServices.EnsureInitialized("en");
        AppHost.Get<ThemeService>().Apply(new ThemeSettings { Mode = ThemeMode.Dark }, "en");
        var gesture = Keys(CtrlAlt, "Space");
        var page = new TriggersPageViewModel(AppHost.Get<UserDataStore>(), AppHost.Get<ILocalizer>());
        page.Gestures.Clear();
        page.Gestures.Add(new TriggerGestureViewModel(gesture, new KeyLocalizer(), () => { }, Holding((CtrlAlt, "Space")), () => [gesture]));
        var window = new Window { Content = new TriggersPage { DataContext = page }, Width = 900, Height = 1400 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var warning = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "triggers.clash|Ctrl + Alt + Space");

            Assert.True(window.TryFindResource("WarningBrush", window.ActualThemeVariant, out var brush));
            Assert.Equal(((ISolidColorBrush)brush!).Color, ((ISolidColorBrush)warning.Foreground!).Color);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void Without_a_way_to_tell_the_card_stays_quiet()
    {
        var card = new TriggerGestureViewModel(Keys(CtrlAlt, "Space"), new KeyLocalizer(), () => { });

        Assert.False(card.HasClash);
        Assert.False(card.HasSuggestion);
    }

    [Fact]
    public void A_clipboard_picture_is_named_by_its_time()
    {
        var name = ClipboardPictures.FileName(new KeyLocalizer(), new DateTime(2026, 12, 16, 15, 30, 12), ".png");

        // KeyLocalizer joins with "|", which a file name can't hold.
        Assert.Equal("clipboard.file_name 2026-12-16 15.30.12.png", name);
    }

    [Fact]
    public void A_clipboard_picture_saves_its_result_in_the_folder_it_names()
    {
        var browser = new WebDropOptions(@"C:\Downloads", SaveOnlyConverted: false);
        var root = Path.Combine(Path.GetTempPath(), "dilim-test-web");
        using var clipboard = new WebDrop([WebDropItem.FromBytes("Clipboard.png", [1, 2, 3])], root) { Folder = @"C:\Projects\Site" };
        using var fromBrowser = new WebDrop([WebDropItem.FromBytes("photo.png", [1, 2, 3])], root);

        Assert.Equal(new WebDropOptions(@"C:\Projects\Site", SaveOnlyConverted: true), ConversionService.OptionsFor(clipboard, browser));
        Assert.Equal(browser, ConversionService.OptionsFor(fromBrowser, browser));
    }

    [AvaloniaFact]
    public void A_clipboard_bitmap_becomes_a_png()
    {
        // A 1×1 red 24-bit BMP.
        byte[] bmp =
        [
            0x42, 0x4D, 58, 0, 0, 0, 0, 0, 0, 0, 54, 0, 0, 0,
            40, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 24, 0, 0, 0, 0, 0, 4, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 255, 0,
        ];

        var png = ClipboardPictures.ToPng(bmp);

        Assert.NotNull(png);
        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, png[..4]);
        Assert.Null(ClipboardPictures.ToPng([1, 2, 3]));
    }
}
