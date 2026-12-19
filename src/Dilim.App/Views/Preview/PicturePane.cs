// A picture: shown within a few milliseconds at about the size of the screen, then replaced by all of its pixels. The
// wheel zooms, a drag pans, a double click switches between fitted and 100 %. Animated GIF, WebP and APNG play.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Dilim.App.Controls;
using Dilim.App.Views.Tools;
using Dilim.Core.Localization;
using SkiaSharp;

namespace Dilim.App.Views.Preview;

internal sealed class PicturePane : PreviewPane
{
    /// <summary>Pixels of the first, quick picture: a full-HD screen's worth.</summary>
    private const long QuickPixels = 2_500_000;

    /// <summary>The most pixels kept: 4 bytes each, and the graphics card keeps them once more.</summary>
    private const long MaxPixels = 64_000_000;

    private readonly ComparePane? _pane;
    private readonly string _path;
    private CompareLayer? _layer;
    private bool _closed;

    private PicturePane(string path, CompareLayer layer, bool complete, double scaling)
    {
        _path = path;
        _layer = layer;
        _pane = new ComparePane([layer], new CompareView()) { Checkerboard = true, MaxFit = 1 };
        Children.Add(_pane);
        Wanted = new Size(layer.Original.Width / scaling, layer.Original.Height / scaling);
        KeepsProportions = true;
        Details = $"{layer.Original.Width} × {layer.Original.Height}";
        if (!complete)
            _ = LoadAllAsync();
    }

    private PicturePane(string path, PixelSize size, double scaling)
    {
        _path = path;
        Wanted = new Size(size.Width / scaling, size.Height / scaling);
        Children.Add(new AnimatedImage { Source = new Uri(path), Stretch = Stretch.Uniform, MaxWidth = Wanted.Width, MaxHeight = Wanted.Height });
        KeepsProportions = true;
        Details = $"{size.Width} × {size.Height}";
    }

    public static async Task<PreviewPane> OpenAsync(string path, double scaling, CancellationToken ct)
    {
        var quick = await Task.Run(() => FastPicture.Decode(path, QuickPixels, ct), ct);
        if (quick is { Animated: true })
            return new PicturePane(path, quick.Original, scaling);
        if (quick?.Bitmap is { } bitmap)
            return new PicturePane(path, new CompareLayer(path, bitmap, quick.Original), quick.Complete, scaling);
        // Formats Skia doesn't read (TIFF, PSD, camera RAW, HEIC…): the way the picture tools open them.
        var layer = await CompareTool.LoadPictureAsync(path, MaxPixels);
        if (ct.IsCancellationRequested)
        {
            layer.Bitmap.Dispose();
            ct.ThrowIfCancellationRequested();
        }
        return new PicturePane(path, layer, complete: true, scaling);
    }

    private async Task LoadAllAsync()
    {
        try
        {
            var all = await Task.Run(() => FastPicture.Decode(_path, MaxPixels, CancellationToken.None));
            if (all?.Bitmap is not { } bitmap)
                return;
            if (_closed)
            {
                bitmap.Dispose();
                return;
            }
            var quick = _layer;
            _layer = new CompareLayer(_path, bitmap, all.Original);
            _pane!.Layers = [_layer];
            _pane.InvalidateVisual();
            quick?.Bitmap.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // The quick picture stays.
        }
    }

    public override bool HandleKey(Key key, KeyModifiers modifiers)
    {
        if (_pane is null) return false;
        var middle = new Point(_pane.Bounds.Width / 2, _pane.Bounds.Height / 2);
        switch (key)
        {
            case Key.OemPlus or Key.Add: _pane.ZoomAt(middle, 1.25); return true;
            case Key.OemMinus or Key.Subtract: _pane.ZoomAt(middle, 0.8); return true;
            case Key.D0 or Key.NumPad0: _pane.View.Fit(); return true;
            case Key.D1 or Key.NumPad1: _pane.ZoomAt(middle, _pane.ActualSizeZoom / _pane.View.Zoom); return true;
            default: return false;
        }
    }

    public override void Dispose()
    {
        _closed = true;
        Children.Clear();
        _layer?.Bitmap.Dispose();
        _layer = null;
        base.Dispose();
    }
}

/// <summary>A picture decoded by Skia: fast, in the screen's colours (its colour profile applied), upright.</summary>
/// <param name="Bitmap">Null for an animation, which plays from the file.</param>
/// <param name="Complete">False when the file has more pixels than were asked for.</param>
internal sealed record FastPicture(WriteableBitmap? Bitmap, PixelSize Original, bool Complete, bool Animated)
{
    /// <summary>Decodes at most about <paramref name="maxPixels"/>; null for a format Skia doesn't read.</summary>
    public static FastPicture? Decode(string path, long maxPixels, CancellationToken ct)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        using var data = SKData.Create(stream);
        if (data is null)
            return null;
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0)
            return null;
        // Camera RAW files: Skia would take the small preview inside some of them for the picture.
        if (codec.EncodedFormat is SKEncodedImageFormat.Dng)
            return null;
        ct.ThrowIfCancellationRequested();
        var turned = codec.EncodedOrigin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var original = turned ? new PixelSize(codec.Info.Height, codec.Info.Width) : new PixelSize(codec.Info.Width, codec.Info.Height);
        if (codec.FrameCount > 1)
            return new FastPicture(null, original, true, Animated: true);

        var pixels = (long)codec.Info.Width * codec.Info.Height;
        var size = new SKSizeI(codec.Info.Width, codec.Info.Height);
        if (pixels > maxPixels)
            size = codec.GetScaledDimensions((float)Math.Sqrt((double)maxPixels / pixels)); // JPEG: 1/2, 1/4, 1/8; PNG: whole
        var opaque = codec.Info.AlphaType == SKAlphaType.Opaque;
        var info = new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, opaque ? SKAlphaType.Opaque : SKAlphaType.Premul, SKColorSpace.CreateSrgb());
        var decoded = (long)size.Width * size.Height;
        if (decoded > 4 * Math.Max(maxPixels, 16_000_000))
            return null; // far too large to decode whole: the other reader makes it smaller while reading
        if (codec.EncodedOrigin == SKEncodedOrigin.TopLeft && decoded <= maxPixels * 2)
        {
            var bitmap = New(info);
            SKCodecResult result;
            using (var frame = bitmap.Lock())
                result = codec.GetPixels(info, frame.Address, frame.RowBytes, SKCodecOptions.Default);
            if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput or SKCodecResult.ErrorInInput))
            {
                bitmap.Dispose(); // after its frame: letting go of the frame still uses the bitmap
                return null;
            }
            return new FastPicture(bitmap, original, size.Width == codec.Info.Width, false);
        }

        // Turned (a photo taken upright) or still too large: draw the decoded picture into its final place.
        using var whole = new SKBitmap();
        if (!whole.TryAllocPixels(info) || codec.GetPixels(info, whole.GetPixels(), whole.RowBytes, SKCodecOptions.Default) is not (SKCodecResult.Success or SKCodecResult.IncompleteInput or SKCodecResult.ErrorInInput))
            return null;
        ct.ThrowIfCancellationRequested();
        var shrink = (float)Math.Min(1, Math.Sqrt((double)maxPixels / decoded));
        var width = Math.Max(1, (int)MathF.Round((turned ? size.Height : size.Width) * shrink));
        var height = Math.Max(1, (int)MathF.Round((turned ? size.Width : size.Height) * shrink));
        var target = New(new SKImageInfo(width, height, SKColorType.Bgra8888, info.AlphaType));
        using (var frame = target.Lock())
        using (var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, info.AlphaType), frame.Address, frame.RowBytes))
        {
            var canvas = surface.Canvas;
            canvas.Clear(SKColors.Transparent);
            canvas.Scale(shrink);
            canvas.Concat(Upright(codec.EncodedOrigin, size.Width, size.Height));
            whole.SetImmutable();
            using var image = SKImage.FromBitmap(whole);
            canvas.DrawImage(image, 0, 0, new SKSamplingOptions(SKFilterMode.Linear, shrink < 0.6f ? SKMipmapMode.Linear : SKMipmapMode.None));
            canvas.Flush();
        }
        return new FastPicture(target, original, size.Width == codec.Info.Width && shrink >= 1, false);
    }

    private static WriteableBitmap New(SKImageInfo info) =>
        new(new PixelSize(info.Width, info.Height), new Vector(96, 96), PixelFormat.Bgra8888, info.AlphaType == SKAlphaType.Opaque ? AlphaFormat.Opaque : AlphaFormat.Premul);

    /// <summary>The EXIF orientation as a matrix from the stored picture (w × h) to the upright one.</summary>
    internal static SKMatrix Upright(SKEncodedOrigin origin, float w, float h) => origin switch
    {
        SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
        SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
        SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
        SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
        SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
        _ => SKMatrix.Identity,
    };
}
