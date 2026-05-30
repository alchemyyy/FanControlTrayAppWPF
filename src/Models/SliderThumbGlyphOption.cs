using System.Xml.Serialization;
using FanControlTrayAppWPF.Visuals;

namespace FanControlTrayAppWPF.Models;

// Which kind of thumb the slider renders.
// - Glyph: a TextBlock drawing the Glyph string in the chosen Font/FontSize.
// - Capsule: a rounded-rectangle Border sized by Width/Height. Used for the OS-style pill thumb
//   that can't be reproduced cleanly with a single font character.
public enum SliderThumbShape
{
    Glyph,
    Capsule,
}

// A selectable slider thumb appearance, stored with its own display properties (font, size,
// width, height, horizontal scale) so differently-proportioned glyphs render correctly both in
// the picker preview and on the slider itself. Defaults target Segoe Fluent Icons at 18 DIP.
public class SliderThumbGlyphOption
{
    [XmlAttribute] public string Name { get; set; } = "Capsule";
    [XmlAttribute] public string Glyph { get; set; } = GlyphCatalog.CIRCLE;
    [XmlAttribute] public string FontFamily { get; set; } = "Segoe Fluent Icons";
    [XmlAttribute] public double FontSize { get; set; } = 18;
    [XmlAttribute] public double Width { get; set; } = 18;
    [XmlAttribute] public double Height { get; set; } = 18;

    // Horizontal layout-scale applied to the rendered glyph. Lets a single glyph (e.g. Square)
    // be repurposed as a narrower variant without authoring a new font character.
    [XmlAttribute] public double XScale { get; set; } = 1.0;

    [XmlAttribute] public SliderThumbShape Shape { get; set; } = SliderThumbShape.Glyph;

    [XmlIgnore] public bool IsGlyph => Shape == SliderThumbShape.Glyph;
    [XmlIgnore] public bool IsCapsule => Shape == SliderThumbShape.Capsule;

    public static List<SliderThumbGlyphOption> CreateDefaults() =>
    [
        new() { Name = "Capsule",  Shape = SliderThumbShape.Capsule, Width = 10, Height = 22 },
        new() { Name = "Circle",   Glyph = GlyphCatalog.CIRCLE,  FontSize = 18 },
        new() { Name = "Diamond",  Glyph = GlyphCatalog.DIAMOND, FontSize = 16 },
        new() { Name = "Star",     Glyph = GlyphCatalog.STAR,    FontSize = 18 },
        new() { Name = "Square",   Glyph = GlyphCatalog.SQUARE,  FontSize = 16 },
        new() { Name = "Heart",    Glyph = GlyphCatalog.HEART,   FontSize = 16 },
    ];
}
