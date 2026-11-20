using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TaskbarMonitor;

/// <summary>
/// One text run drawn with the reference overlay's own engine and surfaced as a bitmap
/// inside the WPF layout: GDI+ <c>Graphics.DrawString</c> at
/// <c>TextRenderingHint.AntiAliasGridFit</c> with <c>StringFormat.GenericTypographic</c>,
/// the same calls the codex-usage overlay makes. WPF only positions the result, so glyph
/// shaping, hinting and advances are the reference engine's, not a DirectWrite
/// approximation.
/// </summary>
public sealed class GdiText : FrameworkElement
{
    private string _text = string.Empty;
    private string _family = AppSettings.DefaultFontFamily;
    private double _pointSize = AppSettings.DefaultFontPt;
    private System.Drawing.FontStyle _fontStyle = System.Drawing.FontStyle.Regular;
    private Color _color = Colors.White;
    private BitmapSource? _bitmap;
    private double _bitmapScale = 1.0;

    public GdiText()
    {
        // A constrained arrange can hand out a slot smaller than the native text bitmap.
        // Clip to it rather than letting the parent scale the image, which would change
        // the glyph size away from the configured point size.
        ClipToBounds = true;
    }

    public string Text
    {
        get => _text;
        set
        {
            Set(ref _text, value);
            // Restore the automation text a TextBlock used to expose on its own peer.
            AutomationProperties.SetName(this, value);
        }
    }

    public string Family { get => _family; set => Set(ref _family, value); }
    public double PointSize { get => _pointSize; set => Set(ref _pointSize, value); }

    /// <summary>Weight/slant, as a GDI+ style (the reference renderer's model).</summary>
    public System.Drawing.FontStyle FontStyle { get => _fontStyle; set => Set(ref _fontStyle, value); }

    public Color Color { get => _color; set => Set(ref _color, value); }

    /// <summary>The bitmap this element actually renders; used by the render-parity check.</summary>
    public BitmapSource? RenderedBitmap => Bitmap?.Source;

    /// <summary>DPI scale the cached bitmap was rasterised at; used by the render-parity check.</summary>
    public double RenderScale => Bitmap?.Scale ?? _bitmapScale;

    // The cached bitmap and the scale it was rasterised at, kept together so the DIP size
    // is always derived from the pixels that backed it, never from a later DPI reading.
    private (BitmapSource Source, double Scale)? Bitmap
    {
        get
        {
            if (_bitmap is null && !string.IsNullOrEmpty(_text))
            {
                _bitmapScale = VisualTreeHelper.GetDpi(this).PixelsPerDip;
                _bitmap = GdiTextRenderer.Render(_text, _family, _pointSize, _fontStyle, _color, _bitmapScale);
            }

            return _bitmap is null ? null : (_bitmap, _bitmapScale);
        }
    }

    private void Set<T>(ref T field, T value)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        _bitmap = null;
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);

        // The cached bitmap was rasterised at the old scale; drop it so it is re-rendered
        // at the new one, and so the DIP size follows the new pixels rather than dividing
        // the old bitmap by the new scale.
        _bitmap = null;
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Bitmap is not { } bitmap)
        {
            return new Size(0, 0);
        }

        return new Size(bitmap.Source.PixelWidth / bitmap.Scale, bitmap.Source.PixelHeight / bitmap.Scale);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (Bitmap is not { } bitmap)
        {
            return;
        }

        // Fixed native DIP size: never stretched to RenderSize.
        drawingContext.DrawImage(
            bitmap.Source,
            new Rect(0, 0, bitmap.Source.PixelWidth / bitmap.Scale, bitmap.Source.PixelHeight / bitmap.Scale));
    }
}

/// <summary>
/// The shared GDI+ text renderer. One place rasterises text with the reference overlay's
/// settings so every surface produces identical glyphs. The text is drawn at the bitmap
/// origin, so the output bytes can be compared against a reference render directly.
/// </summary>
internal static class GdiTextRenderer
{
    // Margin on the right/bottom for glyph overhang beyond the measured advance.
    private const int MarginPixels = 1;

    private static readonly System.Drawing.StringFormat Typographic = new(System.Drawing.StringFormat.GenericTypographic)
    {
        FormatFlags = System.Drawing.StringFormat.GenericTypographic.FormatFlags | System.Drawing.StringFormatFlags.NoClip,
    };

    public static BitmapSource Render(string text, string family, double pointSize,
        System.Drawing.FontStyle style, Color color, double dpiScale)
    {
        var dpi = 96.0 * dpiScale;
        using var font = AppSettings.CreatePointFont(family, (float)pointSize, style);

        float advance;
        float lineHeight;
        using (var probe = new System.Drawing.Bitmap(1, 1))
        {
            probe.SetResolution((float)dpi, (float)dpi);
            using var probeGraphics = System.Drawing.Graphics.FromImage(probe);
            probeGraphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            var measured = probeGraphics.MeasureString(text, font, System.Drawing.PointF.Empty, Typographic);
            advance = measured.Width;
            lineHeight = measured.Height;
        }

        var width = Math.Max(1, (int)Math.Ceiling(advance) + MarginPixels);
        var height = Math.Max(1, (int)Math.Ceiling(lineHeight) + MarginPixels);

        using var bitmap = new System.Drawing.Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        bitmap.SetResolution((float)dpi, (float)dpi);
        using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
        {
            graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            graphics.Clear(System.Drawing.Color.Transparent);
            using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(color.A, color.R, color.G, color.B));
            graphics.DrawString(text, font, brush, System.Drawing.PointF.Empty, Typographic);
        }

        return ToBitmapSource(bitmap);
    }

    public static BitmapSource ToBitmapSource(System.Drawing.Bitmap bitmap)
    {
        var rectangle = new System.Drawing.Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(
            rectangle,
            System.Drawing.Imaging.ImageLockMode.ReadOnly,
            System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        try
        {
            var buffer = new byte[bitmap.Width * bitmap.Height * 4];
            Marshal.Copy(data.Scan0, buffer, 0, buffer.Length);
            var source = BitmapSource.Create(
                bitmap.Width, bitmap.Height, 96, 96, PixelFormats.Pbgra32, null, buffer, bitmap.Width * 4);
            source.Freeze();
            return source;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }
}
