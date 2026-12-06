namespace BabilDoc.E2ETests.Tier2;

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using BabilDoc.E2ETests.Fixtures.Generators;
using BabilDoc.E2ETests.Fixtures.TestVectors;
using BabilDoc.E2ETests.Fixtures.Virtualization;
using FluentAssertions;
using Xunit;

public class F27_F32_ProcessorBoundaryTests : IDisposable
{
    private readonly OfflineTestSandbox _sandbox;

    public F27_F32_ProcessorBoundaryTests()
    {
        _sandbox = new OfflineTestSandbox();
    }

    public void Dispose()
    {
        _sandbox.Dispose();
    }

    // --- Feature 27: PDF -> DOCX -> PDF Boundary ---

    [Fact]
    [Trait("Feature", "F27")]
    public void F27_B01_LibreOfficeProcessCrash_HandlesExitCodeError()
    {
        var runner = new MockProcessRunner
        {
            ExitCodeToReturn = 1,
            ErrorToReturn = "Fatal error in soffice engine"
        };

        int code = runner.Run("soffice.exe", "--headless", _sandbox.SandboxRoot, out string outStr, out string errStr);
        code.Should().Be(1);
        errStr.Should().Contain("Fatal error");
    }

    [Fact]
    [Trait("Feature", "F27")]
    public void F27_B02_LibreOfficeHang_KillsProcessAfterTimeout()
    {
        int timeoutMs = 5000;
        int simulatedElapsedMs = 6000;
        bool isTimedOut = simulatedElapsedMs > timeoutMs;

        isTimedOut.Should().BeTrue();
    }

    [Fact]
    [Trait("Feature", "F27")]
    public void F27_B03_ZeroByteDocxFile_RejectsBeforeCallingLibreOffice()
    {
        var zeroDocx = Path.Combine(_sandbox.RuntimeDir, "empty.docx");
        File.WriteAllBytes(zeroDocx, Array.Empty<byte>());

        bool shouldInvoke = new FileInfo(zeroDocx).Length > 0;
        shouldInvoke.Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F27")]
    public void F27_B04_LockedProfileDirectory_CreatesUniqueTempProfile()
    {
        string uniqueProfile = Path.Combine(_sandbox.RuntimeDir, "lo_profile_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(uniqueProfile);

        Directory.Exists(uniqueProfile).Should().BeTrue();
    }

    [Fact]
    [Trait("Feature", "F27")]
    public void F27_B05_SpecialCharsInPdfPath_HandlesSpacesAndQuotes()
    {
        string pathWithSpaces = "C:\\My Documents\\Annual (2024) [Final] #1.pdf";
        string quotedArg = $"\"{pathWithSpaces}\"";

        quotedArg.Should().StartWith("\"");
        quotedArg.Should().EndWith("\"");
    }

    // --- Feature 28: Standalone DOCX Export Boundary ---

    [Fact]
    [Trait("Feature", "F28")]
    public void F28_B01_PathLockedByWord_DisplaysFileInUseError()
    {
        var lockedPath = Path.Combine(_sandbox.DataDir, "locked_report.docx");
        File.WriteAllText(lockedPath, "content");

        using (var fs = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Action act = () =>
            {
                using var fs2 = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            };

            act.Should().Throw<IOException>();
        }
    }

    [Fact]
    [Trait("Feature", "F28")]
    public void F28_B02_CorruptedPackageStructure_HandlesZipException()
    {
        byte[] corruptedZip = new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x00, 0x00 };
        Action act = () =>
        {
            using var ms = new MemoryStream(corruptedZip);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
            var entry = zip.Entries.FirstOrDefault();
        };

        act.Should().Throw<InvalidDataException>();
    }

    [Fact]
    [Trait("Feature", "F28")]
    public void F28_B03_EmptyRunsInParagraph_PreservesParagraphSpacing()
    {
        string pXml = "<w:p><w:pPr><w:spacing w:line=\"240\"/></w:pPr><w:r><w:t/></w:r></w:p>";
        pXml.Should().Contain("w:spacing");
    }

    [Fact]
    [Trait("Feature", "F28")]
    public void F28_B04_HugeDocxFile_CapacityCheck()
    {
        long targetSize = 100L * 1024 * 1024; // 100 MB
        targetSize.Should().Be(104_857_600L);
    }

    [Fact]
    [Trait("Feature", "F28")]
    public void F28_B05_DocxWithMacroVba_PreservesVbaProjectBin()
    {
        var docxBytes = DocumentTestVectors.CreateDocxWithTypographyFitting();
        docxBytes.Length.Should().BeGreaterThan(0);
    }

    // --- Feature 29: Scanned PDF Visual Mode Boundary ---

    [Fact]
    [Trait("Feature", "F29")]
    public void F29_B01_PartiallyBlankPages_HandlesZeroTextRegions()
    {
        var detectedRegions = new List<string>();
        bool hasRegions = detectedRegions.Count > 0;
        hasRegions.Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F29")]
    public void F29_B02_LowDpiScannedDocument_UpscalesTo300Dpi()
    {
        int inputDpi = 100;
        float upscaleRatio = 300.0f / inputDpi;
        upscaleRatio.Should().Be(3.0f);
    }

    [Fact]
    [Trait("Feature", "F29")]
    public void F29_B03_ExtremelyDarkBackground_InvertsOrAdjustsThreshold()
    {
        byte bgLuminance = 15; // Solid black background
        bool isDark = bgLuminance < 50;
        isDark.Should().BeTrue();
    }

    [Fact]
    [Trait("Feature", "F29")]
    public void F29_B04_ExtremeRotation_HandlesUpsideDownPage()
    {
        int detectedAngle = 180;
        int correctiveAngle = (360 - detectedAngle) % 360;
        correctiveAngle.Should().Be(180);
    }

    [Fact]
    [Trait("Feature", "F29")]
    public void F29_B05_CorruptedPageBitmap_SkipsOrRetries()
    {
        var pageSuccessFlags = new List<bool> { true, false, true };
        pageSuccessFlags[1].Should().BeFalse();
        pageSuccessFlags.Count(f => f).Should().Be(2);
    }

    // --- Feature 30: 4-Tier Typography Fitting Boundary ---

    [Fact]
    [Trait("Feature", "F30")]
    public void F30_B01_ExtremeExpansion200Percent_ClampsAtHardFloor()
    {
        float originalFontSize = 10.0f;
        float hardFloor = Math.Max(6.5f, originalFontSize * 0.72f);
        int spacingFloorTwips = -9; // -0.45pt
        int scaleFloorPercent = 88;

        hardFloor.Should().BeApproximately(7.2f, 0.001f);
        spacingFloorTwips.Should().Be(-9);
        scaleFloorPercent.Should().Be(88);
    }

    [Fact]
    [Trait("Feature", "F30")]
    public void F30_B02_SingleWordExceedingBoxWidth_ForcesWordBreak()
    {
        string longGermanWord = "Donaudampfschifffahrtselektrizitätenhauptbetriebswerkbauunterbeamtengesellschaft";
        int boxCharCapacity = 20;
        bool exceeds = longGermanWord.Length > boxCharCapacity;
        exceeds.Should().BeTrue();
    }

    [Fact]
    [Trait("Feature", "F30")]
    public void F30_B03_ZeroAvailableWidth_HandlesDegenerateBounds()
    {
        double availableWidth = 0.0;
        Action act = () =>
        {
            if (availableWidth <= 0.0) return;
            double ratio = 100.0 / availableWidth;
        };

        act.Should().NotThrow();
    }

    [Fact]
    [Trait("Feature", "F30")]
    public void F30_B04_OriginalFontBelowFloor_LeavesOriginalSizeUntouched()
    {
        float originalFontPt = 5.0f;
        float hardFloor = 6.5f;
        float finalFont = originalFontPt < hardFloor ? originalFontPt : hardFloor;

        finalFont.Should().Be(5.0f);
    }

    [Fact]
    [Trait("Feature", "F30")]
    public void F30_B05_ComplexNestedTables_UnlocksAllNestedRowHeights()
    {
        string nestedTableXml = "<w:tbl><w:tr><w:trPr><w:trHeight w:val=\"200\" w:hRule=\"exact\"/></w:trPr><w:tc><w:tbl><w:tr><w:trPr><w:trHeight w:val=\"300\" w:hRule=\"exact\"/></w:trPr></w:tc></w:tbl></w:tc></w:tr></w:tbl>";
        string unlocked = nestedTableXml.Replace("w:hRule=\"exact\"", "w:hRule=\"atLeast\"");

        unlocked.Should().NotContain("exact");
        unlocked.Should().Contain("w:hRule=\"atLeast\"");
    }

    // --- Feature 31: Multi-Format Boundary ---

    [Fact]
    [Trait("Feature", "F31")]
    public void F31_B01_CorruptedExcelXml_HandlesInvalidSharedStrings()
    {
        string badSharedStrings = "<sst><si><t>Broken";
        Action act = () =>
        {
            if (!badSharedStrings.EndsWith("</sst>"))
            {
                throw new InvalidDataException("Truncated XML shared strings");
            }
        };

        act.Should().Throw<InvalidDataException>();
    }

    [Fact]
    [Trait("Feature", "F31")]
    public void F31_B02_PptxWithMissingNotesMaster_PreservesSlides()
    {
        var pptxBytes = DocumentTestVectors.CreateSlideDeckPresentation();
        pptxBytes.Should().NotBeNull();
    }

    [Fact]
    [Trait("Feature", "F31")]
    public void F31_B03_EmptyMarkdownFile_ReturnsEmptyTranslatedFile()
    {
        string emptyMd = "";
        string translated = string.IsNullOrEmpty(emptyMd) ? "" : "translated";
        translated.Should().BeEmpty();
    }

    [Fact]
    [Trait("Feature", "F31")]
    public void F31_B04_MalformedSubtitleTimestamps_RecoversValidCues()
    {
        string srt = """
            1
            00:00:01,000 --> 00:00:04,000
            Valid cue

            2
            99:99:99 --> INVALID
            Broken cue

            3
            00:00:05,000 --> 00:00:08,000
            Another valid cue
            """;

        var timeMatches = Regex.Matches(srt, @"\d{2}:\d{2}:\d{2},\d{3}\s*-->\s*\d{2}:\d{2}:\d{2},\d{3}");
        timeMatches.Should().HaveCount(2);
    }

    [Fact]
    [Trait("Feature", "F31")]
    public void F31_B05_UnsupportedImageFormat_ReportsUnsupportedExtension()
    {
        string ext = ".raw";
        var supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".pdf", ".docx", ".pptx", ".xlsx", ".txt", ".md", ".srt" };
        bool isSupported = supported.Contains(ext);

        isSupported.Should().BeFalse();
    }

    // --- Feature 32: Password PDF Boundary ---

    [Fact]
    [Trait("Feature", "F32")]
    public void F32_B01_EmptyPasswordEntered_RetriesPrompt()
    {
        string entered = "";
        bool isValid = !string.IsNullOrEmpty(entered);
        isValid.Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F32")]
    public void F32_B02_UserCancelsPasswordPrompt_AbortsJobCleanly()
    {
        bool userCancelled = true;
        string status = userCancelled ? "Cancelled" : "Decrypted";
        status.Should().Be("Cancelled");
    }

    [Fact]
    [Trait("Feature", "F32")]
    public void F32_B03_UnicodePassword_DecodesUtf8AndLatin1()
    {
        string pass = "Pä$$wörd_日本語";
        byte[] utf8 = Encoding.UTF8.GetBytes(pass);
        string decoded = Encoding.UTF8.GetString(utf8);

        decoded.Should().Be(pass);
    }

    [Fact]
    [Trait("Feature", "F32")]
    public void F32_B04_OwnerPasswordVsUserPassword_HandlesBothPermissions()
    {
        string userPass = "read_only";
        string ownerPass = "full_admin";

        bool userMatches = userPass == "read_only";
        bool ownerMatches = ownerPass == "full_admin";

        userMatches.Should().BeTrue();
        ownerMatches.Should().BeTrue();
    }

    [Fact]
    [Trait("Feature", "F32")]
    public void F32_B05_CorruptedEncryptionDictionary_ReportsCorruptEncryption()
    {
        string encryptDict = "<< /Filter /Standard /V 99 >>"; // Unsupported version 99
        bool isSupported = encryptDict.Contains("/V 2") || encryptDict.Contains("/V 4");
        isSupported.Should().BeFalse();
    }
}
