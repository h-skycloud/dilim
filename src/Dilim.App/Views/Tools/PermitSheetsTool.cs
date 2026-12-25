using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Dilim.App.Views.Preview;
using Dilim.Core.Localization;
using Dilim.Core.Permits;
using Dilim.Engines.Ebooks;
using Dilim.Engines.Pdf.PdfA;
using Dilim.Engines.Preview;

namespace Dilim.App.Views.Tools;

/// <summary>
/// "Building permit sheets": the pages of PDFs as the sheets of a digital permit project in Türkiye. Each becomes a
/// PDF/A file of its own with the name the regulation gives it, in a new folder next to the PDF. What a sheet shows is
/// read from its bookmark, the name of its file and the titles in the drawing; the rest is chosen on the right, for one
/// sheet or for several at once.
/// </summary>
public sealed class PermitSheetsTool : ToolShell
{
    private const int PictureWidth = 78, PictureHeight = 56;

    private static readonly FontFamily Monospace = new("Cascadia Mono, Consolas, Menlo, monospace");

    /// <summary>What was typed last: the next PDFs are usually of the same project.</summary>
    private static PermitProject s_last = new("", PermitCodes.OnlyBuilding, "MM", PermitCodes.NoRevision);

    /// <summary>A page, what Dilim read about it and what the user chose, which counts more.</summary>
    private sealed class Sheet(PdfSheets source, int page)
    {
        public PdfSheets Source => source;
        public PdfPages? Pictures => source.Pictures;
        public int Page => page;
        public PdfSheetPage Info => source.Pages[page];
        public Bitmap? Picture { get; set; }
        public bool IsIncluded { get; set; } = true;

        /// <summary>What can tell the kind of drawing: the bookmark and the file name, then the titles on the sheet.</summary>
        public List<string> Names { get; } = [];
        public IReadOnlyList<(string Text, double Size)> Titles { get; set; } = [];

        public PermitSheet Read { get; set; } = PermitSheet.Unknown;
        public PermitSheet Chosen { get; set; } = PermitSheet.Unknown;
        public string Title { get; set; } = "";
        public PermitSheet Parts { get; set; } = PermitSheet.Unknown;
        public string Name { get; set; } = "";
        public PdfSheetSaved? Saved { get; set; }

        /// <summary>Shows the current state in the row of this sheet; null while the list has none for it.</summary>
        public Action? Refresh { get; set; }
    }

    private readonly IReadOnlyList<string> _files;
    private readonly List<PdfSheets> _sources = [];
    private readonly AvaloniaList<Sheet> _sheets = [];
    private readonly Queue<Sheet> _wanted = new();
    private readonly CancellationTokenSource _closed = new();
    private bool _isRead, _loadsPictures, _isShowing;
    private Sheet? _shown;
    private PageCanvas? _canvas;

    private readonly TextBox _project = new() { Name = "Project", MaxLength = 8, PlaceholderText = "270123", MinWidth = 118 };
    private readonly TextBox _building = new() { Name = "Building", MaxLength = 2, MinWidth = 70 };
    private readonly TextBox _revision = new() { Name = "Revision", MaxLength = 3, MinWidth = 84 };
    private readonly ComboBox _discipline = Choice("Discipline"), _kind = Choice("Kind"), _type = Choice("Type"), _element = Choice("Element"), _place = Choice("Place");
    private readonly CheckBox _all = new() { IsThreeState = false };
    private readonly ListBox _list = new() { Name = "Sheets", SelectionMode = SelectionMode.Multiple, Background = Brushes.Transparent, Padding = new Thickness(0) };
    private readonly Image _small = new() { Stretch = Stretch.Uniform, Margin = new Thickness(12) };
    private readonly Panel _preview = new() { ClipToBounds = true };
    private readonly TextBlock _hint = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _unreadable = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false, Margin = new Thickness(0, 8, 0, 0) };
    private readonly StackPanel _parts = new() { Spacing = 12, IsEnabled = false };

    public PermitSheetsTool(IReadOnlyList<string> files, ILocalizer loc) : base("tool.permitSheets", loc, 1080, 760)
    {
        // The order gives sheets that are otherwise alike their numbers; Explorer hands files over as they were clicked.
        _files = [.. files.Where(f => Path.GetExtension(f).Equals(".pdf", StringComparison.OrdinalIgnoreCase)).Order(NaturalComparer.Instance)];
        (MinWidth, MinHeight) = (860, 560);
        PrimaryText = loc["tool.permit.run"];
        PrimaryEnabled = false;
        BodyScrolls = false;
        Body = Build();
        Show(s_last);
        Closed += (_, _) => Release();
        Opened += (_, _) =>
        {
            FitToScreen(1180, 820);
            if (_project.Text is not { Length: > 0 }) _project.Focus();
        };
        Loading = LoadAsync();
    }

    /// <summary>Done when every sheet is listed and read.</summary>
    internal Task Loading { get; }

    internal IReadOnlyList<string> Names => [.. _sheets.Select(s => s.Name)];

    /// <summary>Forgets the project typed last.</summary>
    internal static void Forget() => s_last = new("", PermitCodes.OnlyBuilding, "MM", PermitCodes.NoRevision);

    // ───────── Layout ─────────

    private static ComboBox Choice(string name) => new() { Name = name, HorizontalAlignment = HorizontalAlignment.Stretch, MaxDropDownHeight = 420 };

    private Grid Build()
    {
        _discipline.ItemsSource = PermitCodes.Disciplines;
        _discipline.SelectionChanged += (_, _) => { if (!_isShowing) ChangeDiscipline(); };
        foreach (var box in new[] { _project, _building, _revision })
        {
            box.TextChanged += (_, _) => { if (!_isShowing) Rename(); };
            box.LostFocus += (_, _) => box.Text = PermitNames.Code(box.Text);
        }
        var project = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"), ColumnSpacing = 14, Margin = new Thickness(0, 0, 0, 16) };
        Add(project, Field("tool.permit.project", _project, "tool.permit.project_tip"), 0);
        Add(project, Field("tool.permit.building", _building, "tool.permit.building_tip"), 1);
        Add(project, Field("tool.permit.discipline", _discipline), 2);
        Add(project, Field("tool.permit.revision", _revision, "tool.permit.revision_tip"), 3);

        _all.Content = Loc["preview.reading"];
        _all.IsEnabled = false;
        _all.Click += (_, _) => Include(_sheets, _sheets.Any(s => !s.IsIncluded));
        _list.Classes.Add("soft");
        _list.ItemsSource = _sheets;
        _list.ItemTemplate = new FuncDataTemplate<Sheet>((sheet, _) => sheet is null ? null : Row(sheet));
        _list.SelectionChanged += (_, _) =>
        {
            ShowParts();
            ShowPicture();
        };
        _list.AddHandler(KeyDownEvent, OnListKey, RoutingStrategies.Tunnel);
        _unreadable.Classes.Add("caption");
        _unreadable.Classes.Add("danger");
        var left = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        left.Children.Add(_all);
        Grid.SetRow(_list, 1); left.Children.Add(_list);
        Grid.SetRow(_unreadable, 2); left.Children.Add(_unreadable);

        _preview.Children.Add(_small);
        var paper = new Border { Child = _preview };
        paper.Classes.Add("page-sheet");
        ToolTip.SetTip(paper, Loc["tool.permit.preview_tip"]);
        ToolTip.SetShowDelay(paper, 900);
        _kind.ItemsSource = PermitCodes.Kinds;
        _kind.SelectionChanged += (_, _) => Choose(_kind, (s, code) => s.Chosen = s.Chosen with { Kind = code });
        _type.SelectionChanged += (_, _) => Choose(_type, (s, code) => s.Chosen = s.Chosen with { Type = code });
        _element.SelectionChanged += (_, _) => Choose(_element, (s, code) => s.Chosen = s.Chosen with { Element = code });
        // Floors come from a list; where a section or an elevation is, its author names with three characters.
        _place.IsEditable = true;
        _place.ItemsSource = PermitCodes.Places;
        _place.ItemTemplate = new FuncDataTemplate<PermitCode>((place, _) => new TextBlock { Text = place?.ToString() });
        TextSearch.SetTextBinding(_place, new Binding(nameof(PermitCode.Code)));
        _place.PropertyChanged += (_, e) =>
        {
            if (e.Property == ComboBox.TextProperty && !_isShowing) ChoosePlace(PermitNames.Code(_place.Text));
        };
        _place.LostFocus += (_, _) => ShowParts(); // "0aa" was typed, "0AA" is used
        _hint.Classes.Add("caption");
        var first = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 14 };
        Add(first, Field("tool.permit.kind", _kind), 0);
        Add(first, Field("tool.permit.type", _type), 1);
        var second = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 14 };
        Add(second, Field("tool.permit.place", _place, "tool.permit.place_tip"), 0);
        Add(second, Field("tool.permit.element", _element), 1);
        _parts.Children.AddRange([_hint, first, second]);
        var right = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), RowSpacing = 14, Margin = new Thickness(18, 0, 0, 0) };
        right.Children.Add(paper);
        Grid.SetRow(_parts, 1); right.Children.Add(_parts);

        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), ColumnDefinitions = new ColumnDefinitions("11*,10*") };
        Grid.SetColumnSpan(project, 2); body.Children.Add(project);
        Grid.SetRow(left, 1); body.Children.Add(left);
        Grid.SetRow(right, 1); Grid.SetColumn(right, 1); body.Children.Add(right);
        return body;

        static void Add(Grid grid, Control control, int column)
        {
            Grid.SetColumn(control, column);
            grid.Children.Add(control);
        }
    }

    /// <summary>A control under its name.</summary>
    private StackPanel Field(string label, Control control, string? tip = null)
    {
        var name = new TextBlock { Text = Loc[label] };
        name.Classes.Add("tool-label");
        var field = new StackPanel { Spacing = 6, Background = Brushes.Transparent, Children = { name, control } };
        if (tip is not null) ToolTip.SetTip(field, Loc[tip]);
        return field;
    }

    private Control Row(Sheet sheet)
    {
        var include = new CheckBox { VerticalAlignment = VerticalAlignment.Center, MinWidth = 0, Margin = new Thickness(0, 0, 8, 0) };
        include.Click += (_, _) => Include(_list.SelectedItems!.Contains(sheet) ? Selected() : [sheet], include.IsChecked == true);
        var picture = new Image { Stretch = Stretch.Uniform };
        var paper = new Border { Width = PictureWidth, Height = PictureHeight, Child = picture, VerticalAlignment = VerticalAlignment.Center };
        paper.Classes.Add("page-sheet");

        var title = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        var size = new TextBlock { Text = PaperName(sheet.Info), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        size.Classes.Add("caption");
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { title, size } };
        Grid.SetColumn(size, 1);
        var name = new TextBlock { FontFamily = Monospace, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        name.Classes.Add("muted");
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap };
        note.Classes.Add("caption");
        var texts = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), Children = { head, name, note } };

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*"), Background = Brushes.Transparent, Children = { include, paper, texts } };
        Grid.SetColumn(paper, 1);
        Grid.SetColumn(texts, 2);
        row.AttachedToVisualTree += (_, _) =>
        {
            sheet.Refresh = Refresh;
            Refresh();
            WantPicture(sheet);
        };
        row.DetachedFromVisualTree += (_, _) => { if (sheet.Refresh == Refresh) sheet.Refresh = null; };
        return row;

        void Refresh()
        {
            include.IsChecked = sheet.IsIncluded;
            title.Text = TitleOf(sheet);
            picture.Source = sheet.Picture;
            paper.Opacity = texts.Opacity = sheet.IsIncluded ? 1 : 0.45;
            name.Inlines!.Clear();
            var parts = sheet.Name.Split('_');
            for (var i = 0; i < parts.Length; i++)
            {
                var part = new Run((i > 0 ? "_" : "") + parts[i]);
                if (parts[i].Contains('?')) (part.Foreground, part.FontWeight) = (Brush("DangerBrush"), FontWeight.SemiBold);
                name.Inlines.Add(part);
            }
            var problems = sheet.Saved?.Problems ?? [];
            note.Text = problems.Count > 0 ? string.Join(" ", problems.GroupBy(p => p.Kind).Select(Reason))
                : sheet.Saved is { AddedFonts.Count: > 0 } saved ? Loc.Format("tool.permit.fonts_added", string.Join(", ", saved.AddedFonts)) : "";
            note.IsVisible = note.Text.Length > 0;
            note.Classes.Set("danger", problems.Count > 0);
        }
    }

    private IBrush? Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var value) ? value as IBrush : null;

    private string TitleOf(Sheet sheet) =>
        sheet.Title.Length > 0 ? sheet.Title
        : _files.Count > 1 && sheet.Source.Pages.Count == 1 ? Path.GetFileNameWithoutExtension(sheet.Source.File)
        : _files.Count > 1 ? $"{Path.GetFileNameWithoutExtension(sheet.Source.File)} · {sheet.Page + 1}"
        : Loc.Format("tool.organize.page", sheet.Page + 1);

    /// <summary>"A1", or the size in millimetres when it is none of the A sizes.</summary>
    internal static string PaperName(PdfSheetPage page)
    {
        var (shorter, longer) = (Math.Min(page.Width, page.Height), Math.Max(page.Width, page.Height));
        (double Shorter, double Longer) paper = (841, 1189);
        for (var size = 0; size <= 5; size++)
        {
            if (Math.Abs(shorter - paper.Shorter) <= 3 && Math.Abs(longer - paper.Longer) <= 3)
                return "A" + size;
            paper = (Math.Floor(paper.Longer / 2), paper.Shorter);
        }
        return $"{page.Width:0} × {page.Height:0} mm";
    }

    /// <summary>One sentence for all problems of a kind, with the fonts or features it is about.</summary>
    private string Reason(IGrouping<PdfAProblemKind, PdfAProblem> problems)
    {
        return problems.Key switch
        {
            PdfAProblemKind.FontMissing => Loc.Format("tool.permit.font_missing", Details("”, “")),
            PdfAProblemKind.FontUnusable => Loc.Format("tool.permit.font_unusable", Details("”, “")),
            PdfAProblemKind.PageSize => Loc["tool.permit.page_size"],
            PdfAProblemKind.Damaged => Loc["tool.permit.damaged"],
            _ => Loc.Format("tool.permit.unsupported", Details(", ")),
        };

        string Details(string between) => string.Join(between, problems.Select(p => p.Detail).Distinct());
    }

    // ───────── Reading the PDFs ─────────

    private async Task LoadAsync()
    {
        var unreadable = new List<string>();
        foreach (var file in _files)
        {
            PdfSheets source;
            try
            {
                source = await Task.Run(() => PdfSheets.Open(file));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                unreadable.Add(Path.GetFileName(file));
                _unreadable.Text = Loc.Format("tool.permit.unreadable", string.Join(", ", unreadable));
                _unreadable.IsVisible = true;
                continue;
            }
            _sources.Add(source);
            if (_closed.IsCancellationRequested)
            {
                Release();
                return;
            }
            var stem = Path.GetFileNameWithoutExtension(file);
            // A file that already has such a name is a sheet that comes back, for a revision perhaps.
            var isNamed = PermitNames.TryRead(stem, out var project, out var parts);
            if (isNamed && _sheets.Count == 0) Show(project);
            isNamed = isNamed && project.Discipline == Discipline;
            _sheets.AddRange(Enumerable.Range(0, source.Pages.Count).Select(page =>
            {
                var sheet = new Sheet(source, page);
                if (sheet.Info.Label is { Length: > 0 } label) sheet.Names.Add(label);
                if (source.Pages.Count == 1)
                {
                    sheet.Names.Add(stem);
                    if (isNamed) sheet.Chosen = parts;
                }
                Read(sheet);
                return sheet;
            }));
            Rename();
            if (_list.SelectedIndex < 0) _list.SelectedIndex = 0;
        }
        // The titles in the drawings take longer on full sheets. Each name gets better as soon as its sheet is read.
        foreach (var sheet in _sheets.ToArray())
        {
            try
            {
                sheet.Titles = await Task.Run(() => (IReadOnlyList<(string, double)>)[.. sheet.Source.Texts(sheet.Page, _closed.Token)
                    .Where(t => PermitTitles.IsTitle(t.Text)).Select(t => (t.Text, t.Size))]);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (sheet.Titles.Count == 0) continue;
            Read(sheet);
            Rename();
            if (_list.SelectedItems!.Contains(sheet)) ShowParts();
        }
        _isRead = true;
        Rename();
    }

    private void Read(Sheet sheet) => (sheet.Read, sheet.Title) = PermitTitles.Suggest(Discipline, sheet.Names, sheet.Titles);

    private void Release()
    {
        _closed.Cancel();
        s_last = Project;
        _canvas?.Dispose();
        // Whatever still reads one of the PDFs lets go of it first.
        var sources = _sources.ToArray();
        _ = Task.Run(() =>
        {
            foreach (var source in sources) source.Dispose();
        });
    }

    // ───────── Pictures ─────────

    /// <summary>
    /// Rows ask for their picture when they come into view. The pictures are made one after the other, except those of
    /// rows that were scrolled away in the meantime.
    /// </summary>
    private async void WantPicture(Sheet sheet)
    {
        if (sheet.Picture is not null || sheet.Pictures is null || _wanted.Contains(sheet)) return;
        _wanted.Enqueue(sheet);
        if (_loadsPictures) return;
        _loadsPictures = true;
        while (_wanted.TryDequeue(out var next) && !_closed.IsCancellationRequested)
        {
            if (next.Refresh is null) continue;
            next.Picture = await Task.Run(() => SmallPicture(next));
            next.Refresh?.Invoke();
            if (next == _shown && _canvas is not { Opacity: > 0 }) _small.Source = next.Picture;
        }
        _loadsPictures = false;
    }

    private static Bitmap? SmallPicture(Sheet sheet)
    {
        if (sheet.Page >= sheet.Pictures!.PageCount) return null;
        // Sharp on screens of up to 250 %.
        using var small = sheet.Pictures.Small(sheet.Page, PictureWidth * 5 / 2, PictureHeight * 5 / 2);
        return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, small.GetPixels(), new PixelSize(small.Width, small.Height), new Vector(96, 96), small.RowBytes);
    }

    /// <summary>The first chosen sheet: its small picture at once, then one that is sharp however far it is enlarged.</summary>
    private async void ShowPicture()
    {
        var sheet = _list.SelectedItem as Sheet;
        if (sheet == _shown) return;
        _shown = sheet;
        if (_canvas is not null)
        {
            _preview.Children.Remove(_canvas);
            _canvas.Dispose();
            _canvas = null;
        }
        _small.Source = sheet?.Picture;
        if (sheet?.Pictures is not { } pictures || sheet.Page >= pictures.PageCount) return;
        // Walking through the list with the arrow keys draws only the sheet where it stops.
        await Task.Delay(100);
        if (sheet != _shown || _closed.IsCancellationRequested) return;
        var canvas = _canvas = new PageCanvas(pictures.Single(sheet.Page), scrolls: false, PageBackdrop.None) { Opacity = 0 };
        _preview.Children.Add(canvas);
        UpdateLayout(); // the canvas starts to draw when it has its size
        await canvas.Drawn;
        if (canvas != _canvas) return;
        canvas.Opacity = 1;
        _small.Source = null;
    }

    /// <summary>Done when the chosen sheet is on screen (tests).</summary>
    internal bool IsPictureShown => _canvas is { Opacity: > 0 };

    // ───────── The chosen sheets ─────────

    private List<Sheet> Selected() => [.. _list.SelectedItems!.OfType<Sheet>()];

    /// <summary>The parts of the chosen sheets' names; where they differ, nothing is chosen.</summary>
    private void ShowParts()
    {
        var sheets = Selected();
        _isShowing = true;
        _parts.IsEnabled = sheets.Count > 0;
        _hint.Text = sheets.Count > 1 ? Loc.Format("tool.permit.several", sheets.Count) : Loc["tool.permit.names_note"];
        _type.ItemsSource = PermitCodes.Types(Discipline);
        _element.ItemsSource = PermitCodes.Elements(Discipline);
        Set(_kind, s => s.Kind);
        Set(_type, s => s.Type);
        Set(_element, s => s.Element);
        var place = Same(s => s.Place);
        _place.SelectedItem = PermitCodes.Places.FirstOrDefault(p => p.Code == place);
        _place.Text = place ?? "";
        _place.PlaceholderText = Loc[place is null && sheets.Count > 1 ? "tool.permit.mixed" : "tool.permit.choose"];
        _isShowing = false;

        void Set(ComboBox box, Func<PermitSheet, string> part)
        {
            var code = Same(part);
            box.SelectedItem = ((IReadOnlyList<PermitCode>)box.ItemsSource!).FirstOrDefault(c => c.Code == code);
            box.PlaceholderText = Loc[code is null && sheets.Count > 1 ? "tool.permit.mixed" : "tool.permit.choose"];
        }

        string? Same(Func<PermitSheet, string> part) => sheets.Select(s => part(s.Parts)).Distinct().Take(2).ToList() is [var one] ? one : null;
    }

    private void Choose(ComboBox box, Action<Sheet, string> set)
    {
        if (_isShowing || box.SelectedItem is not PermitCode chosen) return;
        foreach (var sheet in Selected())
        {
            set(sheet, chosen.Code);
            sheet.Saved = null;
        }
        Rename();
        ShowParts();
    }

    private void ChoosePlace(string code)
    {
        foreach (var sheet in Selected())
        {
            sheet.Chosen = sheet.Chosen with { Place = code.Length > 3 ? code[..3] : code };
            sheet.Saved = null;
        }
        Rename();
    }

    private void Include(IEnumerable<Sheet> sheets, bool isIncluded)
    {
        foreach (var sheet in sheets) sheet.IsIncluded = isIncluded;
        Rename();
    }

    private void OnListKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || Selected() is not { Count: > 0 } sheets) return;
        Include(sheets, !sheets[0].IsIncluded);
        e.Handled = true;
    }

    // ───────── Names ─────────

    private string Discipline => (_discipline.SelectedItem as PermitCode)?.Code ?? "MM";

    private PermitProject Project => new(PermitNames.Code(_project.Text), PermitNames.Code(_building.Text), Discipline, PermitNames.Code(_revision.Text));

    private void Show(PermitProject project)
    {
        _isShowing = true;
        (_project.Text, _building.Text, _revision.Text) = (project.Project, project.Building, project.Revision);
        _discipline.SelectedItem = PermitCodes.Disciplines.First(d => d.Code == project.Discipline);
        _isShowing = false;
    }

    /// <summary>Another discipline has other types and elements, and reads titles in its own way.</summary>
    private void ChangeDiscipline()
    {
        foreach (var sheet in _sheets)
        {
            sheet.Chosen = sheet.Chosen with
            {
                Type = PermitCodes.Types(Discipline).Any(t => t.Code == sheet.Chosen.Type) ? sheet.Chosen.Type : "",
                Element = PermitCodes.Elements(Discipline).Any(e => e.Code == sheet.Chosen.Element) ? sheet.Chosen.Element : "",
            };
            Read(sheet);
        }
        Rename();
        ShowParts();
    }

    /// <summary>Puts all names together again: one change can move the number of every sheet after it.</summary>
    private void Rename()
    {
        foreach (var sheet in _sheets) sheet.Parts = Parts(sheet);
        var included = _sheets.Where(s => s.IsIncluded).ToList();
        foreach (var (sheet, name) in included.Zip(PermitNames.Build(Project, [.. included.Select(s => s.Parts)]))) sheet.Name = name;
        foreach (var sheet in _sheets.Where(s => !s.IsIncluded)) sheet.Name = "";
        foreach (var sheet in _sheets) sheet.Refresh?.Invoke();

        _all.IsEnabled = _sheets.Count > 0;
        _all.IsChecked = included.Count == 0 ? false : included.Count == _sheets.Count ? true : null;
        _all.Content = Loc.Format("tool.permit.count", included.Count, _sheets.Count);
        var missing = included.Count(s => !PermitNames.IsComplete(s.Name));
        Status = _sheets.Count == 0 ? ""
            : !PermitNames.IsProject(Project.Project) ? Loc["tool.permit.need_project"]
            : !PermitNames.IsBuilding(Project.Building) ? Loc["tool.permit.need_building"]
            : !PermitNames.IsRevision(Project.Revision) ? Loc["tool.permit.need_revision"]
            : included.Count == 0 ? Loc["tool.permit.need_sheets"]
            : !_isRead ? Loc["preview.reading"]
            : missing > 0 ? Loc.Format("tool.permit.need_names", missing)
            : "";
        PrimaryEnabled = _isRead && included.Count > 0 && missing == 0;
    }

    /// <summary>What the user chose, else what the titles tell, else what sheets of that kind usually have.</summary>
    private PermitSheet Parts(Sheet sheet)
    {
        var kind = First(sheet.Chosen.Kind, sheet.Read.Kind);
        var read = sheet.Read.Kind == kind ? sheet.Read : PermitSheet.Unknown;
        var usual = PermitTitles.Usual(Discipline, kind);
        return new PermitSheet(First(sheet.Chosen.Element, read.Element, usual.Element), kind,
            First(sheet.Chosen.Type, read.Type, usual.Type), First(sheet.Chosen.Place, read.Kind.Length > 0 ? read.Place : usual.Place));

        static string First(params ReadOnlySpan<string> values)
        {
            foreach (var value in values)
                if (value.Length > 0) return value;
            return "";
        }
    }

    // ───────── Saving ─────────

    protected override async Task<IReadOnlyList<string>> RunAsync(IProgress<double> progress, CancellationToken ct)
    {
        var sheets = _sheets.Where(s => s.IsIncluded).ToList();
        var work = sheets.Select(s => (Sheet: s, s.Name, Title: s.Title.Length > 0 ? s.Title : s.Name)).ToList();
        var project = Project;
        s_last = project;
        var folder = NewFolder(_files[0], $"{project.Project}_{project.Building}_{project.Discipline}");
        var saved = new List<string>();
        var results = new List<(Sheet Sheet, PdfSheetSaved Saved)>();
        try
        {
            await Task.Run(() =>
            {
                foreach (var (sheet, name, title) in work)
                {
                    ct.ThrowIfCancellationRequested();
                    var path = Path.Combine(folder, name + ".pdf");
                    var result = sheet.Source.Save(sheet.Page, path, title, ct);
                    results.Add((sheet, result));
                    if (result.Problems.Count == 0) saved.Add(path);
                    progress.Report((double)results.Count / work.Count);
                }
            }, ct);
        }
        catch (Exception)
        {
            // An unfinished set is of no use, and neither is half a file on a full disk.
            foreach (var (_, name, _) in work)
                try { File.Delete(Path.Combine(folder, name + ".pdf")); } catch (IOException) { }
            saved.Clear();
            throw;
        }
        finally
        {
            if (saved.Count == 0 && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
        foreach (var (sheet, result) in results)
        {
            sheet.Saved = result;
            sheet.Refresh?.Invoke();
        }
        var failed = results.Count - saved.Count;
        DoneNote = failed > 0 ? Loc.Format("tool.permit.left_out", failed) : null;
        DoneText = Loc["tool.permit.none_saved"];
        return saved;
    }

    /// <summary>The names of the files are given, so each run gets a folder of its own instead of overwriting anything.</summary>
    private static string NewFolder(string source, string name)
    {
        var parent = Path.Combine(Path.GetDirectoryName(source)!, "Dilim");
        var folder = Path.Combine(parent, name);
        for (var n = 2; Directory.Exists(folder) || File.Exists(folder); n++) folder = Path.Combine(parent, $"{name} ({n})");
        Directory.CreateDirectory(folder);
        return folder;
    }
}
