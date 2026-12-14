using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace TaskbarMonitor;

public partial class MainWindow : Window
{
    private static readonly Color MutedColor = Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF);

    /// <summary>A tick slower than this is a freeze in progress; it is written to the log.</summary>
    private const double SlowTickMs = 2000;

    private readonly MonitorService _monitor = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<MetricId, GdiText> _values = new();
    private readonly string _settingsPath;

    private AppSettings _settings;
    private SettingsWindow? _settingsWindow;
    private Snapshot? _last;
    private Rect _appliedBounds = Rect.Empty;
    private Rect _taskbarRect = Rect.Empty;
    private bool _dragging;
    private double _dragStartLeftDip;
    private double _dragStartCursorPx;
    private double _dragDpiScale;
    private bool _hidden;
    private string? _status;
    private string? _settingsError;
    private TaskbarSurface? _surface;
    private Taskbar.TopmostGuard? _topmostGuard;
    private IntPtr _taskbar;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string className, string? title);

    public MainWindow(AppSettings settings, string? settingsPath = null)
    {
        _settings = settings;
        _settingsPath = settingsPath ?? AppSettings.FilePath;
        InitializeComponent();
        InitializeAppearanceMenu();
        ApplySettings(settings);

        // Place the strip before the window is shown, so it never flashes at a desktop position.
        RecomputePlacement(allowShow: false);

        Loaded += (_, _) =>
        {
            Content = null;
            Hide();
            RecomputePlacement(allowShow: true);
            _ = Task.Run(PollLoopAsync);
        };

        Closed += (_, _) =>
        {
            _surface?.Dispose();
            _topmostGuard?.Dispose();
            _cts.Cancel();
            _monitor.Dispose();
            _settingsWindow?.Close();
            // The overlay is the whole app; closing it (WM_CLOSE or the menu) exits.
            Application.Current.Shutdown();
        };
    }

    /// <summary>
    /// Sink for problems the overlay cannot show itself. The window that owns the tooltip is
    /// hidden and has no content, so <see cref="RefreshTooltip"/> alone would be invisible.
    /// </summary>
    public Action<string>? ErrorNotifier { get; set; }

    public void ReportSettingsError(string message)
    {
        _settingsError = message;
        RefreshTooltip();
        ErrorNotifier?.Invoke(message);
    }

    /// <summary>
    /// Brings the overlay back on demand (tray menu) after the shell hid it, then re-anchors
    /// it and re-asserts topmost. If the taskbar really is gone, it hides again - there is no
    /// band to sit in.
    /// </summary>
    public void ShowOverlay()
    {
        RecomputePlacement(allowShow: true);
    }

    /// <summary>Verification hook: opens the settings window without a mouse gesture.</summary>
    public void OpenSettings()
    {
        if (_settingsWindow is not null)
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(_settings, OnSettingsSaved, _settingsPath);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private void OnSettingsSaved(AppSettings updated)
    {
        _settings = updated;
        ApplySettings(updated);
        UpdateMenuCheckedStates();
    }

    private void ApplySettings(AppSettings settings)
    {
        // The overlay is text-only: the panel background is intentionally not painted,
        // so the taskbar shows through (settings.Background no longer renders here).
        RebuildPanel();
        if (_last is not null)
        {
            ApplySnapshot(_last);
        }

        if (IsLoaded)
        {
            RecomputePlacement(allowShow: true);
        }
    }

    /// <summary>
    /// Re-anchors the overlay inside the real taskbar band: it inspects the live
    /// taskbar, fills the leftmost free gap wide enough for the strip, and clamps
    /// to the band. Called on startup, on every settings change and on each poll
    /// tick, so size, taskbar and free-space changes are all covered.
    ///
    /// The window is only touched when the computed bounds actually move: a layered
    /// topmost window that is re-positioned every tick visibly blinks over the taskbar,
    /// and a poll where nothing changed has nothing to apply.
    /// </summary>
    private void RecomputePlacement(bool allowShow)
    {
        var state = Taskbar.Probe(_surface?.Handle ?? IntPtr.Zero);
        if (!state.Found || !state.Visible)
        {
            HideOverlay();
            return;
        }

        if (allowShow)
        {
            var taskbar = FindWindowW("Shell_TrayWnd", null);
            if (_surface is null || !_surface.IsAlive || _taskbar != taskbar)
            {
                _surface?.Dispose();
                _topmostGuard?.Dispose();
                _surface = new TaskbarSurface(Root, OpenOverlayMenu, OnDragStart, OnDragMove, OnDragEnd);
                _topmostGuard = new Taskbar.TopmostGuard(_surface.Handle);
                _taskbar = taskbar;
                _appliedBounds = Rect.Empty;
            }
        }

        // Unclamped content size, measured without resizing the live window, so an
        // oversized strip is reported instead of hidden.
        Root.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var desired = Root.DesiredSize;

        var placement = TaskbarLayout.Compute(
            state.Rect,
            state.Occupied,
            desired.Width,
            desired.Height,
            keep: _appliedBounds.IsEmpty ? SavedKeep(state.Rect, desired.Width) : _appliedBounds);
        _taskbarRect = state.Rect;
        ApplyPlacement(placement, allowShow);

        if (!placement.Fits)
        {
            SetStatusTooltip(placement.Constraint);
        }
    }

    private void ApplyPlacement(OverlayPlacement placement, bool allowShow)
    {
        if (allowShow && _surface is not null)
        {
            var scale = VisualTreeHelper.GetDpi(Root).DpiScaleX;
            var bounds = placement.Bounds;
            if (!SameBounds(bounds, _appliedBounds) || _hidden)
            {
                // Screen-relative: the surface is a top-level window, not a taskbar child.
                _surface.Place(
                    (int)Math.Round(bounds.Left * scale),
                    (int)Math.Round(bounds.Top * scale),
                    (int)Math.Round(bounds.Width * scale),
                    (int)Math.Round(bounds.Height * scale));
                _appliedBounds = bounds;
            }
            _surface.Render();
            _hidden = false;
            return;
        }

        // Same bounds as already applied: re-applying only re-positions the layered
        // window, which flashes the strip without changing anything on screen.
        if (SameBounds(placement.Bounds, _appliedBounds)) return;

        _appliedBounds = placement.Bounds;
        // Explicit size, not SizeToContent: a window that re-sizes itself whenever a
        // reading gains or loses a digit re-positions the layered surface every tick.
        Width = placement.Bounds.Width;
        Height = placement.Bounds.Height;

        if (Math.Abs(Left - placement.Bounds.Left) > 0.5)
        {
            Left = placement.Bounds.Left;
        }

        if (Math.Abs(Top - placement.Bounds.Top) > 0.5)
        {
            Top = placement.Bounds.Top;
        }

        if (IsLoaded)
        {
            UpdateLayout();
            // The shell can climb above this topmost overlay and bury it inside the
            // opaque taskbar band; re-assert topmost whenever that has happened.
        }
    }

    private static bool SameBounds(Rect a, Rect b) =>
        !b.IsEmpty
        && Math.Abs(a.Left - b.Left) < 0.5
        && Math.Abs(a.Top - b.Top) < 0.5
        && Math.Abs(a.Width - b.Width) < 0.5
        && Math.Abs(a.Height - b.Height) < 0.5;

    /// <summary>Hides the overlay while the taskbar is slid away or a fullscreen app owns the shell.</summary>
    private void HideOverlay()
    {
        if (_hidden || !IsLoaded)
        {
            return;
        }

        _surface?.Hide();
        _hidden = true;
    }

    /// <summary>Weight/slant the overlay text is drawn with, as a GDI+ style.</summary>
    private System.Drawing.FontStyle MetricFontStyle =>
        (_settings.Bold ? System.Drawing.FontStyle.Bold : System.Drawing.FontStyle.Regular) |
        (_settings.Italic ? System.Drawing.FontStyle.Italic : System.Drawing.FontStyle.Regular);

    private void RebuildPanel()
    {
        // Draw at exactly the configured point size. The reference overlay renders its
        // text at the chosen size and lets the taskbar band clip; shrinking the display
        // size to fit (the previous behaviour) made the drawn size differ from the
        // configured one, which is the size mismatch being fixed here.
        BuildMetrics(_settings.FontSize, MetricCatalog.Visible(_settings));
    }

    /// <summary>
    /// Lays the five metrics out on a fixed 3x2 grid: usage on the top row and the
    /// temperature directly below it in the same column, so a reading and its
    /// temperature share one column width and read as a pair. RAM has no temperature,
    /// so its second-row cell stays empty. All three columns and both rows stay in the
    /// grid even when metrics are off, so a disabled metric leaves an empty cell
    /// instead of shifting the others.
    /// </summary>
    private void BuildMetrics(double font, IReadOnlyList<MetricId> visible)
    {
        MetricsPanel.Children.Clear();
        MetricsPanel.ColumnDefinitions.Clear();
        MetricsPanel.RowDefinitions.Clear();
        _values.Clear();

        if (visible.Count == 0)
        {
            MetricsPanel.Children.Add(new GdiText
            {
                Text = "표시할 지표 없음 · 우클릭 설정",
                Family = _settings.FontFamily,
                PointSize = AppSettings.DipToPoints(font),
                FontStyle = MetricFontStyle,
                Color = MutedColor,
                VerticalAlignment = VerticalAlignment.Center,
            });
            return;
        }

        var set = new HashSet<MetricId>(visible);

        // Fixed topology: column 0 CPU, column 1 GPU, column 2 RAM; row 0 usage, row 1 temperature.
        const int columns = 3;
        const int rows = 2;
        for (var i = 0; i < columns; i++)
        {
            MetricsPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        }

        for (var i = 0; i < rows; i++)
        {
            MetricsPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        // Only a column that actually holds a metric is separated from its neighbour:
        // an all-off column collapses to zero width and must not leave a trailing gap.
        var populated = new[]
        {
            set.Contains(MetricId.Cpu) || set.Contains(MetricId.CpuTemp),
            set.Contains(MetricId.Gpu) || set.Contains(MetricId.GpuTemp),
            set.Contains(MetricId.Mem),
        };
        var lastPopulated = Array.FindLastIndex(populated, p => p);
        var hasTemperatureRow = set.Contains(MetricId.CpuTemp) || set.Contains(MetricId.GpuTemp);

        void Place(MetricId id, int column, int row)
        {
            // The grid keeps every cell; a metric that is off simply gets none, so a
            // disabled half never leaks in as a ghost N/A and the others do not move.
            if (!set.Contains(id))
            {
                return;
            }

            var rightGap = column < lastPopulated ? 12 : 0;
            var belowGap = row == 0 && hasTemperatureRow ? 1 : 0;
            var cell = MakeCell(id, font, new Thickness(0, 0, rightGap, belowGap));
            Grid.SetColumn(cell, column);
            Grid.SetRow(cell, row);
            MetricsPanel.Children.Add(cell);
        }

        Place(MetricId.Cpu, 0, 0);
        Place(MetricId.CpuTemp, 0, 1);
        Place(MetricId.Gpu, 1, 0);
        Place(MetricId.GpuTemp, 1, 1);
        Place(MetricId.Mem, 2, 0);
    }

    /// <summary>
    /// The overlay prints usage and its temperature in the same column, so the temperature
    /// cell reuses the plain metric name; the °C unit already marks it as a reading. The
    /// settings window keeps the full label.
    /// </summary>
    private static string OverlayLabel(MetricDef def) =>
        def.Label.Replace(" 온도", string.Empty, StringComparison.Ordinal);

    private FrameworkElement MakeCell(MetricId id, double font, Thickness margin)
    {
        var def = MetricCatalog.Get(id);
        var pointSize = AppSettings.DipToPoints(font);
        var style = MetricFontStyle;
        var cell = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = margin,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(cell, $"Metric_{id}");

        cell.Children.Add(new GdiText
        {
            Text = OverlayLabel(def),
            Family = _settings.FontFamily,
            PointSize = pointSize,
            FontStyle = style,
            Color = MutedColor,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var value = new GdiText
        {
            Text = "N/A",
            Family = _settings.FontFamily,
            PointSize = pointSize,
            FontStyle = style,
            Color = MutedColor,
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        cell.Children.Add(value);

        _values[id] = value;
        return cell;
    }

    private async Task PollLoopAsync()
    {
        // PeriodicTimer never overlaps: the next tick is awaited only after the work returns.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                // One bad tick must not end monitoring for the rest of the session. A
                // sample that throws is retried on the next tick; the previous failure
                // is what the tooltip and the log report.
                var started = Stopwatch.GetTimestamp();
                Snapshot snapshot;
                try
                {
                    snapshot = _monitor.Sample(_settings);
                }
                catch (Exception ex)
                {
                    Diagnostics.Log($"sample threw: {ex.GetType().Name}: {ex.Message}");
                    await TryReportOnUiAsync($"모니터링 샘플 실패: {ex.Message}");
                    continue;
                }

                if (_cts.IsCancellationRequested)
                {
                    break;
                }

                // Async dispatch: the sampling thread never waits on the UI thread, so a
                // busy UI (heavy load, DWM stall) slows the display instead of wedging
                // the loop, and shutdown cannot deadlock behind an Invoke.
                await Dispatcher.InvokeAsync(
                    () =>
                    {
                        try
                        {
                            var uiStart = Stopwatch.GetTimestamp();
                            ApplySnapshot(snapshot);
                            // Left-dragging owns placement until the mouse is released.
                            if (!_dragging)
                            {
                                RecomputePlacement(allowShow: true);
                            }

                            var tickMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                            var uiMs = Stopwatch.GetElapsedTime(uiStart).TotalMilliseconds;
                            if (tickMs > SlowTickMs || uiMs > SlowTickMs)
                            {
                                Diagnostics.Log($"slow tick: total={tickMs:F0}ms ui={uiMs:F0}ms");
                            }
                        }
                        catch (Exception ex)
                        {
                            // A failed resize/blit must not stop the next tick.
                            Diagnostics.Log($"ui update threw: {ex.GetType().Name}: {ex.Message}");
                        }
                    },
                    DispatcherPriority.Normal,
                    _cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is TaskCanceledException or InvalidOperationException)
        {
            // The window closed mid-dispatch; nothing left to update.
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"poll loop stopped: {ex.GetType().Name}: {ex.Message}");
            await TryReportOnUiAsync($"모니터링이 중단되었습니다: {ex.Message}");
        }
    }

    /// <summary>Reports on the UI thread without blocking the sampling thread behind it.</summary>
    private async Task TryReportOnUiAsync(string message)
    {
        try
        {
            if (!_cts.IsCancellationRequested)
            {
                await Dispatcher.InvokeAsync(
                    () =>
                    {
                        SetStatusTooltip(message);
                        ErrorNotifier?.Invoke(message);
                    },
                    DispatcherPriority.Normal,
                    _cts.Token);
            }
        }
        catch (Exception ex) when (ex is TaskCanceledException or InvalidOperationException)
        {
        }
    }

    private void ApplySnapshot(Snapshot snapshot)
    {
        _last = snapshot;

        foreach (var reading in snapshot.Readings)
        {
            if (!_values.TryGetValue(reading.Id, out var value))
            {
                continue;
            }

            var def = MetricCatalog.Get(reading.Id);
            value.Text = MetricCatalog.FormatValue(def, reading.Value);

            if (reading.Value is double number)
            {
                var metric = _settings.For(reading.Id);
                value.Color = ColorOr(metric.ResolveColor(number), MetricCatalog.DefaultNormal);
            }
            else
            {
                value.Color = MutedColor;
            }

            value.ToolTip = reading.Error;
        }

        SetStatusTooltip(snapshot.HardwareError is null
            ? snapshot.GpuName
            : $"{snapshot.HardwareError}\nGPU: {snapshot.GpuName ?? "인식되지 않음"}");
    }

    private void SetStatusTooltip(string? message)
    {
        _status = string.IsNullOrEmpty(message) ? null : message;
        RefreshTooltip();
    }

    private void RefreshTooltip()
    {
        var lines = new List<string>();
        if (!string.IsNullOrEmpty(_settingsError))
        {
            lines.Add(_settingsError);
        }

        if (!string.IsNullOrEmpty(_status))
        {
            lines.Add(_status);
        }

        ToolTip = lines.Count == 0 ? null : string.Join("\n", lines);
    }

    private void InitializeAppearanceMenu()
    {
        for (var size = AppSettings.MinFontSizePt; size <= AppSettings.MaxFontSizePt; size++)
        {
            var item = new MenuItem
            {
                Header = size == AppSettings.DefaultFontPt ? $"{size}pt (기본)" : $"{size}pt",
                Tag = size,
                IsCheckable = true,
            };
            AutomationProperties.SetAutomationId(item, $"FontSize_{size}");
            var targetSize = size;
            item.Click += (_, _) => SaveAppearance("FontSize", targetSize);
            fontSize.Items.Add(item);
        }

        var families = AppSettings.GetFilteredFontFamilies();
        foreach (var name in families)
        {
            var item = new MenuItem
            {
                Header = name,
                IsCheckable = true,
            };
            AutomationProperties.SetAutomationId(item, $"FontFamily_{name}");
            var targetName = name;
            item.Click += (_, _) => SaveAppearance("FontFamily", targetName);
            fontFamily.Items.Add(item);
        }

        UpdateMenuCheckedStates();
    }

    private void UpdateMenuCheckedStates()
    {
        if (bold is not null)
        {
            bold.IsChecked = _settings.Bold;
        }

        var currentPt = (int)Math.Round(AppSettings.DipToPoints(_settings.FontSize));
        var isPtExact = Math.Abs(AppSettings.DipToPoints(_settings.FontSize) - currentPt) < 0.25;

        if (fontSize is not null)
        {
            foreach (var item in fontSize.Items.OfType<MenuItem>())
            {
                if (item.Tag is int s)
                {
                    item.IsChecked = isPtExact && s == currentPt;
                }
            }
        }

        if (fontFamily is not null)
        {
            foreach (var item in fontFamily.Items.OfType<MenuItem>())
            {
                item.IsChecked = string.Equals(item.Header as string, _settings.FontFamily, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    public void SaveAppearance(string? name, object? value)
    {
        try
        {
            if (name is null)
            {
                _settings.FontFamily = AppSettings.DefaultFontFamily;
                _settings.FontSize = AppSettings.PointsToDip(AppSettings.DefaultFontPt);
                _settings.Bold = false;
                _settings.Italic = false;
            }
            else if (string.Equals(name, "Bold", StringComparison.OrdinalIgnoreCase))
            {
                _settings.Bold = value switch
                {
                    int i => i != 0,
                    bool b => b,
                    string s when int.TryParse(s, out var i) => i != 0,
                    string s when bool.TryParse(s, out var b) => b,
                    _ => false,
                };
            }
            else if (string.Equals(name, "FontSize", StringComparison.OrdinalIgnoreCase))
            {
                var pt = value switch
                {
                    int i => i,
                    double d => (int)Math.Round(d),
                    string s when int.TryParse(s, out var i) => i,
                    _ => AppSettings.DefaultFontPt,
                };

                if (pt >= AppSettings.MinFontSizePt && pt <= AppSettings.MaxFontSizePt)
                {
                    _settings.FontSize = AppSettings.PointsToDip(pt);
                }
            }
            else if (string.Equals(name, "FontFamily", StringComparison.OrdinalIgnoreCase))
            {
                _settings.FontFamily = value?.ToString() ?? AppSettings.DefaultFontFamily;
            }

            _ = AppSettings.Normalize(_settings, out _);
            if (!AppSettings.Save(_settings, _settingsPath, out var saveError))
            {
                ReportSettingsError($"글꼴 설정 저장 실패: {saveError}");
            }
            else
            {
                _settingsError = null;
            }

            LoadAppearance();
        }
        catch (Exception ex)
        {
            ReportSettingsError($"글꼴 설정 적용 실패: {ex.Message}");
        }
    }

    public void LoadAppearance()
    {
        if (File.Exists(_settingsPath))
        {
            // A failed read returns defaults; adopting them would silently reset the strip and
            // the next save would overwrite the user's file with those defaults.
            var loaded = AppSettings.Load(_settingsPath, out var loadError);
            if (loadError is null)
            {
                _settings = loaded;
            }
            else
            {
                ReportSettingsError(loadError);
            }
        }

        var families = AppSettings.GetFilteredFontFamilies();
        if (!families.Any(f => string.Equals(f, _settings.FontFamily, StringComparison.OrdinalIgnoreCase)))
        {
            _settings.FontFamily = AppSettings.DefaultFontFamily;
        }

        var pt = AppSettings.DipToPoints(_settings.FontSize);
        if (pt < AppSettings.MinFontSizePt || pt > AppSettings.MaxFontSizePt)
        {
            _settings.FontSize = AppSettings.PointsToDip(AppSettings.DefaultFontPt);
        }

        ApplySettings(_settings);
        UpdateMenuCheckedStates();
        _settingsWindow?.SyncFont(_settings);
    }

    private void OnBoldClick(object sender, RoutedEventArgs e) =>
        SaveAppearance("Bold", bold.IsChecked);

    private void OnRestoreDefaultsClick(object sender, RoutedEventArgs e) =>
        SaveAppearance(null, 0);

    private void OnDragStart(int screenX)
    {
        if (_surface is null || _appliedBounds.IsEmpty || _taskbarRect.IsEmpty || !_surface.IsAlive)
        {
            return;
        }

        _dragging = true;
        _dragDpiScale = VisualTreeHelper.GetDpi(Root).DpiScaleX;
        _dragStartLeftDip = _appliedBounds.Left;
        _dragStartCursorPx = screenX;
    }

    private void OnDragMove(int screenX)
    {
        if (!_dragging || _surface is null || _taskbarRect.IsEmpty)
        {
            return;
        }

        var maxLeft = Math.Max(_taskbarRect.Right - _appliedBounds.Width, _taskbarRect.Left);
        var left = Math.Clamp(
            _dragStartLeftDip + (screenX - _dragStartCursorPx) / _dragDpiScale,
            _taskbarRect.Left, maxLeft);

        // This runs inside a native message handler: an escaping exception would take the
        // process down, and a refused move is not worth more than a dropped frame.
        try
        {
            _surface.Place(
                (int)Math.Round(left * _dragDpiScale),
                (int)Math.Round(_appliedBounds.Top * _dragDpiScale),
                (int)Math.Round(_appliedBounds.Width * _dragDpiScale),
                (int)Math.Round(_appliedBounds.Height * _dragDpiScale));
            _appliedBounds = new Rect(left, _appliedBounds.Top, _appliedBounds.Width, _appliedBounds.Height);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Diagnostics.Log($"drag move failed: {ex.Message}");
        }
    }

    private void OnDragEnd() => EndDrag();

    private void EndDrag()
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;

        if (_taskbarRect.IsEmpty)
        {
            return;
        }

        // Taskbar-relative DIP: a move to another monitor keeps the same spot.
        _settings.Left = _appliedBounds.Left - _taskbarRect.Left;
        _settings.Top = _appliedBounds.Top - _taskbarRect.Top;
        if (!AppSettings.Save(_settings, _settingsPath, out var saveError))
        {
            ReportSettingsError($"위치 저장 실패: {saveError}");
        }
        else
        {
            _settingsError = null;
        }

        // The dropped spot is only kept when still free; Compute re-parks over
        // overlaps, so a neighbour never ends up under the strip.
        RecomputePlacement(allowShow: true);
    }

    /// <summary>Saved drag position as an absolute-DIP anchor, or null to fall back to the left end.</summary>
    private Rect? SavedKeep(Rect taskbar, double width)
    {
        if (_settings.Left is not { } savedLeft || !double.IsFinite(savedLeft)
            || savedLeft < 0 || width < 1 || savedLeft + width > taskbar.Width)
        {
            return null;
        }

        return new Rect(taskbar.Left + savedLeft, taskbar.Top, width, taskbar.Height);
    }

    private void OnRightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        OpenOverlayMenu();
    }

    private void OpenOverlayMenu()
    {
        if (ContextMenu is not { } menu)
        {
            return;
        }

        UpdateMenuCheckedStates();
        // A menu resolves its brushes once and keeps them, so it is matched to the system
        // here; without this a theme switch while the app runs would leave it stale.
        SystemTheme.Refresh();
        SystemTheme.ApplyTo(menu);
        var cursor = System.Windows.Forms.Cursor.Position;
        var dpi = VisualTreeHelper.GetDpi(Root);
        menu.PlacementTarget = null;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.AbsolutePoint;
        menu.HorizontalOffset = cursor.X / dpi.DpiScaleX;
        menu.VerticalOffset = cursor.Y / dpi.DpiScaleY;
        menu.IsOpen = true;
    }

    private void OnOpenSettings(object sender, RoutedEventArgs e) => OpenSettings();

    private void OnExit(object sender, RoutedEventArgs e) => Application.Current.Shutdown();

    private static Color ColorOr(string? value, string fallback)
    {
        if (AppSettings.TryParseColor(value, out var parsed))
        {
            return parsed;
        }

        return AppSettings.TryParseColor(fallback, out var fallbackColor) ? fallbackColor : Colors.White;
    }
}
