namespace BabilDoc.Documents.Pdf;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Project;
using UglyToad.PdfPig.Content;
using PigDocument = UglyToad.PdfPig.PdfDocument;

/// <summary>
/// Faithful PDF layout analyzer that preserves exact line spacing, font family classification (Serif/Sans/Mono),
/// indented book/novel paragraphs, lowercase continuation lines, headings, alignment, and embedded images.
/// </summary>
public static class PdfLayoutAnalyzer
{
    private sealed class RawLine
    {
        public double Left { get; set; }
        public double Right { get; set; }
        public double Bottom { get; set; }
        public double Top { get; set; }
        public double FontSizePt { get; set; }
        public bool IsBold { get; set; }
        public bool IsItalic { get; set; }
        public string RawFontName { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
    }

    public static BabilDocumentProject AnalyzePdfToProject(string pdfPath, string sourceLang, string targetLang)
    {
        var project = BabilDocumentProject.CreateFromSourceFile(pdfPath, sourceLang, targetLang);
        var iconOccurrences = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);

        using (var pigDoc = PigDocument.Open(pdfPath))
        {
            for (int pageNum = 1; pageNum <= pigDoc.NumberOfPages; pageNum++)
            {
                var page = pigDoc.GetPage(pageNum);
                var pageModel = AnalyzePage(page, pageNum - 1, iconOccurrences);
                project.Pages.Add(pageModel);
            }
        }

        foreach (var page in project.Pages)
        {
            foreach (var img in page.ImageElements)
            {
                if (!string.IsNullOrEmpty(img.Sha256Hash) && iconOccurrences.TryGetValue(img.Sha256Hash, out var pages))
                {
                    img.PageOccurrences = pages.Distinct().OrderBy(p => p).ToList();
                }
            }
        }

        project.CaptureSnapshot("İlk An (Orijinal Belge)");
        return project;
    }

    private static DocumentPageModel AnalyzePage(Page page, int pageIndex, Dictionary<string, List<int>> iconOccurrences)
    {
        double pageW = page.Width;
        double pageH = page.Height;

        var pageModel = new DocumentPageModel
        {
            PageIndex = pageIndex,
            SourceOriginalPageIndex = pageIndex,
            WidthPt = pageW,
            HeightPt = pageH
        };

        var lines = ExtractHorizontalLines(page);
        if (lines.Count == 0)
        {
            pageModel.IsScannedPage = true;
        }
        else
        {
            var paragraphs = MergeLinesIntoParagraphs(lines, pageW, pageH, pageIndex);
            pageModel.TextBlocks.AddRange(paragraphs);
        }

        ExtractEmbeddedImages(page, pageIndex, pageH, pageModel.ImageElements, iconOccurrences);
        return pageModel;
    }

    private static List<RawLine> ExtractHorizontalLines(Page page)
    {
        var words = page.GetWords().Where(w => !string.IsNullOrWhiteSpace(w.Text)).ToList();
        if (words.Count == 0) return new List<RawLine>();

        var orderedWords = words
            .OrderByDescending(w => Math.Round(w.BoundingBox.Bottom / 2.5))
            .ThenBy(w => w.BoundingBox.Left)
            .ToList();

        var lines = new List<RawLine>();
        foreach (var word in orderedWords)
        {
            double fontPt = word.Letters.Count > 0
                ? word.Letters.Average(l => Math.Max(6.0, l.PointSize))
                : Math.Max(8.0, word.BoundingBox.Height);
            string rawFont = word.Letters.FirstOrDefault(l => !string.IsNullOrEmpty(l.FontName))?.FontName ?? string.Empty;
            bool isBold = word.Letters.Any(l => l.FontName != null && l.FontName.Contains("Bold", StringComparison.OrdinalIgnoreCase));
            bool isItalic = word.Letters.Any(l => l.FontName != null &&
                (l.FontName.Contains("Italic", StringComparison.OrdinalIgnoreCase) ||
                 l.FontName.Contains("Oblique", StringComparison.OrdinalIgnoreCase)));

            var targetLine = lines.LastOrDefault(line =>
                Math.Abs(line.Bottom - word.BoundingBox.Bottom) <= Math.Max(3.5, fontPt * 0.45) &&
                word.BoundingBox.Left >= line.Right - 4.0 &&
                word.BoundingBox.Left - line.Right <= Math.Max(22.0, fontPt * 2.4));

            if (targetLine != null)
            {
                targetLine.Text += " " + word.Text;
                targetLine.Right = Math.Max(targetLine.Right, word.BoundingBox.Right);
                targetLine.Top = Math.Max(targetLine.Top, word.BoundingBox.Top);
                targetLine.Bottom = Math.Min(targetLine.Bottom, word.BoundingBox.Bottom);
                targetLine.FontSizePt = (targetLine.FontSizePt * 0.7) + (fontPt * 0.3);
                targetLine.IsBold = targetLine.IsBold || isBold;
                targetLine.IsItalic = targetLine.IsItalic || isItalic;
                if (string.IsNullOrEmpty(targetLine.RawFontName)) targetLine.RawFontName = rawFont;
            }
            else
            {
                lines.Add(new RawLine
                {
                    Left = word.BoundingBox.Left,
                    Right = word.BoundingBox.Right,
                    Bottom = word.BoundingBox.Bottom,
                    Top = word.BoundingBox.Top,
                    FontSizePt = Math.Clamp(fontPt, 7.0, 42.0),
                    IsBold = isBold,
                    IsItalic = isItalic,
                    RawFontName = rawFont,
                    Text = word.Text
                });
            }
        }

        return lines.OrderByDescending(l => l.Top).ThenBy(l => l.Left).ToList();
    }

    private static List<EditableTextBlock> MergeLinesIntoParagraphs(List<RawLine> lines, double pageW, double pageH, int pageIndex)
    {
        double bodyLeft = ComputeDominantLeftMargin(lines);
        double bodyRight = lines.Count > 0 ? lines.Max(l => l.Right) : pageW - 40;
        double medianBaselineStep = ComputeMedianBaselineStep(lines);
        double medianGap = ComputeMedianVerticalGap(lines);

        var groups = new List<List<RawLine>>();

        foreach (var line in lines)
        {
            if (groups.Count == 0)
            {
                groups.Add([line]);
                continue;
            }

            var currentGroup = groups[^1];
            var prev = currentGroup[^1];

            if (ShouldMergeIntoSameParagraph(currentGroup, prev, line, bodyLeft, bodyRight, medianGap, medianBaselineStep))
            {
                currentGroup.Add(line);
            }
            else
            {
                groups.Add([line]);
            }
        }

        var blocks = new List<EditableTextBlock>(groups.Count);
        foreach (var grp in groups)
        {
            double minLeft = grp.Min(l => l.Left);
            double maxRight = grp.Max(l => l.Right);
            double maxTop = grp.Max(l => l.Top);
            double minBottom = grp.Min(l => l.Bottom);
            double avgFont = Math.Round(grp.Average(l => l.FontSizePt), 1);

            // Measure faithful line height multiplier directly from this paragraph's baseline steps (or page median).
            double groupStep = ComputeGroupLineHeightMultiplier(grp, avgFont, medianBaselineStep);
            string mappedFont = MapPdfFontToWindowsFamily(grp[0].RawFontName);

            double indentPt = 0;
            if (grp.Count >= 2 && grp[0].Left - minLeft >= 6.0 && grp[0].Left - minLeft <= 65.0)
            {
                indentPt = Math.Round(grp[0].Left - minLeft, 1);
            }
            else if (grp.Count == 1 && grp[0].Left - bodyLeft >= 6.0 && grp[0].Left - bodyLeft <= 65.0)
            {
                indentPt = Math.Round(grp[0].Left - bodyLeft, 1);
                minLeft = bodyLeft;
            }

            double effectiveRight = grp.Count >= 2
                ? Math.Max(maxRight, bodyRight)
                : Math.Max(maxRight, Math.Min(bodyRight, minLeft + Math.Max(140, (maxRight - minLeft) * 1.25)));

            double topLeftY = Math.Max(4.0, pageH - maxTop - 1.5);
            double boxW = Math.Clamp(effectiveRight - minLeft + 4.0, 28.0, Math.Max(28.0, pageW - minLeft - 6.0));
            double boxH = Math.Max(avgFont * groupStep, (maxTop - minBottom) + 3.0);

            var alignment = TextBlockAlignment.Left;
            if (grp.Count <= 2)
            {
                double lineCenter = (minLeft + maxRight) / 2.0;
                double pageCenter = pageW / 2.0;
                if (Math.Abs(lineCenter - pageCenter) < 18.0 && (maxRight - minLeft) < pageW * 0.72 && indentPt == 0)
                {
                    alignment = TextBlockAlignment.Center;
                }
            }

            string joinedText = JoinLinesCleanly(grp);

            blocks.Add(new EditableTextBlock
            {
                PageIndex = pageIndex,
                OriginalPageIndex = pageIndex,
                Left = minLeft,
                Top = topLeftY,
                Width = boxW,
                Height = boxH,
                OriginalLeft = minLeft,
                OriginalTop = topLeftY,
                OriginalWidth = boxW,
                OriginalHeight = boxH,
                OriginalText = joinedText,
                TranslatedText = string.Empty,
                FontFamily = mappedFont,
                OriginalFontFamily = mappedFont,
                FontSizePt = avgFont,
                OriginalFontSizePt = avgFont,
                IsBold = grp.All(l => l.IsBold),
                OriginalIsBold = grp.All(l => l.IsBold),
                IsItalic = grp.All(l => l.IsItalic),
                OriginalIsItalic = grp.All(l => l.IsItalic),
                Alignment = alignment,
                FirstLineIndentPt = indentPt,
                LineHeightMultiplier = groupStep,
                OriginalLineHeightMultiplier = groupStep
            });
        }

        return blocks;
    }

    private static bool ShouldMergeIntoSameParagraph(
        List<RawLine> currentGroup,
        RawLine prev,
        RawLine next,
        double bodyLeft,
        double bodyRight,
        double medianGap,
        double medianBaselineStep)
    {
        if (Math.Abs(prev.FontSizePt - next.FontSizePt) > 2.0) return false;

        double overlap = Math.Min(prev.Right, next.Right) - Math.Max(prev.Left, next.Left);
        if (overlap < -10.0) return false;

        double baselineStep = prev.Bottom - next.Bottom;
        double verticalGap = prev.Bottom - next.Top;
        double maxAllowedStep = Math.Max(prev.FontSizePt * 2.2, medianBaselineStep * 1.38);

        if (verticalGap < -4.0 || baselineStep > maxAllowedStep)
        {
            return false;
        }

        // Next line indented relative to body margin signals a brand-new indented paragraph.
        bool nextIsIndented = next.Left - bodyLeft >= 8.0 && next.Left - bodyLeft <= 65.0;
        if (nextIsIndented) return false;

        // A continuation line at the left margin starting with a lowercase letter (e.g. "agreement.") MUST merge with the previous line!
        string nextTrim = next.Text.TrimStart();
        if (nextTrim.Length > 0 && char.IsLower(nextTrim[0]) && Math.Abs(next.Left - bodyLeft) <= 16.0)
        {
            return true;
        }

        // If previous line did NOT end a sentence (no terminal punctuation), next left-aligned line is its continuation.
        bool prevEndedSentence = EndsWithTerminalPunctuation(prev.Text);
        if (!prevEndedSentence && Math.Abs(next.Left - bodyLeft) <= 16.0)
        {
            return true;
        }

        // Previous line is the indented first line of a paragraph and next line returns to bodyLeft.
        bool prevWasIndentedFirstLine = currentGroup.Count == 1 &&
                                        prev.Left - bodyLeft >= 6.0 &&
                                        prev.Left - bodyLeft <= 65.0 &&
                                        Math.Abs(next.Left - bodyLeft) <= 14.0;
        if (prevWasIndentedFirstLine)
        {
            double columnWidth = Math.Max(100.0, bodyRight - bodyLeft);
            bool prevWasShortStandalone = (prev.Right - bodyLeft) < columnWidth * 0.72 && prevEndedSentence;
            return !prevWasShortStandalone;
        }

        // Standard continuation lines aligned at left margin.
        if (Math.Abs(prev.Left - next.Left) <= 14.0)
        {
            double columnWidth = Math.Max(100.0, bodyRight - bodyLeft);
            bool prevEndedShort = (prev.Right - bodyLeft) < columnWidth * 0.75 && prevEndedSentence;
            if (prevEndedShort) return false;
            return verticalGap <= Math.Max(prev.FontSizePt * 1.35, medianGap * 1.40);
        }

        return false;
    }

    private static double ComputeGroupLineHeightMultiplier(List<RawLine> grp, double avgFont, double medianBaselineStep)
    {
        if (avgFont <= 0) return 1.3;

        if (grp.Count >= 2)
        {
            var steps = new List<double>();
            for (int i = 1; i < grp.Count; i++)
            {
                double step = grp[i - 1].Bottom - grp[i].Bottom;
                if (step >= avgFont * 0.9 && step <= avgFont * 2.6)
                {
                    steps.Add(step);
                }
            }
            if (steps.Count > 0)
            {
                return Math.Round(Math.Clamp(steps.Average() / avgFont, 1.12, 2.25), 2);
            }
        }

        if (medianBaselineStep >= avgFont * 0.95 && medianBaselineStep <= avgFont * 2.4)
        {
            return Math.Round(Math.Clamp(medianBaselineStep / avgFont, 1.12, 2.25), 2);
        }

        return 1.35;
    }

    private static string MapPdfFontToWindowsFamily(string? rawPdfFont)
    {
        if (string.IsNullOrWhiteSpace(rawPdfFont)) return "Georgia";
        string f = rawPdfFont.ToLowerInvariant();

        if (f.Contains("courier") || f.Contains("consolas") || f.Contains("mono") || f.Contains("code"))
            return "Consolas";

        if (f.Contains("times") || f.Contains("serif") || f.Contains("garamond") || f.Contains("minion") ||
            f.Contains("palatino") || f.Contains("cambria") || f.Contains("georgia") || f.Contains("century") ||
            f.Contains("book") || f.Contains("baskerville") || f.Contains("caslon") || f.Contains("charter") ||
            f.Contains("cmr") || f.Contains("ptserif") || f.Contains("merriweather") || f.Contains("crimson"))
            return "Times New Roman";

        if (f.Contains("calibri")) return "Calibri";
        if (f.Contains("arial") || f.Contains("helvetica") || f.Contains("liberation")) return "Arial";
        if (f.Contains("verdana")) return "Verdana";
        if (f.Contains("tahoma")) return "Tahoma";

        return "Segoe UI";
    }

    private static bool EndsWithTerminalPunctuation(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        char last = text.TrimEnd()[^1];
        return last is '.' or '!' or '?' or '”' or '"' or '’' or '…' or '。' or '！' or '？' or '」';
    }

    private static string JoinLinesCleanly(List<RawLine> group)
    {
        var parts = new List<string>(group.Count);
        for (int i = 0; i < group.Count; i++)
        {
            string line = group[i].Text.Trim();
            if (i < group.Count - 1 && line.EndsWith('-') && !line.EndsWith("--", StringComparison.Ordinal) && line.Length > 2)
            {
                parts.Add(line[..^1]);
            }
            else
            {
                parts.Add(i < group.Count - 1 ? line + " " : line);
            }
        }
        return string.Concat(parts).Trim();
    }

    private static double ComputeDominantLeftMargin(List<RawLine> lines)
    {
        if (lines.Count == 0) return 40.0;
        var buckets = lines
            .GroupBy(l => Math.Round(l.Left / 4.0) * 4.0)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key)
            .ToList();

        int maxCount = buckets[0].Count();
        var topCandidates = buckets.Where(b => b.Count() >= Math.Max(2, maxCount * 0.45)).ToList();
        return topCandidates.Count > 0 ? topCandidates.Min(b => b.Key) : buckets[0].Key;
    }

    private static double ComputeMedianBaselineStep(List<RawLine> lines)
    {
        var steps = new List<double>();
        for (int i = 1; i < lines.Count; i++)
        {
            double step = lines[i - 1].Bottom - lines[i].Bottom;
            if (step >= 8.0 && step <= 42.0) steps.Add(step);
        }
        if (steps.Count == 0) return 16.0;
        steps.Sort();
        return steps[steps.Count / 2];
    }

    private static double ComputeMedianVerticalGap(List<RawLine> lines)
    {
        var gaps = new List<double>();
        for (int i = 1; i < lines.Count; i++)
        {
            double gap = lines[i - 1].Bottom - lines[i].Top;
            if (gap >= 0 && gap <= 35.0) gaps.Add(gap);
        }
        if (gaps.Count == 0) return 6.0;
        gaps.Sort();
        return gaps[gaps.Count / 2];
    }

    private static void ExtractEmbeddedImages(
        Page page,
        int pageIndex,
        double pageH,
        List<EditableImageElement> targetList,
        Dictionary<string, List<int>> iconOccurrences)
    {
        try
        {
            foreach (var img in page.GetImages())
            {
                byte[]? pngBytes = null;
                if (img.TryGetPng(out var png)) pngBytes = png;
                else if (img.RawBytes.Length > 0) pngBytes = img.RawBytes.ToArray();

                if (pngBytes == null || pngBytes.Length < 64) continue;

                string sha = Convert.ToHexString(SHA256.HashData(pngBytes)).ToLowerInvariant();
                bool isIcon = img.WidthInSamples <= 128 && img.HeightInSamples <= 128;

                if (!iconOccurrences.TryGetValue(sha, out var occ))
                {
                    occ = new List<int>();
                    iconOccurrences[sha] = occ;
                }
                occ.Add(pageIndex + 1);

                var bbox = img.Bounds;
                targetList.Add(new EditableImageElement
                {
                    PageIndex = pageIndex,
                    Left = bbox.Left,
                    Top = Math.Max(0, pageH - bbox.Top),
                    Width = Math.Max(12, bbox.Width),
                    Height = Math.Max(12, bbox.Height),
                    PixelWidth = img.WidthInSamples,
                    PixelHeight = img.HeightInSamples,
                    Category = isIcon ? AssetCategory.IconOrLogo : AssetCategory.LargeImage,
                    Sha256Hash = sha,
                    OriginalPngBase64 = Convert.ToBase64String(pngBytes)
                });
            }
        }
        catch
        {
            // Ignore malformed PDF image streams.
        }
    }
}
