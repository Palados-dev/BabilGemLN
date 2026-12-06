namespace BabilDoc.Core.Contracts;

/// <summary>
/// Extracts embedded raster assets, diagrams, and text-bearing regions from PDF documents.
/// </summary>
public interface IPdfAssetExtractor
{
    Task<IReadOnlyList<ExtractedAsset>> ExtractAssetsAsync(
        string pdfPath,
        string? password = null,
        IProgress<float>? progress = null,
        CancellationToken ct = default);
}
