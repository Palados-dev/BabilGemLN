namespace BabilDoc.Core.Contracts;

/// <summary>
/// Common contract for document translation engines (local LLM, fast HTTP API, browser CDP).
/// </summary>
public interface ITranslationEngine
{
    string Name { get; }
    bool IsAvailable { get; }
    Task<bool> InitializeAsync(CancellationToken ct = default);
    Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken ct = default);
    Task<IReadOnlyList<string>> TranslateBatchAsync(IReadOnlyList<string> texts, string sourceLang, string targetLang, CancellationToken ct = default);
    Task UnloadAsync();
}
