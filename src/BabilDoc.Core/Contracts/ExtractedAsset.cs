namespace BabilDoc.Core.Contracts;

/// <summary>
/// Represents an extracted visual or text-bearing asset from a document page.
/// </summary>
public sealed class ExtractedAsset
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public int PageNumber { get; init; }
    public AssetCategory Category { get; set; }
    public string? SourcePath { get; set; }
    public byte[]? Data { get; set; }
    public int Width { get; init; }
    public int Height { get; init; }
    public string Sha256Hash { get; init; } = string.Empty;
    public List<int> PageOccurrences { get; init; } = new();
    public List<TextBlockRegion> DetectedTextRegions { get; init; } = new();
    public string? OcrDetectedText { get; set; }
    public string? TranslatedText { get; set; }
    public byte[]? InpaintedImageData { get; set; }
}
