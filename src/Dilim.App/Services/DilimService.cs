using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Dilim.App.ViewModels;
using Dilim.App.Views;
using Dilim.Core.Formats;
using Dilim.Core.Localization;
using Dilim.Core.Presets;
using Dilim.Core.Profiles;
using Dilim.Core.Settings;
using Dilim.Core.Shelf;
using Dilim.Engines.Tools;

namespace Dilim.App.Services;

/// <summary>Dispatches the tools and file actions used by both the catalogue and the desktop pie.</summary>
public sealed class DilimService(ILocalizer loc, WindowService windows, ConversionService conversions, UserDataStore store)
{
    private ShelfWindow? _shelf;
    private ShelfList? _shelfList;

    /// <summary>The shelf's references, kept next to the settings so they survive a restart.</summary>
    public ShelfList Shelf => _shelfList ??= new ShelfList(store.Directory);

    /// <summary>What a conversion or a tool saved goes on the shelf when the user wants that (Settings → General).</summary>
    public void OfferResults(IReadOnlyList<string> outputs)
    {
        if (!store.Settings.AddResultsToShelf || outputs.Count == 0) return;
        Shelf.Add(outputs.Where(o => File.Exists(o) || Directory.Exists(o)));
    }

    /// <summary>Runs one of the user's own slices on the files. A failure is said in a message, never thrown.</summary>
    private void RunCustom(string id, IReadOnlyList<string> files)
    {
        var action = store.Settings.CustomActions.FirstOrDefault(a => a.ToolId == id);
        if (action is null) return;
        try
        {
            var start = action.Kind switch
            {
                CustomActionKind.OpenUrl => new ProcessStartInfo(CustomAction.Expand(action.Target, files, url: true)) { UseShellExecute = true },
                CustomActionKind.OpenWith => new ProcessStartInfo(action.Target, CustomAction.Expand("{files}", files)) { UseShellExecute = true },
                _ => new ProcessStartInfo(action.Target, CustomAction.Expand(action.Arguments, files))
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(files[0]) ?? "",
                },
            };
            Process.Start(start);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            _ = windows.MessageAsync(windows.Main is { IsVisible: true } main ? main : null, loc.Format("tool.custom.failed", action.Name, ex.Message));
        }
    }

    /// <summary>Shows the shelf, adding <paramref name="files"/> to it first.</summary>
    public void ShowShelf(IReadOnlyList<string>? files = null)
    {
        _shelf ??= new ShelfWindow(loc, Shelf);
        if (files is { Count: > 0 }) _shelf.Add(files);
        _shelf.Show();
        _shelf.Activate();
    }

    /// <summary>Upgrade only the untouched two-gesture defaults. Custom bindings remain intact.</summary>
    public static void EnsureGestures(UserDataStore store)
    {
        if (store.Settings.DilimGesturesInitialized) return;
        var gestures = store.Settings.Triggers;
        var defaults = TriggerGesture.Defaults();
        bool Equivalent(TriggerGesture a, TriggerGesture b) => a.Menu == PieMode.Convert && a.Enabled &&
            a.Kind == b.Kind && a.Modifiers == b.Modifiers && a.Button == b.Button && a.Key == b.Key && a.Scope == b.Scope;
        if (gestures.Count == defaults.Count && gestures.Zip(defaults).All(pair => Equivalent(pair.First, pair.Second)))
            store.Settings.Triggers = CreateGestures();
        store.Settings.DilimGesturesInitialized = true;
        store.SaveSettings();
    }

    /// <summary>
    /// Once: settings that still have 0.2's defaults (no start with Windows, ask on close) get the new ones, so the
    /// shortcuts work after a restart. A fresh install's Setup choice is applied after this and still wins.
    /// </summary>
    public static void EnsureBackgroundDefaults(UserDataStore store)
    {
        if (store.Settings.BackgroundDefaultsApplied) return;
        if (!store.Settings.StartWithSystem) store.Settings.StartWithSystem = true;
        if (store.Settings.CloseAction == CloseAction.Ask) store.Settings.CloseAction = CloseAction.Tray;
        store.Settings.BackgroundDefaultsApplied = true;
        store.SaveSettings();
    }

    public static List<TriggerGesture> CreateGestures()
    {
        var result = new List<TriggerGesture>();
        foreach (var (mode, modifier, key) in new[] { (PieMode.Convert, ModifierKeys.Shift, "Space"), (PieMode.Tools, ModifierKeys.Ctrl, "T"), (PieMode.Actions, ModifierKeys.Alt, "A") })
        {
            result.Add(new TriggerGesture { Menu = mode, Kind = TriggerKind.Drag, Modifiers = modifier });
            result.Add(new TriggerGesture { Menu = mode, Kind = TriggerKind.KeyChord, Modifiers = ModifierKeys.Ctrl | ModifierKeys.Alt, Key = key, Button = TriggerMouseButton.None });
        }
        return result;
    }

    /// <summary>
    /// A conversion preset that opens a tool's window from the donut instead of converting right away: "Compress PDF"
    /// opens the PDF size reducer (the command line still converts with it).
    /// </summary>
    public static string? OpensTool(Preset preset) => preset.Id == "compress-pdf" ? "compress" : null;

    public void Show(string id, IReadOnlyList<string> files)
    {
        if (files.Count == 0) return;
        if (id.StartsWith(CustomAction.ToolPrefix, StringComparison.Ordinal))
        {
            RunCustom(id, files);
            return;
        }
        if (id == "cropImage")
        {
            windows.ShowCropOverlay(files, store.FindPreset("tool-crop")!.Clone());
            return;
        }
        if (id == "float")
        {
            ShowShelf(files);
            return;
        }
        if (id == "preview")
        {
            AppHost.Get<PreviewService>().Show(files);
            return;
        }
        if (id == "compress" && files.All(f => Path.GetExtension(f).Equals(".pdf", StringComparison.OrdinalIgnoreCase)))
        {
            var shrink = new Views.Tools.PdfShrinkTool(files, loc);
            shrink.Show();
            shrink.Activate();
            return;
        }
        if (NewToolWindow(id, files) is { } toolWindow)
        {
            toolWindow.Show();
            toolWindow.Activate();
            return;
        }
        if (id == "organizePDF")
        {
            var organize = new Views.Tools.PdfOrganizeTool(files.Where(f => Path.GetExtension(f).Equals(".pdf", StringComparison.OrdinalIgnoreCase)).ToArray() is { Length: > 0 } pdfs ? pdfs : files, loc);
            organize.Show();
            organize.Activate();
            return;
        }
        if (id is "mergePDF" or "joinVideos")
        {
            var merge = new Views.Tools.MergeTool(id, files, loc, RunAsync);
            merge.Show();
            merge.Activate();
            return;
        }
        var tool = new Views.Tools.QuickTool(id, files, loc, RunAsync);
        tool.Show();
        tool.Activate();
    }

    /// <summary>The window of a tool with its own editor, or null for the quick ones (<see cref="Views.Tools.QuickTool"/>).</summary>
    private Window? NewToolWindow(string id, IReadOnlyList<string> files) => id switch
    {
        "changeVideoSpeed" => new Views.Tools.VideoSpeedTool(files, loc, RunAsync),
        "videoSnapshots" => new Views.Tools.VideoFramesTool(files, loc, RunAsync),
        "cropVideo" => new Views.Tools.CropVideoTool(files, loc, RunAsync),
        "trimVideo" => new Views.Tools.TrimVideoTool(files, loc, RunAsync),
        "splitVideo" => new Views.Tools.SplitVideoTool(files, loc, RunAsync),
        "trimAudio" => new Views.Tools.TrimAudioTool(files, loc, RunAsync),
        "audioChannels" => new Views.Tools.AudioChannelsTool(files, loc, RunAsync),
        "normalizeAudio" => new Views.Tools.NormalizeTool(files, loc, RunAsync),
        "audioToVideo" => new Views.Tools.VisualizerTool(files, loc, RunAsync),
        "redactAudio" => new Views.Tools.BleepTool(files, loc, RunAsync),
        "redactImage" => new Views.Tools.RedactPhotoTool(files, loc, RunAsync),
        "redactVideo" => new Views.Tools.RedactVideoTool(files, loc, RunAsync),
        "createCollage" => new Views.Tools.CollageTool(files, loc),
        "compareImages" => new Views.Tools.CompareTool(files, loc),
        "permitSheets" => new Views.Tools.PermitSheetsTool(files, loc),
        "removeMetadata" => new Views.Tools.MetadataTool(files, loc),
        "annotateImage" => new Views.Tools.AnnotateTool(files, loc),
        "editImage" => new Views.Tools.EditPhotoTool(files, loc),
        "compress" when !files.All(f => Path.GetExtension(f).Equals(".pdf", StringComparison.OrdinalIgnoreCase)) => new Views.Tools.CompressTool(files, loc),
        _ => null,
    };

    public JobViewModel? StartConversion(string id, IReadOnlyList<string> files, ToolRequest? request = null)
    {
        var formats = ProfileSelector.DetectFormats(files);
        var category = formats.FirstOrDefault()?.Category;
        string? presetId = id switch
        {
            "splitPDF" => "pdf-split",
            "mergePDF" => "merge-pdf",
            "createPDF" => "to-pdf",
            "extractArchive" => "extract",
            _ => null,
        };
        Preset? preset = presetId is not null ? store.FindPreset(presetId)?.Clone() : null;
        if (id == "compress" && category is FormatCategory.Image or FormatCategory.Pdf or FormatCategory.Video or FormatCategory.Audio)
            preset = CompressionPreset(category.Value, request ?? new ToolRequest());
        if (id == "removeMetadata" && category is not (FormatCategory.Video or FormatCategory.Audio))
        {
            // PDF metadata uses a fresh PDF container in ToolEngine. Images use the normal engine/queue.
            if (id == "removeMetadata" && category == FormatCategory.Pdf) return null;
            preset = new Preset { TargetFormat = BuiltInData.SameAsSource };
            if (category == FormatCategory.Image)
            {
                preset.Image.KeepMetadata = false; preset.Image.KeepColorProfile = false;
            }
            else if (category == FormatCategory.Pdf) preset.Pdf.Compression = PdfCompression.Ebook;
            else throw new InvalidOperationException(loc["tool.error.unsupported"]);
        }
        if (preset is null) return null;
        preset.Name = loc["tool." + id];
        preset.Output.Location = OutputLocation.Subfolder;
        preset.Output.SubfolderName = "Dilim";
        preset.Output.Conflict = ConflictPolicy.Rename;
        return conversions.Start(files, preset);
    }

    internal static Preset CompressionPreset(FormatCategory category, ToolRequest request)
    {
        request.Validate("compress");
        var preset = new Preset { TargetFormat = BuiltInData.SameAsSource };
        switch (category)
        {
            case FormatCategory.Image:
                preset.TargetFormat = request.ImageFormat;
                preset.Image.Quality = request.Quality;
                preset.Image.Resize = request.ResizePercent == 100 ? ResizeMode.None : ResizeMode.Percent;
                preset.Image.ResizePercent = request.ResizePercent;
                break;
            case FormatCategory.Pdf:
                preset.Pdf.Compression = PdfCompression.Ebook;
                preset.Pdf.CompressionDpi = request.PdfDpi;
                preset.Pdf.CompressionQuality = request.PdfQuality;
                break;
            case FormatCategory.Video:
                preset.TargetFormat = "mp4";
                preset.Media.Quality = MediaQuality.Small;
                preset.Media.Crf = request.VideoCrf;
                preset.Media.MaxHeight = request.VideoHeight;
                preset.Media.FrameRate = request.VideoFrameRate;
                preset.Media.VideoCodec = request.VideoCodec;
                preset.Media.AudioBitrateKbps = request.AudioBitrateKbps;
                break;
            case FormatCategory.Audio:
                preset.TargetFormat = "m4a";
                preset.Media.Quality = MediaQuality.Small;
                preset.Media.AudioBitrateKbps = request.AudioBitrateKbps;
                break;
            default: throw new ArgumentException("tool.error.unsupported");
        }
        return preset;
    }

    private async Task<IReadOnlyList<string>> RunAsync(string id, IReadOnlyList<string> files, ToolRequest request,
        Window owner, IProgress<double> progress, CancellationToken ct)
    {
        if (files.Any(f => !File.Exists(f) && !Directory.Exists(f))) throw new FileNotFoundException(loc["tool.error.missing"]);
        if (DilimTools.Actions.Contains(id))
        {
            await FileActionAsync(id, files, owner, ct);
            return [];
        }
        if (StartConversion(id, files, request) is { } job)
        {
            using var registration = ct.Register(() => job.Job.Cancel());
            while (job.Job.State is Dilim.Core.Conversion.JobState.Queued or Dilim.Core.Conversion.JobState.Running)
            {
                ct.ThrowIfCancellationRequested();
                progress.Report(job.Job.Progress);
                await Task.Delay(100, ct);
            }
            if (job.Job.State != Dilim.Core.Conversion.JobState.Completed) throw new InvalidOperationException(job.ErrorDetails ?? job.Status);
            return job.Job.Outputs.ToArray();
        }
        // A private, new folder avoids overwriting any existing output. Concurrent operations get distinct paths.
        var root = Path.Combine(Path.GetDirectoryName(files[0])!, "Dilim");
        var directory = Path.Combine(root, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var outputs = await ToolEngine.RunAsync(id, files, request, directory, progress, ct);
            store.AddHistory(new Dilim.Core.History.HistoryEntry
            {
                JobId = Guid.NewGuid().ToString("N")[..10],
                FinishedAt = DateTime.Now,
                PresetId = "dilim-" + id,
                PresetName = loc["tool." + id],
                State = Dilim.Core.Conversion.JobState.Completed,
                Sources = [.. files],
                Outputs = [.. outputs],
            });
            Avalonia.Threading.Dispatcher.UIThread.Post(() => OfferResults(outputs));
            return outputs;
        }
        catch
        {
            // Only an empty directory created for this operation can be removed.
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
            throw;
        }
    }

    private async Task FileActionAsync(string id, IReadOnlyList<string> files, Window owner, CancellationToken ct)
    {
        var clipboard = owner.Clipboard ?? throw new InvalidOperationException(loc["tool.error.clipboard"]);
        switch (id)
        {
            case "copyPath":
                var text = new DataTransfer(); text.Add(DataTransferItem.CreateText(string.Join(Environment.NewLine, files)));
                await clipboard.SetDataAsync(text); break;
            case "copy":
                var data = new DataTransfer();
                foreach (var path in files)
                {
                    IStorageItem? item = Directory.Exists(path) ? await owner.StorageProvider.TryGetFolderFromPathAsync(path)
                        : await owner.StorageProvider.TryGetFileFromPathAsync(path);
                    if (item is null) throw new FileNotFoundException(path);
                    data.Add(DataTransferItem.CreateFile(item));
                }
                await clipboard.SetDataAsync(data);
                break;
            case "move":
                var picked = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = loc["tool.move.destination"], AllowMultiple = false });
                if (picked.Count == 0) throw new OperationCanceledException();
                var destination = picked[0].TryGetLocalPath() ?? throw new InvalidOperationException(loc["tool.error.local"]);
                await Task.Run(() => MoveFiles(files, destination, ct), ct);
                break;
            case "terminal":
                var folder = Directory.Exists(files[0]) ? files[0] : Path.GetDirectoryName(files[0])!;
                var terminal = new ProcessStartInfo(OperatingSystem.IsWindows() ? "wt.exe" : OperatingSystem.IsMacOS() ? "open" : "x-terminal-emulator") { UseShellExecute = true, WorkingDirectory = folder };
                foreach (var arg in OperatingSystem.IsWindows() ? new[] { "-d", folder } : OperatingSystem.IsMacOS() ? new[] { "-a", "Terminal", folder } : Array.Empty<string>()) terminal.ArgumentList.Add(arg);
                Process.Start(terminal);
                break;
            case "share":
                if (!OperatingSystem.IsWindows()) throw new InvalidOperationException(loc["tool.error.windows"]);
                if (files.Any(Directory.Exists)) throw new InvalidOperationException(loc["tool.hint.share"]);
                var helper = Path.Combine(AppContext.BaseDirectory, "share", "Dilim.Share.exe");
                if (!File.Exists(helper)) throw new InvalidOperationException(loc["tool.error.share"]);
                var share = new ProcessStartInfo(helper) { UseShellExecute = false };
                foreach (var path in files) share.ArgumentList.Add(path);
                Process.Start(share);
                break;
            default: throw new ArgumentException(loc["tool.error.unsupported"]);
        }
    }

    internal static void MoveFiles(IReadOnlyList<string> sources, string destination, CancellationToken ct)
    {
        var root = Path.GetFullPath(destination);
        // Preflight the whole selection before moving even one item. Never merge/replace directories or files.
        var moves = sources.Select(source => (Source: Path.GetFullPath(source), Target: Path.Combine(root, Path.GetFileName(Path.TrimEndingDirectorySeparator(source))))).ToArray();
        if (moves.Select(m => m.Target).Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).Count() != moves.Length) throw new IOException("tool.error.conflict");
        foreach (var (source, target) in moves)
        {
            if (File.Exists(target) || Directory.Exists(target)) throw new IOException("tool.error.conflict");
            if (Directory.Exists(source) && (root.Equals(source, StringComparison.OrdinalIgnoreCase) || root.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("tool.error.destination");
        }
        foreach (var (source, target) in moves)
        {
            ct.ThrowIfCancellationRequested();
            if (Directory.Exists(source)) Directory.Move(source, target);
            else File.Move(source, target, overwrite: false);
        }
    }

    public void ShowGuide()
    {
        var guide = new Views.Tools.GuideWindow(loc);
        guide.Show();
        guide.Activate();
    }
}
