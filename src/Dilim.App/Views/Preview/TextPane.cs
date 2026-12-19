// The viewer of text, program code and settings: line numbers, colours, selecting and copying. Read only.

using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using Avalonia.Styling;
using AvaloniaEdit;
using AvaloniaEdit.Highlighting;
using AvaloniaEdit.Highlighting.Xshd;
using AvaloniaEdit.Rendering;
using Dilim.Core.Localization;

namespace Dilim.App.Views.Preview;

internal sealed class TextPane : PreviewPane
{
    /// <summary>So much of a file is shown: nobody reads further in a preview, and it opens at once.</summary>
    private const int MostBytes = 4 * 1024 * 1024;

    /// <summary>Longer lines (a minified script) are shown without colours, which would take seconds.</summary>
    private const int LongestColoredLine = 5000;

    private readonly TextEditor _editor;

    private TextPane(string text, string extension, bool cut, string encoding, ILocalizer loc)
    {
        var dark = Application.Current?.ActualThemeVariant == ThemeVariant.Dark;
        Wanted = new Size(980, 820);
        _editor = new TextEditor
        {
            IsReadOnly = true,
            ShowLineNumbers = true,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace"),
            FontSize = 13.5,
            Background = Brushes.Transparent,
            Foreground = new ImmutableSolidColorBrush(dark ? Color.FromRgb(0xDE, 0xDE, 0xDA) : Color.FromRgb(0x24, 0x24, 0x22)),
            LineNumbersForeground = new ImmutableSolidColorBrush(dark ? Color.FromRgb(0x70, 0x70, 0x6C) : Color.FromRgb(0xA4, 0xA4, 0x9E)),
            Padding = new Thickness(10, 8, 0, 8),
            WordWrap = extension is "txt" or "log" or "md" or "srt" or "vtt" or "",
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Options = { EnableHyperlinks = false, EnableEmailHyperlinks = false, HighlightCurrentLine = false, AllowScrollBelowDocument = false },
            Text = text,
        };
        if (LongestLine(text) <= LongestColoredLine && CodeLanguages.Find(extension, text) is { } language)
            _editor.TextArea.TextView.LineTransformers.Add(new Colorizer(language, dark));
        Children.Add(_editor);
        Details = string.Join("  ·  ", new[]
        {
            loc.Format("preview.lines", _editor.LineCount.ToString("N0") + (cut ? "+" : "")), encoding, cut ? loc["preview.only_start"] : "",
        }.Where(p => p.Length > 0));
        Tools = [IconButton("Wrap", loc["preview.wrap"], Wrap, 17)];
        Tools[0].Classes.Set("on", _editor.WordWrap);
    }

    public override IReadOnlyList<Control> Tools { get; }

    internal TextEditor Editor => _editor;

    public static async Task<PreviewPane> OpenAsync(string path, ILocalizer loc, CancellationToken ct)
    {
        var extension = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        if (extension.Length == 0)
            extension = Path.GetFileName(path).TrimStart('.').ToLowerInvariant();
        var (text, cut, encoding) = await Task.Run(() =>
        {
            var (read, shortened, name) = Read(path);
            return (Tidy(read, extension, shortened), shortened, name);
        }, ct);
        ct.ThrowIfCancellationRequested();
        return new TextPane(text, extension, cut, encoding, loc);
    }

    internal static (string Text, bool Cut, string Encoding) Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[(int)Math.Min(stream.Length, MostBytes)];
        var count = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        var cut = stream.Length > count;
        var data = bytes.AsSpan(0, count);
        if (data is [0xFF, 0xFE, ..])
            return (Encoding.Unicode.GetString(data[2..]), cut, "UTF-16");
        if (data is [0xFE, 0xFF, ..])
            return (Encoding.BigEndianUnicode.GetString(data[2..]), cut, "UTF-16");
        if (data is [0xEF, 0xBB, 0xBF, ..])
            data = data[3..];
        // The cut may go through a character: back to where it begins.
        var end = data.Length;
        if (cut)
        {
            while (end > 0 && (data[end - 1] & 0xC0) == 0x80)
                end--;
            if (end > 0 && data[end - 1] >= 0xC0)
                end--;
        }
        try
        {
            return (new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(data[..end]), cut, "UTF-8");
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var page = CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
            var old = Encoding.GetEncoding(page > 1 ? page : 1254);
            return (old.GetString(data), cut, old.WebName);
        }
    }

    /// <summary>JSON written on one line is laid out to be read.</summary>
    private static string Tidy(string text, string extension, bool cut)
    {
        if (!cut && extension is "json" or "geojson" or "webmanifest" or "map" && text.Length < 2_000_000 && text.AsSpan().TrimEnd().Count('\n') < 3)
        {
            try
            {
                var options = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
                return JsonNode.Parse(text)?.ToJsonString(options) ?? text;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
            }
        }
        return text.Contains('\0') ? text.Replace('\0', ' ') : text;
    }

    private static int LongestLine(string text)
    {
        var longest = 0;
        foreach (var line in text.AsSpan().EnumerateLines())
            longest = Math.Max(longest, line.Length);
        return longest;
    }

    private void Wrap()
    {
        _editor.WordWrap = !_editor.WordWrap;
        Tools[0].Classes.Set("on", _editor.WordWrap);
    }

    public override bool HandleKey(Key key, KeyModifiers modifiers)
    {
        var page = Math.Max(40, _editor.ViewportHeight - 40);
        var command = modifiers.HasFlag(KeyModifiers.Control) || modifiers.HasFlag(KeyModifiers.Meta);
        switch (key)
        {
            case Key.Down: Scroll(54); return true;
            case Key.Up: Scroll(-54); return true;
            case Key.PageDown: Scroll(page); return true;
            case Key.PageUp: Scroll(-page); return true;
            case Key.Home: _editor.ScrollToHome(); return true;
            case Key.End: _editor.ScrollToEnd(); return true;
            case Key.C when command: _editor.Copy(); return true;
            case Key.A when command: _editor.SelectAll(); return true;
            case Key.OemPlus or Key.Add when command: Resize(1.1); return true;
            case Key.OemMinus or Key.Subtract when command: Resize(1 / 1.1); return true;
            default: return false;
        }
        void Scroll(double by) => _editor.ScrollToVerticalOffset(Math.Max(0, _editor.VerticalOffset + by));
    }

    private void Resize(double factor) => _editor.FontSize = Math.Clamp(_editor.FontSize * factor, 8, 40);

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            Resize(e.Delta.Y > 0 ? 1.1 : 1 / 1.1);
            e.Handled = true;
        }
        base.OnPointerWheelChanged(e);
    }

    /// <summary>The library's colours are made for white paper: on dark ones each gets lighter.</summary>
    private sealed class Colorizer(IHighlightingDefinition definition, bool dark) : HighlightingColorizer(definition)
    {
        private static readonly Dictionary<Color, IBrush> Lighter = [];

        protected override void ApplyColorToElement(VisualLineElement element, HighlightingColor color)
        {
            base.ApplyColorToElement(element, color);
            if (!dark || element.TextRunProperties.ForegroundBrush is not ISolidColorBrush { Color: var own })
                return;
            if (!Lighter.TryGetValue(own, out var brush))
            {
                var hsl = own.ToHsl();
                Lighter[own] = brush = new ImmutableSolidColorBrush(new HslColor(hsl.A, hsl.H, Math.Min(hsl.S, 0.75), Math.Max(hsl.L, 0.70)).ToRgb());
            }
            element.TextRunProperties.SetForegroundBrush(brush);
        }
    }
}

/// <summary>Which colours a file gets: the editor's own languages, and two general ones of Dilim for all the others.</summary>
internal static class CodeLanguages
{
    private static readonly Dictionary<string, string> Known = Invert(new()
    {
        ["C#"] = "cs csx",
        ["JavaScript"] = "js mjs cjs jsx ts tsx mts cts",
        ["HTML"] = "html htm vue svelte",
        ["CSS"] = "css scss less",
        ["C++"] = "c h cpp cc cxx hpp hxx",
        ["Java"] = "java",
        ["PHP"] = "php",
        ["Python"] = "py pyw pyi",
        ["TSQL"] = "sql",
        ["VB"] = "vb",
        ["PowerShell"] = "ps1 psm1 psd1",
        ["Json"] = "json jsonc geojson webmanifest",
        ["TeX"] = "tex sty cls",
        ["Patch"] = "diff patch",
        ["MarkDown"] = "md",
        ["XML"] = "xml xaml axaml csproj vbproj fsproj props targets slnx resx xsd xsl xslt wsdl plist config kml gpx ghx opml dbk svg",
    });

    /// <summary>Languages with // comments and braces.</summary>
    private static readonly HashSet<string> Braces = [.. ("go rs swift kt kts scala groovy gradle dart zig v proto glsl vert frag hlsl wgsl cl json5 graphql gql m mm "
        + "tf hcl sass astro fs ml jsp ms mcr arch").Split(' ')];

    /// <summary>Scripts and settings with # or ; comments.</summary>
    private static readonly HashSet<string> Hashes = [.. ("yaml yml toml ini cfg conf env properties editorconfig gitignore gitattributes dockerfile makefile mk cmake sh bash zsh "
        + "fish rb pl pm r jl ex exs nim lua bat cmd reg inf iss nsi desktop url lock lisp lsp scm el clj hs erl").Split(' ')];

    private static IHighlightingDefinition? _braces, _hashes;

    public static IHighlightingDefinition? Find(string extension, string text)
    {
        if (Known.TryGetValue(extension, out var name))
            return HighlightingManager.Instance.GetDefinition(name);
        if (Braces.Contains(extension))
            return _braces ??= Load("Braces");
        if (Hashes.Contains(extension))
            return _hashes ??= Load("Hashes");
        // Without a telling extension the first characters may say it.
        var start = text.AsSpan(0, Math.Min(text.Length, 200)).TrimStart();
        return start.StartsWith("<?xml") ? HighlightingManager.Instance.GetDefinition("XML") : start.StartsWith("#!") ? _hashes ??= Load("Hashes") : null;
    }

    private static Dictionary<string, string> Invert(Dictionary<string, string> languages) =>
        languages.SelectMany(l => l.Value.Split(' ').Select(extension => (extension, l.Key))).ToDictionary(p => p.extension, p => p.Key);

    private static IHighlightingDefinition Load(string name)
    {
        using var stream = AssetLoader.Open(new Uri($"avares://Dilim/Assets/languages/{name}.xshd"));
        using var reader = XmlReader.Create(stream);
        return HighlightingLoader.Load(reader, HighlightingManager.Instance);
    }
}
