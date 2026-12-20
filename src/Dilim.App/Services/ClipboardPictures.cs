// The selection shortcut with nothing selected and a picture on the clipboard (a Win + Shift + S screenshot, a picture
// copied in a browser): the picture opens in the donut as "Clipboard 2026-12-16 15.30.12.png" of the folder open in
// Explorer. Like a picture dragged in from a browser (WebDrop) nothing is written until a slice is chosen: a conversion
// saves only its result there (next to the source, as for any file), a tool (crop, annotate) saves the picture first and
// opens on it, Esc leaves nothing behind.

using System.Globalization;
using System.Runtime.Versioning;
using Dilim.Core.Localization;
using Dilim.Core.Web;
using Dilim.Platform.Windows;

namespace Dilim.App.Services;

internal static class ClipboardPictures
{
    /// <summary>
    /// The clipboard's picture as a one-file drop saving into the folder open in the foreground Explorer window (else
    /// <paramref name="fallbackFolder"/>), or null when the clipboard holds no picture. Call on the UI thread.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static async Task<WebDrop?> TakeAsync(WindowsPlatformServices platform, ILocalizer loc, string fallbackFolder)
    {
        if (!ClipboardPicture.IsAvailable())
            return null;
        var folder = await platform.FileManagerFolderAsync() ?? fallbackFolder;
        if (await ClipboardPicture.ReadAsync() is not { } picture)
            return null;
        // A bitmap becomes a PNG: smaller, and what people expect a screenshot to be.
        if (picture.Extension == ".bmp" && await Task.Run(() => ToPng(picture.Bytes)) is { } png)
            picture = new ClipboardPictureData(png, ".png");
        var name = FileName(loc, DateTime.Now, picture.Extension);
        var mime = picture.Extension == ".png" ? "image/png" : "image/bmp";
        return new WebDrop([WebDropItem.FromBytes(name, picture.Bytes, mime)], WebDrop.DefaultWorkRoot) { Folder = folder };
    }

    /// <summary>"Clipboard 2026-12-16 15.30.12.png": a name that sorts by time and has no character a path refuses.</summary>
    internal static string FileName(ILocalizer loc, DateTime time, string extension)
    {
        var name = loc.Format("clipboard.file_name", time.ToString("yyyy-MM-dd HH.mm.ss", CultureInfo.InvariantCulture));
        foreach (var bad in Path.GetInvalidFileNameChars())
            name = name.Replace(bad, ' ');
        foreach (var bad in "<>:\"/\\|?*")
            name = name.Replace(bad, ' ');
        return name.Trim() + extension;
    }

    /// <summary>A .bmp file's picture as PNG bytes, or null when it can't be read.</summary>
    internal static byte[]? ToPng(byte[] bmp)
    {
        try
        {
            using var input = new MemoryStream(bmp, writable: false);
            using var bitmap = new Avalonia.Media.Imaging.Bitmap(input);
            using var output = new MemoryStream();
            bitmap.Save(output, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
            return output.ToArray();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }
}
