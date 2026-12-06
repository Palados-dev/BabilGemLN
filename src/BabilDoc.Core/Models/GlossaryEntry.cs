namespace BabilDoc.Core.Models;

/// <summary>
/// Represents a domain glossary term mapping from source language to target language.
/// </summary>
public sealed class GlossaryEntry
{
    public string SourceTerm { get; set; } = string.Empty;
    public string TargetTerm { get; set; } = string.Empty;
    public string? Description { get; set; }
}
