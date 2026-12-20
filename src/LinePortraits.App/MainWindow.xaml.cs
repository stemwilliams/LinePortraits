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
    // ---- Parameter list: drives the generated sliders ----------------------------
    sealed record ParamSpec(string Group, string Property, string Label, double Min, double Max, string Tip, bool IsInt = false)
    {
        public System.Reflection.PropertyInfo Prop { get; } = typeof(WalkerSettings).GetProperty(Property)!;
    }

    static readonly ParamSpec[] Specs =
    [
        new("Walk", nameof(WalkerSettings.BaseStep), "Base step", 0.5, 5, "Step length in px. Darkness and importance shorten it."),
        new("Walk", nameof(WalkerSettings.LightStepMultiplier), "Light-area stride", 1, 8, "How much longer steps get in light areas: sweeping runs."),
        new("Walk", nameof(WalkerSettings.TurnNoise), "Turn noise", 0, 1, "Random turning per step in dark areas. Higher = tighter scribble."),
        new("Walk", nameof(WalkerSettings.Momentum), "Momentum", 0, 0.98, "How long a turn persists. Higher = rounder, loopier curves."),
        new("Walk", nameof(WalkerSettings.LightDamping), "Light damping", 0, 0.95, "How quickly turning settles in light areas. Higher = straighter sweeps."),
        new("Walk", nameof(WalkerSettings.Attraction), "Attraction", 0, 1.5, "Pull towards nearby un-inked darkness."),
        new("Walk", nameof(WalkerSettings.Containment), "Containment", 0, 1, "Turn back at the edge of a dark area instead of looping out over it. Keeps pupils from spreading into blobs."),

        new("Tone", nameof(WalkerSettings.DarknessGamma), "Darkness gamma", 0.5, 3, "Above 1 pushes ink into the shadows."),
        new("Tone", nameof(WalkerSettings.LightCutoff), "Light cutoff", 0, 0.7, "Tones lighter than this are left as paper."),
        new("Tone", nameof(WalkerSettings.Density), "Density", 0.3, 3, "1 = tone matches the photo for this pen and paper. Higher = darker, more passes."),
        new("Tone", nameof(WalkerSettings.PenRadius), "Coverage radius", 0.7, 5, "Radius (px) the pen erases darkness over. Larger = more open line."),
        new("Tone", nameof(WalkerSettings.PathLength), "Max path length", 50, 2000, "Cap per pen, in multiples of the image's long side.", true),
        new("Tone", nameof(WalkerSettings.CompletionThreshold), "Stop at remaining", 0.01, 0.3, "Stop when this fraction of the darkness is still un-inked."),

        new("Face", nameof(WalkerSettings.ImportanceStrength), "Legibility", 0, 1, "0 = pure scribble, 1 = crisp likeness."),
        new("Face", nameof(WalkerSettings.FaceBudget), "Face budget", 0.1, 0.9, "Target share of the line spent inside the face."),
        new("Face", nameof(WalkerSettings.EdgeFollow), "Edge following", 0, 1, "Follow eyelid and lip edges in important areas."),
        new("Face", nameof(WalkerSettings.CatchlightMm), "Catchlight size (mm)", 0, 3, "Minimum white spot kept at each eye highlight; the line steers around it. 0 = exact detected size."),

        new("Colour", nameof(WalkerSettings.BlackGeneration), "Black generation", 0, 1, "How much grey moves from C, M, Y into the black pen."),
        new("Colour", nameof(WalkerSettings.LayerVariation), "Layer variation", 0, 0.5, "How differently each CMYK pen walks."),

        new("Paper & pen", nameof(WalkerSettings.PenWidthMm), "Pen width (mm)", 0.1, 1.5, "Physical line width. Drives the preview and the tone model."),
        new("Paper & pen", nameof(WalkerSettings.PaperWidthMm), "Paper width (mm)", 100, 600, "A4 = 210, A3 = 297.", true),
        new("Paper & pen", nameof(WalkerSettings.PaperHeightMm), "Paper height (mm)", 100, 850, "A4 = 297, A3 = 420.", true),
        new("Paper & pen", nameof(WalkerSettings.MarginMm), "Margin (mm)", 0, 50, "Blank border around the drawing.", true),
        new("Paper & pen", nameof(WalkerSettings.WorkingSize), "Working size (px)", 300, 1600, "Long side of the simulation image. Higher = finer, slower.", true),
    ];

    const double PreviewScale = 2.0;

    WalkerSettings _settings = new();
    readonly List<(ParamSpec spec, Slider slider, TextBlock value)> _sliders = [];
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
    void BuildSliders()
    {
        string? group = null;
        foreach (var spec in Specs)
        {
            if (spec.Group != group)
            {
                group = spec.Group;
                ParamPanel.Children.Add(new TextBlock { Text = group, Style = (Style)FindResource("Header") });
            }
            var label = new TextBlock { Text = spec.Label, ToolTip = spec.Tip };
            var value = new TextBlock { HorizontalAlignment = HorizontalAlignment.Right, Foreground = Brushes.Gray, FontFamily = new FontFamily("Consolas") };
            var head = new DockPanel();
            DockPanel.SetDock(value, Dock.Right);
            head.Children.Add(value);
            head.Children.Add(label);
            var slider = new Slider
            {
                Minimum = spec.Min, Maximum = spec.Max, ToolTip = spec.Tip,
                IsSnapToTickEnabled = spec.IsInt, TickFrequency = spec.IsInt ? 1 : (spec.Max - spec.Min) / 200,
                Margin = new Thickness(0, 0, 0, 4),
            };
            slider.ValueChanged += (_, e) =>
            {
                if (_suppress) return;
                object v = spec.IsInt ? (object)(spec.Prop.PropertyType == typeof(int) ? (int)Math.Round(e.NewValue) : Math.Round(e.NewValue)) : e.NewValue;
                spec.Prop.SetValue(_settings, v);
                value.Text = Format(spec);
                ScheduleRegen();
            };
            ParamPanel.Children.Add(head);
            ParamPanel.Children.Add(slider);
            _sliders.Add((spec, slider, value));
        }
        RefreshSliders();
    }

    string Format(ParamSpec spec)
    {
        double v = Convert.ToDouble(spec.Prop.GetValue(_settings), CultureInfo.InvariantCulture);
        return spec.IsInt ? v.ToString("0", CultureInfo.InvariantCulture) : v.ToString("0.00", CultureInfo.InvariantCulture);
    }

    void RefreshSliders()
    {
        _suppress = true;
        foreach (var (spec, slider, value) in _sliders)
        {
            slider.Value = Convert.ToDouble(spec.Prop.GetValue(_settings), CultureInfo.InvariantCulture);
            value.Text = Format(spec);
        }
        ModeBox.SelectedIndex = _settings.Mode == ColourMode.Cmyk ? 1 : 0;
        _suppress = false;
    }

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
        int impMode = ImportanceBox.SelectedIndex;
        string path = _photoPath;
        string? png = _importancePng;

        CancelButton.IsEnabled = true;
        StatusText.Text = "Generating…";
        var progress = new Progress<(int layer, int layers, double f)>(p =>
        {
            if (cts.IsCancellationRequested) return;
            Progress.Value = (p.layer + Math.Min(1, p.f)) / p.layers;
            StatusText.Text = p.layers > 1 ? $"Walking pen {p.layer + 1} of {p.layers}…" : "Walking…";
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
                if (_img is null || _img.Path != path || Math.Max(_img.Width, _img.Height) != settings.WorkingSize)
                {
                    _img?.Dispose();
                    _img = ImageLoader.Load(path, settings.WorkingSize);
                    newImage = true;
                }
                string key = $"{path}|{settings.WorkingSize}|{impMode}|{png}";
                if (key != _importanceKey || _importance is null)
                {
                    OpenCvSharp.Point2f[] landmarks = [];
                    switch (impMode)
                    {
                        case 0:
                            var fa = FaceImportance.Analyse(_img);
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
                    _importanceKey = key;
                    newImportance = true;
                    var overlay = Overlays.ImportanceOverlay(_img, _importance, landmarks);
                    _overlayBmpPending = Freeze(BitmapSource.Create(_img.Width, _img.Height, 96, 96, PixelFormats.Bgra32, null, overlay, _img.Width * 4));
                }
                if (newImage)
                    _photoBmpPending = Freeze(BitmapSource.Create(_img.Width, _img.Height, 96, 96, PixelFormats.Bgra32, null, _img.ToBgra(), _img.Width * 4));

                return PortraitGenerator.Generate(_img.Source, _importance!, settings, seedText, path, progress, cts.Token);
            }, cts.Token);

            if (newImage) _photoBmp = _photoBmpPending;
            if (newImportance) { _overlayBmp = _overlayBmpPending; if (info is not null) ImportanceInfo.Text = info; }
            if (cts.IsCancellationRequested) return;

            _drawing = drawing;
            await RenderFinishedAsync();
            ShowView();
            Progress.Value = 1;
            StatusText.Text = $"Done in {sw.Elapsed.TotalSeconds:F1}s – seed {drawing.Seed} (\"{seedText}\").";
            UpdateStats();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            StatusText.Text = "Error: " + ex.Message;
        }
        finally
        {
            _gate.Release();
            if (_cts == cts) CancelButton.IsEnabled = false;
        }
    }

    BitmapSource? _photoBmpPending, _overlayBmpPending;

    static BitmapSource Freeze(BitmapSource b) { b.Freeze(); return b; }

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
        var lines = _drawing.Layers.Select(l =>
            $"{l.Ink.Name,-8}{l.LengthPx * layout.MmPerPx / 1000,6:F1} m  {l.Completion,4:P0} done  face {l.FaceShare,4:P0}");
        StatsText.Text = string.Join("\n", lines) +
            $"\nink/pass {Walker.InkPerPass(_drawing.Settings, _drawing.Width, _drawing.Height):F2}   importance: {_drawing.ImportanceSource}";
    }

    // ---- Replay --------------------------------------------------------------------
    void Play_Click(object sender, RoutedEventArgs e)
    {
        if (_drawing is null || _renderer is null) return;
        if (_playing) { StopReplay(); return; }
        _renderer.Clear();
        _playLayer = 0; _playIndex = 0;
        _playing = true;
        PlayButton.Content = "■ Stop";
        ViewDrawing.IsChecked = true;
        CompositionTarget.Rendering += OnFrame;
    }

    void OnFrame(object? sender, EventArgs e)
    {
        if (!_playing || _drawing is null || _renderer is null || _buf is null) return;
        int budget = (int)Math.Pow(10, SpeedSlider.Value);
        while (budget > 0 && _playLayer < _drawing.Layers.Count)
        {
            var layer = _drawing.Layers[_playLayer];
            int to = Math.Min(layer.Points.Count - 1, _playIndex + budget);
            _renderer.DrawRange(layer.Ink, layer.Points, _playIndex, to);
            budget -= to - _playIndex;
            _playIndex = to;
            if (_playIndex >= layer.Points.Count - 1) { _playLayer++; _playIndex = 0; }
        }
        _renderer.CopyToBgra(_buf);
        _drawBmp!.WritePixels(new Int32Rect(0, 0, _renderer.Width, _renderer.Height), _buf, _renderer.Width * 4, 0);
        if (_playLayer < _drawing.Layers.Count)
        {
            var l = _drawing.Layers[_playLayer];
            StatusText.Text = $"Replaying {l.Ink.Name}: {_playIndex:N0} / {l.Points.Count:N0} points";
        }
        else
        {
            StopReplay();
            StatusText.Text = "Replay finished.";
        }
    }

    void StopReplay()
    {
        if (!_playing) return;
        _playing = false;
        CompositionTarget.Rendering -= OnFrame;
        PlayButton.Content = "▶ Replay";
    }

    async void Finish_Click(object sender, RoutedEventArgs e)
    {
        StopReplay();
        await RenderFinishedAsync();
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
        _photoPath = path;
        Title = $"Line Portraits – {Path.GetFileName(path)}";
        if (SeedBox.Text is "" or "hello") { _suppress = true; SeedBox.Text = Path.GetFileNameWithoutExtension(path); _suppress = false; }
        await GenerateAsync();
    }

    async void Generate_Click(object sender, RoutedEventArgs e) { _debounce.Stop(); await GenerateAsync(); }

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
        _settings.Mode = ModeBox.SelectedIndex == 1 ? ColourMode.Cmyk : ColourMode.Mono;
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
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            string json = File.ReadAllText(dlg.FileName);
            // Accept a plot log too: take its "Settings" object and seed text.
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("Settings", out var s))
            {
                _settings = WalkerSettings.FromJson(s.GetRawText());
                if (doc.RootElement.TryGetProperty("SeedText", out var seed)) { _suppress = true; SeedBox.Text = seed.GetString(); _suppress = false; }
            }
            else _settings = WalkerSettings.FromJson(json);
            RefreshSliders();
            ScheduleRegen();
        }
        catch (Exception ex) { StatusText.Text = "Could not load settings: " + ex.Message; }
    }

    void Defaults_Click(object sender, RoutedEventArgs e)
    {
        var mode = _settings.Mode;
        _settings = new WalkerSettings { Mode = mode };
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
