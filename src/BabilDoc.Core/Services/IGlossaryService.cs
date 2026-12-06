namespace BabilDoc.Core.Services;

using System.Collections.Generic;

/// <summary>
/// Pre-translation term locking and post-translation exact term restoration service.
/// </summary>
public interface IGlossaryService
{
    /// <summary>
    /// Replaces known glossary terms with token placeholders like [[GLOSS_0]].
    /// </summary>
    (string LockedText, IReadOnlyDictionary<string, string> TokenMap) LockTerms(string text, IReadOnlyDictionary<string, string> glossary);

    /// <summary>
    /// Locks terms across a batch of texts.
    /// </summary>
    IReadOnlyList<(string LockedText, IReadOnlyDictionary<string, string> TokenMap)> LockBatch(IReadOnlyList<string> texts, IReadOnlyDictionary<string, string> glossary);

    /// <summary>
    /// Restores placeholder tokens with the exact target language terms non-recursively.
    /// </summary>
    string RestoreTerms(string translatedText, IReadOnlyDictionary<string, string> tokenMap);

    /// <summary>
    /// Restores placeholder tokens across a batch of translated texts.
    /// </summary>
    IReadOnlyList<string> RestoreBatch(IReadOnlyList<string> translatedTexts, IReadOnlyList<IReadOnlyDictionary<string, string>> tokenMaps);
}
