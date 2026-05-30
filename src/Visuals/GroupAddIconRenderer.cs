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
/// Renders the composite GROUP_ADD glyph used by the flyout add-group button.
/// </summary>
internal static class GroupAddIconRenderer
{
    private const double GroupScale = 0.90;
    private const double AddScale = 0.25;

    private static Typeface? _segoeFluent;
    private static Typeface SegoeFluent => _segoeFluent ??=
        new Typeface(new FontFamily("Segoe Fluent Icons"),
            FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    public static RenderTargetBitmap RenderBitmap(int size, Color foregroundColor, FontWeight? fontWeight = null)
    {
        FontWeight weight = fontWeight ?? FontWeights.Normal;
        DrawingVisual visual = new();
        using (DrawingContext dc = visual.RenderOpen())
        {
            SolidColorBrush foregroundBrush = new(foregroundColor);
            Geometry groupGeometry = BuildCenteredGlyphGeometry(
                GlyphCatalog.GROUP,
                SegoeFluent,
                size * GroupScale,
                size,
                foregroundColor,
                weight);
            Geometry addGeometry = BuildAddGlyphTopRightGeometry(size);

            dc.DrawGeometry(foregroundBrush, null, groupGeometry);
            dc.DrawGeometry(foregroundBrush, null, addGeometry);
        }

        RenderTargetBitmap rtb = new(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        return rtb;
    }

    private static Geometry BuildCenteredGlyphGeometry(
        string glyph,
        Typeface typeface,
        double fontSize,
        int canvasSize,
        Color color,
        FontWeight fontWeight)
    {
        FormattedText formattedText = CreateFormattedText(glyph, typeface, fontSize, color, fontWeight);
        double x = (canvasSize - formattedText.Width) / 2;
        double y = (canvasSize - formattedText.Height) / 2;
        return formattedText.BuildGeometry(new Point(x, y));
    }

    private static GeometryGroup BuildAddGlyphTopRightGeometry(int canvasSize)
    {
        double badgeSize = canvasSize * AddScale;
        double centerX = canvasSize - badgeSize / 2;
        double centerY = badgeSize / 2;
        double length = badgeSize * 0.9;
        double thickness = badgeSize * 0.24;

        return new GeometryGroup
        {
            FillRule = FillRule.Nonzero,
            Children =
            {
                new RectangleGeometry(new Rect(
                    centerX - length / 2,
                    centerY - thickness / 2,
                    length,
                    thickness)),
                new RectangleGeometry(new Rect(
                    centerX - thickness / 2,
                    centerY - length / 2,
                    thickness,
                    length)),
            },
        };
    }

    private static FormattedText CreateFormattedText(
        string glyph,
        Typeface typeface,
        double fontSize,
        Color color,
        FontWeight fontWeight)
    {
        FormattedText formattedText = new(
            glyph,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            typeface,
            fontSize,
            new SolidColorBrush(color),
            1.0);
        formattedText.SetFontWeight(fontWeight);
        return formattedText;
    }
}
