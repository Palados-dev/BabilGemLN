namespace BabilDoc.Core.Contracts;

/// <summary>
/// Pipeline for OCR text recognition, image background inpainting, and typography overlay.
/// </summary>
public interface IOcrInpaintPipeline
{
    Task<IReadOnlyList<TextBlockRegion>> DetectAndRecognizeTextAsync(byte[] imageBytes, string sourceLang, CancellationToken ct = default);
    Task<byte[]> InpaintMaskAsync(byte[] imageBytes, byte[] maskBytes, CancellationToken ct = default);
    Task<byte[]> OverlayTranslatedTextAsync(byte[] inpaintedImageBytes, IReadOnlyList<TextBlockRegion> textBlocks, CancellationToken ct = default);
}
