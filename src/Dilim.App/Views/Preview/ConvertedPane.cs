// Files without a viewer of their own (.doc, .ppt, .odt, .rtf, CorelDRAW, Visio…): one of the installed engines turns
// them into a PDF or a picture in a scratch folder, and that is shown.

using Dilim.App.Services;
using Dilim.Core.Conversion;
using Dilim.Core.Formats;
using Dilim.Core.Localization;
using Dilim.Core.Presets;
using Dilim.Engines.Preview;

namespace Dilim.App.Views.Preview;

internal static class ConvertedPane
{
    /// <summary>Best first: pages stay sharp in a PDF; a document can also be laid out by Dilim itself.</summary>
    private static readonly string[] Targets = ["pdf", "docx", "pptx", "xlsx", "svg", "png"];

    public static async Task<PreviewPane> OpenAsync(string path, double scaling, ILocalizer loc, CancellationToken ct)
    {
        // Asking the engines whether they are there starts programs the first time: never on the window's thread.
        var (format, direct, route) = await Task.Run(() =>
        {
            if (FormatRegistry.Detect(path)?.Id is not { } id)
                return ("", false, null);
            if (DocumentPages.ReadsWithPandoc(id))
                return (id, true, null);
            var planner = AppHost.Get<ConverterCatalog>().CreatePlanner();
            return (id, false, Targets.Select(to => planner.Plan(id, to)).OfType<Route>().OrderBy(r => r.Cost + (r.Steps[^1].To == "pdf" ? 0 : 5)).FirstOrDefault());
        }, ct);
        if (direct)
            return await PagePane.OpenDocumentAsync(path, format, loc, ct);
        if (route is null)
        {
            // Nothing installed can read it: say what would help instead of nothing at all.
            return new InfoPane(path, loc, loc["preview.needs_engine"], loc["preview.get_engine"], () => AppHost.Get<WindowService>().ShowMain("engines"));
        }
        var folder = Path.Combine(Path.GetTempPath(), "dilim-preview", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var input = path;
            for (var i = 0; i < route.Steps.Count; i++)
            {
                var step = route.Steps[i];
                var work = Directory.CreateDirectory(Path.Combine(folder, "work" + i)).FullName;
                var output = Directory.CreateDirectory(Path.Combine(folder, "out" + i)).FullName;
                var made = await Task.Run(() => step.Converter.ConvertAsync(new ConversionStep(input, step.From, step.To, new Preset { TargetFormat = step.To },
                    new Into(output, Path.GetFileNameWithoutExtension(path)), work), null, ct), ct);
                input = made.FirstOrDefault(File.Exists) ?? throw new InvalidDataException("The engine wrote nothing.");
            }
            var pane = await PreviewFactory.OpenAsync(input, scaling, loc, ct);
            return new Owner(pane, folder);
        }
        catch
        {
            Remove(folder);
            throw;
        }
    }

    private sealed class Into(string folder, string name) : IOutputAllocator
    {
        private int _count;

        public string Allocate(string extension, string? suffix = null)
        {
            var number = Interlocked.Increment(ref _count);
            return Path.Combine(folder, name + suffix + (number > 1 ? $"_{number}" : "") + (extension.Length > 0 ? "." + extension : ""));
        }
    }

    /// <summary>The viewer of the result, and the folder that goes when it goes.</summary>
    private sealed class Owner : PreviewPane
    {
        private readonly PreviewPane _inner;
        private readonly string _folder;

        public Owner(PreviewPane inner, string folder)
        {
            (_inner, _folder) = (inner, folder);
            (Wanted, KeepsProportions, Details) = (inner.Wanted, inner.KeepsProportions, inner.Details);
            inner.DetailsChanged += () => Details = inner.Details;
            Children.Add(inner);
        }

        public override IReadOnlyList<Avalonia.Controls.Control> Tools => _inner.Tools;
        internal override Task Settled => _inner.Settled;
        public override bool HandleKey(Avalonia.Input.Key key, Avalonia.Input.KeyModifiers modifiers) => _inner.HandleKey(key, modifiers);

        public override void Dispose()
        {
            Children.Clear();
            _inner.Dispose();
            Remove(_folder);
            base.Dispose();
        }
    }

    private static void Remove(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
