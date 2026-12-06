namespace BabilDoc.Core.Contracts;

/// <summary>
/// Defines file format processing pipelines (PDF, DOCX, PPTX, XLSX, TXT, MD, Subtitles).
/// </summary>
public interface IDocumentProcessor
{
    IReadOnlyList<string> SupportedExtensions { get; }
    Task<bool> ProcessDocumentAsync(
        string sourcePath,
        string targetPath,
        TranslationRequest translationOptions,
        ITranslationEngine engine,
        IProgress<float>? progress = null,
        CancellationToken ct = default);
}
