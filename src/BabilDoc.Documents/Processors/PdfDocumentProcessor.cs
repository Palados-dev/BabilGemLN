namespace BabilDoc.Documents.Processors;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Project;
using BabilDoc.Documents.Export;
using BabilDoc.Documents.Pdf;
using BabilDoc.Documents.Typography;
using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;

public enum PdfLayoutMode
{
    /// <summary>
    /// Mode 1: Preserves exact PDF page count and fixed bounding boxes, fitting expanded text via controlled font/leading reduction.
    /// </summary>
    CoordinateFit = 0,

    /// <summary>
    /// Mode 2: Converts PDF into a clean reflowable document model (DOCX/EPUB compatible) and typesets a crisp paginated Flow PDF with uniform typography.
    /// </summary>
    FlowBook = 1
}

/// <summary>
/// Dual-mode project-backed PDF processor supporting:
/// 1) CoordinateFit (exact page coordinates + box-fit font scaling, zero overlap via 2-pass masking)
/// 2) FlowBook (reflowable DOCX/EPUB -> clean freshly typeset Flow PDF with uniform typography and automatic pagination)
/// </summary>
public sealed class PdfDocumentProcessor : IDocumentProcessor
{
    private readonly TypographyFitter _typographyFitter = new();

    public PdfLayoutMode LayoutMode { get; set; } = PdfLayoutMode.FlowBook;
    public bool GenerateBilingualPdf { get; set; }
    public bool EnableTypographyFitting { get; set; } = true;
    public IReadOnlyList<string> SupportedExtensions { get; } = [".pdf"];

    public BabilDocumentProject LoadProject(string sourcePdfPath, string sourceLang = "auto", string targetLang = "tr")
    {
        return PdfLayoutAnalyzer.AnalyzePdfToProject(sourcePdfPath, sourceLang, targetLang);
    }

    public async Task TranslateProjectAsync(
        BabilDocumentProject project,
        TranslationRequest translationOptions,
        ITranslationEngine engine,
        IProgress<float>? progress = null,
        CancellationToken ct = default,
        int? onlyPageIndex = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(translationOptions);
        ArgumentNullException.ThrowIfNull(engine);

        var targetBlocks = project.Pages
            .Where(p => !onlyPageIndex.HasValue || p.PageIndex == onlyPageIndex.Value)
            .SelectMany(p => p.TextBlocks)
            .Where(b => !string.IsNullOrWhiteSpace(b.OriginalText))
            .ToList();

        if (targetBlocks.Count == 0)
        {
            progress?.Report(1.0f);
            return;
        }

        var sourceTexts = targetBlocks.Select(b => b.OriginalText).ToList();
        var translated = await SubtitleAndTextProcessor.TranslateChunkedAsync(
            sourceTexts,
            translationOptions,
            engine,
            progress,
            ct,
            chunkSize: 8).ConfigureAwait(false);

        for (int i = 0; i < targetBlocks.Count; i++)
        {
            targetBlocks[i].TranslatedText = translated[i];
            targetBlocks[i].IsTranslated = true;
            targetBlocks[i].ShowOriginalInstead = false;
        }

        project.SourceLanguage = translationOptions.SourceLanguage;
        project.TargetLanguage = translationOptions.TargetLanguage;

        // Apply chosen layout mode cleanly after translation.
        if (LayoutMode == PdfLayoutMode.FlowBook)
        {
            int? origPageFilter = onlyPageIndex.HasValue && onlyPageIndex.Value < project.Pages.Count
                ? project.Pages[onlyPageIndex.Value].SourceOriginalPageIndex
                : null;
            PageFlowReflowEngine.ReflowProject(project, origPageFilter);
        }
        else
        {
            PageFlowReflowEngine.RestoreCoordinateMode(project);
        }

        project.CaptureSnapshot(onlyPageIndex.HasValue
            ? $"Sayfa {onlyPageIndex.Value + 1} Çevirisi"
            : "Otomatik Çeviri");
    }

    public void ExportProjectToDocx(BabilDocumentProject project, string targetDocxPath, ExportCompressionOptions? compression = null) =>
        FlowDocumentConverter.ExportToDocx(project, targetDocxPath, compression);

    public void ExportProjectToEpub(BabilDocumentProject project, string targetEpubPath, ExportCompressionOptions? compression = null) =>
        FlowDocumentConverter.ExportToEpub(project, targetEpubPath, compression);

    public void ExportProjectToPdf(
        BabilDocumentProject project,
        string targetPath,
        bool? bilingualOverride = null,
        PdfLayoutMode? modeOverride = null,
        ExportCompressionOptions? compression = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        SystemFontResolver.EnsureRegistered();
        bool bilingual = bilingualOverride ?? GenerateBilingualPdf;
        PdfLayoutMode activeMode = modeOverride ?? LayoutMode;

        string? outDir = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        string sourcePdfPath = project.SourcePath;
        string? tempSourceCopy = null;
        if (!File.Exists(sourcePdfPath) && project.OriginalFileBytes.Length > 0)
        {
            tempSourceCopy = Path.Combine(outDir!, $".tmp_src_{Guid.NewGuid():N}.pdf");
            File.WriteAllBytes(tempSourceCopy, project.OriginalFileBytes);
            sourcePdfPath = tempSourceCopy;
        }

        string workingTranslatedPdf = bilingual
            ? Path.Combine(outDir!, $".tmp_tr_{Guid.NewGuid():N}.pdf")
            : targetPath;

        try
        {
            // Mode 2 (FlowBook): Typeset a completely clean, publication-grade reflowed PDF directly from structured paragraphs & images.
            if (activeMode == PdfLayoutMode.FlowBook)
            {
                FlowDocumentConverter.ExportToCleanFlowPdf(project, workingTranslatedPdf, compression);
                if (bilingual)
                {
                    BuildBilingualInterleavedPdf(sourcePdfPath, workingTranslatedPdf, targetPath);
                }
                return;
            }

            // Mode 1 (CoordinateFit): 2-pass masking + controlled font fit strictly inside each block's original PDF bounding box.
            using (var origReader = PdfReader.Open(sourcePdfPath, PdfDocumentOpenMode.Import))
            using (var outPdf = new PdfDocument())
            {
                ExportCompressionOptions.ApplyPdfCompression(outPdf, compression);
                foreach (var pageModel in project.Pages)
                {
                    PdfPage page;
                    if (pageModel.IsContinuationPage)
                    {
                        page = outPdf.AddPage();
                        page.Width = XUnit.FromPoint(pageModel.WidthPt);
                        page.Height = XUnit.FromPoint(pageModel.HeightPt);
                    }
                    else
                    {
                        int srcIdx = Math.Clamp(pageModel.SourceOriginalPageIndex, 0, origReader.PageCount - 1);
                        page = outPdf.AddPage(origReader.Pages[srcIdx]);
                    }

                    double pageHeight = page.Height.Point;
                    double pageWidth = page.Width.Point;

                    // Strip original vector text operators cleanly from the PDF page stream so background watermarks/textures stay intact without whiteout boxes.
                    bool pageNeedsRedraw = !pageModel.IsContinuationPage &&
                                           project.Pages.Any(p => p.SourceOriginalPageIndex == pageModel.SourceOriginalPageIndex &&
                                                                  p.TextBlocks.Any(b => (b.IsTranslated && !b.ShowOriginalInstead) ||
                                                                                        !string.Equals(b.FontFamily, b.OriginalFontFamily, StringComparison.OrdinalIgnoreCase) ||
                                                                                        Math.Abs(b.FontSizePt - b.OriginalFontSizePt) > 0.2 ||
                                                                                        !string.Equals(b.TextColorHex, "#111111", StringComparison.OrdinalIgnoreCase)));
                    bool strippedTextCleanly = pageNeedsRedraw && !pageModel.IsScannedPage && PdfTextStripper.StripTextFromPage(page);

                    using XGraphics gfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);

                    if (!string.IsNullOrEmpty(pageModel.InpaintedPagePngBase64))
                    {
                        byte[] overlayBytes = Convert.FromBase64String(pageModel.InpaintedPagePngBase64);
                        using var xImg = XImage.FromStream(() => new MemoryStream(overlayBytes));
                        gfx.DrawImage(xImg, 0, 0, pageWidth, pageHeight);
                    }

                    foreach (var img in pageModel.ImageElements.Where(i => i.IsReplacedOrEdited))
                    {
                        byte[]? pngBytes = img.GetActivePngBytes();
                        if (pngBytes == null || pngBytes.Length == 0) continue;

                        using var xImg = XImage.FromStream(() => new MemoryStream(pngBytes));
                        gfx.DrawImage(xImg, img.Left, img.Top, img.Width, img.Height);
                    }

                    // Pass 1: Fallback masking ONLY if original PDF text could not be stripped cleanly from the content stream.
                    if (pageNeedsRedraw && !strippedTextCleanly)
                    {
                        var allOrigBlocks = project.Pages
                            .Where(p => p.SourceOriginalPageIndex == pageModel.SourceOriginalPageIndex)
                            .SelectMany(p => p.TextBlocks)
                            .Where(b => b.OriginalPageIndex == pageModel.SourceOriginalPageIndex);

                        foreach (var ob in allOrigBlocks)
                        {
                            if (!ob.UseTransparentBackground)
                            {
                                var maskBrush = new XSolidBrush(ParseHexColor(ob.BackgroundColorHex, XColors.White));
                                gfx.DrawRectangle(maskBrush, new XRect(
                                    Math.Max(2, ob.OriginalLeft - 2.0),
                                    Math.Max(2, ob.OriginalTop - 2.0),
                                    Math.Min(pageWidth - 4, Math.Max(24, ob.OriginalWidth + 6.0)),
                                    Math.Max(ob.OriginalFontSizePt * 1.4, ob.OriginalHeight + 4.0)));
                            }
                        }
                    }

                    // Pass 2: Draw each paragraph strictly inside its bounding box using controlled box-fit sizing.
                    foreach (var block in pageModel.TextBlocks)
                    {
                        if (!block.IsVisible) continue;
                        string text = block.ActiveDisplayText;
                        if (string.IsNullOrWhiteSpace(text)) continue;

                        bool hasStyleChange = !string.Equals(block.FontFamily, block.OriginalFontFamily, StringComparison.OrdinalIgnoreCase) ||
                                              Math.Abs(block.FontSizePt - block.OriginalFontSizePt) > 0.2 ||
                                              !string.Equals(block.TextColorHex, "#111111", StringComparison.OrdinalIgnoreCase);
                        if (!pageModel.IsContinuationPage && !strippedTextCleanly && block.ShowOriginalInstead && !hasStyleChange)
                        {
                            continue;
                        }

                        double x = Math.Max(4, block.Left);
                        double y = Math.Max(4, block.Top);
                        double boxW = Math.Min(pageWidth - x - 4, Math.Max(24, block.Width));
                        double boxH = Math.Max(block.FontSizePt * 1.3, block.Height);

                        XFontStyle style = (block.IsBold, block.IsItalic) switch
                        {
                            (true, true) => XFontStyle.BoldItalic,
                            (true, false) => XFontStyle.Bold,
                            (false, true) => XFontStyle.Italic,
                            _ => XFontStyle.Regular
                        };

                        string fontFamily = string.IsNullOrWhiteSpace(block.FontFamily) ? "Times New Roman" : block.FontFamily;
                        double fontSize = Math.Max(TypographyFitter.MinimumReadableFontPt, block.FontSizePt);
                        double minFont = Math.Max(TypographyFitter.MinimumReadableFontPt, fontSize * 0.68);
                        double lineMult = Math.Clamp(block.LineHeightMultiplier, 1.12, 2.35);

                        var font = new XFont(fontFamily, fontSize, style);
                        var wrappedLines = PageFlowReflowEngine.WrapWithIndent(text, boxW, block.FirstLineIndentPt, s => gfx.MeasureString(s, font).Width);

                        while (wrappedLines.Count * (fontSize * lineMult) > boxH * 1.04 && (fontSize > minFont || lineMult > 1.14))
                        {
                            if (lineMult > 1.18) lineMult = Math.Max(1.14, lineMult - 0.12);
                            else fontSize = Math.Max(minFont, fontSize - 0.5);
                            font = new XFont(fontFamily, fontSize, style);
                            wrappedLines = PageFlowReflowEngine.WrapWithIndent(text, boxW, block.FirstLineIndentPt, s => gfx.MeasureString(s, font).Width);
                        }

                        var textBrush = new XSolidBrush(ParseHexColor(block.TextColorHex, XColors.Black));
                        double lineHeight = fontSize * lineMult;

                        var xFormat = block.Alignment switch
                        {
                            TextBlockAlignment.Center => XStringFormats.TopCenter,
                            TextBlockAlignment.Right => XStringFormats.TopRight,
                            _ => XStringFormats.TopLeft
                        };

                        double cursorY = y;
                        for (int li = 0; li < wrappedLines.Count; li++)
                        {
                            if (cursorY + lineHeight > pageHeight - 4) break;

                            double indent = (li == 0 && block.Alignment == TextBlockAlignment.Left)
                                ? Math.Min(block.FirstLineIndentPt, boxW * 0.25)
                                : 0;

                            gfx.DrawString(
                                wrappedLines[li],
                                font,
                                textBrush,
                                new XRect(x + indent, cursorY, Math.Max(10, boxW - indent), lineHeight + 2),
                                xFormat);
                            cursorY += lineHeight;
                        }
                    }
                }

                outPdf.Save(workingTranslatedPdf);
            }

            if (bilingual)
            {
                BuildBilingualInterleavedPdf(sourcePdfPath, workingTranslatedPdf, targetPath);
            }
        }
        finally
        {
            if (bilingual && File.Exists(workingTranslatedPdf))
            {
                try { File.Delete(workingTranslatedPdf); } catch { }
            }
            if (tempSourceCopy != null && File.Exists(tempSourceCopy))
            {
                try { File.Delete(tempSourceCopy); } catch { }
            }
        }
    }

    public async Task<bool> ProcessDocumentAsync(
        string sourcePath,
        string targetPath,
        TranslationRequest translationOptions,
        ITranslationEngine engine,
        IProgress<float>? progress = null,
        CancellationToken ct = default)
    {
        var project = LoadProject(sourcePath, translationOptions.SourceLanguage, translationOptions.TargetLanguage);
        progress?.Report(0.12f);

        var translateProgress = new Progress<float>(p => progress?.Report(0.12f + p * 0.75f));
        await TranslateProjectAsync(project, translationOptions, engine, translateProgress, ct).ConfigureAwait(false);

        ExportProjectToPdf(project, targetPath, GenerateBilingualPdf);
        progress?.Report(1.0f);
        return true;
    }

    private static XColor ParseHexColor(string? hex, XColor fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        string clean = hex.Trim().TrimStart('#');
        try
        {
            if (clean.Length == 6)
            {
                byte r = Convert.ToByte(clean[..2], 16);
                byte g = Convert.ToByte(clean[2..4], 16);
                byte b = Convert.ToByte(clean[4..6], 16);
                return XColor.FromArgb(r, g, b);
            }
        }
        catch
        {
            // Fall back to default color.
        }
        return fallback;
    }

    private static void BuildBilingualInterleavedPdf(string originalPdfPath, string translatedPdfPath, string outputPath)
    {
        using var origDoc = PdfReader.Open(originalPdfPath, PdfDocumentOpenMode.Import);
        using var transDoc = PdfReader.Open(translatedPdfPath, PdfDocumentOpenMode.Import);
        using var bilingual = new PdfDocument();

        int maxPages = Math.Max(origDoc.PageCount, transDoc.PageCount);
        for (int i = 0; i < maxPages; i++)
        {
            if (i < origDoc.PageCount) bilingual.AddPage(origDoc.Pages[i]);
            if (i < transDoc.PageCount) bilingual.AddPage(transDoc.Pages[i]);
        }

        bilingual.Save(outputPath);
    }
}
