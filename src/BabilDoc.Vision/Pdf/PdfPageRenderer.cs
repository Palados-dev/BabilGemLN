namespace BabilDoc.Vision.Pdf;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using BabilDoc.Core.Native;
using BabilDoc.Core.Project;
using SkiaSharp;

/// <summary>
/// High-DPI PDF page renderer using native PDFium when installed, with a graceful SkiaSharp vector layout fallback
/// so interactive document viewing and editing always works out of the box.
/// </summary>
public sealed class PdfPageRenderer : IDisposable
{
    private static readonly object PdfiumLock = new();
    private static bool _pdfiumInitialized;

    public bool IsNativePdfiumAvailable => NativeLibraryResolver.IsLibraryAvailable("pdfium.dll");

    public SKBitmap RenderBasePage(BabilDocumentProject project, int pageIndex, float dpi = 144f)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (pageIndex < 0 || pageIndex >= project.Pages.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(pageIndex));
        }

        var pageModel = project.Pages[pageIndex];
        if (pageModel.IsContinuationPage)
        {
            float scale = dpi / 72f;
            int pxW = Math.Max(120, (int)Math.Round(pageModel.WidthPt * scale));
            int pxH = Math.Max(120, (int)Math.Round(pageModel.HeightPt * scale));
            var blank = new SKBitmap(new SKImageInfo(pxW, pxH, SKColorType.Bgra8888, SKAlphaType.Premul));
            using var blankCanvas = new SKCanvas(blank);
            blankCanvas.Clear(SKColors.White);
            return blank;
        }

        if (project.SourceExtension.Equals(".pdf", StringComparison.OrdinalIgnoreCase) &&
            IsNativePdfiumAvailable &&
            project.OriginalFileBytes.Length > 0)
        {
            try
            {
                var nativeBmp = RenderViaPdfium(project.OriginalFileBytes, pageModel.SourceOriginalPageIndex, dpi);
                if (nativeBmp != null)
                {
                    return nativeBmp;
                }
            }
            catch
            {
                // Fall back to SkiaSharp layout rendering if native PDFium fails on a malformed file.
            }
        }

        return RenderFallbackPage(pageModel, dpi);
    }

    /// <summary>
    /// Renders a specific 0-based page from an arbitrary PDF byte buffer (such as a text-stripped background PDF) via native PDFium.
    /// </summary>
    public SKBitmap? RenderPdfBytesPage(byte[]? pdfBytes, int originalPageIndex, float dpi = 144f)
    {
        if (pdfBytes == null || pdfBytes.Length < 16 || !IsNativePdfiumAvailable || originalPageIndex < 0)
        {
            return null;
        }

        try
        {
            return RenderViaPdfium(pdfBytes, originalPageIndex, dpi);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Renders a clean text-free background bitmap for any non-scanned document page.
    /// Uses native PDFium page-object removal for PDFs (with optional stream-stripped byte fallback)
    /// and a pure background + image composition for non-PDFium PDFs and Office/e-book documents.
    /// </summary>
    public SKBitmap? RenderTextlessBackgroundPage(
        BabilDocumentProject project,
        int pageIndex,
        byte[]? fallbackTextlessPdfBytes,
        float dpi = 144f)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (pageIndex < 0 || pageIndex >= project.Pages.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(pageIndex));
        }

        var pageModel = project.Pages[pageIndex];
        if (pageModel.IsScannedPage)
        {
            return null;
        }

        if (pageModel.IsContinuationPage)
        {
            float scale = dpi / 72f;
            int pxW = Math.Max(120, (int)Math.Round(pageModel.WidthPt * scale));
            int pxH = Math.Max(120, (int)Math.Round(pageModel.HeightPt * scale));
            var blank = new SKBitmap(new SKImageInfo(pxW, pxH, SKColorType.Bgra8888, SKAlphaType.Premul));
            using var blankCanvas = new SKCanvas(blank);
            blankCanvas.Clear(SKColors.White);
            return blank;
        }

        if (project.SourceExtension.Equals(".pdf", StringComparison.OrdinalIgnoreCase) &&
            IsNativePdfiumAvailable &&
            project.OriginalFileBytes.Length > 0)
        {
            try
            {
                var pdfiumTextless = RenderTextlessViaPdfium(
                    project.OriginalFileBytes,
                    pageModel.SourceOriginalPageIndex,
                    dpi,
                    out bool removedAny);

                if (pdfiumTextless != null)
                {
                    if (removedAny || pageModel.TextBlocks.Count == 0)
                    {
                        return pdfiumTextless;
                    }
                    pdfiumTextless.Dispose();
                }
            }
            catch
            {
                // Ignore native page-object stripping failure and try stream-stripped fallback below.
            }

            if (fallbackTextlessPdfBytes != null)
            {
                return RenderPdfBytesPage(fallbackTextlessPdfBytes, pageModel.SourceOriginalPageIndex, dpi);
            }

            return null;
        }

        return RenderBackgroundOnlyFallbackPage(pageModel, dpi);
    }

    /// <summary>
    /// Determines whether a page's background behind text is light and low-saturation (white paper, cream paper, or subtle blueprint grid)
    /// so UI Dark Mode inversion will look crisp and legible. Returns false for dark, photographic, or richly colored backgrounds.
    /// </summary>
    public static bool CanSafelyDarkInvertBackground(SKBitmap? backgroundBitmap, DocumentPageModel page)
    {
        if (backgroundBitmap == null || page == null || page.TextBlocks.Count == 0 || page.WidthPt <= 0 || page.HeightPt <= 0)
        {
            return false;
        }

        double sx = backgroundBitmap.Width / page.WidthPt;
        double sy = backgroundBitmap.Height / page.HeightPt;

        double sumLum = 0;
        double sumSat = 0;
        int samples = 0;

        foreach (var block in page.TextBlocks.Take(12))
        {
            int left = Math.Clamp((int)Math.Round(block.OriginalLeft * sx), 0, backgroundBitmap.Width - 1);
            int right = Math.Clamp((int)Math.Round((block.OriginalLeft + block.OriginalWidth) * sx), left, backgroundBitmap.Width - 1);
            int top = Math.Clamp((int)Math.Round(block.OriginalTop * sy), 0, backgroundBitmap.Height - 1);
            int bottom = Math.Clamp((int)Math.Round((block.OriginalTop + block.OriginalHeight) * sy), top, backgroundBitmap.Height - 1);

            int stepX = Math.Max(1, (right - left) / 6);
            int stepY = Math.Max(1, (bottom - top) / 3);

            for (int y = top; y <= bottom; y += stepY)
            {
                for (int x = left; x <= right; x += stepX)
                {
                    var px = backgroundBitmap.GetPixel(x, y);
                    double r = px.Red / 255.0;
                    double g = px.Green / 255.0;
                    double b = px.Blue / 255.0;
                    double max = Math.Max(r, Math.Max(g, b));
                    double min = Math.Min(r, Math.Min(g, b));
                    double lum = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                    double sat = max > 0.001 ? (max - min) / max : 0.0;

                    sumLum += lum;
                    sumSat += sat;
                    samples++;
                }
            }
        }

        if (samples == 0) return true;

        double avgLum = sumLum / samples;
        double avgSat = sumSat / samples;
        return avgLum >= 0.68 && avgSat <= 0.22;
    }

    private static SKBitmap? RenderViaPdfium(byte[] pdfBytes, int pageIndex, float dpi)
    {
        lock (PdfiumLock)
        {
            EnsurePdfiumInitialized();

            IntPtr pinned = Marshal.AllocHGlobal(pdfBytes.Length);
            IntPtr doc = IntPtr.Zero;
            IntPtr page = IntPtr.Zero;
            try
            {
                Marshal.Copy(pdfBytes, 0, pinned, pdfBytes.Length);
                doc = PdfiumNative.FPDF_LoadMemDocument(pinned, pdfBytes.Length, null);
                if (doc == IntPtr.Zero) return null;

                page = PdfiumNative.FPDF_LoadPage(doc, pageIndex);
                if (page == IntPtr.Zero) return null;

                return RenderLoadedPdfiumPageToBitmap(page, dpi);
            }
            finally
            {
                if (page != IntPtr.Zero) PdfiumNative.FPDF_ClosePage(page);
                if (doc != IntPtr.Zero) PdfiumNative.FPDF_CloseDocument(doc);
                Marshal.FreeHGlobal(pinned);
            }
        }
    }

    private static SKBitmap? RenderTextlessViaPdfium(byte[] pdfBytes, int pageIndex, float dpi, out bool removedAny)
    {
        removedAny = false;
        lock (PdfiumLock)
        {
            EnsurePdfiumInitialized();

            IntPtr pinned = Marshal.AllocHGlobal(pdfBytes.Length);
            IntPtr doc = IntPtr.Zero;
            IntPtr page = IntPtr.Zero;
            try
            {
                Marshal.Copy(pdfBytes, 0, pinned, pdfBytes.Length);
                doc = PdfiumNative.FPDF_LoadMemDocument(pinned, pdfBytes.Length, null);
                if (doc == IntPtr.Zero) return null;

                page = PdfiumNative.FPDF_LoadPage(doc, pageIndex);
                if (page == IntPtr.Zero) return null;

                removedAny = StripPdfiumTextObjects(page);
                if (removedAny)
                {
                    PdfiumNative.FPDFPage_GenerateContent(page);
                }

                return RenderLoadedPdfiumPageToBitmap(page, dpi);
            }
            finally
            {
                if (page != IntPtr.Zero) PdfiumNative.FPDF_ClosePage(page);
                if (doc != IntPtr.Zero) PdfiumNative.FPDF_CloseDocument(doc);
                Marshal.FreeHGlobal(pinned);
            }
        }
    }

    private static void EnsurePdfiumInitialized()
    {
        if (!_pdfiumInitialized)
        {
            PdfiumNative.FPDF_InitLibrary();
            _pdfiumInitialized = true;
        }
    }

    private static SKBitmap? RenderLoadedPdfiumPageToBitmap(IntPtr page, float dpi)
    {
        double wPt = PdfiumNative.FPDF_GetPageWidth(page);
        double hPt = PdfiumNative.FPDF_GetPageHeight(page);
        float scale = dpi / 72f;
        int pxW = Math.Max(64, (int)Math.Round(wPt * scale));
        int pxH = Math.Max(64, (int)Math.Round(hPt * scale));

        var bitmap = new SKBitmap(new SKImageInfo(pxW, pxH, SKColorType.Bgra8888, SKAlphaType.Premul));
        IntPtr fpdfBmp = PdfiumNative.FPDFBitmap_CreateEx(pxW, pxH, PdfiumNative.FPDFBitmap_BGRA, bitmap.GetPixels(), bitmap.RowBytes);
        if (fpdfBmp == IntPtr.Zero)
        {
            bitmap.Dispose();
            return null;
        }

        try
        {
            PdfiumNative.FPDFBitmap_FillRect(fpdfBmp, 0, 0, pxW, pxH, 0xFFFFFFFF);
            PdfiumNative.FPDF_RenderPageBitmap(fpdfBmp, page, 0, 0, pxW, pxH, 0, PdfiumNative.FPDF_ANNOT | PdfiumNative.FPDF_LCD_TEXT);
        }
        finally
        {
            PdfiumNative.FPDFBitmap_Destroy(fpdfBmp);
        }

        return bitmap;
    }

    private static bool StripPdfiumTextObjects(IntPtr page)
    {
        bool removedAny = false;
        int count = PdfiumNative.FPDFPage_CountObjects(page);
        for (int i = count - 1; i >= 0; i--)
        {
            IntPtr obj = PdfiumNative.FPDFPage_GetObject(page, i);
            if (obj == IntPtr.Zero) continue;

            int objType = PdfiumNative.FPDFPageObj_GetType(obj);
            if (objType == PdfiumNative.FPDF_PAGEOBJ_TEXT)
            {
                if (PdfiumNative.FPDFPage_RemoveObject(page, obj))
                {
                    PdfiumNative.FPDFPageObj_Destroy(obj);
                    removedAny = true;
                }
            }
            else if (objType == PdfiumNative.FPDF_PAGEOBJ_FORM)
            {
                if (StripPdfiumFormTextObjects(obj, depth: 1))
                {
                    removedAny = true;
                }
            }
        }
        return removedAny;
    }

    private static bool StripPdfiumFormTextObjects(IntPtr formObject, int depth)
    {
        if (depth > 6 || formObject == IntPtr.Zero)
        {
            return false;
        }

        bool removedAny = false;
        try
        {
            int count = PdfiumNative.FPDFFormObj_CountObjects(formObject);
            for (int i = count - 1; i >= 0; i--)
            {
                IntPtr subObj = PdfiumNative.FPDFFormObj_GetObject(formObject, (uint)i);
                if (subObj == IntPtr.Zero) continue;

                int subType = PdfiumNative.FPDFPageObj_GetType(subObj);
                if (subType == PdfiumNative.FPDF_PAGEOBJ_TEXT)
                {
                    if (PdfiumNative.FPDFFormObj_RemoveObject(formObject, subObj))
                    {
                        PdfiumNative.FPDFPageObj_Destroy(subObj);
                        removedAny = true;
                    }
                }
                else if (subType == PdfiumNative.FPDF_PAGEOBJ_FORM)
                {
                    if (StripPdfiumFormTextObjects(subObj, depth + 1))
                    {
                        removedAny = true;
                    }
                }
            }
        }
        catch (EntryPointNotFoundException)
        {
            // Older pdfium.dll builds may omit FPDFFormObj_RemoveObject; skip nested form editing safely.
        }
        return removedAny;
    }

    private static SKBitmap RenderBackgroundOnlyFallbackPage(DocumentPageModel page, float dpi) =>
        RenderFallbackPageInternal(page, dpi, includeOriginalText: false);

    private static SKBitmap RenderFallbackPage(DocumentPageModel page, float dpi) =>
        RenderFallbackPageInternal(page, dpi, includeOriginalText: true);

    private static SKBitmap RenderFallbackPageInternal(DocumentPageModel page, float dpi, bool includeOriginalText)
    {
        float scale = dpi / 72f;
        int pxW = Math.Max(120, (int)Math.Round(page.WidthPt * scale));
        int pxH = Math.Max(120, (int)Math.Round(page.HeightPt * scale));

        var bitmap = new SKBitmap(new SKImageInfo(pxW, pxH, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);
        canvas.Scale(scale);

        // Draw original embedded images.
        foreach (var img in page.ImageElements)
        {
            byte[]? bytes = img.OriginalPngBase64 != null ? Convert.FromBase64String(img.OriginalPngBase64) : null;
            if (bytes == null || bytes.Length == 0) continue;

            using var skImg = SKImage.FromEncodedData(bytes);
            if (skImg != null)
            {
                canvas.DrawImage(skImg, new SKRect((float)img.Left, (float)img.Top, (float)(img.Left + img.Width), (float)(img.Top + img.Height)));
            }
        }

        if (includeOriginalText)
        {
            // Draw original text blocks cleanly as vector typography.
            foreach (var block in page.TextBlocks)
            {
                DrawTextBlockOnCanvas(canvas, block, renderOriginal: true);
            }
        }

        return bitmap;
    }

    /// <summary>
    /// Samples the outer border pixels around a text block on a rendered page to match paper/card background color seamlessly.
    /// </summary>
    public static string SampleBackgroundColorHex(SKBitmap renderedPage, EditableTextBlock block, double pageWidthPt, double pageHeightPt)
    {
        if (renderedPage == null || pageWidthPt <= 0 || pageHeightPt <= 0)
        {
            return "#FFFFFF";
        }

        double sx = renderedPage.Width / pageWidthPt;
        double sy = renderedPage.Height / pageHeightPt;

        int left = Math.Clamp((int)Math.Round((block.Left - 2) * sx), 0, renderedPage.Width - 1);
        int right = Math.Clamp((int)Math.Round((block.Left + block.Width + 2) * sx), 0, renderedPage.Width - 1);
        int top = Math.Clamp((int)Math.Round((block.Top - 2) * sy), 0, renderedPage.Height - 1);
        int bottom = Math.Clamp((int)Math.Round((block.Top + block.Height + 2) * sy), 0, renderedPage.Height - 1);

        var rList = new List<byte>();
        var gList = new List<byte>();
        var bList = new List<byte>();

        int stepX = Math.Max(1, (right - left) / 12);
        for (int x = left; x <= right; x += stepX)
        {
            SamplePixel(renderedPage, x, top, rList, gList, bList);
            SamplePixel(renderedPage, x, bottom, rList, gList, bList);
        }

        if (rList.Count == 0) return "#FFFFFF";
        rList.Sort();
        gList.Sort();
        bList.Sort();
        int mid = rList.Count / 2;
        return $"#{rList[mid]:X2}{gList[mid]:X2}{bList[mid]:X2}";
    }

    /// <summary>
    /// Draws a single text block onto an SKCanvas (in PDF point coordinate space).
    /// Supports both Fixed-Coordinate box-shrinking mode (shrinkToFitBox=true) and uniform Flow mode (shrinkToFitBox=false).
    /// </summary>
    public static void DrawTextBlockOnCanvas(
        SKCanvas canvas,
        EditableTextBlock block,
        bool renderOriginal,
        bool drawBackgroundMask = false,
        bool shrinkToFitBox = false,
        SKColor? defaultInkOverride = null)
    {
        string text = renderOriginal ? block.OriginalText : block.ActiveDisplayText;
        if (string.IsNullOrWhiteSpace(text)) return;

        float x = (float)block.Left;
        float y = (float)block.Top;
        float w = Math.Max(20f, (float)block.Width);
        float h = Math.Max((float)block.FontSizePt * 1.25f, (float)block.Height);

        if (drawBackgroundMask && !renderOriginal && !block.UseTransparentBackground)
        {
            using var bgPaint = new SKPaint
            {
                Color = ParseSkColor(block.BackgroundColorHex, SKColors.White),
                Style = SKPaintStyle.Fill,
                IsAntialias = false
            };
            canvas.DrawRect(new SKRect(x - 1.5f, y - 1.5f, x + w + 2f, y + h + 2f), bgPaint);
        }

        var fontStyle = (block.IsBold, block.IsItalic) switch
        {
            (true, true) => SKFontStyle.BoldItalic,
            (true, false) => SKFontStyle.Bold,
            (false, true) => SKFontStyle.Italic,
            _ => SKFontStyle.Normal
        };

        using var typeface = SKTypeface.FromFamilyName(string.IsNullOrWhiteSpace(block.FontFamily) ? "Times New Roman" : block.FontFamily, fontStyle)
                             ?? SKTypeface.Default;

        float fontSize = Math.Max(6.5f, (float)(renderOriginal ? block.OriginalFontSizePt : block.FontSizePt));
        float minFontSize = Math.Max(6.5f, fontSize * 0.68f);

        bool isDefaultDarkInk = string.IsNullOrWhiteSpace(block.TextColorHex) ||
                                string.Equals(block.TextColorHex, "#111111", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(block.TextColorHex, "#000000", StringComparison.OrdinalIgnoreCase);

        SKColor inkColor = renderOriginal
            ? (defaultInkOverride ?? SKColors.Black)
            : (isDefaultDarkInk && defaultInkOverride.HasValue
                ? defaultInkOverride.Value
                : ParseSkColor(block.TextColorHex, defaultInkOverride ?? SKColors.Black));

        using var textPaint = new SKPaint
        {
            Typeface = typeface,
            TextSize = fontSize,
            Color = inkColor,
            IsAntialias = true,
            SubpixelText = true
        };

        float lineMult = (float)Math.Clamp(renderOriginal ? block.OriginalLineHeightMultiplier : block.LineHeightMultiplier, 1.08, 2.35);
        List<string> wrapped = WrapForSkia(text, w, (float)block.FirstLineIndentPt, textPaint);

        if (shrinkToFitBox && !renderOriginal)
        {
            // Coordinate/Fixed-Box mode: shrink font (and tighten line leading gently) until paragraph fits cleanly inside original box.
            while (wrapped.Count * (textPaint.TextSize * lineMult) > h * 1.04f && (textPaint.TextSize > minFontSize || lineMult > 1.14f))
            {
                if (lineMult > 1.18f)
                {
                    lineMult = Math.Max(1.14f, lineMult - 0.12f);
                }
                else
                {
                    textPaint.TextSize = Math.Max(minFontSize, textPaint.TextSize - 0.5f);
                }
                wrapped = WrapForSkia(text, w, (float)block.FirstLineIndentPt, textPaint);
            }
        }

        float lineHeight = textPaint.TextSize * lineMult;

        float cursorY = y + textPaint.TextSize * 0.92f;
        for (int i = 0; i < wrapped.Count; i++)
        {
            string line = wrapped[i];
            float lineW = textPaint.MeasureText(line);
            float indent = (i == 0 && block.Alignment == TextBlockAlignment.Left)
                ? Math.Min((float)block.FirstLineIndentPt, w * 0.25f)
                : 0f;

            float drawX = block.Alignment switch
            {
                TextBlockAlignment.Center => x + Math.Max(0, (w - lineW) / 2f),
                TextBlockAlignment.Right => x + Math.Max(0, w - lineW),
                _ => x + indent
            };

            canvas.DrawText(line, drawX, cursorY, textPaint);
            cursorY += lineHeight;
        }
    }

    private static List<string> WrapForSkia(string text, float maxWidth, float firstLineIndent, SKPaint paint)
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
                float avail = result.Count == 0 ? Math.Max(20f, maxWidth - firstLineIndent) : maxWidth;
                string candidate = current + " " + words[i];
                if (paint.MeasureText(candidate) <= avail)
                {
                    current = candidate;
                }
                else
                {
                    result.Add(current);
                    current = words[i];
                }
            }
            if (!string.IsNullOrEmpty(current))
            {
                result.Add(current);
            }
        }
        return result;
    }

    private static void SamplePixel(SKBitmap bmp, int x, int y, List<byte> rs, List<byte> gs, List<byte> bs)
    {
        var c = bmp.GetPixel(x, y);
        rs.Add(c.Red);
        gs.Add(c.Green);
        bs.Add(c.Blue);
    }

    public static SKColor ParseSkColor(string? hex, SKColor fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        return SKColor.TryParse(hex.Trim(), out var parsed) ? parsed : fallback;
    }

    public void Dispose()
    {
        // PDFium library stays alive for process lifetime to avoid re-init crashes across multiple documents.
    }
}
