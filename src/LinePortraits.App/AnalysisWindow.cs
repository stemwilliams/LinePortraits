using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LinePortraits.Core;

namespace LinePortraits.App;

/// <summary>
/// The photo analysis: what the photo is like, how the drawing compares with it, and suggestions to apply. Stays open
/// beside the main window, which refreshes it after every drawing.
/// </summary>
public sealed class AnalysisWindow : Window
{
    readonly StackPanel _body = new() { Margin = new Thickness(24, 20, 24, 20) };
    readonly TextBlock _note = new() { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    readonly Button _undo = new() { Content = "Undo", Height = 32, Margin = new Thickness(8, 0, 0, 0), ToolTip = "Go back to the settings before the last suggestion you applied." };
    readonly Button _copy = new() { Content = "Copy as text", Height = 32, Margin = new Thickness(8, 0, 0, 0), ToolTip = "Copies the measurements, suggestions and changed settings, to paste into a message. The photo itself isn't included." };
    readonly Func<Advice, Task> _apply;
    PhotoAnalysis? _shown;
    double? _errorBefore;

    public AnalysisWindow(Window owner, Func<Advice, Task> apply, Func<Task> undo)
    {
        _apply = apply;
        Owner = owner;
        Resources.MergedDictionaries.Add(owner.Resources); // the theme belongs to the main window
        Title = "Photo analysis";
        Icon = owner.Icon;
        Width = 560; Height = 780; MinWidth = 420; MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Theme("Panel");
        Foreground = Theme("Ink");
        FontFamily = new FontFamily("Segoe UI"); FontSize = 13;

        _note.Style = (Style)FindResource("Note");
        _undo.Click += async (_, _) => { _errorBefore = null; await undo(); };
        _copy.Click += (_, _) =>
        {
            if (_shown is null) return;
            try { Clipboard.SetText(_shown.ToText()); _note.Text = "Copied."; }
            catch (System.Runtime.InteropServices.ExternalException) { _note.Text = "The clipboard is in use by another program. Try again."; }
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Children = { _undo, _copy } };
        DockPanel.SetDock(buttons, Dock.Right);
        var bar = new Border
        {
            BorderBrush = Theme("Line"), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(24, 12, 24, 12),
            Child = new DockPanel { Children = { buttons, _note } },
        };
        DockPanel.SetDock(bar, Dock.Bottom);
        Content = new DockPanel { Children = { bar, new ScrollViewer { Content = _body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } } };
        Working("Analysing…");
    }

    Brush Theme(string key) => (Brush)FindResource(key);

    /// <summary>Nothing can be applied while a drawing is on its way.</summary>
    public void Working(string note)
    {
        _note.Text = note;
        _body.IsEnabled = _undo.IsEnabled = _copy.IsEnabled = false;
        _body.Opacity = 0.5;
    }

    /// <summary>The drawing was cancelled or failed: leave the last analysis readable, but not usable.</summary>
    public void Stopped() => _note.Text = "Out of date: redraw to analyse again.";

    /// <param name="setUp">The advice for the photo has been applied already: what was changed since is a refinement, so don't suggest going back.</param>
    public void Show(PhotoAnalysis a, bool canUndo, bool setUp)
    {
        bool samePhoto = _shown?.PhotoName == a.PhotoName;
        _shown = a;
        _body.Children.Clear();
        _body.Children.Add(Text(a.PhotoName, 20, FontWeights.SemiBold));

        // Suggestions first: they are what the window is for.
        var forPhoto = setUp ? a.ForPhoto with { Changes = [] } : a.ForPhoto;
        var fromPhoto = PhotoAnalysis.Lines(forPhoto, a.Settings);
        var fromDrawing = PhotoAnalysis.Lines(a.ForDrawing, a.Settings);
        Heading("Suggestions");
        if (fromPhoto.Count + fromDrawing.Count == 0) _body.Children.Add(Text("Nothing to change: the settings suit the photo and the drawing matches its tone.", muted: true));
        Suggestion("From this drawing", fromDrawing, a.ForDrawing, a);
        Suggestion("For a photo like this", fromPhoto, forPhoto, a);

        Heading("Drawing against the photo");
        string error = $"Tone error {a.Tone.Score:F1}";
        if (_errorBefore is { } was && samePhoto) error += $", was {was:F1}";
        _body.Children.Add(Text(error + ". 0 matches the photo's light and dark; it says nothing about likeness or style.", muted: true));
        Rows(a.Drawing);

        Heading("The photo");
        Rows(a.Photo);

        _errorBefore = null;
        _body.IsEnabled = _copy.IsEnabled = true;
        _body.Opacity = 1;
        _undo.IsEnabled = canUndo;
        _note.Text = "";
    }

    void Heading(string text) { var t = Text(text, 15, FontWeights.SemiBold); t.Margin = new Thickness(0, 20, 0, 6); _body.Children.Add(t); }

    TextBlock Text(string text, double size = 13, FontWeight? weight = null, bool muted = false) => new()
    {
        Text = text, FontSize = size, FontWeight = weight ?? FontWeights.Normal, TextWrapping = TextWrapping.Wrap,
        Foreground = Theme(muted ? "Muted" : "Ink"),
    };

    void Suggestion(string title, List<string> lines, Advice advice, PhotoAnalysis a)
    {
        if (lines.Count == 0) return;
        var card = new StackPanel { Children = { Text(title, weight: FontWeights.SemiBold) } };
        foreach (string l in lines) { var t = Text("• " + l, 12.5, muted: true); t.Margin = new Thickness(0, 3, 0, 0); card.Children.Add(t); }
        if (!advice.Matches(a.Settings))
        {
            var b = new Button { Content = "Apply", Height = 30, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
            System.Windows.Automation.AutomationProperties.SetName(b, "Apply: " + title);
            b.Click += async (_, _) => { _errorBefore = a.Tone.Score; await _apply(advice); };
            card.Children.Add(b);
        }
        _body.Children.Add(new Border { Background = Theme("Paper"), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 11, 14, 12), Margin = new Thickness(0, 2, 0, 8), Child = card });
    }

    void Rows(IReadOnlyList<Finding> findings)
    {
        var g = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(165) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        foreach (var f in findings)
        {
            int row = g.RowDefinitions.Count;
            g.RowDefinitions.Add(new RowDefinition());
            void Cell(int col, TextBlock t) { t.Margin = new Thickness(0, 4, 12, 4); Grid.SetRow(t, row); Grid.SetColumn(t, col); g.Children.Add(t); }
            Cell(0, Text(f.Label, muted: true));
            Cell(1, Text(f.Words));
            var n = Text(f.Number, muted: true); n.HorizontalAlignment = HorizontalAlignment.Right; Cell(2, n);
        }
        _body.Children.Add(g);
    }
}
