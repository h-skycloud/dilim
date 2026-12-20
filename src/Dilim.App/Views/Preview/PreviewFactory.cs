// Picks the viewer of a file.

using Dilim.App.Services;
using Dilim.Core.Formats;
using Dilim.Core.Localization;
using Dilim.Core.Platform;
using Dilim.Core.Settings;
using Dilim.Engines.Preview;

namespace Dilim.App.Views.Preview;

internal static class PreviewFactory
{
    /// <summary>Tests play nothing aloud.</summary>
    internal static bool Silent { get; set; }

    public static Task<PreviewPane> OpenAsync(string path, double scaling, CancellationToken ct)
    {
        ILocalizer loc = AppHost.Get<LocalizationService>();
        return OpenAsync(path, scaling, loc, ct);
    }

    internal static async Task<PreviewPane> OpenAsync(string path, double scaling, ILocalizer loc, CancellationToken ct)
    {
        // Reading the first bytes can wait on a slow disk or a network folder.
        var (kind, format) = await Task.Run(() => (PreviewKinds.Of(path), FormatRegistry.Detect(path)?.Id ?? "txt"), ct);
        // A table that takes longer to read than anybody waits: its beginning as text.
        if (kind == PreviewKind.Sheet && format is "csv" or "tsv" && new FileInfo(path).Length > 30_000_000)
            kind = PreviewKind.Text;
        return kind switch
        {
            PreviewKind.Picture => await PicturePane.OpenAsync(path, scaling, ct),
            PreviewKind.Svg => await PagePane.OpenSvgAsync(path, ct),
            PreviewKind.Pdf => await PagePane.OpenPdfAsync(path, loc, ct),
            PreviewKind.Font => await PagePane.OpenFontAsync(path, loc, ct),
            PreviewKind.Video or PreviewKind.Audio => await MediaPane.OpenAsync(path, Sound(), loc, () => AppHost.Get<WindowService>().ShowMain("engines"), ct),
            PreviewKind.Drawing => await DrawingPane.OpenAsync(path, loc, ct),
            PreviewKind.Model => await ModelPane.OpenAsync(path, loc, ct),
            PreviewKind.Document or PreviewKind.Markdown => await OpenDocumentAsync(path, format, scaling, loc, ct),
            PreviewKind.Sheet => await SheetPane.OpenAsync(path, format, loc, ct),
            PreviewKind.Archive => await ArchivePane.OpenAsync(path, format, loc, ct),
            PreviewKind.Text => await TextPane.OpenAsync(path, loc, ct),
            PreviewKind.Converted => await ConvertedPane.OpenAsync(path, scaling, loc, ct),
            _ => new InfoPane(path, loc),
        };
    }

    private static async Task<PreviewPane> OpenDocumentAsync(string path, string format, double scaling, ILocalizer loc, CancellationToken ct)
    {
        try
        {
            return await PagePane.OpenDocumentAsync(path, format, loc, ct);
        }
        catch (Exception ex) when (format is "doc" or "rtf"
                                   && ex is not (OperationCanceledException or UnauthorizedAccessException
                                       or FileNotFoundException or DirectoryNotFoundException or OutOfMemoryException)
                                   && ex.Message != "preview.protected")
        {
            return await ConvertedPane.OpenAsync(path, scaling, loc, ct);
        }
    }

    private static readonly SoundDevice Speakers =
        new(() => Silent ? null : AppHost.Get<IPlatformServices>().OpenAudioOutput(MediaPlayer.SampleRate), TimeSpan.FromSeconds(8));

    private static PreviewSound Sound()
    {
        var store = AppHost.Get<UserDataStore>();
        return new PreviewSound(
            Speakers,
            Math.Clamp(store.Settings.PreviewVolume, 0, 100) / 100.0,
            volume =>
            {
                store.Settings.PreviewVolume = (int)Math.Round(volume * 100);
                store.SaveSettings();
            });
    }
}
