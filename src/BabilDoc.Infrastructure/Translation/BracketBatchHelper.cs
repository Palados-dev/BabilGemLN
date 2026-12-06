namespace BabilDoc.Infrastructure.Translation;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// Helper for bracket batching translation requests and resilient tag extraction.
/// </summary>
public static partial class BracketBatchHelper
{
    private static readonly Regex BracketPattern = new(
        @"[\[【〔]\s*(\d+)\s*[\]】〕]\s*:?\s*([\s\S]*?)(?=[\[【〔]\s*\d+\s*[\]】〕]|$)",
        RegexOptions.Compiled);

    private static readonly Regex SplitDelimiterPattern = new(
        @"\n*\s*(?:={1,5}\s*\d+\s*={1,5}|[\[【〔]\s*\d+\s*[\]】〕]\s*:?)\s*\n*",
        RegexOptions.Compiled);

    private static readonly Regex StripTagArtifactsPattern = new(
        @"^[\[【〔]\s*\d+\s*[\]】〕]\s*:?\s*|\s*[\[【〔]\s*\d+\s*[\]】〕]\s*:?$",
        RegexOptions.Compiled);

    /// <summary>
    /// Formats a list of texts into indexed bracket format: [1]\nText 1\n\n[2]\nText 2
    /// </summary>
    public static string FormatBracketBatch(IReadOnlyList<string> texts)
    {
        if (texts == null || texts.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        for (int i = 0; i < texts.Count; i++)
        {
            string clean = (texts[i] ?? string.Empty).Replace("\r\n", " ").Replace('\n', ' ').Trim();
            sb.Append($"[{i + 1}]\n{clean}\n\n");
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Parses bracket batch responses supporting ASCII and Asian brackets with 3-tier fallback recovery.
    /// </summary>
    public static IReadOnlyList<string> ParseBracketBatch(string? translatedStr, int expectedCount, IReadOnlyList<string>? fallbackTexts = null)
    {
        if (expectedCount <= 0)
        {
            return Array.Empty<string>();
        }

        if (string.IsNullOrWhiteSpace(translatedStr))
        {
            return fallbackTexts != null && fallbackTexts.Count == expectedCount
                ? fallbackTexts.ToList()
                : Enumerable.Repeat(string.Empty, expectedCount).ToList();
        }

        string cleanStr = translatedStr.Replace("\r\n", "\n").Replace("\\n", "\n").Trim();
        if (cleanStr.StartsWith("[Sistem]", StringComparison.OrdinalIgnoreCase) ||
            cleanStr.StartsWith("[System]", StringComparison.OrdinalIgnoreCase))
        {
            return fallbackTexts != null && fallbackTexts.Count == expectedCount
                ? fallbackTexts.ToList()
                : Enumerable.Repeat(string.Empty, expectedCount).ToList();
        }

        // Tier 1: Regex matches for bracketed numbers and content
        var matches = BracketPattern.Matches(cleanStr);
        var resDict = new Dictionary<int, string>();

        foreach (Match m in matches)
        {
            if (int.TryParse(m.Groups[1].Value, out int num))
            {
                int idx = num - 1;
                if (idx >= 0 && idx < expectedCount)
                {
                    string val = m.Groups[2].Value.Trim();
                    val = StripTagArtifactsPattern.Replace(val, string.Empty).Trim();
                    resDict[idx] = val;
                }
            }
        }

        if (resDict.Count == expectedCount)
        {
            var result = new string[expectedCount];
            for (int i = 0; i < expectedCount; i++)
            {
                result[i] = resDict[i];
            }
            return result;
        }

        // Tier 2: Split delimiter fallback
        var parts = SplitDelimiterPattern.Split(cleanStr)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .ToList();

        if (parts.Count == expectedCount)
        {
            return parts;
        }

        // Tier 3: Hybrid reconstruction
        var combined = new string[expectedCount];
        for (int i = 0; i < expectedCount; i++)
        {
            if (resDict.TryGetValue(i, out var dVal) && !string.IsNullOrWhiteSpace(dVal))
            {
                combined[i] = dVal;
            }
            else if (i < parts.Count && !string.IsNullOrWhiteSpace(parts[i]))
            {
                combined[i] = parts[i];
            }
            else if (fallbackTexts != null && i < fallbackTexts.Count)
            {
                combined[i] = fallbackTexts[i];
            }
            else
            {
                combined[i] = string.Empty;
            }
        }

        return combined;
    }

    /// <summary>
    /// Partitions texts into batches of up to maxBatchSize items.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<string>> ChunkTexts(IReadOnlyList<string> texts, int maxBatchSize = 15)
    {
        if (texts == null || texts.Count == 0)
        {
            return Array.Empty<IReadOnlyList<string>>();
        }

        if (maxBatchSize <= 0)
        {
            maxBatchSize = 15;
        }

        var chunks = new List<IReadOnlyList<string>>();
        for (int i = 0; i < texts.Count; i += maxBatchSize)
        {
            int count = Math.Min(maxBatchSize, texts.Count - i);
            var chunk = new List<string>(count);
            for (int j = 0; j < count; j++)
            {
                chunk.Add(texts[i + j]);
            }
            chunks.Add(chunk);
        }

        return chunks;
    }
}
