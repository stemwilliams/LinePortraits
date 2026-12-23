using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LinePortraits.Core;
using LinePortraits.Vision;
using Microsoft.Win32;
using Drawing = LinePortraits.Core.Drawing;

namespace LinePortraits.App;

public partial class MainWindow : Window
{
    // Sliders, tooltips and the Help window are all generated from Parameters.All.
    static readonly ParamSpec[] Specs = Parameters.All;

    const double PreviewScale = 2.0;

    WalkerSettings _settings = new();
    readonly List<(ParamSpec spec, Slider slider, TextBlock value)> _sliders = [];
    readonly Dictionary<Slider, UIElement> _sliderHeads = [];
    bool _ready, _suppress;

    string? _photoPath;
    LoadedImage? _img;
    ImportanceMap? _importance;
    string _importanceKey = "";
    string? _importancePng;
    BitmapSource? _photoBmp, _overlayBmp;

    Drawing? _drawing;
    InkRenderer? _renderer;
    WriteableBitmap? _drawBmp;
    byte[]? _buf;

    CancellationTokenSource? _cts;
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly DispatcherTimer _debounce;

    bool _playing;
    int _playLayer, _playIndex;

    public MainWindow()
    {
        InitializeComponent();
        BuildSliders();
        SpeedSlider_ValueChanged(this, null!);
        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _debounce.Tick += async (_, _) => { _debounce.Stop(); await GenerateAsync(); };
        _ready = true;
        // LinePortraits.App.exe photo.jpg  (also how "Open with…" passes a file)
        Loaded += async (_, _) =>
        {
            var args = Environment.GetCommandLineArgs();
            if (args.Length > 1 && File.Exists(args[1])) await OpenPhoto(args[1]);
        };
        if (!FaceImportance.ModelsAvailable)
            ImportanceInfo.Text = $"Face models not installed – see models\\README.md. Using edge density for now.";
    }

    // ---- Sliders -----------------------------------------------------------------
    /// <summary>The settings to try first, shown above the sections (and again in their own section).</summary>
    static readonly string[] Quick =
        [nameof(WalkerSettings.Density), nameof(WalkerSettings.ImportanceStrength), nameof(WalkerSettings.LongStrokes), nameof(WalkerSettings.BackgroundKeep)];

    /// <summary>Where the slider and picker builders put their controls: the section being built.</summary>
    StackPanel _section = null!;
    readonly Dictionary<string, Expander> _sections = [];

    void BuildSliders()
    {
        _section = QuickPanel;
        foreach (var property in Quick.Prepend(nameof(WalkerSettings.MinimalDetail))) AddSlider(Specs.First(s => s.Property == property));

        string? group = null;
        foreach (var spec in Specs.Where(s => s.Group != "Minimal")) // its one slider is always at the top
        {
            if (spec.Group != group)
            {
                group = spec.Group;
                StartSection(group);
                if (group == "Face") BuildImportancePicker();
                if (group == "Paper & pen") BuildPaperAndPenPickers();
                if (group == "Plotter") BuildPlotterPicker();
            }
            AddSlider(spec);
        }
        StartSection("Drawing details");
        _statsText = new TextBlock { Style = (Style)FindResource("Note"), FontFamily = new FontFamily("Consolas"), FontSize = 11, Text = "Open a photo to see each pen's line length and how complete it is." };
        _section.Children.Add(_statsText);
        RefreshSliders();
    }

    TextBlock _statsText = null!;

    /// <summary>A collapsible section; opening one closes the others, so the panel stays short.</summary>
    void StartSection(string name)
    {
        ParamPanel.Children.Add(new Border { Height = 1, Background = (Brush)FindResource("Line") });
        _section = new StackPanel();
        var section = new Expander { Header = name, FontWeight = FontWeights.SemiBold, Content = _section };
        _section.SetValue(System.Windows.Documents.TextElement.FontWeightProperty, FontWeights.Normal);
        var about = Parameters.Groups.FirstOrDefault(g => g.Group == name).About;
        if (about is not null) _section.Children.Add(new TextBlock { Text = about, Style = (Style)FindResource("Note"), Margin = new Thickness(0, 0, 0, 12) });
        section.Expanded += (_, e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, section)) return; // a section inside this one
            foreach (var other in _sections.Values) if (other != section) other.IsExpanded = false;
        };
        _sections[name] = section;
        ParamPanel.Children.Add(section);
    }

    TextBlock FieldLabel(string text) => new() { Text = text, Style = (Style)FindResource("FieldLabel") };

    void AddSlider(ParamSpec spec)
    {
        {
            var label = new TextBlock { Text = spec.Label, ToolTip = ToolTipFor(spec), Cursor = System.Windows.Input.Cursors.Help };
            label.MouseLeftButtonUp += (_, _) => HelpWindow.Show(this, spec.Property);
            var value = new TextBlock { HorizontalAlignment = HorizontalAlignment.Right, Foreground = (Brush)FindResource("Muted") };
            var head = new DockPanel();
            DockPanel.SetDock(value, Dock.Right);
            head.Children.Add(value);
            head.Children.Add(label);
            // The slider works in display units (cm for the border); the setting is stored in its own units.
            var slider = new Slider
            {
                Minimum = spec.Min * spec.Unit, Maximum = spec.Max * spec.Unit, ToolTip = ToolTipFor(spec),
                IsSnapToTickEnabled = spec.IsInt, TickFrequency = spec.IsInt ? spec.Unit : (spec.Max - spec.Min) * spec.Unit / 200,
                Margin = new Thickness(0, 1, 0, 9),
            };
            System.Windows.Automation.AutomationProperties.SetName(slider, spec.Label);
            slider.ValueChanged += (_, e) =>
            {
                if (_suppress) return;
                double stored = e.NewValue / spec.Unit;
                object v = spec.IsInt ? (object)(spec.Prop.PropertyType == typeof(int) ? (int)Math.Round(stored) : Math.Round(stored)) : stored;
                spec.Prop.SetValue(_settings, v);
                _suppress = true; // keep the copy in the other place (quick settings or section) in step
                foreach (var (other, s, v2) in _sliders)
                    if (other == spec) { if (s != slider) s.Value = e.NewValue; v2.Text = Format(spec); }
                _suppress = false;
                if (spec.Property == nameof(WalkerSettings.PenWidthMm)) _settings.PenName = "";
                SyncPickers();
                UpdateSheet();
                if (spec.Redraws) ScheduleRegen(); else UpdatePlotInfo();
            };
            if (spec.Property == nameof(WalkerSettings.BackgroundKeep) && !Matting.Available)
            {
                slider.IsEnabled = false;
                head.ToolTip = slider.ToolTip = label.ToolTip = "Needs the portrait-matting model: see models\\README.md.";
                label.Text += " (model not installed)";
            }
            ToolTipService.SetShowDuration(label, 60_000);
            ToolTipService.SetShowDuration(slider, 60_000);
            _section.Children.Add(head);
            _section.Children.Add(slider);
            _sliders.Add((spec, slider, value));
            _sliderHeads[slider] = head;
        }
    }

    /// <summary>What the setting does, and what lowering and raising it does.</summary>
    static object ToolTipFor(ParamSpec spec)
    {
        TextBlock Line(string text, Brush? accent = null, string? lead = null)
        {
            var t = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 340, Margin = new Thickness(0, 2, 0, 0) };
            if (lead is not null) t.Inlines.Add(new System.Windows.Documents.Run(lead) { Foreground = accent, FontWeight = FontWeights.SemiBold });
            t.Inlines.Add(new System.Windows.Documents.Run(text));
            return t;
        }
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = spec.Label, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(Line(spec.What));
        panel.Children.Add(Line(spec.Lower, Brushes.SteelBlue, "▼ Lower: "));
        panel.Children.Add(Line(spec.Higher, Brushes.SteelBlue, "▲ Higher: "));
        panel.Children.Add(new TextBlock { Text = "Click the name for more help (F1).", Foreground = Brushes.Gray, FontSize = 11, Margin = new Thickness(0, 4, 0, 0) });
        return panel;
    }

    void Help_Click(object sender, RoutedEventArgs e) => HelpWindow.Show(this);

    void More_Click(object sender, RoutedEventArgs e)
    {
        var menu = MoreButton.ContextMenu!;
        menu.PlacementTarget = MoreButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    string Format(ParamSpec spec) => spec.Format(spec.Get(_settings));

    void RefreshSliders()
    {
        _suppress = true;
        foreach (var (spec, slider, value) in _sliders)
        {
            slider.Value = spec.Get(_settings) * spec.Unit;
            value.Text = Format(spec);
        }
        ModeBox.SelectedIndex = (int)_settings.Mode; // the list is in the order of the enum
        _suppress = false;
        SyncPickers();
        UpdateSheet();
        UpdatePlotInfo();
    }

    // ---- Paper, pen and plotter pickers ------------------------------------------------
    ComboBox _paperBox = null!, _orientBox = null!, _penBox = null!, _plotterBox = null!;
    TextBlock _penNote = null!;

    void BuildPaperAndPenPickers()
    {
        _paperBox = new ComboBox { Margin = new Thickness(0, 0, 6, 0), ToolTip = "Standard paper sizes. The width and height sliders below follow; move them for a custom size." };
        foreach (var p in PaperSize.All) _paperBox.Items.Add(new ComboBoxItem { Content = $"{p.Name}  ({p.WidthMm:0.#} × {p.HeightMm:0.#} mm)", Tag = p });
        _paperBox.Items.Add(new ComboBoxItem { Content = "Custom size", IsEnabled = false });
        _orientBox = new ComboBox { Width = 108 };
        _orientBox.Items.Add("Portrait");
        _orientBox.Items.Add("Landscape");
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(_orientBox, Dock.Right);
        row.Children.Add(_orientBox);
        row.Children.Add(_paperBox);
        _section.Children.Add(FieldLabel("Paper"));
        _section.Children.Add(row);

        _penBox = new ComboBox { Margin = new Thickness(0, 0, 0, 5) };
        _penBox.Items.Add(new ComboBoxItem { Content = "Custom (set the width below)" });
        string brand = "";
        foreach (var p in PenSpec.All)
        {
            if (p.Brand != brand)
            {
                brand = p.Brand;
                _penBox.Items.Add(new ComboBoxItem { Content = brand, IsEnabled = false, FontWeight = FontWeights.SemiBold, Foreground = Brushes.Gray });
            }
            _penBox.Items.Add(new ComboBoxItem
            {
                Content = $"{p.Name}  –  {p.LineMm:0.00} mm{(p.Cmyk ? "  ·  CMYK colours" : "")}", Tag = p, Padding = new Thickness(18, 5, 10, 5),
                ToolTip = $"{p.Name}: line about {p.LineMm:0.00} mm on smooth paper. Colours: {p.Colours}.",
            });
        }
        _penNote = new TextBlock { Style = (Style)FindResource("Note"), Margin = new Thickness(0, 0, 0, 14) };
        _section.Children.Add(FieldLabel("Pen"));
        _section.Children.Add(_penBox);
        _section.Children.Add(_penNote);

        _paperBox.SelectionChanged += (_, _) => { if (!_suppress && _paperBox.SelectedItem is ComboBoxItem { Tag: PaperSize }) ApplyPaper(); };
        _orientBox.SelectionChanged += (_, _) => { if (!_suppress) ApplyPaper(); };
        _penBox.SelectionChanged += (_, _) =>
        {
            if (_suppress) return;
            if (_penBox.SelectedItem is ComboBoxItem { Tag: PenSpec pen })
            {
                _settings.PenName = pen.Name;
                _settings.PenWidthMm = pen.LineMm;
            }
            else _settings.PenName = "";
            RefreshSliders();
            ScheduleRegen();
        };
    }

    void ApplyPaper()
    {
        bool landscape = _orientBox.SelectedIndex == 1;
        if (_paperBox.SelectedItem is ComboBoxItem { Tag: PaperSize p })
        {
            _settings.PaperWidthMm = landscape ? p.HeightMm : p.WidthMm;
            _settings.PaperHeightMm = landscape ? p.WidthMm : p.HeightMm;
        }
        else if (landscape != _settings.PaperWidthMm > _settings.PaperHeightMm)
            (_settings.PaperWidthMm, _settings.PaperHeightMm) = (_settings.PaperHeightMm, _settings.PaperWidthMm);
        RefreshSliders();
        ScheduleRegen();
    }

    void BuildPlotterPicker()
    {
        _plotterBox = new ComboBox { Margin = new Thickness(0, 0, 0, 14), ToolTip = "Your AxiDraw model: the app warns if the drawing won't fit its travel." };
        foreach (var p in PlotterSpec.All) _plotterBox.Items.Add(new ComboBoxItem { Content = $"{p.Name}  ({p.TravelXMm:0} × {p.TravelYMm:0} mm)", Tag = p });
        _plotterBox.SelectionChanged += (_, _) =>
        {
            if (_suppress || _plotterBox.SelectedItem is not ComboBoxItem { Tag: PlotterSpec p }) return;
            _settings.Plotter = p.Name;
            UpdatePlotInfo();
        };
        _section.Children.Add(FieldLabel("AxiDraw model"));
        _section.Children.Add(_plotterBox);
    }

    // ---- Importance map and face model choosers -------------------------------------------
    ComboBox ImportanceBox = null!;
    TextBlock ImportanceInfo = null!, ImportanceLabel = null!;
    bool _makingBooklet;
    Expander ModelsExpander = null!;
    readonly StackPanel ModelsPanel = new();
    ComboBox? _finderBox, _parsingBox;

    void BuildImportancePicker()
    {
        ImportanceBox = new ComboBox { Margin = new Thickness(0, 0, 0, 5), ToolTip = "Which areas get more care. The Importance view shows the result." };
        foreach (var name in new[] { "Face landmarks (or edges if no face)", "Edge density", "None (pure scribble)", "Load greyscale PNG…" })
            ImportanceBox.Items.Add(new ComboBoxItem { Content = name });
        ImportanceBox.SelectedIndex = 0;
        ImportanceBox.SelectionChanged += ImportanceBox_SelectionChanged;
        ImportanceInfo = new TextBlock { Style = (Style)FindResource("Note"), Margin = new Thickness(0, 0, 0, 4) };
        _section.Children.Add(ImportanceLabel = FieldLabel("Importance map"));
        _section.Children.Add(ImportanceBox);
        _section.Children.Add(ImportanceInfo);
        BuildModelPickers();
        ModelsExpander = new Expander
        {
            Header = "Face models", Content = ModelsPanel, Margin = new Thickness(0, 0, 0, 6),
            ToolTip = "Which model finds the face and which outlines its parts. Listed best first; Auto uses the best one installed.",
        };
        _section.Children.Add(ModelsExpander);
    }

    /// <summary>A list per model kind: Auto first, then every model best first; missing ones greyed out.</summary>
    void BuildModelPickers()
    {
        ComboBox Picker(string title, ModelKind kind, bool allowOff, string help)
        {
            var box = new ComboBox { Margin = new Thickness(0, 0, 0, 10), ToolTip = help };
            var best = FaceModels.Best(kind);
            box.Items.Add(new ComboBoxItem { Content = best is null ? "Auto (none installed)" : $"Auto – best installed ({best.Name})", Tag = FaceModels.Auto });
            foreach (var m in FaceModels.Ranked(kind))
                box.Items.Add(new ComboBoxItem
                {
                    Content = $"{m.Rank}. {m.Name}{(m.Rank == 1 ? "  (best)" : "")}{(m.Installed ? "" : "  – not installed")}",
                    Tag = m.Id, IsEnabled = m.Installed,
                    ToolTip = $"{m.Strengths} {m.Weaknesses}\n{m.Size}, {m.Licence}." + (m.Installed ? "" : $"\nNot installed: see models\\README.md ({m.File})."),
                });
            if (allowOff) box.Items.Add(new ComboBoxItem { Content = "Off (landmarks only)", Tag = FaceModels.Off });
            box.SelectionChanged += (_, _) =>
            {
                if (_suppress || box.SelectedItem is not ComboBoxItem { Tag: string id }) return;
                if (kind == ModelKind.FaceFinder) _settings.FaceFinder = id; else _settings.FaceParsing = id;
                ScheduleRegen();
            };
            ModelsPanel.Children.Add(FieldLabel(title));
            ModelsPanel.Children.Add(box);
            return box;
        }
        _finderBox = Picker("Face finder", ModelKind.FaceFinder, false,
            "Finds the face; everything face-related depends on it. YuNet also finds turned, tilted and dimly lit faces that the Haar cascade misses.");
        _parsingBox = Picker("Face parsing", ModelKind.Parsing, true,
            "Outlines skin, features, hair and clothes. ResNet34 is a little more accurate at the edges and a little slower; Off uses the landmarks alone.");
        var lm = FaceModels.Best(ModelKind.Landmarks);
        var mat = FaceModels.Best(ModelKind.Matting);
        ModelsPanel.Children.Add(new TextBlock
        {
            Style = (Style)FindResource("Note"),
            Text = $"Landmarks: {lm?.Name ?? "not installed"}. Background: {mat?.Name ?? "not installed"}. (One model each, so no choice.)",
        });
    }

    void SyncModelPickers()
    {
        if (_finderBox is null || _parsingBox is null) return;
        bool was = _suppress;
        _suppress = true;
        static void Select(ComboBox box, string id)
        {
            var item = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => string.Equals(i.Tag as string, id, StringComparison.OrdinalIgnoreCase) && i.IsEnabled);
            box.SelectedItem = item ?? box.Items[0];
        }
        Select(_finderBox, _settings.FaceFinder);
        Select(_parsingBox, _settings.FaceParsing);
        _suppress = was;
    }

    /// <summary>Point the paper, pen and plotter lists at the current settings.</summary>
    bool Minimal => _settings.Mode == ColourMode.Minimal;

    /// <summary>
    /// Show only the controls that do something in this mode. Minimal has one setting of its own; it uses the face
    /// models, paper, pen and plotter, but not the walker's settings, the seed, or anything that compares tones.
    /// </summary>
    void ShowWhatApplies()
    {
        static Visibility If(bool show) => show ? Visibility.Visible : Visibility.Collapsed;
        bool minimal = Minimal;
        foreach (var (name, section) in _sections)
        {
            bool show = name switch { "Colour" => _settings.Mode == ColourMode.Cmyk, "Walk" or "Tone" => !minimal, _ => true };
            section.Visibility = If(show);
            ((UIElement)ParamPanel.Children[ParamPanel.Children.IndexOf(section) - 1]).Visibility = If(show); // its rule
        }
        foreach (var (spec, slider, _) in _sliders)
        {
            bool show = spec.Group == "Minimal" ? minimal
                : !minimal || spec.Group == "Plotter" || (spec.Group == "Paper & pen" && spec.Property != nameof(WalkerSettings.WorkingSize));
            slider.Visibility = _sliderHeads[slider].Visibility = If(show);
        }
        if (ImportanceBox is not null) ImportanceBox.Visibility = ImportanceLabel.Visibility = If(!minimal);
        SeedBox.Visibility = SeedLabel.Visibility = EstimateButton.Visibility = If(!minimal);
        EstimateCard.Visibility = If(!minimal && _beforeEstimate is not null);
        AnalyseButton.IsEnabled = !minimal;
        BookletButton.IsEnabled = !minimal && !_makingBooklet;
        AnalyseButton.Header = minimal ? "Photo analysis (Mono and CMYK)" : "Photo analysis…";
        BookletButton.Header = minimal ? "Proof booklet (Mono and CMYK)" : "Proof booklet…";
    }

    void SyncPickers()
    {
        SyncModelPickers();
        ShowWhatApplies();
        if (_paperBox is null || _plotterBox is null) return;
        bool was = _suppress;
        _suppress = true;
        var (paper, landscape) = PaperSize.Match(_settings.PaperWidthMm, _settings.PaperHeightMm);
        _paperBox.SelectedIndex = paper is null ? _paperBox.Items.Count - 1 : Array.IndexOf(PaperSize.All, paper);
        _orientBox.SelectedIndex = paper is null ? (_settings.PaperWidthMm > _settings.PaperHeightMm ? 1 : 0) : landscape ? 1 : 0;

        var pen = PenSpec.Find(_settings.PenName);
        if (pen is not null && Math.Abs(pen.LineMm - _settings.PenWidthMm) > 0.005) pen = null;
        _penBox.SelectedItem = pen is null ? _penBox.Items[0] : _penBox.Items.OfType<ComboBoxItem>().First(i => ReferenceEquals(i.Tag, pen));
        _penNote.Text = pen is null
            ? "Pick your pen for its line width, or measure a test line and set the width below."
            : $"Colours: {pen.Colours}. Widths are typical lines on smooth paper; soft paper and slow speeds draw wider.";
        if (_settings.Mode == ColourMode.Cmyk && pen is not { Cmyk: true })
            _penNote.Text += " For CMYK you need cyan, magenta, yellow and black in the same pen: Stabilo point 88, Staedtler triplus fineliner or Faber-Castell Grip Finepen.";

        var plotter = PlotterSpec.Find(_settings.Plotter);
        _plotterBox.SelectedItem = _plotterBox.Items.OfType<ComboBoxItem>().First(i => ReferenceEquals(i.Tag, plotter));
        _suppress = was;
    }

    /// <summary>Size the on-screen sheet to the paper, and place the drawing and the border line on it.</summary>
    void UpdateSheet()
    {
        var s = _settings;
        Sheet.Width = s.PaperWidthMm;
        Sheet.Height = s.PaperHeightMm;
        Canvas.SetLeft(BorderGuide, s.MarginMm); Canvas.SetTop(BorderGuide, s.MarginMm);
        BorderGuide.Width = Math.Max(1, s.PaperWidthMm - 2 * s.MarginMm);
        BorderGuide.Height = Math.Max(1, s.PaperHeightMm - 2 * s.MarginMm);
        BorderGuide.Visibility = s.MarginMm > 0 ? Visibility.Visible : Visibility.Collapsed;
        int w = _drawing?.Width ?? _img?.Width ?? 0, h = _drawing?.Height ?? _img?.Height ?? 0;
        if (w > 0)
        {
            var l = PageLayout.Fit(s, w, h);
            Canvas.SetLeft(MainImage, l.OffsetXMm); Canvas.SetTop(MainImage, l.OffsetYMm);
            MainImage.Width = w * l.MmPerPx;
            MainImage.Height = h * l.MmPerPx;
            SheetLabel.Text = $"{PaperName(s)} · drawing {w * l.MmPerPx / 10:0.0} × {h * l.MmPerPx / 10:0.0} cm · border {s.MarginMm / 10:0.0} cm";
        }
        else SheetLabel.Text = PaperName(s);
        PenMarker.Width = PenMarker.Height = Math.Max(4, Math.Max(s.PaperWidthMm, s.PaperHeightMm) / 50);
        PenMarker.StrokeThickness = PenMarker.Width / 6;
    }

    static string PaperName(WalkerSettings s)
    {
        var (p, landscape) = PaperSize.Match(s.PaperWidthMm, s.PaperHeightMm);
        return p is null ? $"{s.PaperWidthMm:0} × {s.PaperHeightMm:0} mm paper" : $"{p.Name} {(landscape ? "landscape" : "portrait")}";
    }

    // ---- Plot time ----------------------------------------------------------------------
    PlotTiming? _timing;
    int _timingVersion;

    /// <summary>Estimate the plot time (in the background: a CMYK drawing has a million points) and check the fit.</summary>
    async void UpdatePlotInfo()
    {
        if (PlotInfo is null) return;
        int w = _drawing?.Width ?? _img?.Width ?? 0, h = _drawing?.Height ?? _img?.Height ?? 0;
        string? warning = w > 0 ? PlotterSpec.Find(_settings.Plotter).Check(_settings, w, h) : null;
        PlotWarning.Text = warning ?? "";
        PlotWarning.Visibility = warning is null ? Visibility.Collapsed : Visibility.Visible;
        if (_drawing is null) { PlotInfo.Text = ""; return; }

        // Time the drawing with the current plotter settings (they don't change the drawing itself).
        var settings = _drawing.Settings.Clone();
        settings.PenDownSpeed = _settings.PenDownSpeed;
        settings.PlotAcceleration = _settings.PlotAcceleration;
        var src = _drawing;
        var d = new Drawing
        {
            Width = src.Width, Height = src.Height, Layers = src.Layers, Settings = settings, SeedText = src.SeedText,
            Seed = src.Seed, ImportanceSource = src.ImportanceSource, CreatedUtc = src.CreatedUtc, SourcePath = src.SourcePath,
        };
        int version = ++_timingVersion;
        var timing = await Task.Run(() => PlotSimulator.Time(d));
        if (version != _timingVersion) return;
        _timing = timing;
        _timedDrawing = d;
        var parts = d.Layers.Select((l, i) => $"{l.Ink.Name} {PlotTiming.Duration(timing.LayerSeconds[i])}");
        string changes = d.Layers.Count > 1 ? $" + {timing.PenChanges} pen changes" : "";
        PlotInfo.Text = $"About {PlotTiming.Duration(timing.TotalSeconds)} to plot{changes}  ·  {timing.DrawMm / 1000:0} m of line";
        PlotInfo.ToolTip = $"At {settings.PenDownSpeed:0}% pen-down speed (see Plotter)." + (d.Layers.Count > 1 ? "\n" + string.Join("\n", parts) : "");
    }

    Drawing? _timedDrawing;

    void ScheduleRegen()
    {
        if (!_ready || _suppress || _photoPath is null || AutoRegen.IsChecked != true) return;
        _debounce.Stop();
        _debounce.Start();
    }

    // ---- Generation ---------------------------------------------------------------
    async Task GenerateAsync()
    {
        if (_photoPath is null) { StatusText.Text = "Open a photo first."; return; }
        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        StopReplay();

        var settings = _settings.Clone();
        string seedText = SeedBox.Text;
        bool minimal = settings.Mode == ColourMode.Minimal;
        int impMode = minimal ? 0 : ImportanceBox.SelectedIndex; // Minimal is built on the face
        string path = _photoPath;
        string? png = _importancePng;
        // Advice goes in by itself only while the look is untouched (or is still what advice made it for the last
        // photo): settings the user chose or loaded are never overwritten, only offered an alternative.
        bool advise = _advise && !minimal, mayApply = LookIsOurs && !_adviceDeclined;
        Advice? advice = null;
        WalkerSettings? before = null;

        CancelButton.IsEnabled = true;
        _analysis?.Working("Drawing…");
        StatusText.Text = "Generating…";
        var progress = new Progress<(int layer, int layers, double f)>(p =>
        {
            if (cts.IsCancellationRequested) return;
            Progress.Value = (p.layer + Math.Min(1, p.f)) / p.layers;
            StatusText.Text = p.layers > 1 ? $"Walking pen {p.layer + 1} of {p.layers}…" : minimal ? "Drawing…" : "Walking…";
        });

        await _gate.WaitAsync();
        try
        {
            if (cts.IsCancellationRequested) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string? info = null;
            bool newImage = false, newImportance = false;

            var drawing = await Task.Run(() =>
            {
                if (_img is null || _img.Path != path || Math.Max(_img.Width, _img.Height) != settings.DrawingSize)
                {
                    _img?.Dispose();
                    _img = ImageLoader.Load(path, settings.DrawingSize);
                    newImage = true;
                }
                string key = $"{path}|{settings.DrawingSize}|{impMode}|{png}|{settings.FaceFinder}|{settings.FaceParsing}";
                if (key != _importanceKey || _importance is null)
                {
                    OpenCvSharp.Point2f[] landmarks = [];
                    switch (impMode)
                    {
                        case 0:
                            var fa = FaceImportance.Analyse(_img, settings.FaceFinder, settings.FaceParsing);
                            _importance = fa.Map; landmarks = fa.Landmarks; info = fa.Message;
                            break;
                        case 1:
                            _importance = ImportanceMap.EdgeDensity(_img.Source.Luminance()); info = "Edge density map.";
                            break;
                        case 3 when png is not null:
                            _importance = FaceImportance.FromPng(png, _img.Width, _img.Height); info = $"Loaded {Path.GetFileName(png)}.";
                            break;
                        default:
                            _importance = ImportanceMap.Uniform(_img.Width, _img.Height); info = "No importance map: strength has no effect.";
                            break;
                    }
                    info = (info ?? "") + Matting.Attach(_img, _importance!);
                    _importanceKey = key;
                    newImportance = true;
                    var overlay = Overlays.ImportanceOverlay(_img, _importance, landmarks);
                    _overlayBmpPending = Freeze(BitmapSource.Create(_img.Width, _img.Height, 96, 96, PixelFormats.Bgra32, null, overlay, _img.Width * 4));
                }
                if (advise)
                {
                    if (mayApply) PhotoAdvice.CopyLook(new WalkerSettings(), settings); // not on top of the last photo's advice
                    advice = PhotoAdvice.For(PhotoSurvey.Measure(_img.Source, _importance!), settings);
                    if (mayApply && advice.AutoApply && advice.Changes.Count > 0)
                    {
                        before = settings.Clone();
                        advice.ApplyTo(settings);
                    }
                }
                // The Photo view shows the photo as it will be drawn (background faded if asked).
                var shown = PortraitGenerator.Prepare(_img.Source, _importance!, settings);
                newImage = true;
                _photoBmpPending = Freeze(BitmapSource.Create(_img.Width, _img.Height, 96, 96, PixelFormats.Bgra32, null,
                    ReferenceEquals(shown, _img.Source) ? _img.ToBgra() : ToBgra(shown), _img.Width * 4));

                return minimal ? MinimalPortrait.Generate(_img.Source, _importance!, settings, seedText, path, progress, cts.Token)
                    : PortraitGenerator.Generate(_img.Source, _importance!, settings, seedText, path, progress, cts.Token);
            }, cts.Token);

            if (newImage) _photoBmp = _photoBmpPending;
            if (newImportance) { _overlayBmp = _overlayBmpPending; if (info is not null) ImportanceInfo.Text = info; }
            if (cts.IsCancellationRequested) return;

            if (advice is not null)
            {
                _advise = false;
                _advice = advice;
                _beforeAdvice = before;
                _advisedLook = before is null ? null : settings.Clone();
                if (mayApply) { PhotoAdvice.CopyLook(settings, _settings); RefreshSliders(); }
            }
            ShowAdvice();
            _drawing = drawing;
            await RenderFinishedAsync();
            ShowView();
            UpdateSheet();
            UpdatePlotInfo();
            Progress.Value = 1;
            PlayBar.Visibility = ThumbCard.Visibility = Visibility.Visible;
            ExportButton.IsEnabled = true;
            StatusText.Text = $"Drawn in {sw.Elapsed.TotalSeconds:F1} s.";
            // The full note is in the Face section; a missing face matters enough to say here too.
            if (impMode == 0 && _importance?.Source == "edge-density") StatusText.Text += " No face was found, so detail follows edges instead (see Face).";
            UpdateStats();
        }
        catch (OperationCanceledException) { }
        catch (MinimalNotPossibleException ex)
        {
            // Nothing to show for this photo: don't leave another drawing up, or let it be exported under this name.
            if (cts.IsCancellationRequested) return;
            ClearDrawing();
            StatusText.Text = ex.Message;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Error: " + ex.Message;
        }
        finally
        {
            _gate.Release();
            if (_cts == cts)
            {
                CancelButton.IsEnabled = false;
                if (cts.IsCancellationRequested || _drawing?.Settings.ToJson() != settings.ToJson()) _analysis?.Stopped();
                else await AnalyseAsync();
            }
        }
    }

    BitmapSource? _photoBmpPending, _overlayBmpPending;

    void ClearDrawing()
    {
        _drawing = null; _renderer = null; _drawBmp = null; _timing = null; _timedDrawing = null;
        _photoBmp = _photoBmpPending; _overlayBmp = _overlayBmpPending;
        ThumbImage.Source = null;
        PlayBar.Visibility = ThumbCard.Visibility = Visibility.Collapsed;
        ExportButton.IsEnabled = false;
        ViewPhoto.IsChecked = true;
        ShowView(); UpdateSheet(); UpdatePlotInfo();
        _statsText.Text = "No drawing.";
        Progress.Value = 0;
    }

    static BitmapSource Freeze(BitmapSource b) { b.Freeze(); return b; }

    static byte[] ToBgra(SourceImage s)
    {
        var buf = new byte[s.Width * s.Height * 4];
        for (int i = 0; i < s.Width * s.Height; i++)
        {
            buf[i * 4] = (byte)(Math.Clamp(s.B.Data[i], 0, 1) * 255 + 0.5f);
            buf[i * 4 + 1] = (byte)(Math.Clamp(s.G.Data[i], 0, 1) * 255 + 0.5f);
            buf[i * 4 + 2] = (byte)(Math.Clamp(s.R.Data[i], 0, 1) * 255 + 0.5f);
            buf[i * 4 + 3] = 255;
        }
        return buf;
    }

    async Task RenderFinishedAsync()
    {
        if (_drawing is null) return;
        var d = _drawing;
        var renderer = InkRenderer.ForDrawing(d, PreviewScale);
        var buf = new byte[renderer.Width * renderer.Height * 4];
        await Task.Run(() => { renderer.DrawAll(d); renderer.CopyToBgra(buf); });
        _renderer = renderer;
        _buf = buf;
        EnsureBitmap();
        _drawBmp!.WritePixels(new Int32Rect(0, 0, renderer.Width, renderer.Height), buf, renderer.Width * 4, 0);
    }

    void EnsureBitmap()
    {
        if (_renderer is null) return;
        if (_drawBmp is null || _drawBmp.PixelWidth != _renderer.Width || _drawBmp.PixelHeight != _renderer.Height)
        {
            _drawBmp = new WriteableBitmap(_renderer.Width, _renderer.Height, 96, 96, PixelFormats.Bgra32, null);
            ThumbImage.Source = _drawBmp;
        }
    }

    void UpdateStats()
    {
        if (_drawing is null) return;
        var layout = PageLayout.Fit(_drawing.Settings, _drawing.Width, _drawing.Height);
        if (_drawing.Settings.Mode == ColourMode.Minimal)
        {
            var line = _drawing.Layers[0];
            _statsText.Text = $"{line.LengthPx * layout.MmPerPx / 1000:F1} m of line, {line.FaceShare:P0} of it in the face";
            return;
        }
        var lines = _drawing.Layers.Select(l =>
            $"{l.Ink.Name,-8}{l.LengthPx * layout.MmPerPx / 1000,6:F1} m  {l.Completion,4:P0} done  face {l.FaceShare,4:P0}");
        _statsText.Text = string.Join("\n", lines) +
            $"\nseed {_drawing.Seed}\nink/pass {Walker.InkPerPass(_drawing.Settings, _drawing.Width, _drawing.Height):F2}   importance: {_drawing.ImportanceSource}";
    }

    // ---- Replay --------------------------------------------------------------------
    // The simulation plays the plot in plotter time: _simTime seconds into the current pen's run,
    // advanced each frame by the real time elapsed × the speed-up.
    double _simTime;
    TimeSpan _lastFrame;
    DateTime _pauseUntil;
    readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

    double SpeedUp => Math.Pow(10, SpeedSlider.Value);

    void SpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SpeedText is null) return;
        double x = SpeedUp;
        SpeedText.Text = x < 10 ? $"×{x:0.#}" : $"×{x:0}";
    }

    void Play_Click(object sender, RoutedEventArgs e)
    {
        if (_drawing is null || _renderer is null) return;
        if (_playing) { StopReplay(); return; }
        if (_timing is null || _timedDrawing?.Layers != _drawing.Layers) { StatusText.Text = "Still timing the plot – try again in a moment."; UpdatePlotInfo(); return; }
        _renderer.Clear();
        _playLayer = 0; _playIndex = 0; _simTime = 0;
        _lastFrame = _clock.Elapsed;
        _pauseUntil = DateTime.MinValue;
        _playing = true;
        PlayButton.Content = "■ Stop";
        FinishButton.Visibility = Visibility.Visible;
        ViewDrawing.IsChecked = true;
        PenMarker.Visibility = Visibility.Visible;
        CompositionTarget.Rendering += OnFrame;
    }

    void OnFrame(object? sender, EventArgs e)
    {
        if (!_playing || _drawing is null || _renderer is null || _buf is null || _timing is null || _timedDrawing is null) return;
        var now = _clock.Elapsed;
        double dt = Math.Min(0.1, (now - _lastFrame).TotalSeconds);
        _lastFrame = now;
        if (DateTime.Now < _pauseUntil) return;   // pen change
        var d = _timedDrawing;

        _simTime += dt * SpeedUp;
        var layer = d.Layers[_playLayer];
        var (pos, down, index) = PlotSimulator.At(d, _timing, _playLayer, _simTime);
        if (index > _playIndex) { _renderer.DrawRange(layer.Ink, layer.Points, _playIndex, index); _playIndex = index; }
        _renderer.CopyToBgra(_buf);   // points are under half a millimetre apart, so the line keeps up with the pen
        _drawBmp!.WritePixels(new Int32Rect(0, 0, _renderer.Width, _renderer.Height), _buf, _renderer.Width * 4, 0);

        var l = PageLayout.Fit(d.Settings, d.Width, d.Height);
        Canvas.SetLeft(PenMarker, pos.X * l.MmPerPx + l.OffsetXMm - PenMarker.Width / 2);
        Canvas.SetTop(PenMarker, pos.Y * l.MmPerPx + l.OffsetYMm - PenMarker.Height / 2);
        var ink = Color.FromRgb(layer.Ink.R, layer.Ink.G, layer.Ink.B);
        PenMarker.Fill = down ? new SolidColorBrush(Color.FromArgb(150, ink.R, ink.G, ink.B)) : null;

        double before = _timing.LayerSeconds.Take(_playLayer).Sum();
        string pen = d.Layers.Count > 1 ? $"{layer.Ink.Name} pen ({_playLayer + 1} of {d.Layers.Count}) · " : "";
        StatusText.Text = $"Simulating: {pen}{PlotTiming.Duration(before + Math.Min(_simTime, _timing.LayerSeconds[_playLayer]))} of {PlotTiming.Duration(_timing.TotalSeconds)} · {(down ? "pen down" : "pen up")} · ×{SpeedUp:0.#}";

        if (_simTime >= _timing.LayerSeconds[_playLayer])
        {
            _renderer.DrawRange(layer.Ink, layer.Points, _playIndex, layer.Points.Count - 1);
            _playLayer++; _playIndex = 0; _simTime = 0;
            if (_playLayer >= d.Layers.Count)
            {
                StopReplay();
                _renderer.CopyToBgra(_buf);
                _drawBmp.WritePixels(new Int32Rect(0, 0, _renderer.Width, _renderer.Height), _buf, _renderer.Width * 4, 0);
                StatusText.Text = $"Plot finished: {PlotTiming.Duration(_timing.TotalSeconds)} of plotting" + (d.Layers.Count > 1 ? $", plus {_timing.PenChanges} pen changes." : ".");
                return;
            }
            StatusText.Text = $"Pen change: put in the {d.Layers[_playLayer].Ink.Name} pen.";
            _pauseUntil = DateTime.Now.AddSeconds(1.5);
        }
    }

    void StopReplay()
    {
        if (!_playing) return;
        _playing = false;
        StatusText.Text = "Simulation stopped.";
        CompositionTarget.Rendering -= OnFrame;
        PlayButton.Content = "▶ Simulate plot";
        FinishButton.Visibility = Visibility.Collapsed;
        PenMarker.Visibility = Visibility.Collapsed;
    }

    async void Finish_Click(object sender, RoutedEventArgs e)
    {
        StopReplay();
        await RenderFinishedAsync();
        StatusText.Text = "Showing the finished drawing.";
        ViewDrawing.IsChecked = true;
        ShowView();
    }

    // ---- View ----------------------------------------------------------------------
    void View_Changed(object sender, RoutedEventArgs e) { if (_ready) ShowView(); }

    void ShowView()
    {
        MainImage.Source = ViewPhoto.IsChecked == true ? _photoBmp
                         : ViewImportance.IsChecked == true ? _overlayBmp
                         : _drawBmp;
    }

    // ---- Inputs --------------------------------------------------------------------
    async void Open_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Images|*.jpg;*.jpeg;*.png;*.bmp;*.tif;*.tiff;*.webp|All files|*.*" };
        if (dlg.ShowDialog(this) == true) await OpenPhoto(dlg.FileName);
    }

    async void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files) await OpenPhoto(files[0]);
    }

    async Task OpenPhoto(string path)
    {
        if (path != _photoPath) { _advise = true; _adviceDeclined = false; _advice = null; _beforeAdvice = null; _beforeSuggestion = null; ShowAdvice(); }
        _photoPath = path;
        GettingStarted.Visibility = Visibility.Collapsed;
        SheetHolder.Visibility = SheetLabel.Visibility = ViewSwitch.Visibility = Visibility.Visible;
        PhotoName.Text = Path.GetFileName(path);
        Title = $"Line Portraits – {Path.GetFileName(path)}";
        if (SeedBox.Text is "" or "hello") { _suppress = true; SeedBox.Text = Path.GetFileNameWithoutExtension(path); _suppress = false; }
        await GenerateAsync();
    }

    async void Generate_Click(object sender, RoutedEventArgs e) { _debounce.Stop(); await GenerateAsync(); }

    // ---- Advice --------------------------------------------------------------------
    /// <summary>Look up advice at the next drawing: a new photo was opened, or the colour mode changed.</summary>
    bool _advise;
    /// <summary>The user undid the advice for this photo: only offer it from now on.</summary>
    bool _adviceDeclined;
    /// <summary>The settings came from a file: never change them, even if the look in it is the default one.</summary>
    bool _loadedSettings;
    Advice? _advice;
    /// <summary>The look before advice was applied (for Undo), and the look it left (to notice later changes by hand).</summary>
    WalkerSettings? _beforeAdvice, _advisedLook;

    void ShowAdvice()
    {
        if (Minimal || _advice is not { IsEmpty: false } advice) { AdviceCard.Visibility = Visibility.Collapsed; return; }
        bool applied = advice.Changes.Count > 0 && advice.Matches(_settings);
        AdviceTitle.Text = advice.Changes.Count == 0 ? "About this photo" : applied ? "Set up for this photo"
            : _beforeAdvice is not null ? "Set up for this photo, then changed" : "Suggested for this photo";
        // Applied: what it changed. Otherwise: what it would change from the settings as they are now.
        var changes = applied ? advice.Changes.Select(c => $"{c.Spec.Label} {c.Spec.Format(c.From)} → {c.Spec.Format(c.To)}")
            : advice.Changes.Where(c => Math.Abs(c.Spec.Get(_settings) - c.To) > 1e-6).Select(c => $"{c.Spec.Label} {c.Spec.Format(c.Spec.Get(_settings))} → {c.Spec.Format(c.To)}");
        AdviceInfo.Text = string.Join("\n", changes.Concat(advice.Reasons).Concat(advice.Hints).Concat(advice.Problems).Select(l => "• " + l));
        AdviceButton.Content = applied ? "Undo" : _beforeAdvice is not null ? "Set up again" : "Apply";
        AdviceButton.Visibility = advice.Changes.Count == 0 || (applied && _beforeAdvice is null) ? Visibility.Collapsed : Visibility.Visible;
        AdviceCard.Visibility = Visibility.Visible;
    }

    async void Advice_Click(object sender, RoutedEventArgs e)
    {
        if (_advice is null) return;
        _debounce.Stop();
        if (_advice.Matches(_settings) && _beforeAdvice is not null)
        {
            // Paper and pen may have been changed since: only the look goes back.
            PhotoAdvice.CopyLook(_beforeAdvice, _settings);
            _beforeAdvice = _advisedLook = null;
            _adviceDeclined = true;
        }
        else
        {
            bool ours = LookIsOurs;
            _beforeAdvice = _settings.Clone();
            _advice.ApplyTo(_settings);
            _advisedLook = ours ? _settings.Clone() : null;
            _adviceDeclined = false;
        }
        _beforeSuggestion = null;
        RefreshSliders();
        await GenerateAsync();
    }

    /// <summary>
    /// The look holds nothing the user chose: it is the default, or what advice made it. Only then may the next photo
    /// start afresh; advice added on top of the user's own settings leaves them theirs.
    /// </summary>
    bool LookIsOurs => !_loadedSettings && (PhotoAdvice.IsDefaultLook(_settings) || (_advisedLook is { } last && PhotoAdvice.SameLook(_settings, last)));

    // ---- Photo analysis ------------------------------------------------------------
    AnalysisWindow? _analysis;
    /// <summary>The settings before the last suggestion applied in the analysis window, and whether they were ours.</summary>
    (WalkerSettings settings, WalkerSettings? advised)? _beforeSuggestion;

    async void Analyse_Click(object sender, RoutedEventArgs e)
    {
        if (_photoPath is null) { StatusText.Text = "Open a photo first."; return; }
        if (_analysis is null)
        {
            _analysis = new AnalysisWindow(this, ApplySuggestion, UndoSuggestion);
            _analysis.Closed += (_, _) => _analysis = null;
            _analysis.Show();
        }
        else _analysis.Activate();
        // The analysis is of the settings as they are now, so draw them first if that hasn't been done.
        if (_drawing is null || _drawing.SourcePath != _photoPath || _drawing.Settings.ToJson() != _settings.ToJson()) { _debounce.Stop(); await GenerateAsync(); }
        else await AnalyseAsync();
    }

    /// <summary>Refresh the analysis window, if it is open, for the drawing just finished.</summary>
    async Task AnalyseAsync()
    {
        if (_analysis is not null && _drawing?.Settings.Mode == ColourMode.Minimal)
        {
            _analysis.Working("The analysis compares tones with the photo, which a Minimal drawing doesn't try to match. Switch to Mono or CMYK.");
            return;
        }
        if (_analysis is null || _photoPath is null || _drawing is not { } drawing || _img is null || _importance is not { } map) return;
        var source = _img.Source;
        string name = Path.GetFileName(_photoPath);
        _analysis.Working("Analysing…");
        try
        {
            var result = await Task.Run(() => PhotoAnalysis.Run(name, source, map, drawing));
            // A newer drawing brings its own analysis.
            if (ReferenceEquals(drawing, _drawing) && !CancelButton.IsEnabled) _analysis?.Show(result, _beforeSuggestion is not null, _beforeAdvice is not null);
        }
        catch (Exception ex) { _analysis?.Working("The analysis failed: " + ex.Message); }
    }

    async Task ApplySuggestion(Advice advice)
    {
        _debounce.Stop();
        bool ours = LookIsOurs;
        _beforeSuggestion = (_settings.Clone(), _advisedLook);
        advice.ApplyTo(_settings);
        _advisedLook = ours ? _settings.Clone() : null;
        RefreshSliders();
        await GenerateAsync();
    }

    async Task UndoSuggestion()
    {
        if (_beforeSuggestion is not { } before) return;
        _debounce.Stop();
        PhotoAdvice.CopyLook(before.settings, _settings);
        _advisedLook = before.advised;
        _beforeSuggestion = null;
        RefreshSliders();
        await GenerateAsync();
    }

    // ---- Estimate ------------------------------------------------------------------
    WalkerSettings? _beforeEstimate;

    /// <summary>
    /// Search the tone settings so the drawing's tone matches the photo, then apply them. Renders the
    /// candidates in parallel, so it takes a few minutes rather than one render per candidate.
    /// </summary>
    async void Estimate_Click(object sender, RoutedEventArgs e)
    {
        if (_photoPath is null) { StatusText.Text = "Open a photo first."; return; }
        _debounce.Stop();
        string key = $"{_photoPath}|{_settings.WorkingSize}|{ImportanceBox.SelectedIndex}|{_importancePng}|{_settings.FaceFinder}|{_settings.FaceParsing}";
        if (_img is null || _importance is null || key != _importanceKey) await GenerateAsync();
        if (_img is null || _importance is null) return;

        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        StopReplay();
        var start = _settings.Clone();
        string seedText = SeedBox.Text, path = _photoPath;
        var source = _img.Source;
        var importance = _importance;

        CancelButton.IsEnabled = true;
        EstimateButton.IsEnabled = false;
        StatusText.Text = "Estimating tone settings…";
        var progress = new Progress<(int done, int total, string stage)>(p =>
        {
            if (cts.IsCancellationRequested) return;
            Progress.Value = (double)p.done / p.total;
            StatusText.Text = $"Estimating ({p.stage}): {p.done} of {p.total} test drawings…";
        });

        await _gate.WaitAsync();
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var est = await Task.Run(() => SettingsEstimator.Estimate(source, importance, start, seedText, progress, cts.Token), cts.Token);
            if (cts.IsCancellationRequested) return;

            _beforeEstimate = start;
            _settings = est.Settings.Clone();
            RefreshSliders();
            var b = est.BestDrawing;
            _drawing = new Drawing
            {
                Width = b.Width, Height = b.Height, Layers = b.Layers, Settings = b.Settings,
                SeedText = b.SeedText, Seed = b.Seed, ImportanceSource = b.ImportanceSource, SourcePath = path,
            };
            await RenderFinishedAsync();
            ViewDrawing.IsChecked = true;
            ShowView();
            UpdateStats();
            UpdatePlotInfo();
            Progress.Value = 1;

            string Change(string name, double a, double c) => Math.Abs(a - c) < 1e-6 ? "" : $"\n{name} {a:0.00} → {c:0.00}";
            string changes = Change("Density", start.Density, est.Settings.Density)
                + Change("Darkness gamma", start.DarknessGamma, est.Settings.DarknessGamma)
                + Change("Light cutoff", start.LightCutoff, est.Settings.LightCutoff)
                + Change("Face budget", start.FaceBudget, est.Settings.FaceBudget);
            EstimateInfo.Text = $"Tone error {est.Before.Score:F1} → {est.After.Score:F1} points (0 = matches the photo)"
                + (changes.Length > 0 ? changes : "\nYour settings were already the best found.")
                + "\n\nDrawing vs photo, darkness:\n" + est.After.Describe();
            EstimateCard.Visibility = Visibility.Visible;
            StatusText.Text = $"Estimated in {sw.Elapsed.TotalSeconds:F0}s from {est.Renders} test drawings.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { StatusText.Text = "Estimate failed: " + ex.Message; }
        finally
        {
            _gate.Release();
            EstimateButton.IsEnabled = true;
            if (_cts == cts) CancelButton.IsEnabled = false;
        }
    }

    // ---- Proof booklet ---------------------------------------------------------------
    async void Booklet_Click(object sender, RoutedEventArgs e)
    {
        if (_photoPath is null) { StatusText.Text = "Open a photo first."; return; }
        var dlg = new SaveFileDialog
        {
            Filter = "PDF, for printing (*.pdf)|*.pdf|HTML page, for the screen (*.html)|*.html",
            FileName = $"{Path.GetFileNameWithoutExtension(_photoPath)}_{Sanitise(SeedBox.Text)}_{_settings.Mode.ToString().ToLowerInvariant()}_booklet",
        };
        if (dlg.ShowDialog(this) == true) await MakeBookletAsync(dlg.FileName);
    }

    /// <summary>Draw the variants and write the booklet to <paramref name="outPath"/> (.pdf or .html), then open it.</summary>
    async Task MakeBookletAsync(string outPath, bool open = true)
    {
        if (_photoPath is null) return;
        _debounce.Stop();
        string key = $"{_photoPath}|{_settings.WorkingSize}|{ImportanceBox.SelectedIndex}|{_importancePng}|{_settings.FaceFinder}|{_settings.FaceParsing}";
        if (_img is null || _importance is null || key != _importanceKey) await GenerateAsync();
        if (_img is null || _importance is null) return;

        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        StopReplay();
        var settings = _settings.Clone();
        string seedText = SeedBox.Text, photoName = Path.GetFileName(_photoPath);
        var source = _img.Source;
        var importance = _importance;

        CancelButton.IsEnabled = true;
        _makingBooklet = true;
        ShowWhatApplies();
        var progress = new Progress<(int done, int total, string stage)>(p =>
        {
            if (cts.IsCancellationRequested) return;
            bool drawing = p.stage == "Drawing";
            Progress.Value = drawing ? 0.8 * p.done / p.total : 0.8 + 0.2 * p.done / p.total;
            StatusText.Text = drawing ? $"Proof booklet: drawing {p.done} of {p.total}…" : $"Proof booklet: {p.stage.ToLowerInvariant()} {p.done} of {p.total}…";
        });

        await _gate.WaitAsync();
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var booklet = await Task.Run(() =>
            {
                var b = ProofBooklet.Build(source, importance, settings, seedText, photoName, 5, null, progress, cts.Token);
                BookletWriter.Write(b, outPath, progress, cts.Token);
                return b;
            }, cts.Token);
            if (cts.IsCancellationRequested) return;
            Progress.Value = 1;
            StatusText.Text = $"Proof booklet written in {sw.Elapsed.TotalSeconds:F0}s: {booklet.Pages.Count} settings, {Path.GetFileName(outPath)}.";
            if (open) try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(outPath) { UseShellExecute = true }); }
            catch { /* no viewer: the file is still written */ }
        }
        catch (OperationCanceledException) { StatusText.Text = "Proof booklet cancelled."; }
        catch (Exception ex) { StatusText.Text = "Proof booklet failed: " + ex.Message; }
        finally
        {
            _gate.Release();
            _makingBooklet = false;
            ShowWhatApplies();
            if (_cts == cts) CancelButton.IsEnabled = false;
        }
    }

    // ---- Movie -------------------------------------------------------------------------
    static readonly int[] MovieLengths = [30, 15, 60];

    async void Movie_Click(object sender, RoutedEventArgs e)
    {
        if (_drawing is null || _photoPath is null) { StatusText.Text = "Open a photo first."; return; }
        var dlg = new SaveFileDialog
        {
            Title = "Save movie (choose its length under “Save as type”)",
            Filter = string.Join("|", MovieLengths.Select(s => $"{s}-second movie (*.mp4)|*.mp4")),
            FileName = $"{Path.GetFileNameWithoutExtension(_photoPath)}_{Sanitise(SeedBox.Text)}_{_drawing.Settings.Mode.ToString().ToLowerInvariant()}_plot",
        };
        if (dlg.ShowDialog(this) == true) await MakeMovieAsync(dlg.FileName, MovieLengths[Math.Clamp(dlg.FilterIndex - 1, 0, MovieLengths.Length - 1)]);
    }

    /// <summary>Save a movie of the current drawing being plotted, then open it.</summary>
    async Task MakeMovieAsync(string outPath, double seconds, bool open = true)
    {
        // The timed copy has the latest plotter speed; the line is the same.
        if ((_timedDrawing?.Layers == _drawing?.Layers ? _timedDrawing : _drawing) is not { } drawing) return;
        _debounce.Stop();
        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        StopReplay();
        CancelButton.IsEnabled = true;
        MovieButton.IsEnabled = false;
        Progress.Value = 0;
        StatusText.Text = "Making the movie…";
        var progress = new Progress<double>(f =>
        {
            if (cts.IsCancellationRequested || !CancelButton.IsEnabled) return;
            Progress.Value = f;
            StatusText.Text = $"Making the movie… {f:P0}";
        });

        await _gate.WaitAsync();
        try
        {
            await Task.Run(() => PlotMovie.Write(drawing, outPath, seconds, progress, cts.Token), cts.Token);
            if (_cts == cts) CancelButton.IsEnabled = false;
            StatusText.Text = $"Movie saved: {Path.GetFileName(outPath)} ({new FileInfo(outPath).Length / 1e6:F0} MB).";
            if (open) try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(outPath) { UseShellExecute = true }); }
            catch { /* no player: the file is still written */ }
        }
        catch (OperationCanceledException) { StatusText.Text = "Movie cancelled."; }
        catch (Exception ex) { StatusText.Text = "Movie failed: " + ex.Message; }
        finally
        {
            _gate.Release();
            MovieButton.IsEnabled = true;
            if (_cts == cts) CancelButton.IsEnabled = false;
        }
    }

    async void UndoEstimate_Click(object sender, RoutedEventArgs e)
    {
        if (_beforeEstimate is null) return;
        _settings = _beforeEstimate;
        _beforeEstimate = null;
        RefreshSliders();
        EstimateCard.Visibility = Visibility.Collapsed;
        await GenerateAsync();
    }

    void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        StatusText.Text = "Cancelled.";
        CancelButton.IsEnabled = false;
    }

    void SeedBox_TextChanged(object sender, TextChangedEventArgs e) => ScheduleRegen();

    void ModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _suppress) return;
        _settings.Mode = (ColourMode)Math.Max(0, ModeBox.SelectedIndex);
        _advise = true; // some advice is for one mode only
        SyncPickers();
        ShowAdvice();
        ScheduleRegen();
    }

    void ImportanceBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        if (ImportanceBox.SelectedIndex == 3)
        {
            var dlg = new OpenFileDialog { Filter = "Greyscale image|*.png;*.jpg;*.bmp|All files|*.*", Title = "Importance map (white = important)" };
            if (dlg.ShowDialog(this) == true) _importancePng = dlg.FileName;
            else { ImportanceBox.SelectedIndex = 0; return; }
        }
        ScheduleRegen();
    }

    // ---- Output --------------------------------------------------------------------
    void ExportSvg_Click(object sender, RoutedEventArgs e)
    {
        if (_drawing is null) { StatusText.Text = "Nothing to export yet."; return; }
        string baseName = $"{Path.GetFileNameWithoutExtension(_photoPath)}_{Sanitise(_drawing.SeedText)}_{_drawing.Settings.Mode.ToString().ToLowerInvariant()}";
        var dlg = new SaveFileDialog { Filter = "SVG|*.svg", FileName = baseName + ".svg" };
        if (dlg.ShowDialog(this) != true) return;
        File.WriteAllText(dlg.FileName, SvgExporter.ToSvg(_drawing));
        File.WriteAllText(Path.ChangeExtension(dlg.FileName, ".json"), _drawing.ToLogJson());
        SavePreview(Path.ChangeExtension(dlg.FileName, ".png"));
        StatusText.Text = $"Exported {Path.GetFileName(dlg.FileName)} with .json plot log and .png preview.";
    }

    void SavePng_Click(object sender, RoutedEventArgs e)
    {
        if (_drawBmp is null) return;
        var dlg = new SaveFileDialog { Filter = "PNG|*.png", FileName = Path.GetFileNameWithoutExtension(_photoPath) + "_preview.png" };
        if (dlg.ShowDialog(this) == true) { SavePreview(dlg.FileName); StatusText.Text = "Saved " + dlg.FileName; }
    }

    void SavePreview(string path)
    {
        if (_drawBmp is null) return;
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(_drawBmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Filter = "Settings|*.json", FileName = "settings.json" };
        if (dlg.ShowDialog(this) == true) File.WriteAllText(dlg.FileName, _settings.ToJson());
    }

    void LoadSettings_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Settings or plot log|*.json" };
        if (dlg.ShowDialog(this) == true) LoadSettings(dlg.FileName);
    }

    void LoadSettings(string path)
    {
        try
        {
            string json = File.ReadAllText(path);
            // Accept a plot log too: take its "Settings" object and seed text.
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("Settings", out var s))
            {
                _settings = WalkerSettings.FromJson(s.GetRawText());
                if (doc.RootElement.TryGetProperty("SeedText", out var seed)) { _suppress = true; SeedBox.Text = seed.GetString(); _suppress = false; }
            }
            else _settings = WalkerSettings.FromJson(json);
            _loadedSettings = true;
            _beforeSuggestion = null;
            _beforeAdvice = _advisedLook = null; // nothing of the advice is left to undo
            RefreshSliders();
            ScheduleRegen();
        }
        catch (Exception ex) { StatusText.Text = "Could not load settings: " + ex.Message; }
    }

    void Defaults_Click(object sender, RoutedEventArgs e)
    {
        // Keep the colour mode, the face models and the physical setup (paper, border, pen, plotter): those describe your kit, not the look.
        var o = _settings;
        _settings = new WalkerSettings
        {
            Mode = o.Mode, PaperWidthMm = o.PaperWidthMm, PaperHeightMm = o.PaperHeightMm, MarginMm = o.MarginMm,
            PenWidthMm = o.PenWidthMm, PenName = o.PenName, Plotter = o.Plotter, PenDownSpeed = o.PenDownSpeed, PlotAcceleration = o.PlotAcceleration,
            FaceFinder = o.FaceFinder, FaceParsing = o.FaceParsing,
        };
        _loadedSettings = false;
        _beforeSuggestion = null;
        _beforeAdvice = _advisedLook = null;
        RefreshSliders();
        ScheduleRegen();
    }

    static string Sanitise(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        var clean = new string(s.Select(c => bad.Contains(c) || c == ' ' ? '-' : c).ToArray());
        return clean.Length > 30 ? clean[..30] : clean;
    }
}
