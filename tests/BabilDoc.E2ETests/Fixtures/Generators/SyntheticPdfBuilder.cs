namespace BabilDoc.E2ETests.Fixtures.Generators;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

/// <summary>
/// In-memory builder for synthetic PDF 1.4 documents.
/// Emits valid PDF syntax with vector paths, text objects, embedded raster images, and encryption dictionary.
/// </summary>
public sealed class SyntheticPdfBuilder
{
    private readonly List<SyntheticPdfPage> _pages = new();
    private bool _isEncrypted;
    private string? _password;

    public SyntheticPdfBuilder AddPage(Action<SyntheticPdfPage> configurePage)
    {
        var page = new SyntheticPdfPage(_pages.Count + 1);
        configurePage(page);
        _pages.Add(page);
        return this;
    }

    public SyntheticPdfBuilder WithPasswordProtection(string password)
    {
        _isEncrypted = true;
        _password = password;
        return this;
    }

    public byte[] Build()
    {
        using var ms = new MemoryStream();
        // Encoding.Latin1 preserves binary high-byte characters (\xE2\xE3\xCF\xD3) without converting to ASCII question marks
        using var writer = new StreamWriter(ms, Encoding.Latin1, leaveOpen: true);

        // PDF 1.4 binary header (exactly 15 bytes to ensure xref byte offset accuracy)
        writer.Write("%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");
        writer.Flush();

        var objectOffsets = new List<long> { 0 };

        // Object 1: Catalog
        objectOffsets.Add(ms.Position);
        writer.Write("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        writer.Flush();

        int pageCount = Math.Max(1, _pages.Count);
        int currentObjId = 3;

        var pageObjIds = new List<int>();
        for (int i = 0; i < pageCount; i++)
        {
            pageObjIds.Add(currentObjId++);
        }

        // Object 2: Pages Tree
        objectOffsets.Add(ms.Position);
        writer.Write($"2 0 obj\n<< /Type /Pages /Kids [{string.Join(" ", pageObjIds.ConvertAll(id => $"{id} 0 R"))}] /Count {pageCount} >>\nendobj\n");
        writer.Flush();

        int fontObjId = currentObjId++;
        var contentObjIds = new List<int>();
        var imageObjIds = new List<int>();

        for (int i = 0; i < pageCount; i++)
        {
            contentObjIds.Add(currentObjId++);
        }

        // Pre-allocate image object IDs
        for (int i = 0; i < _pages.Count; i++)
        {
            for (int j = 0; j < _pages[i].Images.Count; j++)
            {
                imageObjIds.Add(currentObjId++);
            }
        }

        int globalImgIdx = 0;
        // Render Page Objects
        for (int i = 0; i < pageCount; i++)
        {
            var page = i < _pages.Count ? _pages[i] : new SyntheticPdfPage(i + 1);
            objectOffsets.Add(ms.Position);
            writer.Write($"{pageObjIds[i]} 0 obj\n");
            writer.Write($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {page.Width} {page.Height}] ");
            writer.Write($"/Contents {contentObjIds[i]} 0 R /Resources << /Font << /F1 {fontObjId} 0 R >> ");

            if (page.Images.Count > 0)
            {
                writer.Write("/XObject << ");
                for (int imgIdx = 0; imgIdx < page.Images.Count; imgIdx++)
                {
                    int imgObjId = imageObjIds[globalImgIdx++];
                    writer.Write($"/Im{imgIdx + 1} {imgObjId} 0 R ");
                }
                writer.Write(">> ");
            }

            writer.Write(">> >>\nendobj\n");
            writer.Flush();
        }

        // Object: Helvetica Font
        objectOffsets.Add(ms.Position);
        writer.Write($"{fontObjId} 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n");
        writer.Flush();

        // Render Page Content Streams
        int imgRefCounter = 0;
        for (int i = 0; i < pageCount; i++)
        {
            var page = i < _pages.Count ? _pages[i] : new SyntheticPdfPage(i + 1);
            var contentStream = page.BuildContentStream(ref imgRefCounter);
            byte[] contentBytes = Encoding.Latin1.GetBytes(contentStream);

            objectOffsets.Add(ms.Position);
            writer.Write($"{contentObjIds[i]} 0 obj\n<< /Length {contentBytes.Length} >>\nstream\n");
            writer.Flush();
            ms.Write(contentBytes, 0, contentBytes.Length);
            writer.Write("\nendstream\nendobj\n");
            writer.Flush();
        }

        // Render Embedded Image XObjects
        int imageIdIdx = 0;
        for (int i = 0; i < _pages.Count; i++)
        {
            foreach (var img in _pages[i].Images)
            {
                int imgObjId = imageObjIds[imageIdIdx++];
                objectOffsets.Add(ms.Position);

                writer.Write($"{imgObjId} 0 obj\n<< /Type /XObject /Subtype /Image /Width {img.Width} /Height {img.Height} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Length {img.RgbBytes.Length} >>\nstream\n");
                writer.Flush();
                ms.Write(img.RgbBytes, 0, img.RgbBytes.Length);
                writer.Write("\nendstream\nendobj\n");
                writer.Flush();
            }
        }

        // Optional Encryption Dictionary (FPDF_ERR_PASSWORD simulation)
        int encryptObjId = 0;
        if (_isEncrypted)
        {
            encryptObjId = currentObjId++;
            objectOffsets.Add(ms.Position);
            writer.Write($"{encryptObjId} 0 obj\n");
            writer.Write("<< /Filter /Standard /V 2 /R 3 /Length 128 /P -1052 ");
            writer.Write("/O <28BF4E5E4E758A4164004E56FFFA010828BF4E5E4E758A4164004E56FFFA0108> ");
            writer.Write("/U <28BF4E5E4E758A4164004E56FFFA010800000000000000000000000000000000> >>\nendobj\n");
            writer.Flush();
        }

        // Cross-Reference Table
        long xrefOffset = ms.Position;
        int totalObjects = objectOffsets.Count;
        writer.Write($"xref\n0 {totalObjects}\n");
        writer.Write("0000000000 65535 f \n");
        for (int i = 1; i < totalObjects; i++)
        {
            writer.Write($"{objectOffsets[i]:D10} 00000 n \n");
        }

        // Trailer
        writer.Write($"trailer\n<< /Size {totalObjects} /Root 1 0 R ");
        if (_isEncrypted)
        {
            writer.Write($"/Encrypt {encryptObjId} 0 R ");
        }
        writer.Write("/ID [<1A2B3C4D5E6F708192A3B4C5D6E7F809> <1A2B3C4D5E6F708192A3B4C5D6E7F809>] >>\n");
        writer.Write($"startxref\n{xrefOffset}\n%%EOF\n");
        writer.Flush();

        return ms.ToArray();
    }
}

public sealed class SyntheticPdfPage
{
    public int PageIndex { get; }
    public double Width { get; set; } = 595.28;
    public double Height { get; set; } = 841.89;
    public List<SyntheticPdfTextItem> TextItems { get; } = new();
    public List<SyntheticPdfVectorItem> VectorItems { get; } = new();
    public List<SyntheticPdfImageItem> Images { get; } = new();

    public SyntheticPdfPage(int pageIndex) => PageIndex = pageIndex;

    public SyntheticPdfPage AddText(string text, double x, double y, double fontSize = 12, string fontColorHex = "#000000")
    {
        TextItems.Add(new SyntheticPdfTextItem(text, x, y, fontSize, fontColorHex));
        return this;
    }

    public SyntheticPdfPage AddVectorRectangle(double x, double y, double width, double height, (double r, double g, double b)? strokeRgb = null, (double r, double g, double b)? fillRgb = null, double lineWidth = 1.0)
    {
        VectorItems.Add(new SyntheticPdfVectorItem(x, y, width, height, strokeRgb, fillRgb, lineWidth));
        return this;
    }

    public SyntheticPdfPage AddEmbeddedRasterImage(byte[] rgbPixels, int width, int height, double x, double y, double displayWidth, double displayHeight)
    {
        Images.Add(new SyntheticPdfImageItem(rgbPixels, width, height, x, y, displayWidth, displayHeight));
        return this;
    }

    internal string BuildContentStream(ref int imgCounter)
    {
        var sb = new StringBuilder();

        // Render Vector Graphics
        foreach (var vec in VectorItems)
        {
            sb.Append("q ");
            sb.Append($"{vec.LineWidth:F2} w ");
            if (vec.StrokeColor.HasValue)
            {
                var (r, g, b) = vec.StrokeColor.Value;
                sb.Append($"{r:F2} {g:F2} {b:F2} RG ");
            }
            if (vec.FillColor.HasValue)
            {
                var (r, g, b) = vec.FillColor.Value;
                sb.Append($"{r:F2} {g:F2} {b:F2} rg ");
            }

            sb.Append($"{vec.X:F2} {vec.Y:F2} {vec.Width:F2} {vec.Height:F2} re ");
            if (vec.StrokeColor.HasValue && vec.FillColor.HasValue) sb.Append("B ");
            else if (vec.FillColor.HasValue) sb.Append("f ");
            else sb.Append("S ");
            sb.Append("Q\n");
        }

        // Render Text Items
        foreach (var text in TextItems)
        {
            sb.Append("BT ");
            sb.Append($"/F1 {text.FontSize:F1} Tf ");
            sb.Append($"{text.X:F2} {text.Y:F2} Td ");
            string escaped = text.Text.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
            sb.Append($"({escaped}) Tj ET\n");
        }

        // Render Image Placement
        for (int i = 0; i < Images.Count; i++)
        {
            imgCounter++;
            var img = Images[i];
            sb.Append("q ");
            sb.Append($"{img.DisplayWidth:F2} 0 0 {img.DisplayHeight:F2} {img.X:F2} {img.Y:F2} cm ");
            sb.Append($"/Im{i + 1} Do Q\n");
        }

        return sb.ToString();
    }
}

public sealed record SyntheticPdfTextItem(string Text, double X, double Y, double FontSize, string ColorHex);
public sealed record SyntheticPdfVectorItem(double X, double Y, double Width, double Height, (double r, double g, double b)? StrokeColor, (double r, double g, double b)? FillColor, double LineWidth);
public sealed record SyntheticPdfImageItem(byte[] RgbBytes, int Width, int Height, double X, double Y, double DisplayWidth, double DisplayHeight);
