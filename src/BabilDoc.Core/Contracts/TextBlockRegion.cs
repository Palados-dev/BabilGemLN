namespace BabilDoc.Core.Contracts;

/// <summary>
/// Represents a localized text block or OCR detected bounding region with styling and translation state.
/// </summary>
public sealed class TextBlockRegion
{
    public int Id { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public float Width { get; set; }
    public float Height { get; set; }
    public float[][] PolygonPoints { get; set; } = Array.Empty<float[]>();
    public string RawText { get; set; } = string.Empty;
    public string TranslatedText { get; set; } = string.Empty;
    public float Confidence { get; set; }
    public string FontName { get; set; } = "Arial";
    public float FontSize { get; set; } = 12.0f;
    public string TextColorHex { get; set; } = "#000000";
    public string BgColorHex { get; set; } = "#FFFFFF";
    public bool IsVertical { get; set; }
}
