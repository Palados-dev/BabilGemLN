namespace BabilDoc.Infrastructure.Translation;

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Chat prompt template formatting for Hy-MT2 (1.8B/7B), Gemma 4, and Qwen local LLM models.
/// </summary>
public static class LlmPromptFormatter
{
    private static readonly Dictionary<string, string> LangMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["tr"] = "Turkish",
        ["en"] = "English",
        ["ja"] = "Japanese",
        ["ko"] = "Korean",
        ["zh"] = "Chinese",
        ["es"] = "Spanish",
        ["fr"] = "French",
        ["de"] = "German",
        ["ru"] = "Russian",
        ["it"] = "Italian",
        ["pt"] = "Portuguese"
    };

    /// <summary>
    /// Converts a language code (e.g., 'tr') into an English language name (e.g., 'Turkish').
    /// </summary>
    public static string GetLanguageName(string langCode)
    {
        if (string.IsNullOrWhiteSpace(langCode))
        {
            return "Turkish";
        }
        return LangMap.TryGetValue(langCode.Trim(), out var name) ? name : langCode.Trim().ToUpperInvariant();
    }

    /// <summary>
    /// Formats a single text translation prompt adhering to model-specific chat templates.
    /// </summary>
    public static string FormatSinglePrompt(string text, string targetLang, string modelFamily)
    {
        var tlFull = GetLanguageName(targetLang);
        var cleanSrc = (text ?? string.Empty).Trim();

        return modelFamily switch
        {
            "hy_mt_1_8b" =>
                $"<｜hy_begin▁of▁sentence｜><｜hy_User｜>Translate the following text into {tlFull}. " +
                $"Keep all bracket tags like [1], [2] intact and in the same positions. " +
                $"Output ONLY the direct translation:\n\n{cleanSrc}<｜hy_Assistant｜>",

            "hy_mt_7b" =>
                $"<|startoftext|>Translate the following text into {tlFull}. " +
                $"Keep all bracket tags like [1], [2] intact and in the same positions. " +
                $"Output ONLY the direct translation:\n\n{cleanSrc}<|extra_0|>",

            "gemma" or "qwen" =>
                $"<start_of_turn>system\nYou are a professional translator. Translate the text into {tlFull}. " +
                $"Keep all numbers and bracket tags like [1], [2] intact and in their positions. " +
                $"Output ONLY the direct translation without notes or explanations.<end_of_turn>\n" +
                $"<start_of_turn>user\n{cleanSrc}<end_of_turn>\n<start_of_turn>model\n",

            _ =>
                $"Translate the following text into {tlFull}. Output only translation:\n\n{cleanSrc}\n\nTranslation:"
        };
    }

    /// <summary>
    /// Formats a numbered batch translation prompt adhering to model-specific chat templates.
    /// </summary>
    public static string FormatBatchPrompt(IReadOnlyList<(int Tag, string Text)> batchItems, string targetLang, string modelFamily)
    {
        var tlFull = GetLanguageName(targetLang);
        var formattedBatch = string.Join("\n", batchItems.Select(b => $"[{b.Tag}] {b.Text}"));

        return modelFamily switch
        {
            "hy_mt_1_8b" =>
                $"<｜hy_begin▁of▁sentence｜><｜hy_User｜>Translate each numbered line below into {tlFull}. " +
                $"Preserve all [1], [2] numbering format exactly on each translated line. " +
                $"Output ONLY the translated lines:\n\n{formattedBatch}<｜hy_Assistant｜>",

            "hy_mt_7b" =>
                $"<|startoftext|>Translate each numbered line below into {tlFull}. " +
                $"Preserve all [1], [2] numbering format exactly on each translated line. " +
                $"Output ONLY the translated lines:\n\n{formattedBatch}<|extra_0|>",

            "gemma" or "qwen" =>
                $"<start_of_turn>system\nTranslate each numbered line below into {tlFull}. " +
                $"Preserve all [1], [2] numbering format exactly on each translated line. " +
                $"Output ONLY the translated lines without preamble or notes.<end_of_turn>\n" +
                $"<start_of_turn>user\n{formattedBatch}<end_of_turn>\n<start_of_turn>model\n",

            _ =>
                $"Translate each numbered line below into {tlFull}. Preserve [1], [2] format:\n\n{formattedBatch}\n\n"
        };
    }

    /// <summary>
    /// Returns model-family specific stop tokens for generation loops.
    /// </summary>
    public static IReadOnlyList<string> GetStopTokens(string modelFamily)
    {
        return modelFamily switch
        {
            "hy_mt_1_8b" => ["<｜hy_User｜>", "<｜hy_place▁holder▁no▁2｜>", "<｜hy_end▁of▁sentence｜>", "<|im_end|>", "\n\n\n"],
            "hy_mt_7b" => ["<|eos|>", "<|endoftext|>", "<|startoftext|>", "<|extra_0|>", "\n\n\n"],
            "gemma" or "qwen" => ["<end_of_turn>", "<eos>", "<|im_end|>", "\n\n\n"],
            _ => ["\n\n", "<|im_end|>"]
        };
    }
}
