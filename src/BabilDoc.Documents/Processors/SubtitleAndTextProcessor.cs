namespace BabilDoc.Documents.Processors;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;

/// <summary>
/// Translates plain text, Markdown (preserving fenced code blocks), and subtitle files (.srt, .vtt) while preserving timestamps and structure.
/// </summary>
public sealed class SubtitleAndTextProcessor : IDocumentProcessor
{
    private static readonly Regex SrtTimestampRegex = new(@"^\d{2}:\d{2}:\d{2}[,\.]\d{3}\s*-->\s*\d{2}:\d{2}:\d{2}[,\.]\d{3}", RegexOptions.Compiled);
    private static readonly Regex VttTimestampRegex = new(@"^(\d{2}:)?\d{2}:\d{2}\.\d{3}\s*-->\s*(\d{2}:)?\d{2}:\d{2}\.\d{3}", RegexOptions.Compiled);

    public IReadOnlyList<string> SupportedExtensions { get; } = [".txt", ".md", ".srt", ".vtt"];

    public async Task<bool> ProcessDocumentAsync(
        string sourcePath,
        string targetPath,
        TranslationRequest translationOptions,
        ITranslationEngine engine,
        IProgress<float>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentNullException.ThrowIfNull(translationOptions);
        ArgumentNullException.ThrowIfNull(engine);

        string ext = Path.GetExtension(sourcePath).ToLowerInvariant();
        string raw = await File.ReadAllTextAsync(sourcePath, Encoding.UTF8, ct).ConfigureAwait(false);
        progress?.Report(0.05f);

        string output = ext switch
        {
            ".srt" or ".vtt" => await TranslateSubtitleAsync(raw, translationOptions, engine, progress, ct).ConfigureAwait(false),
            ".md" => await TranslateMarkdownAsync(raw, translationOptions, engine, progress, ct).ConfigureAwait(false),
            _ => await TranslatePlainTextAsync(raw, translationOptions, engine, progress, ct).ConfigureAwait(false)
        };

        string? outDir = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        await File.WriteAllTextAsync(targetPath, output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct).ConfigureAwait(false);
        progress?.Report(1.0f);
        return true;
    }

    private static async Task<string> TranslateSubtitleAsync(
        string content,
        TranslationRequest options,
        ITranslationEngine engine,
        IProgress<float>? progress,
        CancellationToken ct)
    {
        string normalized = content.Replace("\r\n", "\n");
        string[] blocks = normalized.Split("\n\n", StringSplitOptions.None);

        var cueIndices = new List<int>();
        var cueHeaders = new Dictionary<int, List<string>>();
        var cuePayloads = new List<string>();

        for (int i = 0; i < blocks.Length; i++)
        {
            string[] lines = blocks[i].Split('\n');
            int tsIndex = -1;
            for (int l = 0; l < lines.Length; l++)
            {
                if (SrtTimestampRegex.IsMatch(lines[l].Trim()) || VttTimestampRegex.IsMatch(lines[l].Trim()))
                {
                    tsIndex = l;
                    break;
                }
            }

            if (tsIndex >= 0 && tsIndex + 1 < lines.Length)
            {
                cueIndices.Add(i);
                cueHeaders[i] = lines.Take(tsIndex + 1).ToList();
                cuePayloads.Add(string.Join("\n", lines.Skip(tsIndex + 1)));
            }
        }

        if (cuePayloads.Count == 0)
        {
            return content;
        }

        var translated = await TranslateChunkedAsync(cuePayloads, options, engine, progress, ct).ConfigureAwait(false);
        for (int idx = 0; idx < cueIndices.Count; idx++)
        {
            int blockIdx = cueIndices[idx];
            var headerLines = cueHeaders[blockIdx];
            blocks[blockIdx] = string.Join("\n", headerLines) + "\n" + translated[idx];
        }

        return string.Join("\n\n", blocks);
    }

    private static async Task<string> TranslateMarkdownAsync(
        string content,
        TranslationRequest options,
        ITranslationEngine engine,
        IProgress<float>? progress,
        CancellationToken ct)
    {
        string[] lines = content.Replace("\r\n", "\n").Split('\n');
        var translatableIndices = new List<int>();
        var translatableLines = new List<string>();
        var prefixes = new Dictionary<int, string>();
        bool insideCodeFence = false;

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            string trimmed = line.TrimStart();

            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                insideCodeFence = !insideCodeFence;
                continue;
            }

            if (insideCodeFence || string.IsNullOrWhiteSpace(trimmed) || Regex.IsMatch(trimmed, @"^[-*_]{3,}$"))
            {
                continue;
            }

            // Preserve leading Markdown structural tokens (# headings, list bullets, blockquotes).
            var prefixMatch = Regex.Match(line, @"^(\s*(?:#{1,6}\s+|[-*+]\s+|\d+\.\s+|>\s*))(.*)$");
            if (prefixMatch.Success && !string.IsNullOrWhiteSpace(prefixMatch.Groups[2].Value))
            {
                prefixes[i] = prefixMatch.Groups[1].Value;
                translatableIndices.Add(i);
                translatableLines.Add(prefixMatch.Groups[2].Value);
            }
            else
            {
                prefixes[i] = string.Empty;
                translatableIndices.Add(i);
                translatableLines.Add(line);
            }
        }

        if (translatableLines.Count == 0)
        {
            return content;
        }

        var translated = await TranslateChunkedAsync(translatableLines, options, engine, progress, ct).ConfigureAwait(false);
        for (int idx = 0; idx < translatableIndices.Count; idx++)
        {
            int lineIdx = translatableIndices[idx];
            lines[lineIdx] = prefixes[lineIdx] + translated[idx];
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static async Task<string> TranslatePlainTextAsync(
        string content,
        TranslationRequest options,
        ITranslationEngine engine,
        IProgress<float>? progress,
        CancellationToken ct)
    {
        string[] paragraphs = content.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.None);
        var indices = new List<int>();
        var payloads = new List<string>();

        for (int i = 0; i < paragraphs.Length; i++)
        {
            if (!string.IsNullOrWhiteSpace(paragraphs[i]))
            {
                indices.Add(i);
                payloads.Add(paragraphs[i]);
            }
        }

        if (payloads.Count == 0)
        {
            return content;
        }

        var translated = await TranslateChunkedAsync(payloads, options, engine, progress, ct).ConfigureAwait(false);
        for (int i = 0; i < indices.Count; i++)
        {
            paragraphs[indices[i]] = translated[i];
        }

        return string.Join(Environment.NewLine + Environment.NewLine, paragraphs);
    }

    public static async Task<IReadOnlyList<string>> TranslateChunkedAsync(
        IReadOnlyList<string> items,
        TranslationRequest baseOptions,
        ITranslationEngine engine,
        IProgress<float>? progress,
        CancellationToken ct,
        int chunkSize = 20)
    {
        var results = new List<string>(items.Count);
        for (int offset = 0; offset < items.Count; offset += chunkSize)
        {
            ct.ThrowIfCancellationRequested();
            var slice = items.Skip(offset).Take(chunkSize).ToList();
            var req = new TranslationRequest
            {
                SourceLanguage = baseOptions.SourceLanguage,
                TargetLanguage = baseOptions.TargetLanguage,
                Texts = slice,
                EngineName = baseOptions.EngineName,
                UseDualStage = baseOptions.UseDualStage,
                Stage1Engine = baseOptions.Stage1Engine,
                Stage2Engine = baseOptions.Stage2Engine,
                Stage1TargetLang = baseOptions.Stage1TargetLang,
                UseGlossary = baseOptions.UseGlossary,
                UseTranslationMemory = baseOptions.UseTranslationMemory
            };

            var res = await engine.TranslateAsync(req, ct).ConfigureAwait(false);
            if (!res.IsSuccess)
            {
                throw new InvalidOperationException($"Translation failed: {res.ErrorMessage}");
            }

            results.AddRange(res.TranslatedTexts);
            progress?.Report(0.05f + 0.90f * ((float)Math.Min(offset + slice.Count, items.Count) / items.Count));
        }

        return results;
    }
}
