using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace TaskbarMonitor;

public partial class SettingsWindow : Window
{
    private AppSettings _liveSettings;
    private readonly AppSettings _draft;
    private readonly Action<AppSettings> _onSaved;
    private readonly string _settingsPath;
    private readonly Dictionary<MetricId, TextBox> _warnBoxes = new();
    private readonly Dictionary<MetricId, TextBox> _highBoxes = new();
    private readonly Dictionary<(MetricId Id, Level Level), Button> _colorButtons = new();
    private readonly Dictionary<MetricId, CheckBox> _toggles = new();
    private readonly Dictionary<MetricId, CheckBox> _useColorBoxes = new();
    private readonly Dictionary<MetricId, Button[]> _levelButtons = new();

    private bool _fontModifiedInDialog;
    private bool _suppressFontModified;

    public SettingsWindow(AppSettings current, Action<AppSettings> onSaved, string settingsPath)
    {
        _liveSettings = current;
        _draft = current.Copy();
        _onSaved = onSaved;
        _settingsPath = settingsPath;

        InitializeComponent();

        _suppressFontModified = true;
        FontSlider.Value = PointsForSlider(_draft.FontSize);
        _suppressFontModified = false;
        FontSlider.ValueChanged += (_, _) =>
        {
            if (!_suppressFontModified)
            {
                _fontModifiedInDialog = true;
            }

            UpdateFontLabel();
        };
        UpdateFontLabel();

        UpdateFontDisplay();

        BuildRows();

        // The OS registry is the truth here, not the JSON file: a stale flag would
        // show autostart as on while nothing starts at logon.
        StartWithWindowsBox.IsChecked = AutoStart.IsRegistered(out var autoStartError);
        if (autoStartError is not null)
        {
            StatusText.Text = autoStartError;
        }
    }

    private void UpdateFontLabel() => FontValue.Text = $"{FontSlider.Value:0} pt";

    /// <summary>The slider speaks points (6..12pt), the stored size is DIP; convert both ways.</summary>
    private static double PointsForSlider(double dipSize) =>
        Math.Clamp(AppSettings.DipToPoints(dipSize), AppSettings.MinFontSizePt, AppSettings.MaxFontSizePt);

    private static string StyleLabel(bool bold, bool italic) =>
        (bold, italic) switch
        {
            (true, true) => "굵게+기울임",
            (true, false) => "굵게",
            (false, true) => "기울임",
            _ => "보통",
        };

    /// <summary>Mirrors the draft font onto the button, so the control previews its own result.</summary>
    private void UpdateFontDisplay()
    {
        FontButton.Content = _draft.FontFamily;
        FontButton.FontFamily = new FontFamily(_draft.FontFamily);
        FontButton.FontWeight = _draft.Bold ? FontWeights.Bold : FontWeights.Normal;
        FontButton.FontStyle = _draft.Italic ? FontStyles.Italic : FontStyles.Normal;
        FontStyleValue.Text = StyleLabel(_draft.Bold, _draft.Italic);
    }

    /// <summary>
    /// The native font dialog, as used for colours above. Its size box is pinned so the
    /// slider stays the single source of size; only family and style are read back.
    /// </summary>
    private void OnPickFont(object sender, RoutedEventArgs e)
    {
        // The slider is the live size in points (the draft only takes it on save), so the
        // dialog must open on the slider, not on a stale draft value.
        var size = (float)Math.Clamp(FontSlider.Value, AppSettings.MinFontSizePt, AppSettings.MaxFontSizePt);
        var style = System.Drawing.FontStyle.Regular;
        if (_draft.Bold)
        {
            style |= System.Drawing.FontStyle.Bold;
        }

        if (_draft.Italic)
        {
            style |= System.Drawing.FontStyle.Italic;
        }

        using var dialog = new System.Windows.Forms.FontDialog
        {
            ShowColor = false,
            ShowEffects = false,
            FontMustExist = true,
            MinSize = (int)Math.Round(size),
            MaxSize = (int)Math.Round(size),
        };

        // A GDI+ font holds a native handle: the dialog borrows it, this method owns it.
        var initial = AppSettings.CreatePointFont(_draft.FontFamily, size, style);
        try
        {
            dialog.Font = initial;
            if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK)
            {
                return;
            }

            var picked = dialog.Font;
            _draft.FontFamily = picked.FontFamily.Name;
            _draft.Bold = (picked.Style & System.Drawing.FontStyle.Bold) != 0;
            _draft.Italic = (picked.Style & System.Drawing.FontStyle.Italic) != 0;
            _fontModifiedInDialog = true;
        }
        finally
        {
            initial.Dispose();
        }

        UpdateFontDisplay();
    }

    public void SyncFont(AppSettings updated)
    {
        // Keep the live snapshot current: OnSave falls back to it for font fields the
        // dialog did not touch, so a stale reference would undo right-click menu changes.
        _liveSettings = updated;
        _suppressFontModified = true;
        try
        {
            _draft.FontFamily = updated.FontFamily;
            _draft.FontSize = updated.FontSize;
            _draft.Bold = updated.Bold;
            _draft.Italic = updated.Italic;
            FontSlider.Value = PointsForSlider(updated.FontSize);
            UpdateFontLabel();
            UpdateFontDisplay();
            _fontModifiedInDialog = false;
        }
        finally
        {
            _suppressFontModified = false;
        }
    }

    private void BuildRows()
    {
        foreach (var def in MetricCatalog.All)
        {
            MetricRows.Children.Add(BuildRow(def, _draft.For(def.Id)));
        }
    }

    private FrameworkElement BuildRow(MetricDef def, MetricSettings metric)
    {
        var grid = new Grid { Margin = new Thickness(0, 8, 0, 8) };
        var widths = new[]
        {
            GridLength.Auto,                                // 0 metric toggle
            new GridLength(118),                            // 1 threshold-colour toggle
            GridLength.Auto, new GridLength(64),            // 2/3 주의 label + value
            GridLength.Auto, new GridLength(64),            // 4/5 위험 label + value
            new GridLength(64), new GridLength(64), new GridLength(64), // 6..8 colour swatches
            new GridLength(1, GridUnitType.Star),           // 9 slack
        };
        foreach (var width in widths)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        }

        // Headers, controls and the hint share one grid so labels sit directly above their control.
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var toggle = new CheckBox
        {
            IsChecked = metric.Enabled,
            VerticalAlignment = VerticalAlignment.Center,
            Content = def.Label,
            MinWidth = 88,
            FontWeight = FontWeights.SemiBold,
        };
        AutomationProperties.SetAutomationId(toggle, $"Toggle_{def.Id}");
        toggle.Checked += (_, _) => metric.Enabled = true;
        toggle.Unchecked += (_, _) => metric.Enabled = false;
        _toggles[def.Id] = toggle;
        Grid.SetColumn(toggle, 0);
        Grid.SetRow(toggle, 0);
        Grid.SetRowSpan(toggle, 2);
        grid.Children.Add(toggle);

        var useColors = new CheckBox
        {
            IsChecked = metric.UseThresholdColors,
            Content = "단계별 색상",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
        };
        AutomationProperties.SetAutomationId(useColors, $"UseColors_{def.Id}");
        AutomationProperties.SetName(useColors, $"{def.Label} 단계별 색상 사용");
        _useColorBoxes[def.Id] = useColors;
        Grid.SetColumn(useColors, 1);
        Grid.SetRow(useColors, 0);
        Grid.SetRowSpan(useColors, 2);
        grid.Children.Add(useColors);

        // Foreground is inherited from the system theme; the overlay's dark palette does not apply here.
        AddHeader(grid, "주의", 2);
        AddHeader(grid, "높음", 4);
        AddHeader(grid, "정상", 6);
        AddHeader(grid, "주의", 7);
        AddHeader(grid, "높음", 8);

        var warn = MakeThresholdBox(metric.Warn, $"Warn_{def.Id}");
        warn.TextChanged += (_, _) => metric.Warn = ParseThreshold(warn.Text);
        _warnBoxes[def.Id] = warn;
        Grid.SetColumn(warn, 3);
        Grid.SetRow(warn, 1);
        grid.Children.Add(warn);

        var high = MakeThresholdBox(metric.High, $"High_{def.Id}");
        high.TextChanged += (_, _) => metric.High = ParseThreshold(high.Text);
        _highBoxes[def.Id] = high;
        Grid.SetColumn(high, 5);
        Grid.SetRow(high, 1);
        grid.Children.Add(high);

        var levels = new[] { Level.Normal, Level.Warning, Level.High };
        var swatches = new Button[levels.Length];
        for (var i = 0; i < levels.Length; i++)
        {
            var swatch = MakeColorButton(def, levels[i], metric);
            Grid.SetColumn(swatch, 6 + i);
            Grid.SetRow(swatch, 1);
            grid.Children.Add(swatch);
            swatches[i] = swatch;
        }

        _levelButtons[def.Id] = swatches;
        useColors.Checked += (_, _) =>
        {
            metric.UseThresholdColors = true;
            SetLevelButtonsEnabled(def.Id, true);
        };
        useColors.Unchecked += (_, _) =>
        {
            metric.UseThresholdColors = false;
            SetLevelButtonsEnabled(def.Id, false);
        };
        SetLevelButtonsEnabled(def.Id, metric.UseThresholdColors);

        var unit = new TextBlock
        {
            Text = def.IsTemperature ? "허용 범위 0–120 °C" : "허용 범위 0–100 %",
            Opacity = 0.6,
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        Grid.SetRow(unit, 2);
        Grid.SetColumn(unit, 0);
        Grid.SetColumnSpan(unit, widths.Length);
        grid.Children.Add(unit);

        return new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x26, 0x00, 0x00, 0x00)),
            Child = grid,
        };
    }

    private static void AddHeader(Grid grid, string text, int column)
    {
        var header = new TextBlock
        {
            Text = text,
            FontSize = 11,
            Opacity = 0.7,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(column >= 6 ? 6 : 12, 0, 6, 3),
        };
        Grid.SetColumn(header, column);
        Grid.SetRow(header, 0);
        grid.Children.Add(header);
    }

    private static TextBox MakeThresholdBox(double value, string automationId)
    {
        var box = new TextBox
        {
            Text = MetricCatalog.FormatThreshold(value),
            Width = 60,
            Height = 26,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Right,
        };
        AutomationProperties.SetAutomationId(box, automationId);
        return box;
    }

    private void SetLevelButtonsEnabled(MetricId id, bool enabled)
    {
        foreach (var button in _levelButtons[id])
        {
            button.IsEnabled = enabled;
        }
    }

    private static double ParseThreshold(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : double.NaN;

    private Button MakeColorButton(MetricDef def, Level level, MetricSettings metric)
    {
        var button = new Button
        {
            Width = 58,
            Height = 26,
            Margin = new Thickness(6, 0, 0, 0),
            Padding = new Thickness(0),
            FontSize = 11,
            Foreground = Brushes.Black,
        };
        AutomationProperties.SetAutomationId(button, $"Color_{def.Id}_{level}");
        AutomationProperties.SetName(button, $"{def.Label} {level} 색상");
        button.Click += (_, _) => PickColor(def, level, metric, button);
        PaintColorButton(button, metric.ColorFor(level));
        _colorButtons[(def.Id, level)] = button;
        return button;
    }

    private void PickColor(MetricDef def, Level level, MetricSettings metric, Button button)
    {
        using var dialog = new System.Windows.Forms.ColorDialog
        {
            FullOpen = true,
            AnyColor = true,
        };

        if (AppSettings.TryParseColor(metric.ColorFor(level), out var current))
        {
            dialog.Color = System.Drawing.Color.FromArgb(current.R, current.G, current.B);
        }

        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK)
        {
            return;
        }

        var picked = $"#FF{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}";
        switch (level)
        {
            case Level.High:
                metric.HighColor = picked;
                break;
            case Level.Warning:
                metric.WarnColor = picked;
                break;
            default:
                metric.NormalColor = picked;
                break;
        }

        PaintColorButton(button, picked);
    }

    private static void PaintColorButton(Button button, string color)
    {
        if (AppSettings.TryParseColor(color, out var parsed))
        {
            button.Background = new SolidColorBrush(parsed);
            button.Content = $"#{parsed.R:X2}{parsed.G:X2}{parsed.B:X2}";
            button.Foreground = Brightness(parsed) > 140 ? Brushes.Black : Brushes.White;
        }
        else
        {
            button.Content = color;
        }
    }

    private static int Brightness(Color color) => (color.R * 299 + color.G * 587 + color.B * 114) / 1000;

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (_fontModifiedInDialog)
        {
            _draft.FontSize = AppSettings.PointsToDip(FontSlider.Value);
        }
        else
        {
            _draft.FontFamily = _liveSettings.FontFamily;
            _draft.FontSize = _liveSettings.FontSize;
            _draft.Bold = _liveSettings.Bold;
            _draft.Italic = _liveSettings.Italic;
        }

        var normalized = AppSettings.Normalize(_draft, out var notes);

        if (notes.Count > 0)
        {
            SyncControls(normalized);
            StatusText.Text = string.Join("\n", notes) + "\n값을 확인한 뒤 다시 저장하세요.";
            return;
        }

        var startWithWindows = StartWithWindowsBox.IsChecked == true;

        // Autostart changes only here, on an explicit save, and a refusal leaves the
        // window open with the reason instead of failing silently.
        if (!AutoStart.Apply(startWithWindows, out var autoStartError))
        {
            StatusText.Text = $"자동 실행을 적용하지 못했습니다. {autoStartError}";
            return;
        }

        if (!AppSettings.Save(normalized, _settingsPath, out var error))
        {
            // The registry write already happened: say so rather than implying nothing changed.
            StatusText.Text = $"설정을 저장하지 못했습니다: {error}\n"
                + $"Windows 자동 실행은 {(startWithWindows ? "켜짐" : "꺼짐")} 상태로 반영되었습니다.";
            return;
        }

        _onSaved(normalized);
        Close();
    }

    /// <summary>Pushes normalized values back into the controls after a repair.</summary>
    private void SyncControls(AppSettings settings)
    {
        _liveSettings = settings;
        FontSlider.Value = PointsForSlider(settings.FontSize);
        UpdateFontDisplay();
        foreach (var def in MetricCatalog.All)
        {
            var metric = settings.For(def.Id);
            _toggles[def.Id].IsChecked = metric.Enabled;
            _useColorBoxes[def.Id].IsChecked = metric.UseThresholdColors;
            SetLevelButtonsEnabled(def.Id, metric.UseThresholdColors);
            _warnBoxes[def.Id].Text = MetricCatalog.FormatThreshold(metric.Warn);
            _highBoxes[def.Id].Text = MetricCatalog.FormatThreshold(metric.High);
            foreach (var level in new[] { Level.Normal, Level.Warning, Level.High })
            {
                PaintColorButton(_colorButtons[(def.Id, level)], metric.ColorFor(level));
            }
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();
}
