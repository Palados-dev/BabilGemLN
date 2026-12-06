namespace BabilDoc.Documents.Export;

using System;
using PdfSharpCore.Pdf;
using SkiaSharp;

/// <summary>
/// Optional file-size reduction and image/stream compression settings for exports and conversions.
/// Disabled by default so lossless quality is preserved unless explicitly opted in by the user.
/// </summary>
public sealed class ExportCompressionOptions
{
    public bool EnableCompression { get; init; }
    public bool ConvertPngToJpeg { get; init; } = true;
    public int JpegQuality { get; init; } = 75;
    public int MaxImageDimensionPx { get; init; } = 1600;
    public bool EnablePdfStreamCompression { get; init; } = true;

    public static ExportCompressionOptions Disabled { get; } = new() { EnableCompression = false };

    public static ExportCompressionOptions Balanced { get; } = new()
    {
        EnableCompression = true,
        ConvertPngToJpeg = true,
        JpegQuality = 78,
        MaxImageDimensionPx = 1600,
        EnablePdfStreamCompression = true
    };

    public static ExportCompressionOptions High { get; } = new()
    {
        EnableCompression = true,
        ConvertPngToJpeg = true,
        JpegQuality = 62,
        MaxImageDimensionPx = 1280,
        EnablePdfStreamCompression = true
    };

    public static ExportCompressionOptions Maximum { get; } = new()
    {
        EnableCompression = true,
        ConvertPngToJpeg = true,
        JpegQuality = 48,
        MaxImageDimensionPx = 1024,
        EnablePdfStreamCompression = true
    };

    /// <summary>
    /// Applies PDF flate stream compression when enabled; leaves document defaults untouched when disabled.
    /// </summary>
    public static void ApplyPdfCompression(PdfDocument doc, ExportCompressionOptions? opts)
    {
        if (doc == null || opts == null || !opts.EnableCompression || !opts.EnablePdfStreamCompression)
        {
            return;
        }

        doc.Options.NoCompression = false;
        doc.Options.CompressContentStreams = true;
        doc.Options.FlateEncodeMode = PdfFlateEncodeMode.BestCompression;
        doc.Options.EnableCcittCompressionForBilevelImages = true;
    }

    /// <summary>
    /// Optimizes an embedded image (downscaling oversized bitmaps and optionally converting PNG to JPEG over a white matte).
    /// Returns original untouched bytes whenever compression is disabled or would not save space.
    /// </summary>
    public static byte[] OptimizeImageBytes(
        byte[] rawBytes,
        ExportCompressionOptions? opts,
        out string mimeType,
        out string extension)
    {
        bool isJpegInput = rawBytes.Length >= 3 && rawBytes[0] == 0xFF && rawBytes[1] == 0xD8 && rawBytes[2] == 0xFF;
        mimeType = isJpegInput ? "image/jpeg" : "image/png";
        extension = isJpegInput ? ".jpg" : ".png";

        if (opts == null || !opts.EnableCompression || rawBytes.Length < 128)
        {
            return rawBytes;
        }

        try
        {
            using var decoded = SKBitmap.Decode(rawBytes);
            if (decoded == null || decoded.Width <= 0 || decoded.Height <= 0)
            {
                return rawBytes;
            }

            int maxDim = Math.Clamp(opts.MaxImageDimensionPx, 480, 4096);
            int targetW = decoded.Width;
            int targetH = decoded.Height;
            if (targetW > maxDim || targetH > maxDim)
            {
                double scale = Math.Min((double)maxDim / targetW, (double)maxDim / targetH);
                targetW = Math.Max(1, (int)Math.Round(targetW * scale));
                targetH = Math.Max(1, (int)Math.Round(targetH * scale));
            }

            // Draw onto an opaque white surface when converting to JPEG so transparent PNG regions never turn black.
            using var surfaceBmp = new SKBitmap(new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Opaque));
            using (var canvas = new SKCanvas(surfaceBmp))
            {
                canvas.Clear(SKColors.White);
                using var paint = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true };
                canvas.DrawBitmap(decoded, new SKRect(0, 0, targetW, targetH), paint);
            }

            var format = opts.ConvertPngToJpeg ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png;
            int quality = Math.Clamp(opts.JpegQuality, 30, 95);

            using var skImg = SKImage.FromBitmap(surfaceBmp);
            using var encoded = skImg.Encode(format, quality);
            if (encoded == null)
            {
                return rawBytes;
            }

            byte[] compressed = encoded.ToArray();
            if (compressed.Length > 0 && compressed.Length < rawBytes.Length)
            {
                mimeType = format == SKEncodedImageFormat.Jpeg ? "image/jpeg" : "image/png";
                extension = format == SKEncodedImageFormat.Jpeg ? ".jpg" : ".png";
                return compressed;
            }
        }
        catch
        {
            // Fall back safely to lossless original bytes if decoding fails.
        }

        return rawBytes;
    }
}
