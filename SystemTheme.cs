using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace TaskbarMonitor;

/// <summary>
/// Resolves the menu colours from the Windows app theme.
///
/// WPF's stock menu template hardcodes a light palette (#F5F5F5 surface, a fixed cyan
/// highlight, a #F0F0F0 submenu border), so on a dark Windows desktop the right-click menu
/// opened as a light slab that did not belong to the shell. Themes/Menu.xaml therefore only
/// references the Menu* brushes defined here: <see cref="Initialize"/> fills them from the
/// shell's current setting, and a light/dark switch repaints them because every consumer is
/// a DynamicResource. The tray menu is a WinForms drop-down, which needs the same colours
/// painted explicitly (<see cref="ApplyTo"/>).
/// </summary>
internal static class SystemTheme
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    private static bool _wired;

    /// <summary>True when the dark palette is the one in force.</summary>
    public static bool IsDark { get; private set; }

    /// <summary>Palette in force, for surfaces that paint themselves (the tray menu).</summary>
    public static (System.Drawing.Color Surface, System.Drawing.Color Border, System.Drawing.Color Foreground,
        System.Drawing.Color Highlight, System.Drawing.Color HighlightForeground) Current { get; private set; } =
        (System.Drawing.Color.FromArgb(0xF9, 0xF9, 0xF9), System.Drawing.Color.FromArgb(0xD6, 0xD6, 0xD6),
         System.Drawing.Color.FromArgb(0x1B, 0x1B, 0x1B), System.Drawing.Color.FromArgb(0xEB, 0xEB, 0xEB),
         System.Drawing.Color.FromArgb(0x1B, 0x1B, 0x1B));

    /// <summary>
    /// Points the menu at the OS palette. Call once, on the UI thread, before the first
    /// window (the menus resolve their brushes when they are created).
    /// </summary>
    public static void Initialize()
    {
        Apply(PreferDark());

        if (_wired)
        {
            return;
        }

        _wired = true;

        // High contrast arrives through SystemParameters; light/dark arrives through the
        // shell's user-preference broadcast. That broadcast is raised on its own thread,
        // so it is marshalled onto the dispatcher the brushes belong to.
        SystemParameters.StaticPropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(SystemParameters.HighContrast))
            {
                Rearm();
            }
        };

        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)
            {
                Rearm();
            }
        };
    }

    /// <summary>Re-reads the OS theme on the UI thread.</summary>
    private static void Rearm()
    {
        if (Application.Current is not { } app)
        {
            return;
        }

        if (app.Dispatcher.CheckAccess())
        {
            Apply(PreferDark());
            return;
        }

        app.Dispatcher.BeginInvoke(() => Apply(PreferDark()));
    }

    /// <summary>The setting WPF does not surface: AppsUseLightTheme 0 means the app theme is dark.</summary>
    private static bool PreferDark()
    {
        // High contrast has its own palette (system colours), so the dark palette is not used.
        if (SystemParameters.HighContrast)
        {
            return false;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Repaints the menu brushes. Public so the self-check can drive both modes.</summary>
    public static void Apply(bool dark)
    {
        if (Application.Current is not { } app)
        {
            return;
        }

        // High contrast overrides the light/dark choice: the accessible system colours win.
        var highContrast = SystemParameters.HighContrast;
        IsDark = !highContrast && dark;
        var palette = highContrast ? SystemPalette() : dark ? Dark : Light;

        Current = (ToDrawing(palette.Surface), ToDrawing(palette.Border), ToDrawing(palette.Foreground),
            ToDrawing(palette.Highlight), ToDrawing(palette.HighlightForeground));

        var resources = app.Resources;
        Set(resources, "MenuSurface", palette.Surface);
        Set(resources, "MenuBorder", palette.Border);
        Set(resources, "MenuForeground", palette.Foreground);
        Set(resources, "MenuHighlight", palette.Highlight);
        Set(resources, "MenuHighlightForeground", palette.HighlightForeground);
        Set(resources, "MenuSeparator", palette.Separator);

        // WPF menus repaint themselves (every setter is a DynamicResource); the WinForms tray
        // menu holds its colours, so it is repainted here.
        foreach (var reference in _trayMenus.ToArray())
        {
            if (reference.TryGetTarget(out var tray))
            {
                Paint(tray);
            }
            else
            {
                _trayMenus.Remove(reference);
            }
        }
    }

    private static readonly List<WeakReference<System.Windows.Forms.ContextMenuStrip>> _trayMenus = [];

    /// <summary>
    /// Paints a WinForms drop-down (the tray menu) with the palette in force. WinForms has no
    /// theme-aware menu renderer here, so every surface and text role is set explicitly or the
    /// menu falls back to the light system colours.
    /// </summary>
    public static void ApplyTo(System.Windows.Forms.ContextMenuStrip menu)
    {
        _trayMenus.Add(new WeakReference<System.Windows.Forms.ContextMenuStrip>(menu));
        Paint(menu);
    }

    private static void Paint(System.Windows.Forms.ContextMenuStrip menu)
    {
        var (surface, border, foreground, highlight, highlightForeground) = Current;

        menu.RenderMode = System.Windows.Forms.ToolStripRenderMode.Professional;
        menu.Renderer = new TrayMenuRenderer(surface, border, foreground, highlight, highlightForeground);
        menu.BackColor = surface;
        menu.ForeColor = foreground;
        menu.DropShadowEnabled = true;

        foreach (System.Windows.Forms.ToolStripItem item in menu.Items)
        {
            item.BackColor = surface;
            item.ForeColor = foreground;
        }
    }

    /// <summary>The tray drop-down's own renderer, so hover, separator and border match the WPF menu.</summary>
    private sealed class TrayMenuRenderer(
        System.Drawing.Color surface,
        System.Drawing.Color border,
        System.Drawing.Color foreground,
        System.Drawing.Color highlight,
        System.Drawing.Color highlightForeground)
        : System.Windows.Forms.ToolStripProfessionalRenderer(new TrayMenuColors(surface, border))
    {
        protected override void OnRenderToolStripBackground(System.Windows.Forms.ToolStripRenderEventArgs e) =>
            Fill(e.Graphics, e.ToolStrip.ClientRectangle, surface);

        // The professional renderer paints the icon gutter with its own light gradient; left
        // alone it shows as a pale strip down the left edge of a dark menu.
        protected override void OnRenderImageMargin(System.Windows.Forms.ToolStripRenderEventArgs e) =>
            Fill(e.Graphics, e.AffectedBounds, surface);

        protected override void OnRenderToolStripBorder(System.Windows.Forms.ToolStripRenderEventArgs e)
        {
            using var pen = new System.Drawing.Pen(border);
            e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }

        protected override void OnRenderMenuItemBackground(System.Windows.Forms.ToolStripItemRenderEventArgs e)
        {
            var bounds = new System.Drawing.Rectangle(System.Drawing.Point.Empty, e.Item.Size);
            Fill(e.Graphics, bounds, e.Item.Selected ? highlight : surface);
            e.Item.ForeColor = e.Item.Selected ? highlightForeground : foreground;
        }

        protected override void OnRenderItemText(System.Windows.Forms.ToolStripItemTextRenderEventArgs e)
        {
            if (!e.Item.Enabled)
            {
                e.TextColor = System.Drawing.Color.FromArgb(110, foreground);
            }

            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(System.Windows.Forms.ToolStripSeparatorRenderEventArgs e) =>
            Fill(e.Graphics, new System.Drawing.Rectangle(8, e.Item.Height / 2, e.Item.Width - 16, 1), border);

        private static void Fill(System.Drawing.Graphics graphics, System.Drawing.Rectangle bounds, System.Drawing.Color color)
        {
            using var brush = new System.Drawing.SolidBrush(color);
            graphics.FillRectangle(brush, bounds);
        }
    }

    /// <summary>Colour table for the parts the professional renderer still asks about.</summary>
    private sealed class TrayMenuColors(System.Drawing.Color surface, System.Drawing.Color border)
        : System.Windows.Forms.ProfessionalColorTable
    {
        public override System.Drawing.Color ToolStripDropDownBackground => surface;
        public override System.Drawing.Color MenuBorder => border;
    }

    private static System.Drawing.Color ToDrawing(Color color) =>
        System.Drawing.Color.FromArgb(color.A, color.R, color.G, color.B);

    /// <summary>
    /// Replaces one menu role's brush. WPF freezes a brush it loads from a resource
    /// dictionary, so the entry is swapped rather than recoloured; a menu that was already
    /// built keeps the instance it resolved, which is why WPF menus are repainted on open
    /// (<see cref="ApplyTo(ContextMenu)"/>).
    /// </summary>
    private static void Set(ResourceDictionary resources, string key, Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        resources[key] = brush;
    }

    /// <summary>The brush in force for a menu role, for painting menus and for verification.</summary>
    public static Brush Brush(string key) =>
        Application.Current.TryFindResource(key) as Brush ?? Brushes.Black;

    /// <summary>
    /// Matches a WPF menu to the system at the moment it opens. A ContextMenu resolves its
    /// styled brushes once, when its style is applied, and keeps those instances; without
    /// this, switching the Windows theme while the app runs would leave the menu on the
    /// palette it was created with.
    /// </summary>
    public static void ApplyTo(ContextMenu menu)
    {
        menu.Background = Brush("MenuSurface");
        menu.BorderBrush = Brush("MenuBorder");
        menu.Foreground = Brush("MenuForeground");
    }

    /// <summary>Re-reads the OS theme, so a menu painted now cannot carry a stale palette.</summary>
    public static void Refresh() => Apply(PreferDark());

    private static Color SystemColor(ResourceKey key) =>
        Application.Current.TryFindResource(key) is SolidColorBrush brush ? brush.Color : Colors.Black;

    private readonly record struct Palette(
        Color Surface,
        Color Border,
        Color Foreground,
        Color Highlight,
        Color HighlightForeground,
        Color Separator);

    /// <summary>Windows 11 light flyout: near-white surface, hairline border, soft grey hover.</summary>
    private static readonly Palette Light = new(
        Surface: Color.FromRgb(0xF9, 0xF9, 0xF9),
        Border: Color.FromRgb(0xD6, 0xD6, 0xD6),
        Foreground: Color.FromRgb(0x1B, 0x1B, 0x1B),
        Highlight: Color.FromRgb(0xEB, 0xEB, 0xEB),
        HighlightForeground: Color.FromRgb(0x1B, 0x1B, 0x1B),
        Separator: Color.FromRgb(0xE1, 0xE1, 0xE1));

    /// <summary>Windows 11 dark flyout: #2C2C2C surface, #3F3F3F border, white text.</summary>
    private static readonly Palette Dark = new(
        Surface: Color.FromRgb(0x2C, 0x2C, 0x2C),
        Border: Color.FromRgb(0x3F, 0x3F, 0x3F),
        Foreground: Color.FromRgb(0xFF, 0xFF, 0xFF),
        Highlight: Color.FromRgb(0x3A, 0x3A, 0x3A),
        HighlightForeground: Color.FromRgb(0xFF, 0xFF, 0xFF),
        Separator: Color.FromRgb(0x3F, 0x3F, 0x3F));

    private static Palette SystemPalette() => new(
        SystemColor(SystemColors.MenuBrushKey),
        SystemColor(SystemColors.WindowFrameBrushKey),
        SystemColor(SystemColors.MenuTextBrushKey),
        SystemColor(SystemColors.HighlightBrushKey),
        SystemColor(SystemColors.HighlightTextBrushKey),
        SystemColor(SystemColors.ControlDarkBrushKey));
}
