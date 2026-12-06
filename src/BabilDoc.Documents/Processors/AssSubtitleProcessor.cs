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
/// Lossless Advanced SubStation Alpha (.ass / .ssa) subtitle processor inspired by AssTranslator.
/// Preserves exact encoding, EOL, headers, styles, timing prefixes, drawing commands (\p1..), override tags ({...}), and \N breaks.
/// </summary>
public sealed class AssSubtitleProcessor : IDocumentProcessor
{
    private static readonly Regex TagBlockRegex = new(@"\{[^}]*\}", RegexOptions.Compiled);
    private static readonly Regex DrawingCmdRegex = new(@"\\p[1-9]\d*(?=$|\\|\s|\})", RegexOptions.Compiled);
    private static readonly Regex DialogueLineRegex = new(@"^(\s*Dialogue:\s*)(.*)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public IReadOnlyList<string> SupportedExtensions { get; } = [".ass", ".ssa"];

    private sealed record AssSegmentPlan(
        int LineIndex,
        string Prefix,
        List<(bool IsTagOrBreak, string Content)> Runs,
        List<int> TranslatableRunIndices);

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

        byte[] rawBytes = await File.ReadAllBytesAsync(sourcePath, ct).ConfigureAwait(false);
        var (encoding, decoded) = DetectEncodingAndDecode(rawBytes);
        string eol = decoded.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        bool endsWithEol = decoded.EndsWith(eol, StringComparison.Ordinal);
        string body = endsWithEol ? decoded[..^eol.Length] : decoded;
        string[] lines = body.Split(eol);

        bool inEvents = false;
        int textColIndex = 9;

        var plans = new List<AssSegmentPlan>();
        var flatChunks = new List<string>();
        var chunkBindings = new List<(int PlanIndex, int RunIndex)>();

        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                inEvents = trimmed.Equals("[Events]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inEvents) continue;

            if (trimmed.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
            {
                var cols = trimmed["Format:".Length..].Split(',').Select(c => c.Trim().ToLowerInvariant()).ToList();
                int idx = cols.IndexOf("text");
                if (idx >= 0) textColIndex = idx;
                continue;
            }

            var match = DialogueLineRegex.Match(lines[i]);
            if (!match.Success) continue;

            string head = match.Groups[1].Value;
            string rest = match.Groups[2].Value;
            int splitPos = FindNthCommaIndex(rest, textColIndex);
            if (splitPos < 0) continue;

            string immutablePrefix = head + rest[..(splitPos + 1)];
            string rawText = rest[(splitPos + 1)..];

            if (!IsTranslatableAssText(rawText)) continue;

            var runs = SplitIntoProtectedRuns(rawText);
            var translatableRunIndices = new List<int>();
            int planIdx = plans.Count;

            for (int r = 0; r < runs.Count; r++)
            {
                if (!runs[r].IsTagOrBreak && HasLetters(runs[r].Content))
                {
                    translatableRunIndices.Add(r);
                    chunkBindings.Add((planIdx, r));
                    flatChunks.Add(runs[r].Content);
                }
            }

            if (translatableRunIndices.Count > 0)
            {
                plans.Add(new AssSegmentPlan(i, immutablePrefix, runs, translatableRunIndices));
            }
        }

        progress?.Report(0.08f);

        if (flatChunks.Count > 0)
        {
            var translated = await SubtitleAndTextProcessor.TranslateChunkedAsync(
                flatChunks,
                translationOptions,
                engine,
                progress,
                ct,
                chunkSize: 14).ConfigureAwait(false);

            for (int k = 0; k < chunkBindings.Count; k++)
            {
                var (planIdx, runIdx) = chunkBindings[k];
                var plan = plans[planIdx];
                string orig = plan.Runs[runIdx].Content;
                string tr = translated[k].Replace("\r", string.Empty).Replace("\n", @"\N");

                // Preserve original leading/trailing whitespace around override tags.
                string leadWs = orig.Length > 0 && char.IsWhiteSpace(orig[0]) ? " " : string.Empty;
                string trailWs = orig.Length > 0 && char.IsWhiteSpace(orig[^1]) ? " " : string.Empty;
                plan.Runs[runIdx] = (false, leadWs + tr.Trim() + trailWs);
            }

            foreach (var plan in plans)
            {
                string rebuiltText = string.Concat(plan.Runs.Select(r => r.Content));
                lines[plan.LineIndex] = plan.Prefix + rebuiltText;
            }
        }

        string finalOutput = string.Join(eol, lines) + (endsWithEol ? eol : string.Empty);
        string? outDir = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        await File.WriteAllBytesAsync(targetPath, encoding.GetBytes(finalOutput), ct).ConfigureAwait(false);
        progress?.Report(1.0f);
        return true;
    }

    private static List<(bool IsTagOrBreak, string Content)> SplitIntoProtectedRuns(string rawText)
    {
        var runs = new List<(bool, string)>();
        var tokenRegex = new Regex(@"(\{[^}]*\}|\\[Nnh])");
        int last = 0;
        foreach (Match m in tokenRegex.Matches(rawText))
        {
            if (m.Index > last)
            {
                runs.Add((false, rawText[last..m.Index]));
            }
            runs.Add((true, m.Value));
            last = m.Index + m.Length;
        }
        if (last < rawText.Length)
        {
            runs.Add((false, rawText[last..]));
        }
        return runs;
    }

    private static bool IsTranslatableAssText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (Match m in TagBlockRegex.Matches(text))
        {
            if (DrawingCmdRegex.IsMatch(m.Value))
            {
                return false;
            }
        }

        string stripped = TagBlockRegex.Replace(text, string.Empty)
            .Replace(@"\N", string.Empty)
            .Replace(@"\n", string.Empty)
            .Replace(@"\h", string.Empty);
        return HasLetters(stripped);
    }

    private static bool HasLetters(string s) => s.Any(char.IsLetter);

    private static int FindNthCommaIndex(string s, int n)
    {
        int count = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == ',')
            {
                count++;
                if (count == n) return i;
            }
        }
        return -1;
    }

    private static (Encoding Encoding, string Text) DetectEncodingAndDecode(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3));
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return (Encoding.Unicode, Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2));
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return (Encoding.BigEndianUnicode, Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2));
        return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), Encoding.UTF8.GetString(bytes));
    }
}
