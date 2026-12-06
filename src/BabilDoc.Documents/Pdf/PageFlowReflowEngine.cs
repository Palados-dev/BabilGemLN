namespace BabilDoc.Documents.Pdf;

using System;
using System.Collections.Generic;
using System.Linq;
using BabilDoc.Core.Project;
using BabilDoc.Documents.Typography;
using PdfSharpCore.Drawing;

/// <summary>
/// Faithful vertical flow & overflow pagination engine.
/// Keeps uniform original font sizes and airy paragraph gaps instead of cramping/shrinking text;
/// when translated text expands beyond available page whitespace, seamlessly spawns a clean continuation page.
/// </summary>
public static class PageFlowReflowEngine
{
    public const double DefaultBottomMarginPt = 44.0;
    public const double DefaultTopMarginPt = 54.0;

    /// <summary>
    /// Restores all blocks back to their exact original PDF pages and coordinates (Mode 1: Coordinate / Fixed-Box Fit).
    /// Removes any continuation pages generated during Flow mode.
    /// </summary>
    public static void RestoreCoordinateMode(BabilDocumentProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (project.Pages.Count == 0 || project.IsSubtitleProject) return;

        var originalPages = new Dictionary<int, DocumentPageModel>();
        foreach (var page in project.Pages)
        {
            if (!page.IsContinuationPage)
            {
                originalPages[page.SourceOriginalPageIndex] = page;
            }
        }

        var allBlocks = project.Pages.SelectMany(p => p.TextBlocks).ToList();
        foreach (var p in originalPages.Values)
        {
            p.TextBlocks.Clear();
        }

        foreach (var block in allBlocks)
        {
            block.Left = block.OriginalLeft;
            block.Top = block.OriginalTop;
            block.Width = block.OriginalWidth;
            block.Height = block.OriginalHeight;

            if (originalPages.TryGetValue(block.OriginalPageIndex, out var targetPage))
            {
                block.PageIndex = targetPage.PageIndex;
                targetPage.TextBlocks.Add(block);
            }
        }

        var ordered = originalPages.Values.OrderBy(p => p.SourceOriginalPageIndex).ToList();
        for (int i = 0; i < ordered.Count; i++)
        {
            ordered[i].PageIndex = i;
            ordered[i].TextBlocks = ordered[i].TextBlocks.OrderBy(b => b.OriginalTop).ThenBy(b => b.OriginalLeft).ToList();
            foreach (var b in ordered[i].TextBlocks) b.PageIndex = i;
            foreach (var im in ordered[i].ImageElements) im.PageIndex = i;
        }

        project.Pages = ordered;
    }

    /// <summary>
    /// Reflows all pages (or pages belonging to a specific original page index) without cramping fonts,
    /// creating clean continuation pages whenever translated paragraphs overflow the bottom margin.
    /// </summary>
    public static void ReflowProject(BabilDocumentProject project, int? onlyOriginalPageIndex = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (project.Pages.Count == 0 || project.IsSubtitleProject) return;

        SystemFontResolver.EnsureRegistered();

        // 1. Consolidate any previously created continuation pages back into their source original page (idempotent).
        var consolidated = new List<DocumentPageModel>();
        foreach (var page in project.Pages)
        {
            if (!page.IsContinuationPage)
            {
                consolidated.Add(page);
            }
            else
            {
                var parent = consolidated.LastOrDefault(p => p.SourceOriginalPageIndex == page.SourceOriginalPageIndex);
                if (parent != null)
                {
                    foreach (var blk in page.TextBlocks)
                    {
                        blk.PageIndex = parent.PageIndex;
                        parent.TextBlocks.Add(blk);
                    }
                }
            }
        }

        var finalPages = new List<DocumentPageModel>();
        using var dummyDoc = new PdfSharpCore.Pdf.PdfDocument();
        var dummyPage = dummyDoc.AddPage();
        using var measureGfx = XGraphics.FromPdfPage(dummyPage);

        foreach (var origPage in consolidated)
        {
            if (onlyOriginalPageIndex.HasValue && origPage.SourceOriginalPageIndex != onlyOriginalPageIndex.Value)
            {
                finalPages.Add(origPage);
                continue;
            }

            // Only reflow single-column / non-scanned pages with translated or resized text blocks.
            if (origPage.IsScannedPage || origPage.TextBlocks.Count == 0)
            {
                finalPages.Add(origPage);
                continue;
            }

            var orderedBlocks = origPage.TextBlocks
                .OrderBy(b => b.OriginalTop)
                .ThenBy(b => b.OriginalLeft)
                .ToList();

            // Check if page is multi-column (two blocks side by side at same Y); skip vertical push on multi-column forms.
            if (IsMultiColumnLayout(orderedBlocks))
            {
                finalPages.Add(origPage);
                continue;
            }

            double pageH = origPage.HeightPt;
            double pageW = origPage.WidthPt;
            double topMargin = Math.Min(DefaultTopMarginPt, Math.Max(36.0, orderedBlocks[0].OriginalTop));
            double maxBottom = pageH - DefaultBottomMarginPt;

            // Collect significant foreground embedded illustrations on the original page so flowing text never overlaps artwork.
            // Ignore page-wide background/watermark images that sit behind all paragraphs.
            var imageZones = origPage.ImageElements
                .Where(im => im.Width >= 28.0 && im.Height >= 28.0 && !origPage.IsBackgroundWatermarkImage(im))
                .OrderBy(im => im.Top)
                .Select(im => (Top: im.Top - 8.0, Bottom: im.Top + im.Height + 14.0))
                .ToList();

            origPage.TextBlocks.Clear();
            finalPages.Add(origPage);

            DocumentPageModel currentPage = origPage;
            double cursorY = orderedBlocks[0].OriginalTop;
            double prevOrigBottom = orderedBlocks[0].OriginalTop;

            for (int i = 0; i < orderedBlocks.Count; i++)
            {
                var block = orderedBlocks[i];
                double origGap = i == 0
                    ? 0
                    : Math.Clamp(block.OriginalTop - prevOrigBottom, 6.0, Math.Max(28.0, block.FontSizePt * 1.4));
                prevOrigBottom = block.OriginalTop + block.OriginalHeight;

                double targetY = i == 0
                    ? block.OriginalTop
                    : Math.Max(block.OriginalTop, cursorY + origGap);

                // Ensure block width uses original horizontal column bounds before measuring.
                block.Left = block.OriginalLeft;
                block.Width = block.OriginalWidth;

                double neededHeight = MeasureBlockHeightPt(block, measureGfx);

                // Push text cleanly below any embedded illustration it would intersect on the source page.
                if (ReferenceEquals(currentPage, origPage) && imageZones.Count > 0)
                {
                    targetY = AvoidImageZones(targetY, neededHeight, imageZones);
                }

                // If this paragraph overflows the bottom margin (or is pushed past it by an image), open a clean continuation page!
                if (targetY + neededHeight > maxBottom && (currentPage.TextBlocks.Count > 0 || (ReferenceEquals(currentPage, origPage) && imageZones.Count > 0)))
                {
                    var contPage = new DocumentPageModel
                    {
                        PageIndex = finalPages.Count,
                        SourceOriginalPageIndex = origPage.SourceOriginalPageIndex,
                        WidthPt = pageW,
                        HeightPt = pageH,
                        IsContinuationPage = true
                    };
                    finalPages.Add(contPage);
                    currentPage = contPage;
                    targetY = topMargin;
                }

                block.Top = targetY;
                block.Height = neededHeight;
                block.PageIndex = currentPage.PageIndex;
                currentPage.TextBlocks.Add(block);

                cursorY = targetY + block.Height;
            }
        }

        // Re-index pages cleanly from 0..N-1.
        for (int i = 0; i < finalPages.Count; i++)
        {
            finalPages[i].PageIndex = i;
            foreach (var b in finalPages[i].TextBlocks) b.PageIndex = i;
            foreach (var im in finalPages[i].ImageElements) im.PageIndex = i;
        }

        project.Pages = finalPages;
    }

    public static double MeasureBlockHeightPt(EditableTextBlock block, XGraphics gfx)
    {
        string text = block.ActiveDisplayText;
        double fontSize = Math.Max(TypographyFitter.MinimumReadableFontPt, block.FontSizePt);
        double lineMult = Math.Clamp(block.LineHeightMultiplier, 1.08, 2.35);
        if (string.IsNullOrWhiteSpace(text))
        {
            return fontSize * lineMult;
        }

        XFontStyle style = (block.IsBold, block.IsItalic) switch
        {
            (true, true) => XFontStyle.BoldItalic,
            (true, false) => XFontStyle.Bold,
            (false, true) => XFontStyle.Italic,
            _ => XFontStyle.Regular
        };

        string family = string.IsNullOrWhiteSpace(block.FontFamily) ? "Segoe UI" : block.FontFamily;
        var font = new XFont(family, fontSize, style);
        double usableWidth = Math.Max(30.0, block.Width);

        var lines = WrapWithIndent(text, usableWidth, block.FirstLineIndentPt, s => gfx.MeasureString(s, font).Width);
        int lineCount = Math.Max(1, lines.Count);
        return lineCount * (fontSize * lineMult) + Math.Max(4.0, fontSize * 0.25);
    }

    private static double AvoidImageZones(double proposedTop, double blockHeight, List<(double Top, double Bottom)> imageZones)
    {
        double y = proposedTop;
        bool adjusted = true;
        int guard = 0;
        while (adjusted && guard++ < 8)
        {
            adjusted = false;
            foreach (var zone in imageZones)
            {
                bool intersects = y < zone.Bottom && (y + blockHeight) > zone.Top;
                if (intersects)
                {
                    y = zone.Bottom;
                    adjusted = true;
                }
            }
        }
        return y;
    }

    public static List<string> WrapWithIndent(string text, double maxWidthPt, double firstLineIndentPt, Func<string, double> measure)
    {
        var result = new List<string>();
        foreach (string para in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(para)) continue;
            string[] words = para.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) continue;

            string current = words[0];
            for (int i = 1; i < words.Length; i++)
            {
                double avail = result.Count == 0
                    ? Math.Max(30.0, maxWidthPt - Math.Min(firstLineIndentPt, maxWidthPt * 0.25))
                    : maxWidthPt;

                string candidate = current + " " + words[i];
                if (measure(candidate) <= avail)
                {
                    current = candidate;
                }
                else
                {
                    result.Add(current);
                    current = words[i];
                }
            }
            if (!string.IsNullOrEmpty(current)) result.Add(current);
        }
        return result;
    }

    private static bool IsMultiColumnLayout(List<EditableTextBlock> orderedBlocks)
    {
        for (int i = 1; i < orderedBlocks.Count; i++)
        {
            var a = orderedBlocks[i - 1];
            var b = orderedBlocks[i];
            bool verticalOverlap = Math.Min(a.OriginalTop + a.OriginalHeight, b.OriginalTop + b.OriginalHeight) - Math.Max(a.OriginalTop, b.OriginalTop) > 10.0;
            bool horizontallyDisjoint = b.OriginalLeft > a.OriginalLeft + a.OriginalWidth + 12.0 ||
                                        a.OriginalLeft > b.OriginalLeft + b.OriginalWidth + 12.0;
            if (verticalOverlap && horizontallyDisjoint)
            {
                return true;
            }
        }
        return false;
    }
}
