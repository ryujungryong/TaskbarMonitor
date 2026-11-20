using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Media;

namespace TaskbarMonitor;

public enum MetricId
{
    Cpu,
    CpuTemp,
    Mem,
    Gpu,
    GpuTemp,
}

public enum Level
{
    Normal,
    Warning,
    High,
}

public sealed class MetricDef
{
    public required MetricId Id { get; init; }
    public required string Label { get; init; }
    public required string Unit { get; init; }
    public required bool IsTemperature { get; init; }
    public required double DefaultWarn { get; init; }
    public required double DefaultHigh { get; init; }
}

/// <summary>Static catalogue of the five metrics and their defaults.</summary>
public static class MetricCatalog
{
    public const string DefaultNormal = "#FF6EE7A8";
    public const string DefaultWarn = "#FFF2C14E";
    public const string DefaultHigh = "#FFFF6B6B";

    public static readonly MetricDef[] All =
    [
        new() { Id = MetricId.Cpu, Label = "CPU", Unit = "%", IsTemperature = false, DefaultWarn = 70, DefaultHigh = 90 },
        new() { Id = MetricId.CpuTemp, Label = "CPU 온도", Unit = "°C", IsTemperature = true, DefaultWarn = 70, DefaultHigh = 85 },
        new() { Id = MetricId.Mem, Label = "RAM", Unit = "%", IsTemperature = false, DefaultWarn = 80, DefaultHigh = 92 },
        new() { Id = MetricId.Gpu, Label = "GPU", Unit = "%", IsTemperature = false, DefaultWarn = 80, DefaultHigh = 95 },
        new() { Id = MetricId.GpuTemp, Label = "GPU 온도", Unit = "°C", IsTemperature = true, DefaultWarn = 75, DefaultHigh = 90 },
    ];

    public static MetricDef Get(MetricId id) => All.First(m => m.Id == id);

    /// <summary>Enabled metrics only, in display order.</summary>
    public static IReadOnlyList<MetricId> Visible(AppSettings settings) =>
        All.Where(m => settings.For(m.Id).Enabled).Select(m => m.Id).ToArray();

    public static string FormatValue(MetricDef def, double? value) =>
        value is double v
            ? Math.Round(v).ToString("0", CultureInfo.InvariantCulture) + def.Unit
            : "N/A";

    public static string FormatThreshold(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);
}

public static class Thresholds
{
    /// <summary>Upper boundary is inclusive: value &gt;= high is High, value &gt;= warn is Warning.</summary>
    public static Level Classify(double value, double warn, double high) =>
        value >= high ? Level.High : value >= warn ? Level.Warning : Level.Normal;
}

public sealed class MetricSettings
{
    public bool Enabled { get; set; }
    public double Warn { get; set; }
    public double High { get; set; }

    /// <summary>When false the metric always uses <see cref="NormalColor"/>, ignoring thresholds.</summary>
    public bool UseThresholdColors { get; set; } = true;

    public string NormalColor { get; set; } = MetricCatalog.DefaultNormal;
    public string WarnColor { get; set; } = MetricCatalog.DefaultWarn;
    public string HighColor { get; set; } = MetricCatalog.DefaultHigh;

    public string ColorFor(Level level) => level switch
    {
        Level.High => HighColor,
        Level.Warning => WarnColor,
        _ => NormalColor,
    };

    /// <summary>Colour a live value should paint with, honouring <see cref="UseThresholdColors"/>.</summary>
    public string ResolveColor(double value) =>
        UseThresholdColors ? ColorFor(Thresholds.Classify(value, Warn, High)) : NormalColor;
}

public sealed class AppSettings
{
    public const double MinFont = 8;
    public const double MaxFont = 48;
    public const double MaxTemperature = 120;
    public const string DefaultFontFamily = "Segoe UI";
    private const int MaxFontFamilyLength = 128;
    public const string DefaultBackground = "#E614171C";

    public const int DefaultFontPt = 8;
    public const int MinFontSizePt = 6;
    public const int MaxFontSizePt = 12;
    public const double MaxFontPt = 36;

    public static double PointsToDip(double pt) => pt * 96.0 / 72.0;
    public static double DipToPoints(double dip) => dip * 72.0 / 96.0;

    /// <summary>
    /// Stock text size in DIP, pinned to <see cref="DefaultFontPt"/> so the right-click
    /// menu, the settings slider and the default JSON all agree on the same point size.
    /// </summary>
    public static readonly double DefaultFont = PointsToDip(DefaultFontPt);

    /// <summary>
    /// The single font factory every surface uses, so the overlay text, the settings
    /// preview and the native font dialog resolve to identical family/size/style through
    /// the same fallback chain. <paramref name="dipSize"/> is the WPF/DIP size; GDI+ and
    /// the font dialog take points.
    /// </summary>
    public static System.Drawing.Font CreateFont(string family, double dipSize, System.Drawing.FontStyle style) =>
        CreatePointFont(family, (float)DipToPoints(dipSize), style);

    public static System.Drawing.Font CreatePointFont(string family, float pointSize, System.Drawing.FontStyle style)
    {
        try
        {
            return new System.Drawing.Font(family, pointSize, style);
        }
        catch (ArgumentException)
        {
            try
            {
                return new System.Drawing.Font(DefaultFontFamily, pointSize, style);
            }
            catch (ArgumentException)
            {
                return new System.Drawing.Font(System.Drawing.FontFamily.GenericSansSerif, pointSize, style);
            }
        }
    }

    private static List<string>? _cachedFontFamilies;

    public static List<string> GetFilteredFontFamilies()
    {
        if (_cachedFontFamilies is not null)
        {
            return _cachedFontFamilies;
        }

        var list = new List<string>();
        foreach (var family in System.Drawing.FontFamily.Families)
        {
            try
            {
                if (family.IsStyleAvailable(System.Drawing.FontStyle.Regular) &&
                    family.IsStyleAvailable(System.Drawing.FontStyle.Bold))
                {
                    list.Add(family.Name);
                }
            }
            catch
            {
            }
            finally
            {
                family.Dispose();
            }
        }

        if (!list.Contains(DefaultFontFamily, StringComparer.OrdinalIgnoreCase))
        {
            list.Add(DefaultFontFamily);
        }

        _cachedFontFamilies = list.OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase).ToList();
        return _cachedFontFamilies;
    }

    public double FontSize { get; set; } = DefaultFont;

    /// <summary>Family name only; the style flags below carry weight and slant.</summary>
    public string FontFamily { get; set; } = DefaultFontFamily;
    public bool Bold { get; set; }
    public bool Italic { get; set; }
    public string Background { get; set; } = DefaultBackground;
    public double? Left { get; set; }
    public double? Top { get; set; }
    public Dictionary<string, MetricSettings> Metrics { get; set; } = new();

    public static string Directory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TaskbarMonitor");

    public static string FilePath => Path.Combine(Directory, "settings.json");

    /// <summary>Live instance for the metric; created with defaults when missing.</summary>
    public MetricSettings For(MetricId id)
    {
        var key = id.ToString();
        if (Metrics is not null && Metrics.TryGetValue(key, out var existing) && existing is not null)
        {
            return existing;
        }

        var created = Defaults(MetricCatalog.Get(id));
        Metrics ??= new Dictionary<string, MetricSettings>();
        Metrics[key] = created;
        return created;
    }

    public static MetricSettings Defaults(MetricDef def) => new()
    {
        Enabled = true,
        Warn = def.DefaultWarn,
        High = def.DefaultHigh,
        UseThresholdColors = true,
        NormalColor = MetricCatalog.DefaultNormal,
        WarnColor = MetricCatalog.DefaultWarn,
        HighColor = MetricCatalog.DefaultHigh,
    };

    public static AppSettings CreateDefault()
    {
        var settings = new AppSettings();
        foreach (var def in MetricCatalog.All)
        {
            settings.Metrics[def.Id.ToString()] = Defaults(def);
        }

        return settings;
    }

    public AppSettings Copy() =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this)) ?? CreateDefault();

    /// <summary>Clamps and repairs every field, reporting each repair. Mutates and returns <paramref name="source"/>.</summary>
    public static AppSettings Normalize(AppSettings? source, out List<string> notes)
    {
        notes = [];
        var s = source ?? new AppSettings();
        s.Metrics ??= new Dictionary<string, MetricSettings>();

        if (!double.IsFinite(s.FontSize))
        {
            notes.Add($"글꼴 크기 값이 올바르지 않아 {DefaultFont}로 되돌렸습니다.");
            s.FontSize = DefaultFont;
        }

        if (s.FontSize < MinFont)
        {
            notes.Add($"글꼴 크기를 최소 {MinFont}로 조정했습니다.");
            s.FontSize = MinFont;
        }
        else if (s.FontSize > MaxFont)
        {
            notes.Add($"글꼴 크기를 최대 {MaxFont}로 조정했습니다.");
            s.FontSize = MaxFont;
        }

        if (string.IsNullOrWhiteSpace(s.FontFamily) || s.FontFamily.Length > MaxFontFamilyLength)
        {
            notes.Add($"글꼴 종류가 올바르지 않아 {DefaultFontFamily}로 되돌렸습니다.");
            s.FontFamily = DefaultFontFamily;
        }

        foreach (var def in MetricCatalog.All)
        {
            var key = def.Id.ToString();
            if (!s.Metrics.TryGetValue(key, out var m) || m is null)
            {
                s.Metrics[key] = Defaults(def);
                notes.Add($"{def.Label}: 설정이 없어 기본값을 사용합니다.");
                continue;
            }

            var max = def.IsTemperature ? MaxTemperature : 100;
            if (!double.IsFinite(m.Warn) || m.Warn < 0 || m.Warn > max)
            {
                m.Warn = def.DefaultWarn;
                notes.Add($"{def.Label}: 주의 임계값이 범위를 벗어나 기본값 {MetricCatalog.FormatThreshold(def.DefaultWarn)}으로 되돌렸습니다.");
            }

            if (!double.IsFinite(m.High) || m.High < 0 || m.High > max)
            {
                m.High = def.DefaultHigh;
                notes.Add($"{def.Label}: 높음 임계값이 범위를 벗어나 기본값 {MetricCatalog.FormatThreshold(def.DefaultHigh)}으로 되돌렸습니다.");
            }

            if (m.High <= m.Warn)
            {
                m.Warn = def.DefaultWarn;
                m.High = def.DefaultHigh;
                notes.Add($"{def.Label}: 높음 임계값이 주의 이하라 기본값({MetricCatalog.FormatThreshold(def.DefaultWarn)} / {MetricCatalog.FormatThreshold(def.DefaultHigh)})으로 되돌렸습니다.");
            }

            m.NormalColor = RepairColor(m.NormalColor, MetricCatalog.DefaultNormal, $"{def.Label}: 정상 색상", notes);
            m.WarnColor = RepairColor(m.WarnColor, MetricCatalog.DefaultWarn, $"{def.Label}: 주의 색상", notes);
            m.HighColor = RepairColor(m.HighColor, MetricCatalog.DefaultHigh, $"{def.Label}: 위험 색상", notes);
        }

        s.Background = RepairColor(s.Background, DefaultBackground, "배경 색상", notes);

        if (s.Left is double l && !double.IsFinite(l))
        {
            s.Left = null;
            notes.Add("창 위치가 올바르지 않아 기본 위치를 사용합니다.");
        }

        if (s.Top is double t && !double.IsFinite(t))
        {
            s.Top = null;
            notes.Add("창 위치가 올바르지 않아 기본 위치를 사용합니다.");
        }

        return s;
    }

    private static string RepairColor(string? value, string fallback, string what, List<string> notes)
    {
        if (TryParseColor(value, out _))
        {
            return value!;
        }

        notes.Add($"{what}이(가) 올바르지 않아 기본값으로 되돌렸습니다.");
        return fallback;
    }

    public static bool TryParseColor(string? value, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            if (ColorConverter.ConvertFromString(value) is Color parsed)
            {
                color = parsed;
                return true;
            }
        }
        catch (FormatException)
        {
        }
        catch (NotSupportedException)
        {
        }

        return false;
    }

    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    public static AppSettings Load(string path, out string? error)
    {
        error = null;
        if (!File.Exists(path))
        {
            return CreateDefault();
        }

        try
        {
            var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), ReadOptions);
            return Normalize(loaded, out _);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            error = $"설정 파일을 읽지 못했습니다 ({ex.GetType().Name}). 기본값으로 시작합니다.";
            return CreateDefault();
        }
    }

    /// <summary>Atomic save: temp file then replace, so a crash cannot truncate settings.</summary>
    public static bool Save(AppSettings settings, string path, out string? error)
    {
        error = null;
        var temp = path + ".tmp";
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                System.IO.Directory.CreateDirectory(dir);
            }

            File.WriteAllText(temp, JsonSerializer.Serialize(settings, WriteOptions));
            if (File.Exists(path))
            {
                File.Replace(temp, path, destinationBackupFileName: null);
            }
            else
            {
                File.Move(temp, path);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            try
            {
                File.Delete(temp);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
            }

            return false;
        }
    }
}
