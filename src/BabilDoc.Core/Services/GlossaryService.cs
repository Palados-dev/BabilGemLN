namespace BabilDoc.Core.Services;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>
/// Implements pre-translation token locking ([[GLOSS_n]]) and exact post-translation term restoration.
/// </summary>
public sealed class GlossaryService : IGlossaryService
{
    private static readonly Regex TokenPlaceholderPattern = new(@"\[\[GLOSS_\d+\]\]", RegexOptions.Compiled);

    /// <inheritdoc/>
    public (string LockedText, IReadOnlyDictionary<string, string> TokenMap) LockTerms(string text, IReadOnlyDictionary<string, string> glossary)
    {
        if (string.IsNullOrEmpty(text) || glossary == null || glossary.Count == 0)
        {
            return (text ?? string.Empty, new Dictionary<string, string>());
        }

        var tokenMap = new Dictionary<string, string>();
        // Sort keys descending by length to match composite phrases before substrings
        var sortedKeys = glossary.Keys
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .OrderByDescending(k => k.Length)
            .ToList();

        string current = text;
        int index = 0;

        foreach (var key in sortedKeys)
        {
            string token = $"[[GLOSS_{index++}]]";
            string pattern = Regex.Escape(key);

            if (Regex.IsMatch(current, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                current = Regex.Replace(current, pattern, token, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                tokenMap[token] = glossary[key];
            }
        }

        return (current, tokenMap);
    }

    /// <inheritdoc/>
    public IReadOnlyList<(string LockedText, IReadOnlyDictionary<string, string> TokenMap)> LockBatch(IReadOnlyList<string> texts, IReadOnlyDictionary<string, string> glossary)
    {
        if (texts == null || texts.Count == 0)
        {
            return Array.Empty<(string, IReadOnlyDictionary<string, string>)>();
        }

        var result = new List<(string, IReadOnlyDictionary<string, string>)>(texts.Count);
        foreach (var t in texts)
        {
            result.Add(LockTerms(t, glossary));
        }

        return result;
    }

    /// <inheritdoc/>
    public string RestoreTerms(string translatedText, IReadOnlyDictionary<string, string> tokenMap)
    {
        if (string.IsNullOrEmpty(translatedText) || tokenMap == null || tokenMap.Count == 0)
        {
            return translatedText ?? string.Empty;
        }

        // Single-pass regex evaluation prevents recursive token replacement
        return TokenPlaceholderPattern.Replace(translatedText, match =>
        {
            return tokenMap.TryGetValue(match.Value, out var targetTerm) ? targetTerm : match.Value;
        });
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> RestoreBatch(IReadOnlyList<string> translatedTexts, IReadOnlyList<IReadOnlyDictionary<string, string>> tokenMaps)
    {
        if (translatedTexts == null || translatedTexts.Count == 0)
        {
            return Array.Empty<string>();
        }

        var result = new List<string>(translatedTexts.Count);
        for (int i = 0; i < translatedTexts.Count; i++)
        {
            var tokens = (tokenMaps != null && i < tokenMaps.Count) ? tokenMaps[i] : null;
            result.Add(RestoreTerms(translatedTexts[i], tokens ?? new Dictionary<string, string>()));
        }

        return result;
    }
}
