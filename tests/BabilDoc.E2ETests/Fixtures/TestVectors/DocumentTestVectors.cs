namespace BabilDoc.E2ETests.Fixtures.TestVectors;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BabilDoc.E2ETests.Fixtures.Generators;

/// <summary>
/// Pre-packaged deterministic test vectors for E2E scenarios and subsystem tests.
/// </summary>
public static class DocumentTestVectors
{
    /// <summary>
    /// Generates a multi-page corporate report PDF with vector charts, embedded logos, and headers.
    /// </summary>
    public static byte[] CreateCorporateReportPdf()
    {
        var logoA = SyntheticImageBuilder.CreateIconWithAlpha(64, 0, 102, 204, 0);

        return new SyntheticPdfBuilder()
            .AddPage(p =>
            {
                p.AddText("Quarterly Financial Report", 50, 750, 24);
                p.AddText("Executive Summary and Highlights", 50, 710, 14);
                p.AddVectorRectangle(50, 680, 495, 2, fillRgb: (0.2, 0.4, 0.8));
                p.AddText("Total revenue increased by 14% year over year driven by cloud services expansion.", 50, 640, 11);
                p.AddEmbeddedRasterImage(logoA, 64, 64, 450, 730, 48, 48);
                p.AddVectorRectangle(50, 450, 400, 150, strokeRgb: (0, 0, 0), lineWidth: 1.5);
                p.AddText("Figure 1: Revenue growth by quarter", 50, 430, 10);
            })
            .AddPage(p =>
            {
                p.AddText("Operating Expenses and Breakdown", 50, 750, 18);
                p.AddEmbeddedRasterImage(logoA, 64, 64, 450, 730, 48, 48);
                p.AddText("Research and development investments grew to maintain technology leadership.", 50, 700, 11);
                p.AddVectorRectangle(50, 500, 495, 120, strokeRgb: (0.5, 0.5, 0.5));
            })
            .Build();
    }

    /// <summary>
    /// Generates a scanned technical blueprint PDF (0 vector text, 300 DPI raster image with text labels).
    /// </summary>
    public static byte[] CreateScannedTechnicalBlueprintPdf()
    {
        var textBlocks = new List<SyntheticTextBlock>
        {
            new("SPEC-HYD-01: HIGH PRESSURE VALVE", 40, 40, 300, 20),
            new("PRESSURE TOLERANCE: 4500 PSI MAX", 40, 80, 280, 18),
            new("MATERIAL: TITANIUM ALLOY GRADE 5", 40, 120, 260, 18)
        };

        var bmpBytes = SyntheticImageBuilder.CreateTextBearingBitmap(600, 400, textBlocks);

        return new SyntheticPdfBuilder()
            .AddPage(p =>
            {
                p.AddEmbeddedRasterImage(bmpBytes, 600, 400, 0, 0, 595, 842);
            })
            .Build();
    }

    /// <summary>
    /// Generates an OpenXML Word document with typography elements for testing 4-tier fitting.
    /// </summary>
    public static byte[] CreateDocxWithTypographyFitting()
    {
        return new SyntheticDocxBuilder()
            .AddParagraph("Title of the Document", f => f.WithFontSize(32))
            .AddParagraph("This is a standard body paragraph that may undergo translation expansion and will require character spacing and scaling adjustments.",
                f => f.WithFontSize(22).WithCharacterSpacing(-4).WithHorizontalScale(95).WithLineSpacing(1.15))
            .AddTable(t =>
            {
                t.AddRow(r => r.WithExactHeight(360).AddCell("Metric").AddCell("Value"));
                t.AddRow(r => r.WithAtLeastHeight(240).AddCell("Latency").AddCell("12 ms"));
            })
            .Build();
    }

    /// <summary>
    /// Generates an OpenXML Excel workbook with formulas (<x:f>) and shared strings.
    /// </summary>
    public static byte[] CreateFinancialExcelWorkbook()
    {
        return new SyntheticXlsxBuilder()
            .AddSheet("IncomeStatement", s =>
            {
                s.SetSharedStringCell("A", 1, "Revenue");
                s.SetNumericCell("B", 1, 100000);
                s.SetSharedStringCell("A", 2, "Operating Expenses");
                s.SetNumericCell("B", 2, 45000);
                s.SetSharedStringCell("A", 3, "Net Profit");
                s.SetFormulaCell("B", 3, "B1-B2", 55000);
            })
            .AddSheet("BalanceSheet", s =>
            {
                s.SetSharedStringCell("A", 1, "Assets");
                s.SetNumericCell("B", 1, 250000);
                s.SetSharedStringCell("A", 2, "Liabilities");
                s.SetNumericCell("B", 2, 90000);
                s.SetSharedStringCell("A", 3, "Equity");
                s.SetFormulaCell("B", 3, "B1-B2", 160000);
            })
            .Build();
    }

    /// <summary>
    /// Generates an OpenXML Presentation with grouped shapes and presenter notes.
    /// </summary>
    public static byte[] CreateSlideDeckPresentation()
    {
        return new SyntheticPptxBuilder()
            .AddSlide(s =>
            {
                s.AddShape("Title", "BabilDoc Studio Architecture");
                s.AddShape("Subtitle", "High Performance Document Translation");
                s.AddNestedGroup("Core Engine", "Translation Pipeline", "Typography Fitter");
                s.WithSpeakerNotes("Ensure to emphasize zero external writes and native single root isolation.");
            })
            .AddSlide(s =>
            {
                s.AddShape("Slide2Heading", "Performance Metrics");
                s.AddShape("Metric1", "Cold Start: < 250 ms");
                s.WithSpeakerNotes("Point out DirectML and Vulkan hardware acceleration.");
            })
            .Build();
    }

    /// <summary>
    /// Generates synthetic GGUF model header bytes with optional corrupt EOS token (Hy-MT2 1.8B bug).
    /// </summary>
    public static byte[] CreateGgufHeaderBytes(bool corruptEos = false)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        // GGUF Magic Header
        bw.Write(new byte[] { 0x47, 0x47, 0x55, 0x46 }); // "GGUF"
        bw.Write((uint)3); // Version 3
        bw.Write((ulong)100); // Tensor count
        bw.Write((ulong)5);   // Metadata KV count

        // Simulated padding / KV entries
        bw.Write(Encoding.ASCII.GetBytes("general.architecture"));
        bw.Write((uint)1); // STRING
        bw.Write((ulong)5);
        bw.Write(Encoding.ASCII.GetBytes("llama"));

        // EOS token metadata key
        byte[] keyBytes = Encoding.ASCII.GetBytes("tokenizer.ggml.eos_token_id");
        bw.Write(keyBytes);
        bw.Write((uint)4); // UINT32 type (4)

        if (corruptEos)
        {
            bw.Write(new byte[] { 0x03, 0x00, 0x00, 0x00 }); // Corrupt EOS token 3
        }
        else
        {
            bw.Write(new byte[] { 0xD4, 0xD4, 0x01, 0x00 }); // Patched EOS token 120020
        }

        byte[] filler = new byte[1024];
        bw.Write(filler);

        return ms.ToArray();
    }

    /// <summary>
    /// Generates sample SRT subtitle content.
    /// </summary>
    public static string CreateSampleSubtitles()
    {
        return """
            1
            00:00:01,000 --> 00:00:04,000
            Welcome to <i>BabilDoc Desktop Studio</i>.

            2
            00:00:05,200 --> 00:00:08,500
            Fast, secure, and completely portable document translation.

            3
            00:00:09,000 --> 00:00:12,000
            Enjoy full offline privacy and seamless workflow.
            """;
    }

    /// <summary>
    /// Generates sample Markdown content with code blocks, tables, and links.
    /// </summary>
    public static string CreateSampleMarkdown()
    {
        return """
            # Project Overview

            BabilDoc Studio is designed for high-performance translation.

            ## Code Example
            ```csharp
            var result = await engine.TranslateAsync(request);
            ```

            ## Performance Table
            | Engine | Latency | VRAM |
            | --- | --- | --- |
            | Llama Vulkan | 120ms | 2.5GB |
            | Fast API | 45ms | 0MB |

            Visit [Official Site](https://example.com) for updates.
            """;
    }
}
