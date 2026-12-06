namespace BabilDoc.Core.Contracts;

/// <summary>
/// Output of an engine translation operation including translated segments, timing, and origin.
/// </summary>
public sealed class TranslationResult
{
    public string RequestId { get; init; } = string.Empty;
    public bool IsSuccess { get; init; }
    public IReadOnlyList<string> TranslatedTexts { get; init; } = Array.Empty<string>();
    public string EngineUsed { get; init; } = string.Empty;
    public double ElapsedMilliseconds { get; init; }
    public string? ErrorMessage { get; init; }
    public bool FromTranslationMemory { get; init; }
}
