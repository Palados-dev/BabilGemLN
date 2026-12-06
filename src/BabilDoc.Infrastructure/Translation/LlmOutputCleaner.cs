namespace BabilDoc.Infrastructure.Translation;

using System;
using System.Text.RegularExpressions;

/// <summary>
/// Strips model preamble, reasoning think tags, role headers, special tokens, and enclosing quotes.
/// </summary>
public static class LlmOutputCleaner
{
    private static readonly Regex ThinkPattern = new(@"<think>(?:(?!<think>).)*?</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ThoughtPattern = new(@"<thought>(?:(?!<thought>).)*?</thought>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AssistantHeaderPattern = new(@"^.*?assistant\s*\n", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SpecialTokensPattern = new(@"<[\|｜].*?[\|｜]>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex ExtraTokenPattern = new(@"<extra_\d+>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex StartTurnPattern = new(@"<start_of_turn>.*?\n", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EndTurnPattern = new(@"<end_of_turn>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PrefixesPattern = new(@"^(?:Çeviri|Translation|Translated|الترجمة)\s*:\s*", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Cleans raw LLM generation outputs into direct translations.
    /// </summary>
    public static string Clean(string rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput))
        {
            return string.Empty;
        }

        string text = rawOutput;

        // 1. Recursively strip matched <think> and <thought> tags
        int prevLen;
        do
        {
            prevLen = text.Length;
            text = ThinkPattern.Replace(text, string.Empty);
            text = ThoughtPattern.Replace(text, string.Empty);
        } while (text.Length < prevLen);

        // 2. Truncate if unclosed <think> or <thought> tag exists
        int unclosedThink = text.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        if (unclosedThink >= 0)
        {
            text = text[..unclosedThink];
        }

        int unclosedThought = text.IndexOf("<thought>", StringComparison.OrdinalIgnoreCase);
        if (unclosedThought >= 0)
        {
            text = text[..unclosedThought];
        }

        // 3. Remove assistant role header, special tokens, and turn markers
        text = AssistantHeaderPattern.Replace(text, string.Empty);
        text = SpecialTokensPattern.Replace(text, string.Empty);
        text = ExtraTokenPattern.Replace(text, string.Empty);
        text = StartTurnPattern.Replace(text, string.Empty);
        text = EndTurnPattern.Replace(text, string.Empty);

        // 4. Strip translation label prefixes
        text = PrefixesPattern.Replace(text, string.Empty).Trim();

        // 5. Strip enclosing quotes if matched
        if (text.Length >= 2)
        {
            if ((text.StartsWith('"') && text.EndsWith('"')) ||
                (text.StartsWith('“') && text.EndsWith('”')))
            {
                text = text[1..^1].Trim();
            }
        }

        return text.Trim();
    }
}
