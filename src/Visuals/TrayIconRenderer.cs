using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Color = System.Windows.Media.Color;
using FlowDirection = System.Windows.FlowDirection;
using FontFamily = System.Windows.Media.FontFamily;
using Point = System.Windows.Point;

namespace FanControlTrayAppWPF.Visuals;

/// <summary>
/// Skeleton tray-icon renderer: draws a single glyph on a transparent canvas
/// at the taskbar's native DPI / icon size. Text glyphs use a theme-aware foreground color;
/// image glyphs render from their resource colors. The fan glyph uses the bundled FanFont.ttf.
///
/// This is the customization seam for downstream apps - swap <see cref="Glyph"/>,
/// override <see cref="CustomColor"/>, or replace <see cref="RenderBitmap"/> with
/// app-specific artwork (e.g. a percentage indicator, a status badge).
/// </summary>
public sealed class TrayIconRenderer(AppTheme theme) : IDisposable
{
    private Icon? _currentIcon;
    private bool _isDirty = true;
    private bool _disposed;
    private bool _isLightTheme;
    private Color? _customColor;
    private string _glyph = GlyphCatalog.FAN;

    // Lazy init to avoid static-constructor COM issues with trimming.
    private static Typeface? _segoeFluent;
    private static Typeface SegoeFluent => _segoeFluent ??=
        new Typeface(new FontFamily("Segoe Fluent Icons"),
            FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private static Typeface? _fanFont;
    private static Typeface FanFont => _fanFont ??=
        new Typeface(new FontFamily(new Uri("pack://application:,,,/"), "./Visuals/#Untitled1"),
            FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    /// <summary>
    /// Whether the taskbar is using light theme.
    /// Forces a redraw on the next <see cref="CreateIcon"/> when changed.
    /// </summary>
    public bool IsLightTheme
    {
        get => _isLightTheme;
        set
        {
            if (_isLightTheme == value) return;
            _isLightTheme = value;
            _isDirty = true;
        }
    }

    /// <summary>
    /// Optional override for text glyph foreground color.
    /// When null, the renderer falls back to the theme-aware default foreground.
    /// </summary>
    public Color? CustomColor
    {
        get => _customColor;
        set
        {
            if (_customColor == value) return;
            _customColor = value;
            _isDirty = true;
        }
    }

    /// <summary>
    /// The Segoe Fluent Icons codepoint string or image resource URI the tray icon renders.
    /// Defaults to <see cref="GlyphCatalog.FAN"/>.
    /// </summary>
    public string Glyph
    {
        get => _glyph;
        set
        {
            if (string.IsNullOrEmpty(value) || _glyph == value) return;
            _glyph = value;
            _isDirty = true;
        }
    }

    /// <summary>
    /// Invalidates the cached icon so the next CreateIcon call re-renders.
    /// </summary>
    public void InvalidateCache() => _isDirty = true;

    /// <summary>
    /// Renders and returns the current tray icon.
    /// Returns null when nothing has changed and the cached icon is still valid.
    /// </summary>
    public Icon? CreateIcon()
    {
        if (!_isDirty && _currentIcon != null) return null;

        _isDirty = false;

        uint dpi = IconRenderingHelper.GetTaskbarDpi();
        int iconSize = IconRenderingHelper.GetIconSizeForDpi(dpi);

        Color foregroundColor = _customColor ?? theme.Foreground.For(IsLightTheme);

        Icon icon = IconRenderingHelper.BitmapToIcon(RenderBitmap(iconSize, _glyph, foregroundColor));

        Icon? oldIcon = _currentIcon;
        _currentIcon = icon;
        oldIcon?.Dispose();

        return icon;
    }

    /// <summary>
    /// Renders a single centered glyph or image at the given size in the given color.
    /// Exposed so tooling (e.g. <see cref="AppIconGenerator"/>) can produce the same artwork
    /// at any resolution without going through System.Drawing.Icon.
    /// </summary>
    public static RenderTargetBitmap RenderBitmap(int size, string glyph, Color foregroundColor)
    {
        DrawingVisual visual = new();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);

        using (DrawingContext dc = visual.RenderOpen())
        {
            if (IsImageGlyph(glyph))
                DrawImageGlyph(dc, LoadImageGlyph(glyph), size);
            else
                DrawGlyph(dc, glyph, ResolveTypeface(glyph), size, size, foregroundColor);
        }

        RenderTargetBitmap rtb = new(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        return rtb;
    }

    private static bool IsImageGlyph(string glyph) =>
        glyph.EndsWith(".png", StringComparison.OrdinalIgnoreCase);

    private static Typeface ResolveTypeface(string glyph) =>
        glyph == GlyphCatalog.FAN ? FanFont : SegoeFluent;

    private static BitmapImage LoadImageGlyph(string glyph)
    {
        BitmapImage bitmap = new();
        bitmap.BeginInit();
        bitmap.UriSource = new Uri(glyph, UriKind.RelativeOrAbsolute);
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private static void DrawImageGlyph(DrawingContext dc, BitmapSource image, int canvasSize)
    {
        double imageWidth = image.PixelWidth > 0 ? image.PixelWidth : image.Width;
        double imageHeight = image.PixelHeight > 0 ? image.PixelHeight : image.Height;
        if (imageWidth <= 0 || imageHeight <= 0)
        {
            dc.DrawImage(image, new Rect(0, 0, canvasSize, canvasSize));
            return;
        }

        double scale = Math.Min(canvasSize / imageWidth, canvasSize / imageHeight);
        double width = imageWidth * scale;
        double height = imageHeight * scale;
        double x = (canvasSize - width) / 2;
        double y = (canvasSize - height) / 2;

        dc.DrawImage(image, new Rect(x, y, width, height));
    }

    /// <summary>
    /// Draws a centered glyph using the specified settings.
    /// </summary>
    private static void DrawGlyph(
        DrawingContext dc, string glyph, Typeface typeface, double fontSize, int canvasSize, Color color)
    {
        FormattedText formattedText = new(
            glyph,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            typeface,
            fontSize,
            new SolidColorBrush(color),
            1.0);

        double x = (canvasSize - formattedText.Width) / 2;
        double y = (canvasSize - formattedText.Height) / 2;

        dc.DrawText(formattedText, new Point(x, y));
    }

    public void Dispose()
    {
        if (_disposed) return;

        _disposed = true;
        _currentIcon?.Dispose();
        _currentIcon = null;
    }
}
