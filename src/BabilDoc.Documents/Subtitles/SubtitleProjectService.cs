namespace BabilDoc.Documents.Subtitles;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Project;
using BabilDoc.Documents.Processors;

/// <summary>
/// Lossless Studio project loader, tag-safe chunked translator, and exporter for .ass, .ssa, .srt, and .vtt subtitle files.
/// Preserves exact headers, styles, encoding, EOL, timing prefixes, vector drawings (\p1..), ASS override tags ({...}),
/// line breaks (\N), and SRT/VTT HTML formatting tags.
/// </summary>
public static class SubtitleProjectService
{
    private static readonly Regex AssTagBlockRegex = new(@"\{[^}]*\}", RegexOptions.Compiled);
    private static readonly Regex AssDrawingCmdRegex = new(@"\\p[1-9]\d*(?=$|\\|\s|\})", RegexOptions.Compiled);
    private static readonly Regex AssDialogueLineRegex = new(@"^(\s*Dialogue:\s*)(.*)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AssTokenRegex = new(@"(\{[^}]*\}|\\[Nnh])", RegexOptions.Compiled);
    private static readonly Regex LeadingAssTagsRegex = new(@"^((?:\{[^}]*\})+)(.*)$", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex TrailingAssTagsRegex = new(@"^(.*?)((?:\{[^}]*\})+)$", RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex SrtTimingLineRegex = new(@"^\s*(?:\d{1,3}:\d{2}|0-1 day).*-->", RegexOptions.Compiled);
    private static readonly Regex VttSkipBlockRegex = new(@"^(?:NOTE|STYLE|REGION)(?:\s|$)", RegexOptions.Compiled);
    private static readonly Regex HtmlTagRegex = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex OuterHtmlPairRegex = new(@"^(<(?:i|b|u|font\b[^>]*)>)(.*)(</(?:i|b|u|font)>)$", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    public static bool IsSubtitleExtension(string? ext) =>
        !string.IsNullOrWhiteSpace(ext) &&
        (ext.Equals(".ass", StringComparison.OrdinalIgnoreCase) ||
         ext.Equals(".ssa", StringComparison.OrdinalIgnoreCase) ||
         ext.Equals(".srt", StringComparison.OrdinalIgnoreCase) ||
         ext.Equals(".vtt", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Detects legacy subtitle .bdoc projects created before per-cue parsing existed (where entire [Events] became 1 giant block).
    /// </summary>
    public static bool NeedsLegacySubtitleMigration(BabilDocumentProject? project)
    {
        if (project == null || !project.IsSubtitleProject) return false;
        var allBlocks = project.Pages.SelectMany(p => p.TextBlocks).ToList();
        return allBlocks.Count > 0 && allBlocks.All(b => b.SubtitleCueIndex <= 0);
    }

    public static BabilDocumentProject LoadSubtitleProject(string filePath, string sourceLang, string targetLang)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        byte[] rawBytes = File.ReadAllBytes(filePath);
        string title = Path.GetFileName(filePath);
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        return LoadSubtitleProjectFromBytes(rawBytes, title, filePath, ext, sourceLang, targetLang);
    }

    public static BabilDocumentProject LoadSubtitleProjectFromBytes(
        byte[] rawBytes,
        string title,
        string sourcePath,
        string sourceExt,
        string sourceLang,
        string targetLang)
    {
        ArgumentNullException.ThrowIfNull(rawBytes);

        string ext = string.IsNullOrWhiteSpace(sourceExt) ? ".srt" : sourceExt.ToLowerInvariant();
        var project = new BabilDocumentProject
        {
            Title = string.IsNullOrWhiteSpace(title) ? $"subtitle{ext}" : title,
            SourcePath = sourcePath ?? string.Empty,
            SourceExtension = ext,
            SourceSha256 = Convert.ToHexString(SHA256.HashData(rawBytes)).ToLowerInvariant(),
            SourceLanguage = sourceLang,
            TargetLanguage = targetLang,
            OriginalFileBytes = rawBytes
        };

        var (_, decoded) = DetectEncodingAndDecode(rawBytes);
        var (_, _, rawLines) = SplitLinesLossless(decoded);

        var page = new DocumentPageModel
        {
            PageIndex = 0,
            SourceOriginalPageIndex = 0,
            WidthPt = 595,
            HeightPt = 842
        };

        if (ext is ".ass" or ".ssa")
        {
            ParseAssCuesIntoPage(rawLines, page);
        }
        else
        {
            ParseSrtOrVttCuesIntoPage(rawLines, ext == ".vtt", page);
        }

        project.Pages.Add(page);
        project.CaptureSnapshot("İlk An (Orijinal Altyazı)");
        return project;
    }

    private static void ParseAssCuesIntoPage(string[] rawLines, DocumentPageModel page)
    {
        bool inEvents = false;
        int startCol = 1;
        int endCol = 2;
        int styleCol = 3;
        int nameCol = 4;
        int textCol = 9;
        int cueNumber = 0;

        for (int i = 0; i < rawLines.Length; i++)
        {
            string line = rawLines[i];
            string trimmed = line.Trim();

            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                inEvents = trimmed.Equals("[Events]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inEvents) continue;

            if (trimmed.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
            {
                var cols = trimmed["Format:".Length..].Split(',').Select(c => c.Trim().ToLowerInvariant()).ToList();
                int idx;
                if ((idx = cols.IndexOf("start")) >= 0) startCol = idx;
                if ((idx = cols.IndexOf("end")) >= 0) endCol = idx;
                if ((idx = cols.IndexOf("style")) >= 0) styleCol = idx;
                if ((idx = cols.IndexOf("name")) >= 0 || (idx = cols.IndexOf("actor")) >= 0) nameCol = idx;
                if ((idx = cols.IndexOf("text")) >= 0) textCol = idx;
                continue;
            }

            var match = AssDialogueLineRegex.Match(line);
            if (!match.Success) continue;

            string head = match.Groups[1].Value;
            string rest = match.Groups[2].Value;
            int splitPos = FindNthCommaIndex(rest, textCol);
            if (splitPos < 0) continue;

            string prefixPart = rest[..splitPos];
            string[] metaCols = prefixPart.Split(',');
            string rawText = rest[(splitPos + 1)..];
            string immutablePrefix = head + rest[..(splitPos + 1)];

            if (!IsTranslatableAssText(rawText)) continue;

            cueNumber++;
            string start = startCol < metaCols.Length ? metaCols[startCol].Trim() : string.Empty;
            string end = endCol < metaCols.Length ? metaCols[endCol].Trim() : string.Empty;
            string style = styleCol < metaCols.Length ? metaCols[styleCol].Trim() : "Default";
            string actor = nameCol < metaCols.Length ? metaCols[nameCol].Trim() : string.Empty;
            string displayText = CleanAssForDisplay(rawText);

            page.TextBlocks.Add(new EditableTextBlock
            {
                PageIndex = 0,
                OriginalPageIndex = 0,
                Left = 24,
                Top = cueNumber * 20,
                Width = 540,
                Height = 18,
                OriginalLeft = 24,
                OriginalTop = cueNumber * 20,
                OriginalWidth = 540,
                OriginalHeight = 18,
                OriginalText = displayText,
                FontSizePt = 11,
                OriginalFontSizePt = 11,
                SubtitleCueIndex = cueNumber,
                SubtitleStartTime = start,
                SubtitleEndTime = end,
                SubtitleStyle = style,
                SubtitleActor = actor,
                SubtitleSourceLineIndex = i,
                SubtitleSourceEndLineIndex = i + 1,
                SubtitleImmutablePrefix = immutablePrefix,
                SubtitleRawText = rawText
            });
        }
    }

    private static void ParseSrtOrVttCuesIntoPage(string[] rawLines, bool forceVtt, DocumentPageModel page)
    {
        bool isVtt = forceVtt || rawLines.Any(l => l.Trim().StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase));
        string styleLabel = isVtt ? "VTT" : "SRT";
        int cueNumber = 0;
        int i = 0;

        while (i < rawLines.Length)
        {
            string line = rawLines[i];
            string stripped = line.Trim();

            if (isVtt && VttSkipBlockRegex.IsMatch(stripped) && !line.Contains("-->", StringComparison.Ordinal))
            {
                i++;
                while (i < rawLines.Length && !string.IsNullOrWhiteSpace(rawLines[i]))
                {
                    i++;
                }
                continue;
            }

            if (SrtTimingLineRegex.IsMatch(line))
            {
                int bodyStart = i + 1;
                int j = bodyStart;
                while (j < rawLines.Length && !string.IsNullOrWhiteSpace(rawLines[j]) && !SrtTimingLineRegex.IsMatch(rawLines[j]))
                {
                    j++;
                }

                if (j > bodyStart)
                {
                    string rawBody = string.Join("\n", rawLines[bodyStart..j]);
                    if (IsTranslatableSrtText(rawBody))
                    {
                        cueNumber++;
                        var (start, end) = ExtractTimingBounds(line);
                        string displayText = CleanSrtForDisplay(rawBody);

                        page.TextBlocks.Add(new EditableTextBlock
                        {
                            PageIndex = 0,
                            OriginalPageIndex = 0,
                            Left = 24,
                            Top = cueNumber * 20,
                            Width = 540,
                            Height = 18,
                            OriginalLeft = 24,
                            OriginalTop = cueNumber * 20,
                            OriginalWidth = 540,
                            OriginalHeight = 18,
                            OriginalText = displayText,
                            FontSizePt = 11,
                            OriginalFontSizePt = 11,
                            SubtitleCueIndex = cueNumber,
                            SubtitleStartTime = start,
                            SubtitleEndTime = end,
                            SubtitleStyle = styleLabel,
                            SubtitleSourceLineIndex = bodyStart,
                            SubtitleSourceEndLineIndex = j,
                            SubtitleImmutablePrefix = line,
                            SubtitleRawText = rawBody
                        });
                    }
                }

                i = j;
                continue;
            }

            i++;
        }
    }

    /// <summary>
    /// Translates the specified subtitle blocks in safe batches while preserving ASS override tags, \N breaks, and SRT/VTT HTML tags.
    /// </summary>
    public static async Task TranslateSubtitleBlocksAsync(
        BabilDocumentProject project,
        IReadOnlyList<EditableTextBlock> targetBlocks,
        TranslationRequest translationOptions,
        ITranslationEngine engine,
        IProgress<float>? progress = null,
        CancellationToken ct = default,
        Action<IReadOnlyList<EditableTextBlock>>? onBatchCompleted = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(targetBlocks);
        ArgumentNullException.ThrowIfNull(translationOptions);
        ArgumentNullException.ThrowIfNull(engine);

        if (targetBlocks.Count == 0)
        {
            progress?.Report(1.0f);
            return;
        }

        bool isAss = project.SourceExtension.Equals(".ass", StringComparison.OrdinalIgnoreCase) ||
                     project.SourceExtension.Equals(".ssa", StringComparison.OrdinalIgnoreCase);

        const int batchBlockCount = 12;
        int total = targetBlocks.Count;
        for (int offset = 0; offset < total; offset += batchBlockCount)
        {
            ct.ThrowIfCancellationRequested();
            var batch = targetBlocks.Skip(offset).Take(batchBlockCount).ToList();

            if (isAss)
            {
                await TranslateAssBlocksTagSafeAsync(batch, translationOptions, engine, null, ct).ConfigureAwait(false);
            }
            else
            {
                await TranslateSrtBlocksTagSafeAsync(batch, translationOptions, engine, null, ct).ConfigureAwait(false);
            }

            onBatchCompleted?.Invoke(batch);
            progress?.Report(Math.Min(1.0f, (float)(offset + batch.Count) / total));
        }

        project.SourceLanguage = translationOptions.SourceLanguage;
        project.TargetLanguage = translationOptions.TargetLanguage;
        progress?.Report(1.0f);
    }

    private static async Task TranslateAssBlocksTagSafeAsync(
        IReadOnlyList<EditableTextBlock> blocks,
        TranslationRequest options,
        ITranslationEngine engine,
        IProgress<float>? progress,
        CancellationToken ct)
    {
        var blockPlans = new List<(EditableTextBlock Block, List<(bool IsTagOrBreak, string Content)> Runs)>(blocks.Count);
        var flatChunks = new List<string>();
        var bindings = new List<(int PlanIdx, int RunIdx)>();

        foreach (var block in blocks)
        {
            string raw = !string.IsNullOrEmpty(block.SubtitleRawText) ? block.SubtitleRawText : block.OriginalText.Replace("\n", @"\N");
            var runs = SplitAssIntoProtectedRuns(raw);
            int planIdx = blockPlans.Count;
            blockPlans.Add((block, runs));

            for (int r = 0; r < runs.Count; r++)
            {
                if (!runs[r].IsTagOrBreak && HasLetters(runs[r].Content))
                {
                    bindings.Add((planIdx, r));
                    flatChunks.Add(runs[r].Content);
                }
            }
        }

        if (flatChunks.Count == 0)
        {
            progress?.Report(1.0f);
            return;
        }

        var translated = await SubtitleAndTextProcessor.TranslateChunkedAsync(
            flatChunks,
            options,
            engine,
            progress,
            ct,
            chunkSize: 14).ConfigureAwait(false);

        for (int k = 0; k < bindings.Count && k < translated.Count; k++)
        {
            var (planIdx, runIdx) = bindings[k];
            var runs = blockPlans[planIdx].Runs;
            string orig = runs[runIdx].Content;
            string tr = (translated[k] ?? string.Empty).Replace("\r", string.Empty).Replace("\n", @"\N");

            string leadWs = orig.Length > 0 && char.IsWhiteSpace(orig[0]) ? " " : string.Empty;
            string trailWs = orig.Length > 0 && char.IsWhiteSpace(orig[^1]) ? " " : string.Empty;
            runs[runIdx] = (false, leadWs + tr.Trim() + trailWs);
        }

        foreach (var (block, runs) in blockPlans)
        {
            string rebuiltRaw = string.Concat(runs.Select(r => r.Content));
            block.SubtitleTranslatedRawText = rebuiltRaw;
            block.TranslatedText = CleanAssForDisplay(rebuiltRaw);
            block.IsTranslated = !string.IsNullOrWhiteSpace(block.TranslatedText);
            block.ShowOriginalInstead = false;
        }
    }

    private static async Task TranslateSrtBlocksTagSafeAsync(
        IReadOnlyList<EditableTextBlock> blocks,
        TranslationRequest options,
        ITranslationEngine engine,
        IProgress<float>? progress,
        CancellationToken ct)
    {
        var envelopes = new List<(EditableTextBlock Block, string Prefix, string Suffix, string CleanText)>(blocks.Count);
        var chunks = new List<string>(blocks.Count);

        foreach (var block in blocks)
        {
            string raw = !string.IsNullOrEmpty(block.SubtitleRawText) ? block.SubtitleRawText : block.OriginalText;
            var (prefix, inner, suffix) = PeelSrtOuterFormatting(raw);
            string plain = CleanSrtForDisplay(inner);
            envelopes.Add((block, prefix, suffix, plain));
            chunks.Add(plain);
        }

        var translated = await SubtitleAndTextProcessor.TranslateChunkedAsync(
            chunks,
            options,
            engine,
            progress,
            ct,
            chunkSize: 14).ConfigureAwait(false);

        for (int i = 0; i < envelopes.Count && i < translated.Count; i++)
        {
            var (block, prefix, suffix, _) = envelopes[i];
            string cleanTr = (translated[i] ?? string.Empty).Replace("\r\n", "\n").Trim();
            block.TranslatedText = cleanTr;
            block.SubtitleTranslatedRawText = prefix + cleanTr + suffix;
            block.IsTranslated = !string.IsNullOrWhiteSpace(cleanTr);
            block.ShowOriginalInstead = false;
        }
    }

    /// <summary>
    /// Updates both clean display text and tag-preserving raw subtitle text when a user manually edits a cue in Studio.
    /// </summary>
    public static void ApplyManualTranslationEdit(EditableTextBlock block, string newCleanText, bool isAssFormat)
    {
        ArgumentNullException.ThrowIfNull(block);
        string normalized = (newCleanText ?? string.Empty).Replace("\r\n", "\n").Trim();
        block.TranslatedText = normalized;
        block.IsTranslated = !string.IsNullOrWhiteSpace(normalized);
        block.ShowOriginalInstead = false;

        if (!block.IsTranslated)
        {
            block.SubtitleTranslatedRawText = string.Empty;
            return;
        }

        if (isAssFormat)
        {
            string rawSrc = block.SubtitleRawText ?? string.Empty;
            string leadTags = string.Empty;
            string trailTags = string.Empty;

            var leadMatch = LeadingAssTagsRegex.Match(rawSrc);
            string middle = rawSrc;
            if (leadMatch.Success)
            {
                leadTags = leadMatch.Groups[1].Value;
                middle = leadMatch.Groups[2].Value;
            }

            var trailMatch = TrailingAssTagsRegex.Match(middle);
            if (trailMatch.Success)
            {
                trailTags = trailMatch.Groups[2].Value;
            }

            string assBody = normalized.Replace("\n", @"\N");
            block.SubtitleTranslatedRawText = leadTags + assBody + trailTags;
        }
        else
        {
            var (prefix, _, suffix) = PeelSrtOuterFormatting(block.SubtitleRawText ?? string.Empty);
            block.SubtitleTranslatedRawText = prefix + normalized + suffix;
        }
    }

    /// <summary>
    /// Exports a subtitle project losslessly when keeping the same format (.ass/.ssa/.srt/.vtt),
    /// or cleanly converts across subtitle formats (.ass &lt;-&gt; .srt &lt;-&gt; .vtt -&gt; .txt).
    /// </summary>
    public static void ExportSubtitleProject(BabilDocumentProject project, string targetPath)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        string? outDir = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        string srcExt = project.SourceExtension.ToLowerInvariant();
        string dstExt = Path.GetExtension(targetPath).ToLowerInvariant();

        bool sameAssFamily = (srcExt is ".ass" or ".ssa") && (dstExt is ".ass" or ".ssa");
        bool sameSrtFamily = srcExt == dstExt && (dstExt is ".srt" or ".vtt");

        if (sameAssFamily && project.OriginalFileBytes.Length > 0)
        {
            ExportAssLossless(project, targetPath);
            return;
        }

        if (sameSrtFamily && project.OriginalFileBytes.Length > 0)
        {
            ExportSrtOrVttLossless(project, targetPath);
            return;
        }

        // Cross-format export (.ass -> .srt/.vtt/.txt, .srt -> .vtt/.ass/.txt, etc.)
        var cues = project.Pages.SelectMany(p => p.TextBlocks).OrderBy(b => b.SubtitleCueIndex).ToList();
        string content = dstExt switch
        {
            ".srt" => BuildSrtText(cues),
            ".vtt" => BuildVttText(cues),
            ".ass" or ".ssa" => BuildAssText(project.Title, cues),
            _ => BuildPlainTranscriptText(cues)
        };

        File.WriteAllText(targetPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static void ExportAssLossless(BabilDocumentProject project, string targetPath)
    {
        var (encoding, decoded) = DetectEncodingAndDecode(project.OriginalFileBytes);
        var (eol, endsWithEol, lines) = SplitLinesLossless(decoded);

        foreach (var block in project.Pages.SelectMany(p => p.TextBlocks))
        {
            if (block.SubtitleSourceLineIndex < 0 || block.SubtitleSourceLineIndex >= lines.Length) continue;
            if (!block.IsTranslated || block.ShowOriginalInstead || string.IsNullOrWhiteSpace(block.TranslatedText)) continue;

            string rawOut = !string.IsNullOrWhiteSpace(block.SubtitleTranslatedRawText)
                ? block.SubtitleTranslatedRawText
                : block.TranslatedText.Replace("\r", string.Empty).Replace("\n", @"\N");

            lines[block.SubtitleSourceLineIndex] = block.SubtitleImmutablePrefix + rawOut;
        }

        string finalOutput = string.Join(eol, lines) + (endsWithEol ? eol : string.Empty);
        File.WriteAllBytes(targetPath, EncodeWithExactBom(finalOutput, encoding));
    }

    private static void ExportSrtOrVttLossless(BabilDocumentProject project, string targetPath)
    {
        var (encoding, decoded) = DetectEncodingAndDecode(project.OriginalFileBytes);
        var (eol, endsWithEol, rawLines) = SplitLinesLossless(decoded);
        var linesList = rawLines.ToList();

        // Patch from bottom to top so variable line-count edits never shift earlier line indices.
        var blocksDesc = project.Pages
            .SelectMany(p => p.TextBlocks)
            .Where(b => b.SubtitleSourceLineIndex >= 0 && b.SubtitleSourceEndLineIndex > b.SubtitleSourceLineIndex &&
                        b.IsTranslated && !b.ShowOriginalInstead && !string.IsNullOrWhiteSpace(b.TranslatedText))
            .OrderByDescending(b => b.SubtitleSourceLineIndex)
            .ToList();

        foreach (var block in blocksDesc)
        {
            if (block.SubtitleSourceEndLineIndex > linesList.Count) continue;

            string outBody = !string.IsNullOrWhiteSpace(block.SubtitleTranslatedRawText)
                ? block.SubtitleTranslatedRawText
                : block.TranslatedText;
            var replacementLines = outBody.Replace("\r\n", "\n").Split('\n');

            int count = block.SubtitleSourceEndLineIndex - block.SubtitleSourceLineIndex;
            linesList.RemoveRange(block.SubtitleSourceLineIndex, count);
            linesList.InsertRange(block.SubtitleSourceLineIndex, replacementLines);
        }

        string finalOutput = string.Join(eol, linesList) + (endsWithEol ? eol : string.Empty);
        File.WriteAllBytes(targetPath, EncodeWithExactBom(finalOutput, encoding));
    }

    private static string BuildSrtText(List<EditableTextBlock> cues)
    {
        var sb = new StringBuilder();
        int idx = 1;
        foreach (var cue in cues)
        {
            string start = NormalizeTimestamp(cue.SubtitleStartTime, commaMs: true);
            string end = NormalizeTimestamp(cue.SubtitleEndTime, commaMs: true);
            sb.AppendLine(idx.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine($"{start} --> {end}");
            sb.AppendLine(cue.ActiveDisplayText.Replace("\r\n", "\n").Trim());
            sb.AppendLine();
            idx++;
        }
        return sb.ToString();
    }

    private static string BuildVttText(List<EditableTextBlock> cues)
    {
        var sb = new StringBuilder();
        sb.AppendLine("WEBVTT");
        sb.AppendLine();
        foreach (var cue in cues)
        {
            string start = NormalizeTimestamp(cue.SubtitleStartTime, commaMs: false);
            string end = NormalizeTimestamp(cue.SubtitleEndTime, commaMs: false);
            sb.AppendLine($"{start} --> {end}");
            sb.AppendLine(cue.ActiveDisplayText.Replace("\r\n", "\n").Trim());
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string BuildAssText(string title, List<EditableTextBlock> cues)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[Script Info]");
        sb.AppendLine($"Title: {title}");
        sb.AppendLine("ScriptType: v4.00+");
        sb.AppendLine("PlayResX: 1920");
        sb.AppendLine("PlayResY: 1080");
        sb.AppendLine();
        sb.AppendLine("[V4+ Styles]");
        sb.AppendLine("Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding");
        sb.AppendLine("Style: Default,Arial,54,&H00FFFFFF,&H000000FF,&H00000000,&H80000000,0,0,0,0,100,100,0,0,1,2,1,2,30,30,36,1");
        sb.AppendLine();
        sb.AppendLine("[Events]");
        sb.AppendLine("Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text");
        foreach (var cue in cues)
        {
            string start = ToAssTimestamp(cue.SubtitleStartTime);
            string end = ToAssTimestamp(cue.SubtitleEndTime);
            string style = string.IsNullOrWhiteSpace(cue.SubtitleStyle) || cue.SubtitleStyle is "SRT" or "VTT" ? "Default" : cue.SubtitleStyle;
            string body = cue.ActiveDisplayText.Replace("\r\n", "\n").Replace("\n", @"\N");
            sb.AppendLine($"Dialogue: 0,{start},{end},{style},{cue.SubtitleActor},0,0,0,,{body}");
        }
        return sb.ToString();
    }

    private static string BuildPlainTranscriptText(List<EditableTextBlock> cues)
    {
        var sb = new StringBuilder();
        foreach (var cue in cues)
        {
            sb.AppendLine($"[{cue.SubtitleStartTime} -> {cue.SubtitleEndTime}] {cue.ActiveDisplayText.Replace("\n", " ")}");
        }
        return sb.ToString();
    }

    private static List<(bool IsTagOrBreak, string Content)> SplitAssIntoProtectedRuns(string rawText)
    {
        var runs = new List<(bool, string)>();
        int last = 0;
        foreach (Match m in AssTokenRegex.Matches(rawText))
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

    private static (string Prefix, string Inner, string Suffix) PeelSrtOuterFormatting(string raw)
    {
        string prefix = string.Empty;
        string suffix = string.Empty;
        string middle = raw ?? string.Empty;

        var assLead = LeadingAssTagsRegex.Match(middle);
        if (assLead.Success)
        {
            prefix += assLead.Groups[1].Value;
            middle = assLead.Groups[2].Value;
        }

        var htmlPair = OuterHtmlPairRegex.Match(middle.Trim());
        if (htmlPair.Success)
        {
            prefix += htmlPair.Groups[1].Value;
            middle = htmlPair.Groups[2].Value;
            suffix = htmlPair.Groups[3].Value + suffix;
        }

        return (prefix, middle, suffix);
    }

    public static string CleanAssForDisplay(string rawAssText)
    {
        if (string.IsNullOrEmpty(rawAssText)) return string.Empty;
        string cleaned = AssTagBlockRegex.Replace(rawAssText, string.Empty)
            .Replace(@"\N", "\n", StringComparison.Ordinal)
            .Replace(@"\n", "\n", StringComparison.Ordinal)
            .Replace(@"\h", " ", StringComparison.Ordinal);
        return cleaned.Trim();
    }

    public static string CleanSrtForDisplay(string rawSrtText)
    {
        if (string.IsNullOrEmpty(rawSrtText)) return string.Empty;
        string cleaned = AssTagBlockRegex.Replace(rawSrtText, string.Empty);
        cleaned = HtmlTagRegex.Replace(cleaned, string.Empty);
        return cleaned.Replace("\r\n", "\n").Trim();
    }

    private static bool IsTranslatableAssText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (Match m in AssTagBlockRegex.Matches(text))
        {
            if (AssDrawingCmdRegex.IsMatch(m.Value)) return false;
        }
        return HasLetters(CleanAssForDisplay(text));
    }

    private static bool IsTranslatableSrtText(string text) => HasLetters(CleanSrtForDisplay(text));

    private static bool HasLetters(string s) => !string.IsNullOrEmpty(s) && s.Any(char.IsLetter);

    private static (string Start, string End) ExtractTimingBounds(string timingLine)
    {
        int arrow = timingLine.IndexOf("-->", StringComparison.Ordinal);
        if (arrow < 0) return (string.Empty, string.Empty);
        string start = timingLine[..arrow].Trim();
        string right = timingLine[(arrow + 3)..].Trim();
        string end = right.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? right;
        return (start, end);
    }

    private static string NormalizeTimestamp(string raw, bool commaMs)
    {
        if (string.IsNullOrWhiteSpace(raw)) return commaMs ? "00:00:00,000" : "00:00:00.000";
        string s = raw.Trim().Replace(',', '.');
        var parts = s.Split(':');
        if (parts.Length == 2) s = "00:" + s;
        else if (parts.Length == 3 && parts[0].Length == 1) s = "0" + s;

        int dot = s.LastIndexOf('.');
        if (dot >= 0)
        {
            string frac = s[(dot + 1)..];
            if (frac.Length == 2) frac += "0";
            else if (frac.Length == 1) frac += "00";
            else if (frac.Length > 3) frac = frac[..3];
            s = s[..dot] + (commaMs ? "," : ".") + frac;
        }
        else
        {
            s += commaMs ? ",000" : ".000";
        }
        return s;
    }

    private static string ToAssTimestamp(string raw)
    {
        string norm = NormalizeTimestamp(raw, commaMs: false);
        var parts = norm.Split(':');
        if (parts.Length != 3) return "0:00:00.00";
        int h = int.TryParse(parts[0], out int hv) ? hv : 0;
        string sec = parts[2];
        int dot = sec.IndexOf('.');
        string cs = dot >= 0 && sec.Length >= dot + 3 ? sec[(dot + 1)..(dot + 3)] : "00";
        string wholeSec = dot >= 0 ? sec[..dot] : sec;
        return $"{h}:{parts[1]}:{wholeSec}.{cs}";
    }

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

    private static (string Eol, bool EndsWithEol, string[] Lines) SplitLinesLossless(string text)
    {
        if (string.IsNullOrEmpty(text)) return ("\r\n", false, Array.Empty<string>());
        string eol = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        bool endsWithEol = text.EndsWith(eol, StringComparison.Ordinal);
        string body = endsWithEol ? text[..^eol.Length] : text;
        return (eol, endsWithEol, body.Split(eol));
    }

    private static (Encoding Encoding, string Text) DetectEncodingAndDecode(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3));
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return (new UnicodeEncoding(bigEndian: false, byteOrderMark: true), Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2));
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return (new UnicodeEncoding(bigEndian: true, byteOrderMark: true), Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2));
        return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), Encoding.UTF8.GetString(bytes));
    }

    private static byte[] EncodeWithExactBom(string text, Encoding encoding)
    {
        byte[] preamble = encoding.GetPreamble();
        byte[] payload = encoding.GetBytes(text);
        if (preamble.Length == 0) return payload;
        byte[] combined = new byte[preamble.Length + payload.Length];
        Buffer.BlockCopy(preamble, 0, combined, 0, preamble.Length);
        Buffer.BlockCopy(payload, 0, combined, preamble.Length, payload.Length);
        return combined;
    }
}
