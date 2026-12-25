// Makes a PDF/A-2b file (ISO 19005-2, level B) from one page of a PDF: the archive form the Turkish regulation on
// digital building projects asks for.
//
// The drawing stays what it is: lines, text and pictures are copied, never redrawn or turned into a picture. Dilim
// walks through everything the page draws (its instructions, and the forms, patterns, pictures, fonts and colours
// they use), copies only that, and changes what PDF/A doesn't allow where the change can't be seen: colours without a
// profile get one, layers stay as they are but are all listed, comments drawn on the page become part of it. When
// something can't be put right without changing the drawing (a font that isn't in the file), there is no file but
// the reason.

using System.Globalization;
using System.Text;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;

namespace Dilim.Engines.Pdf.PdfA;

/// <summary>Why a page can't become PDF/A.</summary>
public enum PdfAProblemKind
{
    /// <summary>A font used by the drawing isn't in the file (Detail: its name).</summary>
    FontMissing,

    /// <summary>A font in the file is damaged or lacks characters the drawing uses (Detail: its name).</summary>
    FontUnusable,

    /// <summary>The page is smaller or larger than PDF/A allows (3 to 14 400 points a side).</summary>
    PageSize,

    /// <summary>A part of the page is damaged.</summary>
    Damaged,

    /// <summary>The page uses something Dilim can't bring into PDF/A (Detail: what).</summary>
    Unsupported,
}

/// <summary>A reason a page can't become PDF/A.</summary>
public sealed record PdfAProblem(PdfAProblemKind Kind, string Detail = "");

/// <param name="File">The PDF/A file, or null when there are problems.</param>
/// <param name="AddedFonts">Fonts the PDF only names: the ones installed in Windows were put into the file.</param>
internal sealed record PdfASheetFile(byte[]? File, IReadOnlyList<PdfAProblem> Problems, IReadOnlyList<string> AddedFonts);

internal sealed partial class PdfASheet
{
    /// <summary>Saved graphics states inside each other at most (ISO 19005-2, 6.1.13).</summary>
    private const int MaxNesting = 28;

    private const double SmallestSide = 3, LargestSide = 14400;

    private readonly PdfDocument _source;
    private readonly PdfDictionary _page;
    private readonly PdfInstalledFonts _installed;
    private readonly CancellationToken _cancellation;
    private readonly Dictionary<PdfObject, PdfNode> _changed = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<PdfAProblem> _problems = [];

    /// <summary>Forms being walked through: one that draws itself would never end.</summary>
    private readonly HashSet<PdfDictionary> _open = new(ReferenceEqualityComparer.Instance);

    private PdfASheet(PdfDocument source, int page, PdfInstalledFonts installed, CancellationToken cancellation)
    {
        _source = source;
        _page = source.Pages[page];
        _installed = installed;
        _cancellation = cancellation;
    }

    /// <summary>The page as a PDF/A-2b file, or null with the reasons why it can't be one.</summary>
    /// <param name="source">Opened for import; it isn't changed and can be used for the next page.</param>
    public static PdfASheetFile Make(PdfDocument source, int page, PdfAInfo info, PdfInstalledFonts installed, CancellationToken cancellation)
    {
        var sheet = new PdfASheet(source, page, installed, cancellation);
        byte[]? file = null;
        try
        {
            file = sheet.Build(info);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or FormatException or OverflowException or ArgumentException or NotSupportedException)
        {
            sheet._problems.Add(new(PdfAProblemKind.Damaged));
        }
        return sheet._problems.Count == 0 ? new(file, [], [.. sheet._addedFonts])
            : new(null, [.. sheet._problems.OrderBy(p => p.Kind).ThenBy(p => p.Detail, StringComparer.Ordinal)], []);
    }

    private void Problem(PdfAProblemKind kind, string detail = "") => _problems.Add(new(kind, detail));

    private byte[]? Build(PdfAInfo info)
    {
        var pages = new PdfNode { Indirect = true };
        var page = new PdfNode { Indirect = true };
        page["/Type"] = PdfNode.Name("/Page");
        page["/Parent"] = pages;
        Boxes(page);
        foreach (var key in new[] { "/Rotate", "/UserUnit", "/VP" })
            page[key] = _page.Elements[key];
        if (_page.Dict("/Group") is { } group)
            page["/Group"] = Group(group);

        var streams = ContentStreams();
        var data = Joined(streams);
        var scope = new Scope(_page.Dict("/Resources"));
        var walked = Walk(data, scope, default);
        var comments = Comments(scope);
        page["/Contents"] = comments.Length == 0
            ? walked.Edited is null ? streams.Select(s => (object?)s).ToArray() : new PdfNode { Data = walked.Edited }
            : new object?[]
            {
                new PdfNode { Data = "q"u8.ToArray() },
                new PdfNode { Data = walked.Edited ?? data },
                new PdfNode { Data = Encoding.ASCII.GetBytes("\nQ" + string.Concat(Enumerable.Repeat("\nQ", walked.Open)) + comments) },
            };
        page["/Resources"] = Resources(scope);
        FinishFonts();
        if (_problems.Count > 0)
            return null;

        pages["/Type"] = PdfNode.Name("/Pages");
        pages["/Kids"] = new object?[] { page };
        pages["/Count"] = 1;

        var metadata = new PdfNode { Data = PdfAProfiles.Xmp(info) };
        metadata["/Type"] = PdfNode.Name("/Metadata");
        metadata["/Subtype"] = PdfNode.Name("/XML");
        var profile = new PdfNode { Data = PdfAProfiles.Srgb };
        profile["/N"] = 3;
        var intent = new PdfNode();
        intent["/Type"] = PdfNode.Name("/OutputIntent");
        intent["/S"] = PdfNode.Name("/GTS_PDFA1");
        intent["/OutputConditionIdentifier"] = "sRGB IEC61966-2.1";
        intent["/Info"] = "sRGB IEC61966-2.1";
        intent["/RegistryName"] = "http://www.color.org";
        intent["/DestOutputProfile"] = profile;

        var root = new PdfNode { Indirect = true };
        root["/Type"] = PdfNode.Name("/Catalog");
        root["/Pages"] = pages;
        root["/Metadata"] = metadata;
        root["/OutputIntents"] = new object?[] { intent };
        root["/OCProperties"] = LayerSettings();
        return new PdfFileWriter(_changed).Write(root, PdfAProfiles.Information(info));
    }

    // ───────── The page ─────────

    private void Boxes(PdfNode page)
    {
        foreach (var key in new[] { "/MediaBox", "/CropBox", "/BleedBox", "/TrimBox", "/ArtBox" })
        {
            if (_page.Elements[key] is not { } item)
                continue;
            var box = PdfCompressor.Resolve(item) switch
            {
                PdfRectangle r => (r.X1, r.Y1, r.X2, r.Y2),
                PdfArray { Elements.Count: >= 4 } a => (a.NumberAt(0) ?? 0, a.NumberAt(1) ?? 0, a.NumberAt(2) ?? 0, a.NumberAt(3) ?? 0),
                _ => default,
            };
            var (width, height) = (Math.Abs(box.Item3 - box.Item1), Math.Abs(box.Item4 - box.Item2));
            if (width is >= SmallestSide and <= LargestSide && height is >= SmallestSide and <= LargestSide)
                page[key] = new object?[] { Math.Min(box.Item1, box.Item3), Math.Min(box.Item2, box.Item4), Math.Max(box.Item1, box.Item3), Math.Max(box.Item2, box.Item4) };
            else if (key == "/MediaBox")
                Problem(PdfAProblemKind.PageSize);
        }
        if (page["/MediaBox"] is null)
            Problem(PdfAProblemKind.PageSize);
    }

    private List<PdfDictionary> ContentStreams() => _page.Get("/Contents") switch
    {
        PdfDictionary { Stream: not null } single => [single],
        PdfArray several => [.. Enumerable.Range(0, several.Elements.Count).Select(several.At).OfType<PdfDictionary>().Where(d => d.Stream is not null)],
        _ => [],
    };

    /// <summary>The instructions of the page as one: an operator may have its operands in the stream before.</summary>
    private static byte[] Joined(List<PdfDictionary> streams)
    {
        if (streams.Count == 1)
            return PdfStreamData.Plain(streams[0]);
        var all = new MemoryStream();
        foreach (var stream in streams)
        {
            all.Write(PdfStreamData.Plain(stream));
            all.WriteByte((byte)'\n');
        }
        return all.ToArray();
    }

    /// <summary>
    /// Draws comments and form fields into the page, as they show: PDF/A allows only comments of certain kinds and
    /// with certain settings, and a sheet handed in shouldn't have loose parts. Notes, links and comments without a
    /// picture of their own (AutoCAD keeps the text of its line fonts in such) aren't visible parts of the drawing.
    /// </summary>
    private string Comments(Scope scope)
    {
        var text = new StringBuilder();
        if (_page.Array("/Annots") is not { } comments)
            return "";
        for (var i = 0; i < comments.Elements.Count; i++)
        {
            if (comments.At(i) is not PdfDictionary comment
                || comment.NameOf("/Subtype") is "/Popup" or "/Text" or "/Link" or "/FileAttachment" or "/Sound" or "/Movie"
                || ((int)(comment.NumberOf("/F") ?? 0) & (2 | 32)) != 0 // hidden, or not on the screen
                || comment.Dict("/AP") is not { } appearances
                || comment.Array("/Rect") is not { Elements.Count: 4 } rect)
                continue;
            var look = appearances.Dict("/N");
            if (look is { Stream: null })
                look = comment.NameOf("/AS") is { } state ? look.Dict(state) : null;
            if (look?.Stream is null || look.Array("/BBox") is not { Elements.Count: 4 } bounds)
                continue;

            // ISO 32000-1, 12.5.5: the box of the turned picture is fitted into the comment's rectangle.
            var m = look.Array("/Matrix") is { Elements.Count: 6 } matrix
                ? Enumerable.Range(0, 6).Select(n => matrix.NumberAt(n) ?? 0).ToArray() : [1, 0, 0, 1, 0, 0];
            var corners = (from x in new[] { bounds.NumberAt(0) ?? 0, bounds.NumberAt(2) ?? 0 }
                           from y in new[] { bounds.NumberAt(1) ?? 0, bounds.NumberAt(3) ?? 0 }
                           select (X: m[0] * x + m[2] * y + m[4], Y: m[1] * x + m[3] * y + m[5])).ToList();
            var (left, bottom) = (corners.Min(c => c.X), corners.Min(c => c.Y));
            var (width, height) = (corners.Max(c => c.X) - left, corners.Max(c => c.Y) - bottom);
            double x1 = rect.NumberAt(0) ?? 0, y1 = rect.NumberAt(1) ?? 0, x2 = rect.NumberAt(2) ?? 0, y2 = rect.NumberAt(3) ?? 0;
            if (width <= 0 || height <= 0 || x1 == x2 || y1 == y2)
                continue;
            var (scaleX, scaleY) = (Math.Abs(x2 - x1) / width, Math.Abs(y2 - y1) / height);

            Form(look, null, default);
            var name = scope.Add("/XObject", "/DlmComment", look);
            var layer = comment.Get("/OC") is PdfDictionary oc && Layer(oc) ? scope.Add("/Properties", "/DlmLayer", oc) : null;
            if (layer is not null)
                text.Append(CultureInfo.InvariantCulture, $"\n/OC {layer} BDC");
            text.Append(CultureInfo.InvariantCulture, $"\nq {PdfItems.Text(scaleX)} 0 0 {PdfItems.Text(scaleY)} ")
                .Append(CultureInfo.InvariantCulture, $"{PdfItems.Text(Math.Min(x1, x2) - left * scaleX)} {PdfItems.Text(Math.Min(y1, y2) - bottom * scaleY)} cm {name} Do Q");
            if (layer is not null)
                text.Append("\nEMC");
        }
        return text.ToString();
    }

    // ───────── Layers ─────────

    private readonly HashSet<PdfDictionary> _layers = new(ReferenceEqualityComparer.Instance);

    /// <summary>Remembers the layers something belongs to; false when it isn't a layer.</summary>
    private bool Layer(PdfItem? item)
    {
        if (PdfCompressor.Resolve(item) is not PdfDictionary layer)
            return false;
        if (layer.NameOf("/Type") == "/OCG")
        {
            _layers.Add(layer);
            return true;
        }
        if (layer.NameOf("/Type") != "/OCMD")
            return false;
        Members(layer.Get("/OCGs"), 0);
        Members(layer.Get("/VE"), 0);
        return true;

        void Members(PdfItem? item, int depth)
        {
            if (item is PdfDictionary single)
                _layers.Add(single);
            else if (item is PdfArray several && depth < 16)
                for (var i = 0; i < several.Elements.Count; i++)
                    Members(several.At(i), depth + 1);
        }
    }

    /// <summary>
    /// The layer settings of the new file: the layers the sheet uses, shown or hidden as they are in the source. PDF/A
    /// wants every layer in the list users see, a name for the settings, and no automatic switching.
    /// </summary>
    private PdfNode? LayerSettings()
    {
        if (_layers.Count == 0)
            return null;
        var source = _source.Internals.Catalog.Dict("/OCProperties")?.Dict("/D");
        var off = Listed(source?.Array("/OFF"));
        var on = Listed(source?.Array("/ON"));
        var hiddenUnlessOn = source?.NameOf("/BaseState") == "/OFF";
        var settings = new PdfNode();
        settings["/Name"] = "Dilim";
        var shown = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        var order = Ordered(source?.Array("/Order"), 0);
        order.AddRange(_layers.Where(l => !shown.Contains(l)));
        settings["/Order"] = order.ToArray();
        settings["/OFF"] = _layers.Where(l => off.Contains(l) || hiddenUnlessOn && !on.Contains(l)).Select(l => (object?)l).ToArray();
        if (source?.Array("/Locked") is { } locked)
            settings["/Locked"] = Listed(locked).Where(_layers.Contains).Select(l => (object?)l).ToArray();
        var layers = new PdfNode();
        layers["/OCGs"] = _layers.Select(l => (object?)l).ToArray();
        layers["/D"] = settings;
        return layers;

        static HashSet<PdfDictionary> Listed(PdfArray? array) => new(
            array is null ? [] : Enumerable.Range(0, array.Elements.Count).Select(array.At).OfType<PdfDictionary>(), ReferenceEqualityComparer.Instance);

        // The source's order with its groups and labels, without the layers of other sheets.
        List<object?> Ordered(PdfArray? array, int depth)
        {
            var result = new List<object?>();
            for (var i = 0; array is not null && depth < 16 && i < array.Elements.Count; i++)
            {
                switch (array.At(i))
                {
                    case PdfDictionary layer when _layers.Contains(layer) && shown.Add(layer):
                        result.Add(layer);
                        break;
                    case PdfArray group:
                        var inner = Ordered(group, depth + 1);
                        if (inner.Any(v => v is not (PdfString or PdfStringObject)))
                            result.Add(inner.ToArray());
                        break;
                    case PdfItem label and (PdfString or PdfStringObject) when i == 0 && depth > 0:
                        result.Add(label);
                        break;
                }
            }
            return result;
        }
    }

    // ───────── Instructions ─────────

    /// <summary>What an instruction finds by name, and what of it the new file needs.</summary>
    private sealed class Scope(PdfDictionary? source)
    {
        private readonly Dictionary<string, Dictionary<string, object?>> _used = new(StringComparer.Ordinal);
        private readonly Dictionary<string, PdfDictionary?> _categories = new(StringComparer.Ordinal);

        public PdfDictionary? Source => source;

        public IReadOnlyDictionary<string, Dictionary<string, object?>> Used => _used;

        /// <summary>True when the drawing uses CMYK colours without a profile.</summary>
        public bool HasPlainCmyk { get; set; }

        public PdfItem? Find(string category, string name)
        {
            if (!_categories.TryGetValue(category, out var items))
                _categories[category] = items = source?.Dict(category);
            return items?.Elements[PdfRawName.Read(name)];
        }

        public bool Has(string category, string name) => _used.TryGetValue(category, out var items) && items.ContainsKey(name);

        public void Keep(string category, string name, object? value)
        {
            if (!_used.TryGetValue(category, out var items))
                _used[category] = items = new(StringComparer.Ordinal);
            items[name] = value;
        }

        /// <summary>Adds something of Dilim's own under a free name.</summary>
        public string Add(string category, string prefix, object value)
        {
            for (var number = 1; ; number++)
            {
                var name = prefix + number.ToString(CultureInfo.InvariantCulture);
                if (Has(category, name) || Find(category, name) is not null)
                    continue;
                Keep(category, name, value);
                return name;
            }
        }
    }

    /// <summary>Text settings that are saved and restored with the graphics state.</summary>
    /// <param name="MissingFont">The name of a font that was asked for but isn't there.</param>
    private readonly record struct TextState(FontUse? Font, int RenderMode, string? MissingFont);

    /// <param name="Edited">The instructions without what PDF/A forbids; null when there was nothing to change.</param>
    /// <param name="Open">Saved graphics states that are never restored.</param>
    private readonly record struct Walked(byte[]? Edited, int Open);

    /// <summary>Reads instructions: finds everything they use, and removes what viewers ignore but PDF/A forbids.</summary>
    /// <param name="onGlyphWidth">For the drawing of a Type 3 character: gets the width it states and may give another.</param>
    private Walked Walk(byte[] data, Scope scope, TextState state, Func<double, double?>? onGlyphWidth = null)
    {
        var reader = new PdfContentReader(data);
        var edits = new List<(int Start, int End, string Text)>();
        var saved = new Stack<TextState>();
        var fonts = new Dictionary<string, FontUse?>(StringComparer.Ordinal);
        var chosen = new List<(FontUse? Font, string Name, int Start, int End)>();
        var deepest = 0;
        var count = 0;
        while (reader.Next())
        {
            if ((++count & 0x3FFF) == 0)
                _cancellation.ThrowIfCancellationRequested();
            var operands = reader.Operands;
            switch (reader.Operator)
            {
                case PdfOperators.SaveState:
                    saved.Push(state);
                    deepest = Math.Max(deepest, saved.Count);
                    break;
                case PdfOperators.RestoreState:
                    if (saved.Count > 0)
                        state = saved.Pop();
                    else
                        Remove();
                    break;

                case PdfOperators.Font:
                    if (reader.NameAt(operands.Count - 2) is not { } fontName)
                    {
                        Remove();
                        break;
                    }
                    if (!fonts.TryGetValue(fontName, out var font))
                    {
                        font = PdfCompressor.Resolve(scope.Find("/Font", fontName)) is PdfDictionary dictionary ? Font(dictionary, scope) : null;
                        fonts[fontName] = font;
                    }
                    chosen.Add((font, fontName, reader.Start, reader.End));
                    state = state with { Font = font, MissingFont = font is null ? fontName[1..] : null };
                    break;
                case PdfOperators.RenderMode:
                    state = state with { RenderMode = (int)(reader.NumberAt(operands.Count - 1) ?? 0) };
                    break;
                case PdfOperators.ShowText or PdfOperators.ShowTexts or PdfOperators.ShowOnNextLine or PdfOperators.ShowSpaced:
                    // Writing nothing still needs a font. Without letters, only spacing (numbers) and new lines have an effect.
                    if (reader.Operator is PdfOperators.ShowText or PdfOperators.ShowTexts
                        && !operands.Any(o => o.Kind == PdfOperandKind.Number || o.Kind is PdfOperandKind.Text or PdfOperandKind.Hex && o.End - o.Start > 2))
                    {
                        Remove();
                        break;
                    }
                    if (state.MissingFont is not null && state.RenderMode != 3)
                        Problem(PdfAProblemKind.FontMissing, state.MissingFont);
                    if (state.Font is not null)
                        foreach (var operand in operands)
                            if (operand.Kind is PdfOperandKind.Text or PdfOperandKind.Hex)
                                state.Font.Show(reader.Text(operand), state.RenderMode == 3);
                    break;

                case PdfOperators.Draw:
                    if (reader.NameAt(operands.Count - 1) is not { } drawn || !Draws(scope, drawn, state))
                        Remove();
                    break;
                case PdfOperators.State:
                    if (reader.NameAt(operands.Count - 1) is not { } stateName || PdfCompressor.Resolve(scope.Find("/ExtGState", stateName)) is not PdfDictionary settings)
                    {
                        Remove();
                        break;
                    }
                    if (!scope.Has("/ExtGState", stateName))
                        scope.Keep("/ExtGState", stateName, GraphicsState(settings, scope, state));
                    if (settings.Array("/Font")?.At(0) is PdfDictionary stateFont)
                        state = state with { Font = Font(stateFont, scope), MissingFont = null };
                    break;
                case PdfOperators.Shade:
                    if (reader.NameAt(operands.Count - 1) is not { } shadeName)
                        Remove();
                    else if (!scope.Has("/Shading", shadeName))
                    {
                        if (PdfCompressor.Resolve(scope.Find("/Shading", shadeName)) is PdfDictionary shading)
                            scope.Keep("/Shading", shadeName, Shading(shading));
                        else
                            Remove();
                    }
                    break;
                case PdfOperators.FillSpace or PdfOperators.StrokeSpace:
                    if (reader.NameAt(operands.Count - 1) is not { } spaceName)
                        Remove();
                    else if (spaceName is "/DeviceCMYK")
                        scope.HasPlainCmyk = true;
                    else if (spaceName is not ("/DeviceRGB" or "/DeviceGray" or "/Pattern") && !scope.Has("/ColorSpace", spaceName))
                    {
                        if (scope.Find("/ColorSpace", spaceName) is { } space)
                            scope.Keep("/ColorSpace", spaceName, ColorSpace(space));
                        else
                            Problem(PdfAProblemKind.Damaged);
                    }
                    break;
                case PdfOperators.FillCmyk or PdfOperators.StrokeCmyk:
                    scope.HasPlainCmyk = true;
                    break;
                case PdfOperators.FillColorN or PdfOperators.StrokeColorN:
                    if (reader.NameAt(operands.Count - 1) is { } patternName && !scope.Has("/Pattern", patternName))
                    {
                        if (PdfCompressor.Resolve(scope.Find("/Pattern", patternName)) is PdfDictionary pattern)
                            scope.Keep("/Pattern", patternName, Pattern(pattern, scope));
                        else
                            Problem(PdfAProblemKind.Damaged);
                    }
                    break;
                case PdfOperators.Intent:
                    if (!IsIntent(reader.NameAt(operands.Count - 1)))
                        Remove();
                    break;

                case PdfOperators.BeginMarkedWith or PdfOperators.MarkPointWith:
                    // The properties of marked content are a name, or a dictionary written in place.
                    if (operands.Count == 2 && reader.NameAt(1) is { } propertyName && !scope.Has("/Properties", propertyName))
                    {
                        if (PdfCompressor.Resolve(scope.Find("/Properties", propertyName)) is PdfDictionary properties)
                        {
                            Layer(properties);
                            scope.Keep("/Properties", propertyName, properties);
                        }
                        else
                        {
                            edits.Add((operands[1].Start, operands[1].End, "<<>>"));
                        }
                    }
                    break;

                case PdfOperators.PictureData:
                    InlinePicture();
                    break;
                case PdfOperators.GlyphWidth or PdfOperators.GlyphWidthAndBox:
                    if (reader.NumberAt(0) is { } width && onGlyphWidth?.Invoke(width) is { } other)
                        edits.Add((operands[0].Start, operands[0].End, PdfItems.Text(other)));
                    break;

                default:
                    if (!PdfOperators.IsKnown(reader.Operator))
                        Remove();
                    break;
            }
        }
        if (deepest > MaxNesting)
            Problem(PdfAProblemKind.Unsupported, "q/Q");
        // Programs often choose a font without writing anything with it. Such a font needn't be in the file.
        foreach (var (font, name, start, end) in chosen)
        {
            if (font is { IsUsed: true })
                scope.Keep("/Font", name, font.Source);
            else
                edits.Add((start, end, ""));
        }
        return new Walked(edits.Count == 0 ? null : Apply(data, edits), saved.Count);

        void Remove() => edits.Add((reader.Start, reader.End, ""));

        // An inline picture with something PDF/A forbids becomes a picture of its own.
        void InlinePicture()
        {
            var start = reader.Start; // BI came before as an operator of its own
            var entries = InlineEntries(reader);
            var (from, to) = reader.InlinePictureData();
            if (entries["/ColorSpace"] is PdfRawName { Value: var name })
            {
                if (name == "/DeviceCMYK")
                    scope.HasPlainCmyk = true;
                else if (name is not ("/DeviceRGB" or "/DeviceGray") && !scope.Has("/ColorSpace", name) && scope.Find("/ColorSpace", name) is { } space)
                    scope.Keep("/ColorSpace", name, ColorSpace(space));
            }
            var filters = entries["/Filter"] switch
            {
                PdfRawName one => [one.Value],
                object?[] several => several.OfType<PdfRawName>().Select(f => f.Value).ToArray(),
                _ => Array.Empty<string>(),
            };
            if (!filters.Contains("/LZWDecode") && !filters.Contains("/Crypt") && entries["/Interpolate"] is not true
                && (entries["/Intent"] is not PdfRawName intent || IsIntent(intent.Value)))
                return;
            entries["/Interpolate"] = null;
            entries["/Intent"] = null;
            entries["/Type"] = PdfNode.Name("/XObject");
            entries["/Subtype"] = PdfNode.Name("/Image");
            if (entries["/ColorSpace"] is PdfRawName used)
                entries["/ColorSpace"] = used.Value == "/DeviceCMYK" ? CmykSpace() : scope.Has("/ColorSpace", used.Value) ? scope.Used["/ColorSpace"][used.Value] : used;
            entries.Data = data[from..to];
            var begin = LastBeginPicture(data, start);
            edits.Add((begin, reader.End, scope.Add("/XObject", "/DlmPicture", entries) + " Do"));
        }
    }

    /// <summary>The place of the BI that starts an inline picture whose first entry is at <paramref name="start"/>.</summary>
    private static int LastBeginPicture(byte[] data, int start)
    {
        for (var i = start - 2; i >= 0; i--)
            if (data[i] == 'B' && data[i + 1] == 'I')
                return i;
        throw new InvalidDataException("An inline picture has no start.");
    }

    /// <summary>The settings of an inline picture, by their full names.</summary>
    private static PdfNode InlineEntries(PdfContentReader reader)
    {
        var node = new PdfNode();
        var operands = reader.Operands;
        for (var i = 0; i < operands.Count;)
        {
            if (operands[i].Kind != PdfOperandKind.Name)
            {
                i++;
                continue;
            }
            var key = reader.Name(operands[i++]) switch
            {
                "/BPC" => "/BitsPerComponent",
                "/CS" => "/ColorSpace",
                "/D" => "/Decode",
                "/DP" => "/DecodeParms",
                "/F" => "/Filter",
                "/H" => "/Height",
                "/IM" => "/ImageMask",
                "/I" => "/Interpolate",
                "/W" => "/Width",
                var name => name,
            };
            node[key] = Value(ref i, key, 0);
        }
        return node;

        object? Value(ref int i, string key, int depth)
        {
            if (i >= operands.Count || depth > 8)
                return null;
            var operand = operands[i];
            var index = i++;
            switch (operand.Kind)
            {
                case PdfOperandKind.Name:
                    return new PdfRawName(FullName(reader.Name(operand), key));
                case PdfOperandKind.Number:
                    var number = reader.NumberAt(index) ?? 0;
                    return number == Math.Floor(number) && Math.Abs(number) < int.MaxValue ? (int)number : number;
                case PdfOperandKind.Text or PdfOperandKind.Hex:
                    return reader.Text(operand).ToArray();
                case PdfOperandKind.Word:
                    return operand.End - operand.Start == 4 && reader.IsTrue(operand);
                case PdfOperandKind.ArrayStart:
                    var items = new List<object?>();
                    while (i < operands.Count && operands[i].Kind != PdfOperandKind.ArrayEnd)
                        items.Add(Value(ref i, key, depth + 1));
                    i++;
                    return items.ToArray();
                case PdfOperandKind.DictionaryStart:
                    var inner = new PdfNode();
                    while (i < operands.Count && operands[i].Kind != PdfOperandKind.DictionaryEnd)
                    {
                        var name = reader.NameAt(i++);
                        var value = Value(ref i, "", depth + 1);
                        if (name is not null)
                            inner[name] = value;
                    }
                    i++;
                    return inner;
                default:
                    return null;
            }
        }

        static string FullName(string name, string key) => (key, name) switch
        {
            ("/ColorSpace", "/G") => "/DeviceGray",
            ("/ColorSpace", "/RGB") => "/DeviceRGB",
            ("/ColorSpace", "/CMYK") => "/DeviceCMYK",
            ("/ColorSpace", "/I") => "/Indexed",
            ("/Filter", _) => PdfStreamData.FullName(name),
            _ => name,
        };
    }

    private static byte[] Apply(byte[] data, List<(int Start, int End, string Text)> edits)
    {
        var result = new MemoryStream(data.Length);
        var at = 0;
        foreach (var (start, end, text) in edits.OrderBy(e => e.Start))
        {
            if (start < at)
                continue;
            result.Write(data, at, start - at);
            result.Write(Encoding.Latin1.GetBytes(text));
            at = end;
        }
        result.Write(data, at, data.Length - at);
        return result.ToArray();
    }

    /// <summary>The resources something draws with: only those it uses, as they are in the new file.</summary>
    private PdfNode Resources(Scope scope)
    {
        // Colour spaces that stand in for the plain ones, set by the source itself.
        foreach (var name in new[] { "/DefaultGray", "/DefaultRGB", "/DefaultCMYK" })
            if (scope.Find("/ColorSpace", name) is { } given)
                scope.Keep("/ColorSpace", name, ColorSpace(given));
        if (scope.HasPlainCmyk && !scope.Has("/ColorSpace", "/DefaultCMYK"))
            scope.Keep("/ColorSpace", "/DefaultCMYK", CmykSpace());
        var node = new PdfNode();
        foreach (var (category, items) in scope.Used)
        {
            var entries = new PdfNode();
            foreach (var (name, value) in items)
                entries[name] = value;
            node[category] = entries;
        }
        return node;
    }

    // ───────── Things instructions draw ─────────

    /// <summary>Takes in the form or picture a Do instruction draws; false when there is none.</summary>
    private bool Draws(Scope scope, string name, TextState state)
    {
        if (scope.Has("/XObject", name))
            return true;
        if (PdfCompressor.Resolve(scope.Find("/XObject", name)) is not PdfDictionary { Stream: not null } item || _open.Contains(item))
            return false;
        switch (item.NameOf("/Subtype"))
        {
            case "/Image":
                Picture(item);
                break;
            case "/Form":
                Form(item, scope.Source, state);
                break;
            default:
                return false; // PostScript for printers: viewers don't draw it, PDF/A forbids it
        }
        scope.Keep("/XObject", name, item);
        return true;
    }

    /// <summary>A form: a drawing of its own, with its own resources.</summary>
    /// <param name="outer">The resources of what draws it: old files leave a form's own ones out.</param>
    private void Form(PdfDictionary form, PdfDictionary? outer, TextState state)
    {
        if (_changed.ContainsKey(form))
            return;
        var node = _changed[form] = new PdfNode(form);
        foreach (var key in new[] { "/Ref", "/PS", "/Subtype2", "/Name" })
            node[key] = null;
        node["/Type"] = PdfNode.Name("/XObject");
        node["/Subtype"] = PdfNode.Name("/Form");
        Layer(form.Get("/OC"));
        if (form.Dict("/Group") is { } group)
            node["/Group"] = Group(group);
        Drawing(form, node, outer, state);
    }

    /// <summary>The instructions and resources of a form or pattern.</summary>
    private void Drawing(PdfDictionary source, PdfNode node, PdfDictionary? outer, TextState state)
    {
        _open.Add(source);
        var scope = new Scope(source.Dict("/Resources") ?? outer);
        var walked = Walk(PdfStreamData.Plain(source), scope, state);
        if (walked.Edited is not null)
        {
            node.Data = walked.Edited;
            node["/Filter"] = null;
            node["/DecodeParms"] = null;
        }
        node["/Resources"] = Resources(scope);
        _open.Remove(source);
    }

    /// <summary>How transparent parts are mixed: only its colour space can need a change.</summary>
    private object Group(PdfDictionary group) =>
        group.Elements["/CS"] is { } space && ColorSpace(space) is var allowed && !ReferenceEquals(allowed, space)
            ? new PdfNode(group) { ["/CS"] = allowed }
            : group;

    private PdfDictionary Pattern(PdfDictionary pattern, Scope scope)
    {
        if (_changed.ContainsKey(pattern) || _open.Contains(pattern))
            return pattern;
        var node = _changed[pattern] = new PdfNode(pattern);
        if (pattern.Stream is not null)
        {
            Drawing(pattern, node, scope.Source, default);
            return pattern;
        }
        if (pattern.Dict("/Shading") is { } shading)
            node["/Shading"] = Shading(shading);
        if (pattern.Dict("/ExtGState") is { } settings)
            node["/ExtGState"] = GraphicsState(settings, scope, default);
        return pattern;
    }

    private PdfDictionary Shading(PdfDictionary shading)
    {
        if (!_changed.ContainsKey(shading) && shading.Elements["/ColorSpace"] is { } space && ColorSpace(space) is var allowed && !ReferenceEquals(allowed, space))
            _changed[shading] = new PdfNode(shading) { ["/ColorSpace"] = allowed };
        return shading;
    }

    private static readonly string[] BlendModes =
    [
        "/Normal", "/Compatible", "/Multiply", "/Screen", "/Overlay", "/Darken", "/Lighten", "/ColorDodge", "/ColorBurn", "/HardLight",
        "/SoftLight", "/Difference", "/Exclusion", "/Hue", "/Saturation", "/Color", "/Luminosity",
    ];

    private static bool IsIntent(string? name) => name is "/RelativeColorimetric" or "/AbsoluteColorimetric" or "/Perceptual" or "/Saturation";

    /// <summary>
    /// Graphics settings without those for a printing press (transfer curves, halftones, black generation): screens
    /// ignore them and PDF/A forbids most.
    /// </summary>
    private PdfDictionary GraphicsState(PdfDictionary settings, Scope scope, TextState state)
    {
        if (_changed.ContainsKey(settings))
            return settings;
        var node = new PdfNode(settings);
        var before = node.Entries.Count;
        foreach (var key in new[] { "/TR", "/TR2", "/HT", "/HTP", "/BG", "/BG2", "/UCR", "/UCR2" })
            node[key] = null;
        var isChanged = node.Entries.Count != before;
        if (settings.Get("/RI") is { } intent && !IsIntent((intent as PdfName)?.Value))
        {
            node["/RI"] = null;
            isChanged = true;
        }
        if (settings.NumberOf("/OPM") is > 0)
        {
            // Not allowed together with CMYK colours that have a profile, as they do here. It only matters on a press.
            node["/OPM"] = 0;
            isChanged = true;
        }
        if (settings.Get("/BM") is { } blend)
        {
            // An array names several modes to choose from: the first one known.
            var modes = blend is PdfArray several ? [.. Enumerable.Range(0, several.Elements.Count).Select(i => (several.At(i) as PdfName)?.Value)] : new[] { (blend as PdfName)?.Value };
            var mode = modes.FirstOrDefault(m => BlendModes.Contains(m)) ?? "/Normal";
            if (blend is PdfArray || mode != modes.FirstOrDefault())
            {
                node["/BM"] = PdfNode.Name(mode);
                isChanged = true;
            }
        }
        if (settings.Dict("/SMask") is { } mask && mask.Dict("/G") is { Stream: not null } group && !_open.Contains(group))
            Form(group, scope.Source, state);
        if (settings.Array("/Font")?.At(0) is PdfDictionary font)
            Font(font, scope).Show([], hidden: false);
        if (isChanged)
            _changed[settings] = node;
        return settings;
    }
}
