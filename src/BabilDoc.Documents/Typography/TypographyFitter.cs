namespace BabilDoc.Documents.Typography;

using System;
using System.Collections.Generic;
using System.Linq;
using BabilDoc.Core.Typography;
using DocumentFormat.OpenXml.Wordprocessing;

/// <summary>
/// Calculated layout adjustments produced by the 4-tier typography fitting algorithm.
/// </summary>
public sealed record TypographyFitPlan(
    double AdjustedFontSizePt,
    int HorizontalScalePercent,
    int CharacterSpacingTwips,
    int TierApplied,
    IReadOnlyList<string> WrappedLines);

/// <summary>
/// Implements the 4-tier typography fitting strategy to prevent overflow in agglutinative languages (e.g. Turkish):
/// Tier 1: character spacing & horizontal scale compression.
/// Tier 2: controlled font size shrink floored at max(6.5pt, original * 0.72).
/// Tier 3: container/table-row expansion (Exact -> AtLeast).
/// Tier 4: balanced word wrapping with Unicode font fallback.
/// </summary>
public sealed class TypographyFitter : ITypographyFitter
{
    public const double MinimumReadableFontPt = 6.5;
    public const double MaxShrinkRatio = 0.72;

    /// <summary>
    /// Computes optimal font size, scaling, spacing, and wrapped lines for a bounded text box.
    /// </summary>
    public TypographyFitPlan ComputeBoxFit(
        string text,
        double boxWidthPt,
        double boxHeightPt,
        double originalFontSizePt,
        Func<string, double, double> measureTextWidth)
    {
        double origPt = Math.Max(MinimumReadableFontPt, originalFontSizePt);
        double minPt = Math.Max(MinimumReadableFontPt, origPt * MaxShrinkRatio);
        double safeWidth = Math.Max(20.0, boxWidthPt);
        double safeHeight = Math.Max(origPt * 1.2, boxHeightPt);

        // Tier 0 / Tier 1: Try original font size (with up to 8% horizontal compression if slightly tight).
        var linesOrig = WrapLines(text, safeWidth, origPt, measureTextWidth);
        if (linesOrig.Count * (origPt * 1.18) <= safeHeight * 1.08)
        {
            double maxLineW = linesOrig.Count > 0 ? linesOrig.Max(l => measureTextWidth(l, origPt)) : 0;
            bool needsMildCompress = maxLineW > safeWidth * 0.96;
            return new TypographyFitPlan(
                origPt,
                needsMildCompress ? 94 : 100,
                needsMildCompress ? -4 : 0,
                needsMildCompress ? 1 : 0,
                linesOrig);
        }

        // Tier 2: Stepwise font reduction down to max(6.5pt, original * 0.72).
        double candidatePt = origPt;
        while (candidatePt > minPt + 0.1)
        {
            candidatePt = Math.Max(minPt, candidatePt - 0.5);
            var lines = WrapLines(text, safeWidth, candidatePt, measureTextWidth);
            if (lines.Count * (candidatePt * 1.15) <= safeHeight * 1.12)
            {
                return new TypographyFitPlan(candidatePt, 95, -4, 2, lines);
            }
        }

        // Tier 3 & 4: Allow vertical expansion slightly below minPt floor if extreme text expansion occurs.
        double floorPt = Math.Max(MinimumReadableFontPt, minPt);
        var wrappedFinal = WrapLines(text, safeWidth, floorPt, measureTextWidth);
        while (wrappedFinal.Count * (floorPt * 1.12) > safeHeight * 1.25 && floorPt > MinimumReadableFontPt)
        {
            floorPt = Math.Max(MinimumReadableFontPt, floorPt - 0.5);
            wrappedFinal = WrapLines(text, safeWidth, floorPt, measureTextWidth);
        }

        return new TypographyFitPlan(floorPt, 92, -6, 4, wrappedFinal);
    }

    /// <inheritdoc/>
    public void FitParagraph(object paragraphElement, double availableWidth, double originalWidth)
    {
        if (paragraphElement is not Paragraph paragraph || originalWidth <= 0 || availableWidth <= 0)
        {
            return;
        }

        double expansionRatio = availableWidth / originalWidth;
        if (expansionRatio <= 1.08)
        {
            return;
        }

        // Tier 1: mild character spacing tightening and horizontal width scale (92% - 96%).
        int spacingTwips = expansionRatio > 1.25 ? -6 : -4;
        int scalePercent = expansionRatio > 1.30 ? 92 : 95;
        bool applyFontShrink = expansionRatio > 1.35;

        foreach (var run in paragraph.Descendants<Run>())
        {
            run.RunProperties ??= new RunProperties();
            var rPr = run.RunProperties;

            rPr.Spacing ??= new Spacing { Val = spacingTwips };
            rPr.CharacterScale ??= new CharacterScale { Val = scalePercent };

            // Tier 2: controlled font size shrink floored at max(6.5pt, original * 0.72).
            if (applyFontShrink && rPr.FontSize?.Val?.Value is string szStr && int.TryParse(szStr, out int halfPts) && halfPts > 0)
            {
                double origPt = halfPts / 2.0;
                double targetPt = Math.Max(MinimumReadableFontPt, Math.Max(origPt * MaxShrinkRatio, origPt / Math.Sqrt(expansionRatio)));
                int newHalfPts = Math.Max(13, (int)Math.Round(targetPt * 2.0));
                rPr.FontSize.Val = newHalfPts.ToString();
            }
        }
    }

    /// <inheritdoc/>
    public void FitTable(object tableElement)
    {
        if (tableElement is not Table table)
        {
            return;
        }

        // Tier 3: convert fixed Exact row heights into AtLeast so expanded translations do not clip.
        foreach (var row in table.Elements<TableRow>())
        {
            var trPr = row.TableRowProperties;
            var height = trPr?.GetFirstChild<TableRowHeight>();
            if (height != null && height.HeightType?.Value == HeightRuleValues.Exact)
            {
                height.HeightType = HeightRuleValues.AtLeast;
            }
        }
    }

    public static List<string> WrapLines(
        string text,
        double maxWidthPt,
        double fontSizePt,
        Func<string, double, double> measureTextWidth)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        string[] paragraphs = text.Replace("\r\n", "\n").Split('\n');
        foreach (string para in paragraphs)
        {
            if (string.IsNullOrWhiteSpace(para))
            {
                continue;
            }

            string[] words = para.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
            {
                continue;
            }

            string currentLine = words[0];
            for (int i = 1; i < words.Length; i++)
            {
                string candidate = currentLine + " " + words[i];
                if (measureTextWidth(candidate, fontSizePt) <= maxWidthPt)
                {
                    currentLine = candidate;
                }
                else
                {
                    result.Add(currentLine);
                    currentLine = words[i];
                }
            }

            if (!string.IsNullOrEmpty(currentLine))
            {
                result.Add(currentLine);
            }
        }

        return result;
    }
}
