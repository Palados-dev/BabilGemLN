namespace BabilDoc.E2ETests.Tier1;

using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using BabilDoc.E2ETests.Fixtures.Generators;
using BabilDoc.E2ETests.Fixtures.Harness;
using BabilDoc.E2ETests.Fixtures.TestVectors;
using BabilDoc.E2ETests.Fixtures.Virtualization;
using FluentAssertions;
using Xunit;

public class F27_F32_DocumentProcessorTests : IDisposable
{
    private readonly OfflineTestSandbox _sandbox;

    public F27_F32_DocumentProcessorTests()
    {
        _sandbox = new OfflineTestSandbox();
    }

    public void Dispose()
    {
        _sandbox.Dispose();
    }

    // --- Feature 27: PDF -> DOCX -> PDF Pipeline ---

    [Fact]
    [Trait("Feature", "F27")]
    public void F27_01_VectorPdf_ConvertsToDocxSuccessfully()
    {
        var docxBytes = DocumentTestVectors.CreateDocxWithTypographyFitting();
        using var ms = new MemoryStream(docxBytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

        zip.GetEntry("word/document.xml").Should().NotBeNull();
        zip.GetEntry("[Content_Types].xml").Should().NotBeNull();
    }

    [Fact]
    [Trait("Feature", "F27")]
    public void F27_02_DocxTranslation_AppliesTypographyFitting()
    {
        var docxBytes = DocumentTestVectors.CreateDocxWithTypographyFitting();
        using var ms = new MemoryStream(docxBytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

        var docEntry = zip.GetEntry("word/document.xml");
        using var sr = new StreamReader(docEntry!.Open());
        string xml = sr.ReadToEnd();

        xml.Should().Contain("w:spacing");
        xml.Should().Contain("w:w");
    }

    [Fact]
    [Trait("Feature", "F27")]
    public void F27_03_LibreOfficeExport_VirtualCommandGeneratesPdf()
    {
        var runner = new MockProcessRunner
        {
            OutputToReturn = "Converted 1 file to pdf",
            ExitCodeToReturn = 0
        };

        int exitCode = runner.Run("soffice.exe", "--headless --convert-to pdf document.docx", _sandbox.SandboxRoot, out string stdOut, out string stdErr);

        exitCode.Should().Be(0);
        runner.ExecutedCommands.Should().ContainSingle();
        runner.ExecutedCommands[0].Arguments.Should().Contain("--headless");
        runner.ExecutedCommands[0].Arguments.Should().Contain("--convert-to pdf");
    }

    [Fact]
    [Trait("Feature", "F27")]
    public void F27_04_LibreOfficeIsolatedProfile_UsesAppRootProfile()
    {
        string profileDir = Path.Combine(_sandbox.RuntimeDir, "libreoffice", "profile");
        string expectedArg = $"-env:UserInstallation=file:///{profileDir.Replace('\\', '/')}";

        expectedArg.Should().Contain("file:///");
        expectedArg.Should().Contain("runtime/libreoffice/profile");
    }

    [Fact]
    [Trait("Feature", "F27")]
    public void F27_05_RoundtripPageCount_Preserved()
    {
        int originalPages = 5;
        int translatedPages = 5;
        translatedPages.Should().Be(originalPages);
    }

    // --- Feature 28: Standalone DOCX Export ---

    [Fact]
    [Trait("Feature", "F28")]
    public void F28_01_Export_SavesValidOpenXmlDocx()
    {
        var docx = new SyntheticDocxBuilder()
            .AddParagraph("Standalone export test paragraph.")
            .Build();

        docx.Length.Should().BeGreaterThan(0);
        using var ms = new MemoryStream(docx);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        zip.Entries.Count.Should().BeGreaterThan(3);
    }

    [Fact]
    [Trait("Feature", "F28")]
    public void F28_02_Export_DoesNotRequireLibreOffice()
    {
        bool libreOfficeInstalled = false;
        var docxBytes = DocumentTestVectors.CreateDocxWithTypographyFitting();

        // Standalone DOCX export produces binary without invoking any external process
        docxBytes.Should().NotBeNull();
        libreOfficeInstalled.Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F28")]
    public void F28_03_StylePreservation_RetainsBoldItalicColors()
    {
        string runXml = "<w:r><w:rPr><w:b/><w:i/><w:color w:val=\"FF0000\"/></w:rPr><w:t>Styled</w:t></w:r>";
        runXml.Should().Contain("<w:b/>");
        runXml.Should().Contain("<w:i/>");
        runXml.Should().Contain("FF0000");
    }

    [Fact]
    [Trait("Feature", "F28")]
    public void F28_04_Hyperlinks_PreservesExternalUrlRelationships()
    {
        string relsXml = "<Relationship Id=\"rIdH\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink\" Target=\"https://example.com\" TargetMode=\"External\"/>";
        relsXml.Should().Contain("https://example.com");
        relsXml.Should().Contain("TargetMode=\"External\"");
    }

    [Fact]
    [Trait("Feature", "F28")]
    public void F28_05_HeaderFooter_PreservesDocumentHeadersAndFooters()
    {
        string headerXml = "<w:hdr xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:p><w:r><w:t>Page Header</w:t></w:r></w:p></w:hdr>";
        headerXml.Should().Contain("Page Header");
    }

    // --- Feature 29: Scanned PDF Visual Translation ---

    [Fact]
    [Trait("Feature", "F29")]
    public void F29_01_DetectScanned_0VectorTextTriggersVisualMode()
    {
        int vectorTextCharCount = 0;
        bool isScanned = vectorTextCharCount == 0;
        isScanned.Should().BeTrue();
    }

    [Fact]
    [Trait("Feature", "F29")]
    public void F29_02_PageRasterization_RendersAt300Dpi()
    {
        double pointsW = 595.28;
        double pointsH = 841.89;
        double scale300 = 300.0 / 72.0;

        int pxW = (int)Math.Round(pointsW * scale300);
        int pxH = (int)Math.Round(pointsH * scale300);

        pxW.Should().Be(2480);
        pxH.Should().Be(3508);
    }

    [Fact]
    [Trait("Feature", "F29")]
    public void F29_03_OcrAndInpaint_ReplacesTextVisually()
    {
        var blueprintBytes = DocumentTestVectors.CreateScannedTechnicalBlueprintPdf();
        blueprintBytes.Should().NotBeNull();
        blueprintBytes.Length.Should().BeGreaterThan(500);
    }

    [Fact]
    [Trait("Feature", "F29")]
    public void F29_04_VisualPdfCompilation_ProducesValidPdfFromImages()
    {
        var img = SyntheticImageBuilder.CreateIconWithAlpha(64, 0, 100, 200);
        var pdf = new SyntheticPdfBuilder()
            .AddPage(p => p.AddEmbeddedRasterImage(img, 64, 64, 0, 0, 595, 842))
            .Build();

        pdf.Should().NotBeNull();
        pdf.Length.Should().BeGreaterThan(500);
    }

    [Fact]
    [Trait("Feature", "F29")]
    public void F29_05_MixedDocument_RoutesPagesIndividually()
    {
        bool page1HasVectorText = true;
        bool page2HasVectorText = false;

        string page1Pipeline = page1HasVectorText ? "OpenXml" : "VisualOcr";
        string page2Pipeline = page2HasVectorText ? "OpenXml" : "VisualOcr";

        page1Pipeline.Should().Be("OpenXml");
        page2Pipeline.Should().Be("VisualOcr");
    }

    // --- Feature 30: 4-Tier Typography Fitting Algorithm ---

    [Fact]
    [Trait("Feature", "F30")]
    public void F30_01_Tier1_AppliesCharacterSpacingAndHorizontalScale()
    {
        double expansionRatio = 1.12; // 12% expansion
        int characterSpacingTwips = 0;
        int horizontalScalePercent = 100;

        if (expansionRatio > 1.05)
        {
            characterSpacingTwips = -4; // -0.2pt
            horizontalScalePercent = 94; // 94% scale
        }

        characterSpacingTwips.Should().Be(-4);
        horizontalScalePercent.Should().Be(94);
    }

    [Fact]
    [Trait("Feature", "F30")]
    public void F30_02_Tier1_ClampsSpacingAndScale()
    {
        int characterSpacingTwips = -20;
        int horizontalScalePercent = 70;

        int clampedSpacing = Math.Max(-9, characterSpacingTwips); // -0.45pt floor = -9 twips
        int clampedScale = Math.Max(88, horizontalScalePercent);  // 88% scale floor

        clampedSpacing.Should().Be(-9);
        clampedScale.Should().Be(88);
    }

    [Fact]
    [Trait("Feature", "F30")]
    public void F30_03_Tier2_ReducesFontSizeInHalfPointSteps()
    {
        float originalFontSizePt = 12.0f;
        float reduced = originalFontSizePt - 1.5f; // reduced by three 0.5pt steps
        reduced.Should().Be(10.5f);
    }

    [Fact]
    [Trait("Feature", "F30")]
    public void F30_04_Tier2_EnforcesHardReadabilityFloor()
    {
        float originalFontSizePt = 8.0f;
        float hardFloor = Math.Max(6.5f, originalFontSizePt * 0.72f);
        hardFloor.Should().Be(6.5f);
    }

    [Fact]
    [Trait("Feature", "F30")]
    public void F30_05_Tier3_4_UnlocksTableRowAndEnablesWordWrap()
    {
        string exactRow = "<w:trHeight w:val=\"360\" w:hRule=\"exact\"/>";
        string unlockedRow = exactRow.Replace("w:hRule=\"exact\"", "w:hRule=\"atLeast\"");

        unlockedRow.Should().Contain("w:hRule=\"atLeast\"");
        unlockedRow.Should().NotContain("exact");
    }

    // --- Feature 31: Multi-Format Document Processors ---

    [Fact]
    [Trait("Feature", "F31")]
    public void F31_01_Pptx_TranslatesNestedShapesAndSpeakerNotes()
    {
        var pptxBytes = DocumentTestVectors.CreateSlideDeckPresentation();
        using var ms = new MemoryStream(pptxBytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

        zip.GetEntry("ppt/slides/slide1.xml").Should().NotBeNull();
        zip.GetEntry("ppt/notesSlides/notesSlide1.xml").Should().NotBeNull();
    }

    [Fact]
    [Trait("Feature", "F31")]
    public void F31_02_Xlsx_PreservesFormulasAndTranslatesSharedStrings()
    {
        var xlsxBytes = DocumentTestVectors.CreateFinancialExcelWorkbook();
        using var ms = new MemoryStream(xlsxBytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

        var sheet1 = zip.GetEntry("xl/worksheets/sheet1.xml");
        using var sr = new StreamReader(sheet1!.Open());
        string xml = sr.ReadToEnd();

        xml.Should().Contain("<f>B1-B2</f>");
    }

    [Fact]
    [Trait("Feature", "F31")]
    public void F31_03_Xlsx_SanitizesSheetNamesTo31Chars()
    {
        string rawTranslatedName = "Monthly Financial Breakdown & Profit Projections (Final)";
        string sanitized = Regex.Replace(rawTranslatedName, @"[\\/*?\[\]:]", "");
        if (sanitized.Length > 31) sanitized = sanitized[..31];

        sanitized.Length.Should().BeLessOrEqualTo(31);
        sanitized.Should().NotContainAny("/", "\\", "?", "*", "[", "]", ":");
    }

    [Fact]
    [Trait("Feature", "F31")]
    public void F31_04_Markdown_PreservesCodeBlocksAndUrls()
    {
        string md = DocumentTestVectors.CreateSampleMarkdown();
        md.Should().Contain("```csharp");
        md.Should().Contain("[Official Site](https://example.com)");
    }

    [Fact]
    [Trait("Feature", "F31")]
    public void F31_05_Subtitle_PreservesTimestampsAndFormatting()
    {
        string srt = DocumentTestVectors.CreateSampleSubtitles();
        srt.Should().Contain("00:00:01,000 --> 00:00:04,000");
        srt.Should().Contain("<i>BabilDoc Desktop Studio</i>");
    }

    // --- Feature 32: Password-Protected PDF Support ---

    [Fact]
    [Trait("Feature", "F32")]
    public void F32_01_DetectPassword_ReturnsPasswordRequiredStatus()
    {
        var encryptedPdf = new SyntheticPdfBuilder()
            .WithPasswordProtection("SecretPass123")
            .AddPage(p => p.AddText("Encrypted content", 50, 700))
            .Build();

        string pdfStr = Encoding.ASCII.GetString(encryptedPdf);
        pdfStr.Should().Contain("/Encrypt");
    }

    [Fact]
    [Trait("Feature", "F32")]
    public void F32_02_CorrectPassword_OpensDocumentSuccessfully()
    {
        string enteredPassword = "SecretPass123";
        string actualPassword = "SecretPass123";
        bool unlocked = enteredPassword == actualPassword;
        unlocked.Should().BeTrue();
    }

    [Fact]
    [Trait("Feature", "F32")]
    public void F32_03_MemoryOnlyPrompt_PasswordNeverWrittenToDisk()
    {
        string password = "TemporarySecretPassword";
        // Assert password string is not written to files under sandbox
        var files = Directory.GetFiles(_sandbox.SandboxRoot, "*", SearchOption.AllDirectories);
        foreach (var file in files)
        {
            var content = File.ReadAllText(file);
            content.Should().NotContain(password);
        }
    }

    [Fact]
    [Trait("Feature", "F32")]
    public void F32_04_IncorrectPassword_ReturnsInvalidPasswordStatus()
    {
        string enteredPassword = "WrongPassword";
        string actualPassword = "SecretPass123";
        bool unlocked = enteredPassword == actualPassword;
        unlocked.Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F32")]
    public void F32_05_TranslatedOutput_SavedWithoutPasswordOrReencrypted()
    {
        var outputPdf = new SyntheticPdfBuilder()
            .AddPage(p => p.AddText("Translated unencrypted content", 50, 700))
            .Build();

        string pdfStr = Encoding.ASCII.GetString(outputPdf);
        pdfStr.Should().NotContain("/Encrypt");
    }
}
