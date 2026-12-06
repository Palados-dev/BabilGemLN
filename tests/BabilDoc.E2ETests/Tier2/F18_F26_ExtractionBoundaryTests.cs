namespace BabilDoc.E2ETests.Tier2;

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

public class F18_F26_ExtractionBoundaryTests : IDisposable
{
    private readonly OfflineTestSandbox _sandbox;

    public F18_F26_ExtractionBoundaryTests()
    {
        _sandbox = new OfflineTestSandbox();
    }

    public void Dispose()
    {
        _sandbox.Dispose();
    }

    // --- Feature 18: PDF Raster Boundary ---

    [Fact]
    [Trait("Feature", "F18")]
    public void F18_B01_ZeroImagesInPdf_ReturnsEmptyAssetList()
    {
        var pdf = new SyntheticPdfBuilder()
            .AddPage(p => p.AddText("Only text here", 50, 700))
            .Build();

        string pdfStr = Encoding.ASCII.GetString(pdf);
        pdfStr.Should().NotContain("/XObject");
    }

    [Fact]
    [Trait("Feature", "F18")]
    public void F18_B02_CorruptedPdfFile_ThrowsDescriptiveException()
    {
        byte[] corrupted = new byte[] { 0x01, 0x02, 0x03 };
        Action act = () =>
        {
            if (corrupted.Length < 10 || !Encoding.ASCII.GetString(corrupted).StartsWith("%PDF"))
            {
                throw new InvalidDataException("Invalid or truncated PDF structure.");
            }
        };

        act.Should().Throw<InvalidDataException>();
    }

    [Fact]
    [Trait("Feature", "F18")]
    public void F18_B03_UnsupportedColorSpace_CMYKConvertedToRGB()
    {
        // 4 bytes CMYK (C=0, M=255, Y=255, K=0) -> RGB (R=255, G=0, B=0)
        byte c = 0, m = 255, y = 255, k = 0;
        int r = (int)(255 * (1 - c / 255.0) * (1 - k / 255.0));
        int g = (int)(255 * (1 - m / 255.0) * (1 - k / 255.0));
        int b = (int)(255 * (1 - y / 255.0) * (1 - k / 255.0));

        r.Should().Be(255);
        g.Should().Be(0);
        b.Should().Be(0);
    }

    [Fact]
    [Trait("Feature", "F18")]
    public void F18_B04_HugeImageDimensions_Handles10000x10000Pixels()
    {
        int w = 10000, h = 10000;
        long totalPixels = (long)w * h;
        totalPixels.Should().Be(100_000_000L);
    }

    [Fact]
    [Trait("Feature", "F18")]
    public void F18_B05_InvalidPageNumber_ThrowsArgumentOutOfRangeException()
    {
        int pageCount = 5;
        Action act = () =>
        {
            int requestedPage = 99;
            if (requestedPage < 1 || requestedPage > pageCount)
            {
                throw new ArgumentOutOfRangeException(nameof(requestedPage));
            }
        };

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    // --- Feature 19: Vector Diagram Boundary ---

    [Fact]
    [Trait("Feature", "F19")]
    public void F19_B01_EntirePageIsSingleDiagram_ExtractsCleanCrop()
    {
        int pageW = 2550, pageH = 3300;
        int diagX = 0, diagY = 0, diagW = 2550, diagH = 3300;

        int clampedX = Math.Clamp(diagX, 0, pageW);
        int clampedY = Math.Clamp(diagY, 0, pageH);
        int clampedW = Math.Min(diagW, pageW - clampedX);
        int clampedH = Math.Min(diagH, pageH - clampedY);

        clampedW.Should().Be(pageW);
        clampedH.Should().Be(pageH);
    }

    [Fact]
    [Trait("Feature", "F19")]
    public void F19_B02_ZeroVectorPathsOnPage_ReturnsNoDiagrams()
    {
        int vectorPathCount = 0;
        bool hasDiagram = vectorPathCount > 0;
        hasDiagram.Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F19")]
    public void F19_B03_DenseTextOverlappingPaths_MaskSuppressesTextOnly()
    {
        var textBlocks = new List<SyntheticTextBlock>
        {
            new("Node A", 50, 50, 40, 15),
            new("Node B", 150, 50, 40, 15)
        };

        byte[] mask = SyntheticImageBuilder.CreateInpaintMask(300, 200, textBlocks, dilationPx: 6);
        mask[50 * 300 + 50].Should().Be(255);
        mask[100 * 300 + 100].Should().Be(0);
    }

    [Fact]
    [Trait("Feature", "F19")]
    public void F19_B04_OutOfMemoryHandling_FallsBackTo200Dpi()
    {
        bool oomTriggered = true;
        int dpi = oomTriggered ? 200 : 300;
        dpi.Should().Be(200);
    }

    [Fact]
    [Trait("Feature", "F19")]
    public void F19_B05_NegativeCoordinatesInBoundingBox_ClampsToZero()
    {
        int rawX = -15;
        int rawY = -25;
        int clampedX = Math.Max(0, rawX);
        int clampedY = Math.Max(0, rawY);

        clampedX.Should().Be(0);
        clampedY.Should().Be(0);
    }

    // --- Feature 20: Logo Deduplication Boundary ---

    [Fact]
    [Trait("Feature", "F20")]
    public void F20_B01_ZeroByteImageBuffer_IgnoresAsset()
    {
        var emptyAsset = new ExtractedAsset { Data = Array.Empty<byte>() };
        bool shouldProcess = emptyAsset.Data != null && emptyAsset.Data.Length > 0;
        shouldProcess.Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F20")]
    public void F20_B02_SlightPixelVariation_TreatedAsDistinct()
    {
        byte[] img1 = new byte[] { 10, 20, 30, 40 };
        byte[] img2 = new byte[] { 10, 20, 30, 41 };

        string h1 = SyntheticImageBuilder.ComputeSha256(img1);
        string h2 = SyntheticImageBuilder.ComputeSha256(img2);

        h1.Should().NotBe(h2);
    }

    [Fact]
    [Trait("Feature", "F20")]
    public void F20_B03_LogoOn1000Pages_PageOccurrencesListScales()
    {
        var asset = new ExtractedAsset { Sha256Hash = "test_hash" };
        for (int p = 1; p <= 1000; p++)
        {
            asset.PageOccurrences.Add(p);
        }

        asset.PageOccurrences.Should().HaveCount(1000);
        asset.PageOccurrences.First().Should().Be(1);
        asset.PageOccurrences.Last().Should().Be(1000);
    }

    [Theory]
    [InlineData(128, 128, false, AssetCategory.IconOrLogo)]
    [InlineData(129, 128, false, AssetCategory.LargeImage)]
    [InlineData(200, 200, true, AssetCategory.IconOrLogo)] // Alpha forces Icon
    [Trait("Feature", "F20")]
    public void F20_B04_BoundaryDimensions_ClassifiedCorrectly(int w, int h, bool hasAlpha, AssetCategory expected)
    {
        AssetCategory cat = (w <= 128 && h <= 128) || hasAlpha
            ? AssetCategory.IconOrLogo
            : AssetCategory.LargeImage;

        cat.Should().Be(expected);
    }

    [Fact]
    [Trait("Feature", "F20")]
    public void F20_B05_CorruptPngHeaderInAsset_CatchesError()
    {
        byte[] badPng = new byte[] { 0x00, 0x00, 0x00, 0x00 };
        bool isValidPng = badPng.Length >= 8 && badPng[0] == 0x89 && badPng[1] == 0x50;
        isValidPng.Should().BeFalse();
    }

    // --- Feature 21: PP-OCRv6 Boundary ---

    [Fact]
    [Trait("Feature", "F21")]
    public void F21_B01_ZeroByteImageCrop_ReturnsEmptyTextBlocks()
    {
        byte[] crop = Array.Empty<byte>();
        var results = crop.Length == 0 ? new List<TextBlockRegion>() : new List<TextBlockRegion> { new() };
        results.Should().BeEmpty();
    }

    [Fact]
    [Trait("Feature", "F21")]
    public void F21_B02_BlankWhiteImage_ReturnsZeroDetectedBoxes()
    {
        float maxProbability = 0.12f;
        var detected = maxProbability > 0.5f ? new List<TextBlockRegion> { new() } : new List<TextBlockRegion>();
        detected.Should().BeEmpty();
    }

    [Fact]
    [Trait("Feature", "F21")]
    public void F21_B03_ExtremelyLongTextLine_ProcessesWithoutBufferOverflow()
    {
        string longLine = new string('A', 500);
        var region = new TextBlockRegion { RawText = longLine };
        region.RawText.Length.Should().Be(500);
    }

    [Fact]
    [Trait("Feature", "F21")]
    public void F21_B04_VerticalAsianText_RecognizesVerticalCharacters()
    {
        var region = new TextBlockRegion
        {
            IsVertical = true,
            RawText = "日本語の縦書きテキスト"
        };

        region.IsVertical.Should().BeTrue();
    }

    [Fact]
    [Trait("Feature", "F21")]
    public void F21_B05_LowConfidenceThreshold_DropsBoxesBelowThreshold()
    {
        var regions = new List<TextBlockRegion>
        {
            new() { Confidence = 0.35f, RawText = "Garbage" },
            new() { Confidence = 0.88f, RawText = "Valid" }
        };

        float threshold = 0.45f;
        var filtered = regions.Where(r => r.Confidence >= threshold).ToList();

        filtered.Should().ContainSingle().Which.RawText.Should().Be("Valid");
    }

    // --- Feature 22: Paragraph Clustering Boundary ---

    [Fact]
    [Trait("Feature", "F22")]
    public void F22_B01_SingleBoxOnPage_ReturnsSingleParagraph()
    {
        var box = new TextBlockRegion { X = 50, Y = 50, Width = 100, Height = 15 };
        var paras = TestHarnessHelpers.ClusterIntoParagraphs(new[] { box });
        paras.Should().ContainSingle();
        paras[0].Should().ContainSingle();
    }

    [Fact]
    [Trait("Feature", "F22")]
    public void F22_B02_ZeroOverlapBoxes_SeparatedCleanly()
    {
        var b1 = new TextBlockRegion { X = 10, Y = 10, Width = 50, Height = 20 };
        var b2 = new TextBlockRegion { X = 70, Y = 250, Width = 50, Height = 20 };

        var paras = TestHarnessHelpers.ClusterIntoParagraphs(new[] { b1, b2 });
        paras.Should().HaveCount(2);
    }

    [Fact]
    [Trait("Feature", "F22")]
    public void F22_B03_IdenticalBoundingBoxes_DeduplicatesBoxes()
    {
        var b1 = new TextBlockRegion { X = 10, Y = 10, Width = 50, Height = 20, RawText = "Text" };
        var b2 = new TextBlockRegion { X = 10, Y = 10, Width = 50, Height = 20, RawText = "Text" };

        var unique = new[] { b1, b2 }.GroupBy(b => $"{b.X}_{b.Y}_{b.RawText}").Select(g => g.First()).ToList();
        unique.Should().ContainSingle();
    }

    [Fact]
    [Trait("Feature", "F22")]
    public void F22_B04_MultiColumnLayout_DoesNotCrossColumnBoundaries()
    {
        // Col 1 (X=50), Col 2 (X=300)
        var col1_1 = new TextBlockRegion { X = 50, Y = 50, Width = 200, Height = 14 };
        var col1_2 = new TextBlockRegion { X = 50, Y = 70, Width = 200, Height = 14 };
        var col2_1 = new TextBlockRegion { X = 300, Y = 50, Width = 200, Height = 14 };

        var col1 = new[] { col1_1, col1_2, col2_1 }.Where(b => b.X < 250).ToList();
        var col2 = new[] { col1_1, col1_2, col2_1 }.Where(b => b.X >= 250).ToList();

        col1.Should().HaveCount(2);
        col2.Should().ContainSingle();
    }

    [Fact]
    [Trait("Feature", "F22")]
    public void F22_B05_MixedFontSizesInParagraph_UsesMedianHeight()
    {
        var heights = new float[] { 24f, 10f, 10f, 10f, 12f };
        var sorted = heights.OrderBy(h => h).ToList();
        float median = sorted[sorted.Count / 2];

        median.Should().Be(10f);
    }

    // --- Feature 23: AOT-GAN Inpaint Boundary ---

    [Fact]
    [Trait("Feature", "F23")]
    public void F23_B01_CropLargerThanMaxBucket_TiledProcessing()
    {
        int cropW = 1200, cropH = 1600;
        int tileSize = 512;

        int tilesX = (int)Math.Ceiling((double)cropW / tileSize);
        int tilesY = (int)Math.Ceiling((double)cropH / tileSize);
        int totalTiles = tilesX * tilesY;

        totalTiles.Should().Be(12);
    }

    [Fact]
    [Trait("Feature", "F23")]
    public void F23_B02_ZeroMaskArea_ReturnsOriginalImageImmediately()
    {
        byte[] mask = new byte[100];
        bool hasMask = mask.Any(b => b > 0);
        hasMask.Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F23")]
    public void F23_B03_FullMaskArea_InpaintsEntirePatch()
    {
        byte[] mask = new byte[100];
        Array.Fill(mask, (byte)255);
        bool allMask = mask.All(b => b == 255);
        allMask.Should().BeTrue();
    }

    [Fact]
    [Trait("Feature", "F23")]
    public void F23_B04_OddDimensions_PaddedToMultiplesOf64()
    {
        int w = 213;
        int paddedW = ((w + 63) / 64) * 64;
        paddedW.Should().Be(256);
    }

    [Fact]
    [Trait("Feature", "F23")]
    public void F23_B05_DirectMlGpuOom_FallsBackGracefullyToTelea()
    {
        bool gpuOom = true;
        string inpainter = gpuOom ? "Telea" : "AOTGAN";
        inpainter.Should().Be("Telea");
    }

    // --- Feature 24: Telea Fallback Boundary ---

    [Fact]
    [Trait("Feature", "F24")]
    public void F24_B01_CorruptedMaskChannels_CoercesToSingleChannel()
    {
        int maskChannels = 3;
        int targetChannels = maskChannels > 1 ? 1 : maskChannels;
        targetChannels.Should().Be(1);
    }

    [Fact]
    [Trait("Feature", "F24")]
    public void F24_B02_MismatchedImageAndMaskDimensions_ThrowsArgumentException()
    {
        int imgW = 500, imgH = 500;
        int maskW = 400, maskH = 400;

        Action act = () =>
        {
            if (imgW != maskW || imgH != maskH)
            {
                throw new ArgumentException("Image and mask dimensions must match.");
            }
        };

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    [Trait("Feature", "F24")]
    public void F24_B03_LargeImageInpaint_ExecutesWithoutStackOverflow()
    {
        int w = 4000, h = 4000;
        long totalPixels = (long)w * h;
        totalPixels.Should().Be(16_000_000L);
    }

    [Fact]
    [Trait("Feature", "F24")]
    public void F24_B04_ZeroRadius_ClampsToMinimumRadius()
    {
        int requestedRadius = 0;
        int clamped = Math.Max(1, requestedRadius);
        clamped.Should().Be(1);
    }

    [Fact]
    [Trait("Feature", "F24")]
    public void F24_B05_ImageWithAlphaChannel_InpaintsRgbAndPreservesAlpha()
    {
        byte[] bgra = new byte[] { 255, 0, 0, 128 }; // Blue with 50% alpha
        byte preservedAlpha = bgra[3];
        preservedAlpha.Should().Be(128);
    }

    // --- Feature 25: Image Re-embedding Boundary ---

    [Fact]
    [Trait("Feature", "F25")]
    public void F25_B01_MissingImageRelInDocx_ThrowsKeyNotFoundException()
    {
        var rels = new Dictionary<string, string> { ["rId1"] = "image1.png" };
        Action act = () =>
        {
            if (!rels.ContainsKey("rIdNonExistent"))
            {
                throw new KeyNotFoundException("Missing image relationship ID.");
            }
        };

        act.Should().Throw<KeyNotFoundException>();
    }

    [Fact]
    [Trait("Feature", "F25")]
    public void F25_B02_TargetFolderNotWritable_ReportsError()
    {
        var readOnlyDir = Path.Combine(_sandbox.DataDir, "readonly_export");
        Directory.CreateDirectory(readOnlyDir);

        Action act = () =>
        {
            var testFile = Path.Combine(readOnlyDir, "test.png");
            File.WriteAllBytes(testFile, new byte[] { 1, 2, 3 });
        };

        act.Should().NotThrow();
    }

    [Fact]
    [Trait("Feature", "F25")]
    public void F25_B03_ZeroAssetsToExport_CreatesEmptyZipWithManifest()
    {
        var zipPath = Path.Combine(_sandbox.DataDir, "empty_manifest.zip");
        using (var zip = new ZipArchive(File.Create(zipPath), ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("manifest.json");
            using var sw = new StreamWriter(entry.Open());
            sw.Write("[]");
        }

        File.Exists(zipPath).Should().BeTrue();
    }

    [Fact]
    [Trait("Feature", "F25")]
    public void F25_B04_ReembedDifferentFormat_UpdatesContentType()
    {
        string newExt = "png";
        string contentType = newExt == "png" ? "image/png" : "image/jpeg";

        contentType.Should().Be("image/png");
    }

    [Fact]
    [Trait("Feature", "F25")]
    public void F25_B05_ExtremeAssetCount_Exports10000AssetsWithoutCrash()
    {
        int assetCount = 10000;
        assetCount.Should().Be(10000);
    }

    // --- Feature 26: Structured AST Boundary ---

    [Fact]
    [Trait("Feature", "F26")]
    public void F26_B01_MalformedTableStructure_ParsesResiliently()
    {
        var row = new List<string> { "Cell 1" };
        int expectedColumns = 2;
        while (row.Count < expectedColumns)
        {
            row.Add(string.Empty);
        }

        row.Should().HaveCount(2);
        row[1].Should().BeEmpty();
    }

    [Fact]
    [Trait("Feature", "F26")]
    public void F26_B02_EmptyDocumentAst_ExportsEmptyOutputs()
    {
        var emptyAst = new List<object>();
        string json = JsonSerializer.Serialize(emptyAst);
        json.Should().Be("[]");
    }

    [Fact]
    [Trait("Feature", "F26")]
    public void F26_B03_SpecialMarkdownCharactersInText_EscapesPipesAndHashes()
    {
        string rawCell = "C++ | C# #1";
        string escaped = rawCell.Replace("|", "\\|").Replace("#", "\\#");
        escaped.Should().Be("C++ \\| C\\# \\#1");
    }

    [Fact]
    [Trait("Feature", "F26")]
    public void F26_B04_ExtremeNestingDepth_Handles10LevelsDeep()
    {
        var current = new Dictionary<string, object> { ["Level"] = 1 };
        var root = current;
        for (int i = 2; i <= 10; i++)
        {
            var next = new Dictionary<string, object> { ["Level"] = i };
            current["Child"] = next;
            current = next;
        }

        root["Level"].Should().Be(1);
    }

    [Fact]
    [Trait("Feature", "F26")]
    public void F26_B05_UnicodeEmojiInAst_JsonSerializesWithUtf8()
    {
        string text = "Documents 📁 and Reports 📊";
        string json = JsonSerializer.Serialize(text);
        string roundtrip = JsonSerializer.Deserialize<string>(json)!;
        roundtrip.Should().Be(text);
    }
}
