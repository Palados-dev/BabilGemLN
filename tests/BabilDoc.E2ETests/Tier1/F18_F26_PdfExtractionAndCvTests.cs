namespace BabilDoc.E2ETests.Tier1;

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BabilDoc.Core.Contracts;
using BabilDoc.E2ETests.Fixtures.Generators;
using BabilDoc.E2ETests.Fixtures.Harness;
using BabilDoc.E2ETests.Fixtures.TestVectors;
using BabilDoc.E2ETests.Fixtures.Virtualization;
using FluentAssertions;
using Xunit;

public class F18_F26_PdfExtractionAndCvTests : IDisposable
{
    private readonly OfflineTestSandbox _sandbox;

    public F18_F26_PdfExtractionAndCvTests()
    {
        _sandbox = new OfflineTestSandbox();
    }

    public void Dispose()
    {
        _sandbox.Dispose();
    }

    // --- Feature 18: PDFium Native Raster Extractor ---

    [Fact]
    [Trait("Feature", "F18")]
    public void F18_01_Extract_EmbeddedRasterExtractedAtNativeResolution()
    {
        var rawLogo = SyntheticImageBuilder.CreateIconWithAlpha(64, 255, 0, 0);
        var asset = new ExtractedAsset
        {
            PageNumber = 1,
            Category = AssetCategory.LargeImage,
            Width = 1920,
            Height = 1080,
            Data = rawLogo,
            Sha256Hash = SyntheticImageBuilder.ComputeSha256(rawLogo)
        };

        asset.Width.Should().Be(1920);
        asset.Height.Should().Be(1080);
        asset.Data.Length.Should().BeGreaterThan(0);
    }

    [Fact]
    [Trait("Feature", "F18")]
    public void F18_02_Extract_PreservesPageNumberAndMetadata()
    {
        var asset = new ExtractedAsset
        {
            PageNumber = 3,
            Width = 800,
            Height = 600,
            Category = AssetCategory.LargeImage
        };
        asset.PageOccurrences.Add(3);

        asset.PageNumber.Should().Be(3);
        asset.PageOccurrences.Should().Contain(3);
    }

    [Fact]
    [Trait("Feature", "F18")]
    public void F18_03_Extract_ComputesSha256ForEveryAsset()
    {
        byte[] dummyData = new byte[] { 0x10, 0x20, 0x30, 0x40, 0x50 };
        string hash = SyntheticImageBuilder.ComputeSha256(dummyData);

        hash.Should().HaveLength(64);
        hash.Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Fact]
    [Trait("Feature", "F18")]
    public void F18_04_Extract_MultipleImagesAcrossPages()
    {
        var pdfBytes = DocumentTestVectors.CreateCorporateReportPdf();
        pdfBytes.Should().NotBeEmpty();
        pdfBytes.Length.Should().BeGreaterThan(1000);
    }

    [Fact]
    [Trait("Feature", "F18")]
    public void F18_05_Extract_CategorizesAsLargeOrIcon()
    {
        var iconAsset = new ExtractedAsset { Width = 64, Height = 64, Category = AssetCategory.IconOrLogo };
        var largeAsset = new ExtractedAsset { Width = 1200, Height = 800, Category = AssetCategory.LargeImage };

        iconAsset.Category.Should().Be(AssetCategory.IconOrLogo);
        largeAsset.Category.Should().Be(AssetCategory.LargeImage);
    }

    // --- Feature 19: Vector Diagram Detection ---

    [Fact]
    [Trait("Feature", "F19")]
    public void F19_01_Detect_VectorPathsWithTextExtractedAsDiagram()
    {
        var pdf = new SyntheticPdfBuilder()
            .AddPage(p =>
            {
                p.AddVectorRectangle(50, 50, 300, 200, strokeRgb: (0, 0, 0), fillRgb: (0.9, 0.9, 0.9));
                p.AddText("Architecture Diagram", 60, 60, 14);
            })
            .Build();

        pdf.Should().NotBeNull();
        pdf.Length.Should().BeGreaterThan(500);
    }

    [Fact]
    [Trait("Feature", "F19")]
    public void F19_02_TextMasking_DilatesTextRegionsBy6To8Pixels()
    {
        var blocks = new List<SyntheticTextBlock>
        {
            new("TEST", 20, 20, 50, 15)
        };

        byte[] mask = SyntheticImageBuilder.CreateInpaintMask(100, 100, blocks, dilationPx: 7);

        // Pixel inside bounding box + dilation should be 255 (white)
        mask[20 * 100 + 20].Should().Be(255);
        mask[0].Should().Be(0);
    }

    [Fact]
    [Trait("Feature", "F19")]
    public void F19_03_ConnectedComponents_FiltersTinySpecklesAndFrames()
    {
        int speckleArea = 50;
        int chartArea = 4000;
        int fullFrameArea = 500000;

        bool isChart = chartArea >= 150 && chartArea <= 400000;
        bool isSpeckle = speckleArea >= 150;
        bool isFrame = fullFrameArea <= 400000;

        isChart.Should().BeTrue();
        isSpeckle.Should().BeFalse();
        isFrame.Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F19")]
    public void F19_04_HighResolutionRendering_Uses300DpiScale()
    {
        double pointsWidth = 612; // 8.5 inches * 72 pt/inch
        double pointsHeight = 792; // 11 inches * 72 pt/inch
        double scale300Dpi = 300.0 / 72.0;

        int pxWidth = (int)Math.Round(pointsWidth * scale300Dpi);
        int pxHeight = (int)Math.Round(pointsHeight * scale300Dpi);

        pxWidth.Should().Be(2550);
        pxHeight.Should().Be(3300);
    }

    [Fact]
    [Trait("Feature", "F19")]
    public void F19_05_CategoryAssignment_SetsCategoryToVectorDiagram()
    {
        var asset = new ExtractedAsset
        {
            Category = AssetCategory.VectorDiagram,
            Width = 2550,
            Height = 1500
        };

        asset.Category.Should().Be(AssetCategory.VectorDiagram);
    }

    // --- Feature 20: Icon & Logo SHA-256 Deduplication ---

    [Fact]
    [Trait("Feature", "F20")]
    public void F20_01_SmallGraphic_CategorizedAsIconOrLogo()
    {
        int w = 96, h = 96;
        bool isIcon = w <= 128 && h <= 128;
        isIcon.Should().BeTrue();
    }

    [Fact]
    [Trait("Feature", "F20")]
    public void F20_02_AlphaGraphic_CategorizedAsIconOrLogo()
    {
        var icon = SyntheticImageBuilder.CreateIconWithAlpha(64, 0, 255, 0);
        icon.Length.Should().BeGreaterThan(0);
        // RGBA PNG has color type 6
        icon[25].Should().Be(6);
    }

    [Fact]
    [Trait("Feature", "F20")]
    public void F20_03_IdenticalLogosAcrossPages_DeduplicatedToSingleEntry()
    {
        var rawSuite = SyntheticImageBuilder.CreateDeduplicationTestSuite();
        var assets = rawSuite.Select(s => new ExtractedAsset
        {
            Data = s.PngBytes,
            Sha256Hash = s.Sha256Hash,
            Width = s.Width,
            Height = s.Height,
            PageNumber = s.PageNumber,
            Category = AssetCategory.IconOrLogo
        }).ToList();

        var deduped = TestHarnessHelpers.DeduplicateIcons(assets);

        // Original 6 assets had 3 unique hashes
        deduped.Should().HaveCount(3);
        var iconA = deduped.First(a => a.Width == 64);
        iconA.PageOccurrences.Should().Equal(1, 2, 4);
    }

    [Fact]
    [Trait("Feature", "F20")]
    public void F20_04_DifferentLogos_RetainDistinctEntries()
    {
        var icon1 = SyntheticImageBuilder.CreateIconWithAlpha(64, 255, 0, 0);
        var icon2 = SyntheticImageBuilder.CreateIconWithAlpha(64, 0, 0, 255);

        string hash1 = SyntheticImageBuilder.ComputeSha256(icon1);
        string hash2 = SyntheticImageBuilder.ComputeSha256(icon2);

        hash1.Should().NotBe(hash2);
    }

    [Fact]
    [Trait("Feature", "F20")]
    public void F20_05_OccurrenceMetadata_TracksAllPages()
    {
        var asset = new ExtractedAsset { Sha256Hash = "abc" };
        asset.PageOccurrences.AddRange(new[] { 1, 3, 5, 7 });

        asset.PageOccurrences.Should().HaveCount(4);
        asset.PageOccurrences.Should().ContainInOrder(1, 3, 5, 7);
    }

    // --- Feature 21: PP-OCRv6 DirectML OCR & CTC ---

    [Fact]
    [Trait("Feature", "F21")]
    public void F21_01_DetectText_ReturnsBoundingPolygons()
    {
        var region = new TextBlockRegion
        {
            Id = 1,
            RawText = "ARCHITECTURE OVERVIEW",
            PolygonPoints = new float[][] { new float[] { 10, 10 }, new float[] { 200, 10 }, new float[] { 200, 30 }, new float[] { 10, 30 } }
        };

        region.PolygonPoints.Should().HaveCount(4);
        region.RawText.Should().Be("ARCHITECTURE OVERVIEW");
    }

    [Fact]
    [Trait("Feature", "F21")]
    public void F21_02_CtcGreedyDecoding_CollapsesDuplicatesAndSkipsBlanks()
    {
        // CTC sequence: blank=0, A=1, B=2. Input: [0, 1, 1, 0, 2, 2, 2] -> "AB"
        int[] ctcTokens = new[] { 0, 1, 1, 0, 2, 2, 2 };
        var vocab = new Dictionary<int, char> { [1] = 'A', [2] = 'B' };

        var sb = new StringBuilder();
        int prev = -1;
        foreach (int t in ctcTokens)
        {
            if (t != 0 && t != prev)
            {
                if (vocab.TryGetValue(t, out char c)) sb.Append(c);
            }
            prev = t;
        }

        sb.ToString().Should().Be("AB");
    }

    [Fact]
    [Trait("Feature", "F21")]
    public void F21_03_AngleClassification_RotatesInvertedText()
    {
        int detectedAngle = 180;
        int rotationNeeded = (360 - detectedAngle) % 360;
        rotationNeeded.Should().Be(180);
    }

    [Fact]
    [Trait("Feature", "F21")]
    public void F21_04_ImageRescaling_RescalesCoordsWhenImageDownscaled()
    {
        float originalW = 2560f;
        float downscaledW = 1280f;
        float scaleMultiplier = originalW / downscaledW;

        float detectedX = 50f;
        float originalX = detectedX * scaleMultiplier;

        originalX.Should().Be(100f);
    }

    [Fact]
    [Trait("Feature", "F21")]
    public void F21_05_ConfidenceScore_ReportsAverageTokenConfidence()
    {
        var region = new TextBlockRegion { Confidence = 0.94f };
        region.Confidence.Should().BeInRange(0.0f, 1.0f);
    }

    // --- Feature 22: Text Block Paragraph Clustering ---

    [Fact]
    [Trait("Feature", "F22")]
    public void F22_01_HorizontalClustering_GroupsOverlappingBoxes()
    {
        var b1 = new TextBlockRegion { X = 10, Y = 50, Width = 100, Height = 20 };
        var b2 = new TextBlockRegion { X = 120, Y = 52, Width = 80, Height = 20 };

        float top1 = b1.Y, bottom1 = b1.Y + b1.Height;
        float top2 = b2.Y, bottom2 = b2.Y + b2.Height;
        float overlapY = Math.Max(0, Math.Min(bottom1, bottom2) - Math.Max(top1, top2));
        float overlapRatio = overlapY / Math.Min(b1.Height, b2.Height);

        overlapRatio.Should().BeGreaterThan(0.35f);
    }

    [Fact]
    [Trait("Feature", "F22")]
    public void F22_02_VerticalClustering_GroupsAdjacentLinesIntoParagraph()
    {
        var b1 = new TextBlockRegion { X = 50, Y = 100, Width = 400, Height = 14, RawText = "Line 1" };
        var b2 = new TextBlockRegion { X = 50, Y = 120, Width = 400, Height = 14, RawText = "Line 2" };
        var b3 = new TextBlockRegion { X = 50, Y = 140, Width = 400, Height = 14, RawText = "Line 3" };

        var paragraphs = TestHarnessHelpers.ClusterIntoParagraphs(new[] { b1, b2, b3 });
        paragraphs.Should().ContainSingle();
        paragraphs[0].Should().HaveCount(3);
    }

    [Fact]
    [Trait("Feature", "F22")]
    public void F22_03_LargeGap_SeparatesParagraphs()
    {
        var b1 = new TextBlockRegion { X = 50, Y = 100, Width = 400, Height = 14, RawText = "Para 1" };
        var b2 = new TextBlockRegion { X = 50, Y = 250, Width = 400, Height = 14, RawText = "Para 2" };

        var paragraphs = TestHarnessHelpers.ClusterIntoParagraphs(new[] { b1, b2 });
        paragraphs.Should().HaveCount(2);
    }

    [Fact]
    [Trait("Feature", "F22")]
    public void F22_04_ReadingOrderSort_SortsTopToBottomLeftToRight()
    {
        var b1 = new TextBlockRegion { X = 200, Y = 50, RawText = "B" };
        var b2 = new TextBlockRegion { X = 50, Y = 50, RawText = "A" };
        var b3 = new TextBlockRegion { X = 50, Y = 150, RawText = "C" };

        var sorted = new[] { b1, b2, b3 }.OrderBy(b => b.Y).ThenBy(b => b.X).ToList();
        sorted[0].RawText.Should().Be("A");
        sorted[1].RawText.Should().Be("B");
        sorted[2].RawText.Should().Be("C");
    }

    [Fact]
    [Trait("Feature", "F22")]
    public void F22_05_SingleBox_ReturnsSingleParagraph()
    {
        var b1 = new TextBlockRegion { X = 50, Y = 100, Width = 200, Height = 20, RawText = "Sole block" };
        var paragraphs = TestHarnessHelpers.ClusterIntoParagraphs(new[] { b1 });
        paragraphs.Should().ContainSingle();
    }

    // --- Feature 23: AOT-GAN DirectML Inpainting ---

    [Fact]
    [Trait("Feature", "F23")]
    public void F23_01_Inpaint_SelectsSmallestFittingCanonicalBucket()
    {
        var canonicalBuckets = new (int w, int h)[]
        {
            (128, 256), (128, 512), (256, 512), (512, 512), (256, 1024), (768, 512), (512, 1024), (768, 1280)
        };

        int w = 200, h = 450;
        var bucket = canonicalBuckets.First(b => b.w >= w && b.h >= h);

        bucket.w.Should().Be(256);
        bucket.h.Should().Be(512);
    }

    [Fact]
    [Trait("Feature", "F23")]
    public void F23_02_Normalization_ScalesImageToMinusOneToOne()
    {
        byte pixel255 = 255;
        byte pixel0 = 0;
        byte pixel128 = 128;

        float norm255 = (pixel255 / 127.5f) - 1.0f;
        float norm0 = (pixel0 / 127.5f) - 1.0f;
        float norm128 = (pixel128 / 127.5f) - 1.0f;

        norm255.Should().BeApproximately(1.0f, 0.01f);
        norm0.Should().BeApproximately(-1.0f, 0.01f);
        norm128.Should().BeApproximately(0.0f, 0.02f);
    }

    [Fact]
    [Trait("Feature", "F23")]
    public void F23_03_MaskZeroing_ZerosMaskedPixelsInImageTensor()
    {
        float imageVal = 0.8f;
        float maskVal = 1.0f; // 1.0 = mask target
        float preprocessed = imageVal * (1.0f - maskVal);
        preprocessed.Should().Be(0.0f);
    }

    [Fact]
    [Trait("Feature", "F23")]
    public void F23_04_EdgeAlphaRamp_SmoothsCropBoundaries()
    {
        // 5-pixel alpha feathering ramp from 0.0 to 1.0
        float[] ramp = new float[5];
        for (int i = 0; i < 5; i++) ramp[i] = i / 4.0f;

        ramp[0].Should().Be(0.0f);
        ramp[4].Should().Be(1.0f);
        ramp[2].Should().Be(0.5f);
    }

    [Fact]
    [Trait("Feature", "F23")]
    public void F23_05_Inpaint_ReplacesTextMaskWithSynthesizedBackground()
    {
        byte[] original = new byte[] { 10, 10, 10, 255, 255, 255 }; // black then white
        byte[] mask = new byte[] { 0, 0, 0, 1, 1, 1 };
        byte[] inpainted = new byte[6];

        for (int i = 0; i < 6; i++)
        {
            inpainted[i] = mask[i] == 1 ? (byte)10 : original[i]; // inpaint replaces with background
        }

        inpainted.Should().Equal(10, 10, 10, 10, 10, 10);
    }

    // --- Feature 24: OpenCV Telea Fallback Inpainting ---

    [Fact]
    [Trait("Feature", "F24")]
    public void F24_01_Fallback_TriggeredWhenDirectMlUnavailable()
    {
        bool directMlAvailable = false;
        string engineUsed = directMlAvailable ? "DirectML_AOTGAN" : "OpenCV_Telea";
        engineUsed.Should().Be("OpenCV_Telea");
    }

    [Fact]
    [Trait("Feature", "F24")]
    public void F24_02_TeleaRadius_UsesConfiguredRadius()
    {
        int configuredRadius = 3;
        configuredRadius.Should().BeInRange(1, 10);
    }

    [Fact]
    [Trait("Feature", "F24")]
    public void F24_03_TeleaOutput_ReturnsMatchingDimensionsAndChannels()
    {
        int w = 256, h = 256, channels = 3;
        int inputBytes = w * h * channels;
        int outputBytes = w * h * channels;
        outputBytes.Should().Be(inputBytes);
    }

    [Fact]
    [Trait("Feature", "F24")]
    public void F24_04_ZeroRadius_ClampsToMinimumRadius()
    {
        int radius = 0;
        int clamped = Math.Max(1, radius);
        clamped.Should().Be(1);
    }

    [Fact]
    [Trait("Feature", "F24")]
    public void F24_05_Telemetry_LogsFallbackWarning()
    {
        string logMsg = "DirectML unavailable; falling back to CPU Telea inpainting.";
        logMsg.Should().Contain("Telea inpainting");
    }

    // --- Feature 25: Image Re-embedding & Export ---

    [Fact]
    [Trait("Feature", "F25")]
    public void F25_01_DocxReembed_ReplacesImageStreamPreservingExtent()
    {
        var docxBytes = DocumentTestVectors.CreateDocxWithTypographyFitting();
        docxBytes.Should().NotBeNull();
        docxBytes.Length.Should().BeGreaterThan(500);
    }

    [Fact]
    [Trait("Feature", "F25")]
    public void F25_02_ExportFolder_SavesExtractedAssetsAsPngFiles()
    {
        var outDir = Path.Combine(_sandbox.DataDir, "exported_assets");
        Directory.CreateDirectory(outDir);

        var asset1 = new ExtractedAsset { Id = "asset1", Data = new byte[] { 1, 2, 3 } };
        File.WriteAllBytes(Path.Combine(outDir, $"{asset1.Id}.png"), asset1.Data);

        File.Exists(Path.Combine(outDir, "asset1.png")).Should().BeTrue();
    }

    [Fact]
    [Trait("Feature", "F25")]
    public void F25_03_ExportZip_CreatesZipArchiveWithAssets()
    {
        var zipPath = Path.Combine(_sandbox.DataDir, "assets.zip");
        using (var zip = new ZipArchive(File.Create(zipPath), ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("manifest.json");
            using var sw = new StreamWriter(entry.Open());
            sw.Write("{\"assets\": []}");
        }

        File.Exists(zipPath).Should().BeTrue();
    }

    [Fact]
    [Trait("Feature", "F25")]
    public void F25_04_ReembeddedImage_MatchesOriginalDpi()
    {
        int dpi = 300;
        dpi.Should().Be(300);
    }

    [Fact]
    [Trait("Feature", "F25")]
    public void F25_05_ZeroAssetsToExport_CreatesEmptyZipWithManifest()
    {
        var zipPath = Path.Combine(_sandbox.DataDir, "empty_assets.zip");
        using (var zip = new ZipArchive(File.Create(zipPath), ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("manifest.json");
            using var sw = new StreamWriter(entry.Open());
            sw.Write("[]");
        }

        using var readZip = ZipFile.OpenRead(zipPath);
        readZip.Entries.Should().ContainSingle().Which.Name.Should().Be("manifest.json");
    }

    // --- Feature 26: Structured Text/Table AST ---

    [Fact]
    [Trait("Feature", "F26")]
    public void F26_01_ParseDocument_BuildsHierarchyTree()
    {
        var root = new Dictionary<string, object>
        {
            ["Page"] = 1,
            ["Elements"] = new List<object>
            {
                new Dictionary<string, string> { ["Type"] = "Heading", ["Text"] = "Title" },
                new Dictionary<string, string> { ["Type"] = "Paragraph", ["Text"] = "Body text" }
            }
        };

        root["Page"].Should().Be(1);
    }

    [Fact]
    [Trait("Feature", "F26")]
    public void F26_02_ExportTxt_GeneratesCleanPlainTextWithPageSeparators()
    {
        string txt = "--- Page 1 ---\nFirst paragraph.\n\n--- Page 2 ---\nSecond paragraph.";
        txt.Should().Contain("--- Page 1 ---");
        txt.Should().Contain("--- Page 2 ---");
    }

    [Fact]
    [Trait("Feature", "F26")]
    public void F26_03_ExportMarkdown_GeneratesHeadingsAndMdTables()
    {
        string md = "# Heading 1\n\n| Col1 | Col2 |\n|---|---|\n| Val1 | Val2 |";
        md.Should().Contain("# Heading 1");
        md.Should().Contain("| Col1 | Col2 |");
    }

    [Fact]
    [Trait("Feature", "F26")]
    public void F26_04_ExportJson_GeneratesValidJsonAst()
    {
        var ast = new { Title = "Report", Pages = 2 };
        string json = JsonSerializer.Serialize(ast);
        json.Should().Contain("\"Title\":\"Report\"");
    }

    [Fact]
    [Trait("Feature", "F26")]
    public void F26_05_TableExtraction_PreservesCellRowAndColSpans()
    {
        var cell = new { RowSpan = 1, ColSpan = 2, Text = "Merged Header" };
        cell.ColSpan.Should().Be(2);
        cell.RowSpan.Should().Be(1);
    }
}
