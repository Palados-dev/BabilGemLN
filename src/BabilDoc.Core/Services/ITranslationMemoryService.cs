namespace BabilDoc.Core.Services;

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Service interface for persistent translation memory storage and lookup.
/// </summary>
public interface ITranslationMemoryService
{
    /// <summary>
    /// Stores or updates a translation pair in translation memory.
    /// </summary>
    Task StoreAsync(string sourceText, string targetLang, string translatedText, CancellationToken ct = default);

    /// <summary>
    /// Stores a batch of translation pairs atomically in translation memory.
    /// </summary>
    Task StoreBatchAsync(IReadOnlyList<string> sourceTexts, string targetLang, IReadOnlyList<string> translatedTexts, CancellationToken ct = default);

    /// <summary>
    /// Looks up a cached translation for a given source text and target language.
    /// </summary>
    Task<string?> LookupAsync(string sourceText, string targetLang, CancellationToken ct = default);

    /// <summary>
    /// Looks up multiple translations, returning a map of array index to translated text for cache hits.
    /// </summary>
    Task<IReadOnlyDictionary<int, string>> LookupBatchAsync(IReadOnlyList<string> texts, string targetLang, CancellationToken ct = default);

    /// <summary>
    /// Stores a batch of translation pairs scoped to a specific translation engine key.
    /// </summary>
    Task StoreBatchAsync(IReadOnlyList<string> sourceTexts, string targetLang, string? engineKey, IReadOnlyList<string> translatedTexts, CancellationToken ct = default) =>
        StoreBatchAsync(sourceTexts, FormatScopedTarget(targetLang, engineKey), translatedTexts, ct);

    /// <summary>
    /// Looks up multiple translations scoped to a specific translation engine key.
    /// </summary>
    Task<IReadOnlyDictionary<int, string>> LookupBatchAsync(IReadOnlyList<string> texts, string targetLang, string? engineKey, CancellationToken ct = default) =>
        LookupBatchAsync(texts, FormatScopedTarget(targetLang, engineKey), ct);

    private static string FormatScopedTarget(string targetLang, string? engineKey) =>
        string.IsNullOrWhiteSpace(engineKey) ? targetLang : $"{targetLang}::{engineKey.Trim().ToLowerInvariant()}";
}
