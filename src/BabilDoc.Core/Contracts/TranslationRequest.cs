namespace BabilDoc.Core.Contracts;

/// <summary>
/// Request parameters for translating a batch of texts using specified engine configurations.
/// </summary>
public sealed class TranslationRequest
{
    public string RequestId { get; init; } = Guid.NewGuid().ToString("N");
    public string SourceLanguage { get; init; } = "auto";
    public string TargetLanguage { get; init; } = "tr";
    public IReadOnlyList<string> Texts { get; init; } = Array.Empty<string>();
    public string EngineName { get; init; } = "google_fast_api";
    public bool UseDualStage { get; init; }
    public string Stage1Engine { get; init; } = "llama_vulkan";
    public string Stage2Engine { get; init; } = "google_fast_api";
    public string Stage1TargetLang { get; init; } = "en";
    public bool UseGlossary { get; init; } = true;
    public bool UseTranslationMemory { get; init; } = true;
}
