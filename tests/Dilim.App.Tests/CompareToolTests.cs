// Compare: up to four pictures side by side, stacked, in a grid or as layers; zooming or panning one moves the others.
// And a key no keyboard has (F13–F24) as the whole shortcut, for a mouse button or a macro keyboard to send.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dilim.App.Controls;
using Dilim.App.Services;
using Dilim.App.Services.Triggers;
using Dilim.App.ViewModels.Pages;
using Dilim.App.Views.Tools;
using Dilim.Core.Localization;
using Dilim.Core.Presets;
using Dilim.Core.Settings;

namespace Dilim.App.Tests;

public class CompareToolTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "dilim-compare", Guid.NewGuid().ToString("N")[..8]);

    private static string Photo(string name, int w, int h, string colors = "skyblue-seagreen")
    {
        Directory.CreateDirectory(Root);
        var path = Path.Combine(Root, name);
        using var image = new ImageMagick.MagickImage($"plasma:{colors}", (uint)w, (uint)h);
        new ImageMagick.Drawing.Drawables().FillColor(new ImageMagick.MagickColor("#E8873A")).Circle(w * 0.5, h * 0.5, w * 0.5, h * 0.7).Draw(image);
        image.Write(path);
        return path;
    }

    private static void Wait(Func<bool> until, int tries = 400)
    {
        for (var i = 0; i < tries && !until(); i++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(25); }
        RenderTests.Pump();
    }

    [Fact]
    public void A_picture_is_fitted_and_centred_in_its_pane()
    {
        var frame = CompareGeometry.Frame(new Size(400, 400), new Size(800, 400), 1, new Point(0.5, 0.5));
        Assert.Equal(new Rect(0, 100, 400, 200), frame);

        // Twice as close on the picture's left quarter.
        frame = CompareGeometry.Frame(new Size(400, 400), new Size(800, 400), 2, new Point(0.25, 0.5));
        Assert.Equal(new Rect(0, 0, 800, 400), frame);
    }

    [Fact]
    public void Zooming_keeps_the_point_under_the_pointer()
    {
        var pane = new Size(600, 400);
        var picture = new Size(1200, 800);
        var pointer = new Point(150, 100);
        var before = CompareGeometry.Frame(pane, picture, 1, new Point(0.5, 0.5));
        var at = new Point((pointer.X - before.X) / before.Width, (pointer.Y - before.Y) / before.Height);

        var (zoom, center) = CompareGeometry.ZoomAt(pane, picture, 1, new Point(0.5, 0.5), pointer, 3);
        var after = CompareGeometry.Frame(pane, picture, zoom, center);

        Assert.Equal(3, zoom);
        Assert.Equal(pointer.X, after.X + at.X * after.Width, 6);
        Assert.Equal(pointer.Y, after.Y + at.Y * after.Height, 6);
    }

    [Fact]
    public void Dragging_moves_the_picture_with_the_pointer_and_the_view_stays_in_bounds()
    {
        var pane = new Size(400, 400);
        var picture = new Size(400, 400);
        var center = CompareGeometry.Pan(pane, picture, 2, new Point(0.5, 0.5), new Vector(-80, 40));
        // 800 px wide at 2×: 80 px left is a tenth of the picture to the right.
        Assert.Equal(0.6, center.X, 6);
        Assert.Equal(0.45, center.Y, 6);

        var view = new CompareView();
        view.Set(1000, new Point(-3, 7));
        Assert.Equal(CompareView.MaxZoom, view.Zoom);
        Assert.Equal(new Point(0, 1), view.Center);
    }

    [Fact]
    public void A_layer_of_other_proportions_sits_centred_inside_the_bottom_picture()
    {
        var inside = CompareGeometry.Inside(new Rect(10, 10, 400, 200), new Size(100, 100));
        Assert.Equal(new Rect(110, 10, 200, 200), inside);
    }

    [Fact]
    public void Compare_is_a_tool_for_two_or_more_pictures()
    {
        IReadOnlyList<Dilim.Core.Formats.FileFormat> formats = [Dilim.Core.Formats.FormatRegistry.FindById("jpg")!];
        Assert.Contains(DilimTools.For(formats, 2), p => p.ToolId == "compareImages");
        Assert.DoesNotContain(DilimTools.For(formats, 1), p => p.ToolId == "compareImages");
        Assert.Contains("compareImages", DilimTools.All);
        // Added at the end: the number keys of the tools before it stay the same.
        var tools = DilimTools.For(formats, 2).Select(p => p.ToolId).ToList();
        Assert.Equal(tools.Count - 1, tools.IndexOf("compareImages"));
    }

    [AvaloniaFact]
    public void Pictures_move_together_and_the_layers_stack()
    {
        TestServices.EnsureInitialized("tr");
        var loc = AppHost.Get<ILocalizer>();
        var files = new[]
        {
            Photo("Önce.jpg", 1600, 1000),
            Photo("Sonra.jpg", 1600, 1000, "orange-purple"),
            Photo("Dikey.png", 600, 900, "white-gray"),
        };
        var tool = new CompareTool(files, loc);
        tool.Show();
        Wait(() => tool.PicturesShown.IsCompleted && tool.Panes.Count > 0);

        // Three pictures open in a grid, all at the shared view.
        Assert.Equal(CompareLayout.Grid, tool.Layout);
        Assert.Equal(3, tool.Panes.Count);
        Assert.Equal((1600, 1000), (tool.Layers[0].Original.Width, tool.Layers[0].Original.Height));
        var first = tool.Panes[0];
        first.ZoomAt(new Point(first.Bounds.Width / 3, first.Bounds.Height / 3), 4);
        Assert.All(tool.Panes, p => Assert.Equal(4, p.View.Zoom, 6));
        Assert.All(tool.Panes, p => Assert.Equal(first.View.Center, p.View.Center));
        RenderTests.Save(tool, "tool-compare-grid-tr.png");

        // Not together: each pane keeps its own view.
        tool.GetVisualDescendants().OfType<CheckBox>().Single().IsChecked = false;
        Wait(() => tool.Panes.Count == 3);
        tool.Panes[1].ZoomAt(new Point(10, 10), 2);
        Assert.Equal(8, tool.Panes[1].View.Zoom, 6);
        Assert.Equal(4, tool.Panes[0].View.Zoom, 6);
        tool.GetVisualDescendants().OfType<CheckBox>().Single().IsChecked = true;

        // Layers: one pane with every picture, the top one first in the list; moving one changes the order.
        tool.Layout = CompareLayout.Layers;
        Wait(() => tool.Panes.Count == 1);
        Assert.Equal(3, tool.Panes[0].Layers.Count);
        Assert.Equal(3, tool.GetVisualDescendants().OfType<Slider>().Count());
        var top = tool.Layers[2];
        tool.Move(top, -1);
        Assert.Same(top, tool.Layers[1]);
        // "Show difference" makes its layer fully opaque: only then do the matching parts turn black.
        bool IsDifference(CheckBox c) => c.Content as string == loc["tool.compare.difference"];
        Wait(() => tool.GetVisualDescendants().OfType<CheckBox>().Any(IsDifference));
        var difference = tool.GetVisualDescendants().OfType<CheckBox>().First(IsDifference);
        difference.IsChecked = true;
        Assert.True(tool.Layers[2].Difference);
        Assert.Equal(1, tool.Layers[2].Opacity);
        tool.Panes[0].View.Fit();
        Wait(() => false, 20);
        RenderTests.Save(tool, "tool-compare-layers-tr.png");

        // Save view: a PNG of what is on screen next to the first picture.
        tool.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == loc["tool.compare.save"] && b.Classes.Contains("accent"))
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        string? saved = null;
        Wait(() => (saved = Directory.EnumerateFiles(Path.Combine(Root, "Dilim"), "Önce*karşılaştırma*.png").FirstOrDefault()) is not null);
        Assert.NotNull(saved);
        using (var image = new ImageMagick.MagickImage(saved!)) Assert.True(image.Width > 300);
        tool.Close();
    }

    [AvaloniaFact]
    public void A_picture_opens_upright_in_its_colours_and_a_large_one_smaller()
    {
        TestServices.EnsureInitialized("en");
        Directory.CreateDirectory(Root);

        // Colours and see-through parts come out as they are (the pixels go straight into the bitmap).
        var dots = Path.Combine(Root, "dots.png");
        using (var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Lime, 3, 2))
        {
            image.Alpha(ImageMagick.AlphaOption.Set);
            using var cells = image.GetPixels();
            cells.SetPixel(0, 0, [255, 0, 0, 255]);
            cells.SetPixel(1, 0, [0, 0, 255, 128]);
            image.Write(dots);
        }
        var layer = CompareTool.LoadPictureAsync(dots, 1_000_000).GetAwaiter().GetResult();
        var pixels = Pixels(layer);
        Assert.Equal([0, 0, 255, 255], pixels[..4]);    // red, as blue-green-red-alpha
        Assert.Equal([255, 0, 0, 128], pixels[4..8]);   // half see-through blue
        Assert.Equal([0, 255, 0, 255], pixels[8..12]);
        layer.Bitmap.Dispose();

        // Grey pictures are turned into colour pixels too.
        var grey = Path.Combine(Root, "grey.png");
        using (var image = new ImageMagick.MagickImage(new ImageMagick.MagickColor(80, 80, 80), 5, 3)) { image.ColorType = ImageMagick.ColorType.Grayscale; image.Write(grey); }
        layer = CompareTool.LoadPictureAsync(grey, 1_000_000).GetAwaiter().GetResult();
        Assert.Equal([80, 80, 80, 255], Pixels(layer)[..4]);
        layer.Bitmap.Dispose();

        // A phone photo stored on its side (EXIF) opens upright, and its size is given upright.
        var side = Path.Combine(Root, "side.jpg");
        using (var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Gray, 40, 20))
        {
            var exif = new ImageMagick.ExifProfile();
            exif.SetValue(ImageMagick.ExifTag.Orientation, (ushort)6);   // "turn right to view", as phones store portraits
            image.SetProfile(exif);
            image.Orientation = ImageMagick.OrientationType.RightTop;   // else the writer puts its own (none) back
            image.Write(side);
        }
        using (var stored = new ImageMagick.MagickImage(side)) Assert.Equal(ImageMagick.OrientationType.RightTop, stored.Orientation);
        layer = CompareTool.LoadPictureAsync(side, 1_000_000).GetAwaiter().GetResult();
        Assert.Equal(new PixelSize(20, 40), layer.Bitmap.PixelSize);
        Assert.Equal(new PixelSize(20, 40), layer.Original);
        layer.Bitmap.Dispose();

        // A photo larger than its share opens smaller, but keeps its own size for the badge and 100 %.
        var large = Photo("large.jpg", 2000, 1000);
        layer = CompareTool.LoadPictureAsync(large, 200_000).GetAwaiter().GetResult();
        Assert.InRange((long)layer.Bitmap.PixelSize.Width * layer.Bitmap.PixelSize.Height, 150_000, 200_000);
        Assert.Equal(new PixelSize(2000, 1000), layer.Original);
        layer.Bitmap.Dispose();

        // Four pictures together keep a fixed amount, however large; two keep up to a camera photo each.
        Assert.Equal(CompareTool.PixelBudget / 4, Math.Min(CompareTool.MaxPicturePixels, CompareTool.PixelBudget / 4));
        Assert.Equal(24_000_000, Math.Min(CompareTool.MaxPicturePixels, CompareTool.PixelBudget / 2));

        static byte[] Pixels(CompareLayer layer)
        {
            using var frame = ((Avalonia.Media.Imaging.WriteableBitmap)layer.Bitmap).Lock();
            var bytes = new byte[frame.Size.Width * 4];
            System.Runtime.InteropServices.Marshal.Copy(frame.Address, bytes, 0, bytes.Length);
            return bytes;
        }
    }

    [AvaloniaFact]
    public void Five_pictures_open_the_first_four_side_by_side_choices_for_two()
    {
        TestServices.EnsureInitialized("tr");
        var loc = AppHost.Get<ILocalizer>();
        var five = Enumerable.Range(1, 5).Select(i => Photo($"{i}.jpg", 320, 200)).ToList();
        var tool = new CompareTool(five, loc);
        tool.Show();
        Wait(() => tool.PicturesShown.IsCompleted && tool.Panes.Count > 0);
        Assert.Equal(4, tool.Layers.Count);
        Assert.Contains(tool.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains(loc.Format("tool.compare.first", 4)) == true);
        tool.Close();

        // Two pictures: side by side, and no grid to choose.
        var two = new CompareTool(five.Take(2).ToList(), loc);
        two.Show();
        Wait(() => two.PicturesShown.IsCompleted && two.Panes.Count > 0);
        Assert.Equal(CompareLayout.SideBySide, two.Layout);
        Assert.Equal(3, two.GetVisualDescendants().OfType<Segmented>().Single().GetVisualDescendants().OfType<Button>().Count());
        two.Close();
    }

    [Fact]
    public void A_spare_key_alone_is_the_whole_shortcut()
    {
        var gesture = new TriggerGesture { Kind = TriggerKind.KeyChord, Modifiers = ModifierKeys.Ctrl | ModifierKeys.Alt, Button = TriggerMouseButton.None, Key = "Space" };
        var saved = 0;
        var card = new TriggerGestureViewModel(gesture, new KeyLocalizer(), () => saved++);
        Assert.Null(card.SpareKey);
        Assert.Equal(["F13", "F14", "F15", "F16", "F17", "F18", "F19", "F20", "F21", "F22", "F23", "F24", "ScrollLock", "Pause"],
            card.SpareKeys.Select(k => k.Value));

        card.SpareKey = card.SpareKeys.First(k => k.Value == "F13");

        Assert.Equal("F13", gesture.Key);
        Assert.Equal(ModifierKeys.None, gesture.Modifiers);
        Assert.False(card.Ctrl || card.Alt || card.Shift || card.Meta);
        Assert.Equal("F13", card.Summary);
        Assert.True(saved > 0);

        // A key with Ctrl is no longer "the spare key alone".
        card.Ctrl = true;
        Assert.Null(card.SpareKey);
        Assert.Equal(ModifierKeys.Ctrl, gesture.Modifiers);

        // Opened again, the list shows it.
        var again = new TriggerGestureViewModel(new TriggerGesture { Kind = TriggerKind.KeyChord, Modifiers = ModifierKeys.None, Key = "ScrollLock" }, new KeyLocalizer(), () => { });
        Assert.Equal("ScrollLock", again.SpareKey?.Value);
        Assert.Equal("Scroll Lock", again.SpareKey?.Label);
    }

    [Fact]
    public void F13_alone_opens_the_donut_and_scroll_lock_can_be_recorded()
    {
        var detector = new GestureDetector();
        detector.Configure([new TriggerGesture { Kind = TriggerKind.KeyChord, Modifiers = ModifierKeys.None, Key = "F13", Scope = TriggerScope.Anywhere }]);
        var fired = 0;
        detector.KeyChordTriggered += (_, _, _) => fired++;

        detector.KeyDown("F13", ModifierKeys.Ctrl);
        Assert.Equal(0, fired);
        detector.KeyDown("F13", ModifierKeys.None);
        Assert.Equal(1, fired);

        Assert.Equal("ScrollLock", KeyNames.ToHookName(Avalonia.Input.Key.Scroll));
        Assert.Equal("F13", KeyNames.ToHookName(Avalonia.Input.Key.F13));
    }
}
