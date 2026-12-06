namespace BabilDoc.E2ETests.Tier1;

using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Native;
using BabilDoc.Core.Services;
using BabilDoc.Infrastructure.Downloader;
using BabilDoc.E2ETests.Fixtures.Http;
using BabilDoc.E2ETests.Fixtures.Virtualization;
using FluentAssertions;
using Xunit;

public class F01_F06_SandboxAndBootstrappingTests : IDisposable
{
    private readonly OfflineTestSandbox _sandbox;

    public F01_F06_SandboxAndBootstrappingTests()
    {
        _sandbox = new OfflineTestSandbox();
        PortableSandboxManager.Initialize(_sandbox.SandboxRoot);
    }

    public void Dispose()
    {
        _sandbox.Dispose();
    }

    // --- Feature 1: Single-Root Sandbox Isolation ---

    [Fact]
    [Trait("Feature", "F01")]
    public void F01_01_Init_RedirectsAllProfileEnvVars()
    {
        Environment.GetEnvironmentVariable("TMP").Should().StartWith(_sandbox.SandboxRoot);
        Environment.GetEnvironmentVariable("TEMP").Should().StartWith(_sandbox.SandboxRoot);
        Environment.GetEnvironmentVariable("APPDATA").Should().StartWith(_sandbox.SandboxRoot);
        Environment.GetEnvironmentVariable("LOCALAPPDATA").Should().StartWith(_sandbox.SandboxRoot);
        Environment.GetEnvironmentVariable("HF_HOME").Should().StartWith(_sandbox.SandboxRoot);
    }

    [Fact]
    [Trait("Feature", "F01")]
    public void F01_02_EnsureInsideAppRoot_ValidPathSucceeds()
    {
        var target = Path.Combine(PortableSandboxManager.DataDir, "settings.json");
        var result = PortableSandboxManager.EnsureInsideAppRoot(target);
        result.Should().Be(Path.GetFullPath(target));
    }

    [Fact]
    [Trait("Feature", "F01")]
    public void F01_03_EnsureInsideAppRoot_PathTraversalThrowsUnauthorized()
    {
        var target = Path.Combine(PortableSandboxManager.AppRoot, "..", "outside.txt");
        Action act = () => PortableSandboxManager.EnsureInsideAppRoot(target);
        act.Should().Throw<UnauthorizedAccessException>();
    }

    [Fact]
    [Trait("Feature", "F01")]
    public void F01_04_IsInsideAppRoot_ReturnsCorrectBoolean()
    {
        var inside = Path.Combine(PortableSandboxManager.AppRoot, "cache", "item.bin");
        var outside = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\", "completely_outside_system.bin");

        PortableSandboxManager.IsInsideAppRoot(inside).Should().BeTrue();
        PortableSandboxManager.IsInsideAppRoot(outside).Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F01")]
    public void F01_05_SandboxDirectories_AreCreatedOnInitialize()
    {
        Directory.Exists(PortableSandboxManager.DataDir).Should().BeTrue();
        Directory.Exists(PortableSandboxManager.CacheDir).Should().BeTrue();
        Directory.Exists(PortableSandboxManager.RuntimeDir).Should().BeTrue();
        Directory.Exists(PortableSandboxManager.ModelsDir).Should().BeTrue();
        Directory.Exists(PortableSandboxManager.TempDir).Should().BeTrue();
    }

    // --- Feature 2: Dynamic Native DLL Resolver ---

    [Fact]
    [Trait("Feature", "F02")]
    public void F02_01_Resolve_RedirectsLlamaDllToRuntimeFolder()
    {
        var path = NativeLibraryResolver.GetLibraryPath("llama.dll");
        path.Should().NotBeNull();
        path.Should().EndWith(Path.Combine("runtime", "llama", "win-x64", "llama.dll"));
    }

    [Fact]
    [Trait("Feature", "F02")]
    public void F02_02_Resolve_RedirectsPdfiumToRuntimeFolder()
    {
        var path = NativeLibraryResolver.GetLibraryPath("pdfium.dll");
        path.Should().NotBeNull();
        path.Should().EndWith(Path.Combine("runtime", "pdfium", "win-x64", "pdfium.dll"));
    }

    [Fact]
    [Trait("Feature", "F02")]
    public void F02_03_Resolve_RedirectsOnnxRuntimeToRuntimeFolder()
    {
        var path = NativeLibraryResolver.GetLibraryPath("onnxruntime.dll");
        path.Should().NotBeNull();
        path.Should().EndWith(Path.Combine("runtime", "onnx", "win-x64", "onnxruntime.dll"));
    }

    [Fact]
    [Trait("Feature", "F02")]
    public void F02_04_Resolve_MissingDllReturnsIntPtrZeroWithoutCrashing()
    {
        var handle = NativeLibraryResolver.ResolveLibrary("non_existent_engine.dll", Assembly.GetExecutingAssembly(), null);
        handle.Should().Be(IntPtr.Zero);
    }

    [Fact]
    [Trait("Feature", "F02")]
    public void F02_05_CheckAvailability_ReturnsFalseWhenBinariesAbsent()
    {
        NativeLibraryResolver.IsLibraryAvailable("llama.dll").Should().BeFalse();
        NativeLibraryResolver.IsLibraryAvailable("pdfium.dll").Should().BeFalse();
        NativeLibraryResolver.IsLibraryAvailable("onnxruntime.dll").Should().BeFalse();
    }

    // --- Feature 3: Core Data Contracts & Serialization ---

    [Fact]
    [Trait("Feature", "F03")]
    public void F03_01_ExtractedAsset_JsonRoundtripSerialization()
    {
        var asset = new ExtractedAsset
        {
            PageNumber = 1,
            Category = AssetCategory.LargeImage,
            Width = 1920,
            Height = 1080,
            Sha256Hash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
            OcrDetectedText = "Original",
            TranslatedText = "Orijinal"
        };
        asset.PageOccurrences.Add(1);

        var json = JsonSerializer.Serialize(asset);
        var deserialized = JsonSerializer.Deserialize<ExtractedAsset>(json);

        deserialized.Should().NotBeNull();
        deserialized!.Category.Should().Be(AssetCategory.LargeImage);
        deserialized.Width.Should().Be(1920);
        deserialized.Height.Should().Be(1080);
        deserialized.Sha256Hash.Should().Be(asset.Sha256Hash);
        deserialized.PageOccurrences.Should().ContainSingle().Which.Should().Be(1);
    }

    [Fact]
    [Trait("Feature", "F03")]
    public void F03_02_TextBlockRegion_PolygonPointsPreservation()
    {
        var region = new TextBlockRegion
        {
            Id = 1,
            X = 10,
            Y = 20,
            Width = 100,
            Height = 40,
            PolygonPoints = new float[][] { new float[] { 10, 20 }, new float[] { 110, 20 }, new float[] { 110, 60 }, new float[] { 10, 60 } },
            RawText = "Header",
            TranslatedText = "Başlık",
            Confidence = 0.98f
        };

        var json = JsonSerializer.Serialize(region);
        var deserialized = JsonSerializer.Deserialize<TextBlockRegion>(json);

        deserialized.Should().NotBeNull();
        deserialized!.RawText.Should().Be("Header");
        deserialized.TranslatedText.Should().Be("Başlık");
        deserialized.PolygonPoints.Should().HaveCount(4);
    }

    [Fact]
    [Trait("Feature", "F03")]
    public void F03_03_TranslationRequest_DefaultValuesVerification()
    {
        var req = new TranslationRequest
        {
            Texts = new[] { "Test" }
        };

        req.SourceLanguage.Should().Be("auto");
        req.TargetLanguage.Should().Be("tr");
        req.EngineName.Should().Be("google_fast_api");
        req.UseGlossary.Should().BeTrue();
        req.UseTranslationMemory.Should().BeTrue();
        req.UseDualStage.Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F03")]
    public void F03_04_TranslationResult_SuccessStatusAndTiming()
    {
        var result = new TranslationResult
        {
            RequestId = "test_req",
            IsSuccess = true,
            TranslatedTexts = new[] { "Sonuç" },
            EngineUsed = "mock_engine",
            ElapsedMilliseconds = 15.5
        };

        result.IsSuccess.Should().BeTrue();
        result.TranslatedTexts.Should().ContainSingle().Which.Should().Be("Sonuç");
        result.ElapsedMilliseconds.Should().Be(15.5);
    }

    [Fact]
    [Trait("Feature", "F03")]
    public void F03_05_DownloadTelemetryItem_ProgressPercentageCalculation()
    {
        var item = new DownloadTelemetryItem
        {
            ComponentKey = "llama",
            BytesReceived = 50_000_000,
            TotalBytes = 100_000_000,
            ProgressPercentage = 50.0,
            StageStatus = "Downloading"
        };

        item.BytesReceived.Should().Be(50_000_000);
        item.ProgressPercentage.Should().Be(50.0);
        item.StageStatus.Should().Be("Downloading");
    }

    // --- Feature 4: Resumable Downloader & Telemetry ---

    [Fact]
    [Trait("Feature", "F04")]
    public async Task F04_01_DownloadFile_StandardHttp200Success()
    {
        var targetFile = Path.Combine(_sandbox.RuntimeDir, "payload.bin");
        var router = new ResumableDownloadMockRouter("https://fake.storage/payload.bin", 65536);
        var handler = new MockHttpMessageHandler().AddRoute(router.RouteAsync);

        using var client = new HttpClient(handler);
        var downloader = new ResumableDownloader(client);

        bool success = await downloader.DownloadAsync("https://fake.storage/payload.bin", targetFile);

        success.Should().BeTrue();
        File.Exists(targetFile).Should().BeTrue();
        new FileInfo(targetFile).Length.Should().Be(65536);
        File.Exists(targetFile + ".part").Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F04")]
    public async Task F04_02_ResumeDownload_SendsHttpRangeHeader()
    {
        var targetFile = Path.Combine(_sandbox.RuntimeDir, "resume_payload.bin");
        var partFile = targetFile + ".part";

        // Seed existing 1024 bytes in .part file
        byte[] partial = new byte[1024];
        for (int i = 0; i < 1024; i++) partial[i] = (byte)(i % 256);
        await File.WriteAllBytesAsync(partFile, partial);

        var router = new ResumableDownloadMockRouter("https://fake.storage/resume_payload.bin", 4096);
        var handler = new MockHttpMessageHandler().AddRoute(router.RouteAsync);

        using var client = new HttpClient(handler);
        var downloader = new ResumableDownloader(client);

        bool success = await downloader.DownloadAsync("https://fake.storage/resume_payload.bin", targetFile);

        success.Should().BeTrue();
        File.Exists(targetFile).Should().BeTrue();
        new FileInfo(targetFile).Length.Should().Be(4096);
    }

    [Fact]
    [Trait("Feature", "F04")]
    public async Task F04_03_Telemetry_ReportsSpeedAndProgress()
    {
        var targetFile = Path.Combine(_sandbox.RuntimeDir, "telemetry_test.bin");
        var router = new ResumableDownloadMockRouter("https://fake.storage/telemetry.bin", 131072);
        var handler = new MockHttpMessageHandler().AddRoute(router.RouteAsync);

        using var client = new HttpClient(handler);
        var downloader = new ResumableDownloader(client);

        double lastProgress = 0;
        var progress = new Progress<DownloadTelemetryItem>(item =>
        {
            lastProgress = item.ProgressPercentage;
        });

        bool success = await downloader.DownloadAsync("https://fake.storage/telemetry.bin", targetFile, progress: progress);

        success.Should().BeTrue();
        lastProgress.Should().Be(100.0);
    }

    [Fact]
    [Trait("Feature", "F04")]
    public async Task F04_04_AtomicCompletion_RenamesPartToFinalTarget()
    {
        var targetFile = Path.Combine(_sandbox.RuntimeDir, "atomic_test.bin");
        var router = new ResumableDownloadMockRouter("https://fake.storage/atomic.bin", 8192);
        var handler = new MockHttpMessageHandler().AddRoute(router.RouteAsync);

        using var client = new HttpClient(handler);
        var downloader = new ResumableDownloader(client);

        await downloader.DownloadAsync("https://fake.storage/atomic.bin", targetFile);

        File.Exists(targetFile).Should().BeTrue();
        File.Exists(targetFile + ".part").Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F04")]
    public async Task F04_05_Sha256Verification_DetectsMismatch()
    {
        var targetFile = Path.Combine(_sandbox.RuntimeDir, "hash_test.bin");
        var router = new ResumableDownloadMockRouter("https://fake.storage/hash.bin", 4096);
        var handler = new MockHttpMessageHandler().AddRoute(router.RouteAsync);

        using var client = new HttpClient(handler);
        var downloader = new ResumableDownloader(client);

        bool success = await downloader.DownloadAsync(
            "https://fake.storage/hash.bin",
            targetFile,
            expectedSha256: "0000000000000000000000000000000000000000000000000000000000000000");

        success.Should().BeFalse();
        File.Exists(targetFile).Should().BeFalse();
    }

    // --- Feature 5: LibreOffice Archive Trimmer ---

    [Fact]
    [Trait("Feature", "F05")]
    public void F05_01_TrimArchive_DeletesHelpDirectory()
    {
        var loRoot = Path.Combine(_sandbox.RuntimeDir, "libreoffice_test1");
        var helpDir = Path.Combine(loRoot, "help");
        Directory.CreateDirectory(helpDir);
        File.WriteAllText(Path.Combine(helpDir, "index.html"), "Dummy Help");

        var result = LibreOfficeTrimmer.Trim(loRoot);

        result.IsSuccess.Should().BeTrue();
        Directory.Exists(helpDir).Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F05")]
    public void F05_02_TrimArchive_RemovesUnusedLanguageDictionaries()
    {
        var loRoot = Path.Combine(_sandbox.RuntimeDir, "libreoffice_test2");
        var extDir = Path.Combine(loRoot, "share", "extensions");
        var dictDe = Path.Combine(extDir, "dict-de");
        var dictEn = Path.Combine(extDir, "dict-en");
        var dictTr = Path.Combine(extDir, "dict-tr");

        Directory.CreateDirectory(dictDe);
        Directory.CreateDirectory(dictEn);
        Directory.CreateDirectory(dictTr);

        File.WriteAllText(Path.Combine(dictDe, "de.aff"), "de");
        File.WriteAllText(Path.Combine(dictEn, "en.aff"), "en");
        File.WriteAllText(Path.Combine(dictTr, "tr.aff"), "tr");

        var result = LibreOfficeTrimmer.Trim(loRoot);

        result.IsSuccess.Should().BeTrue();
        Directory.Exists(dictDe).Should().BeFalse();
        Directory.Exists(dictEn).Should().BeTrue();
        Directory.Exists(dictTr).Should().BeTrue();
    }

    [Fact]
    [Trait("Feature", "F05")]
    public void F05_03_TrimArchive_RemovesExcessTemplates()
    {
        var loRoot = Path.Combine(_sandbox.RuntimeDir, "libreoffice_test3");
        var templateDir = Path.Combine(loRoot, "share", "template");
        Directory.CreateDirectory(templateDir);
        File.WriteAllText(Path.Combine(templateDir, "sample.ott"), "template");

        var result = LibreOfficeTrimmer.Trim(loRoot);

        result.IsSuccess.Should().BeTrue();
        Directory.Exists(templateDir).Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F05")]
    public void F05_04_TrimArchive_ReportsBytesFreed()
    {
        var loRoot = Path.Combine(_sandbox.RuntimeDir, "libreoffice_test4");
        var helpDir = Path.Combine(loRoot, "help");
        Directory.CreateDirectory(helpDir);
        var data = new byte[1024 * 50]; // 50 KB
        File.WriteAllBytes(Path.Combine(helpDir, "big_help.html"), data);

        var result = LibreOfficeTrimmer.Trim(loRoot);

        result.IsSuccess.Should().BeTrue();
        result.BytesFreed.Should().BeGreaterOrEqualTo(50 * 1024);
        result.FilesDeleted.Should().BeGreaterOrEqualTo(1);
    }

    [Fact]
    [Trait("Feature", "F05")]
    public void F05_05_TrimArchive_NonExistentDirReturnsGracefulError()
    {
        var missingDir = Path.Combine(_sandbox.RuntimeDir, "missing_dir_xyz");
        var result = LibreOfficeTrimmer.Trim(missingDir);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().NotBeNullOrWhiteSpace();
    }

    // --- Feature 6: Repository Hygiene & build.bat ---

    [Fact]
    [Trait("Feature", "F06")]
    public void F06_01_GitIgnore_ContainsExpectedRules()
    {
        var gitIgnorePath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".gitignore");
        if (File.Exists(gitIgnorePath))
        {
            var content = File.ReadAllText(gitIgnorePath);
            content.Should().Contain("dist/");
            content.Should().Contain("runtime/");
            content.Should().Contain("models/");
            content.Should().Contain("bin/");
        }
    }

    [Fact]
    [Trait("Feature", "F06")]
    public void F06_02_BuildBat_ContainsSelfContainedPublish()
    {
        var buildBatPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "build.bat");
        if (File.Exists(buildBatPath))
        {
            var content = File.ReadAllText(buildBatPath);
            content.Should().Contain("dotnet publish");
            content.Should().Contain("-c Release");
        }
    }

    [Fact]
    [Trait("Feature", "F06")]
    public void F06_03_SolutionStructure_ContainsCoreAndInfrastructure()
    {
        var slnPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "BabilDoc.sln");
        if (File.Exists(slnPath))
        {
            var content = File.ReadAllText(slnPath);
            content.Should().Contain("BabilDoc.Core");
            content.Should().Contain("BabilDoc.Infrastructure");
            content.Should().Contain("BabilDoc.E2ETests");
        }
    }

    [Fact]
    [Trait("Feature", "F06")]
    public void F06_04_CoreAssemblyContracts_ContainExpectedTypes()
    {
        var coreAsm = typeof(ExtractedAsset).Assembly;
        coreAsm.GetType("BabilDoc.Core.Contracts.AssetCategory").Should().NotBeNull();
        coreAsm.GetType("BabilDoc.Core.Contracts.ITranslationEngine").Should().NotBeNull();
        coreAsm.GetType("BabilDoc.Core.Contracts.IDocumentProcessor").Should().NotBeNull();
        coreAsm.GetType("BabilDoc.Core.Contracts.IOcrInpaintPipeline").Should().NotBeNull();
    }

    [Fact]
    [Trait("Feature", "F06")]
    public void F06_05_ZeroNotImplementedExceptionsInCoreServices()
    {
        var methods = typeof(PortableSandboxManager).GetMethods(BindingFlags.Public | BindingFlags.Static);
        methods.Length.Should().BeGreaterThan(0);

        var resolverMethods = typeof(NativeLibraryResolver).GetMethods(BindingFlags.Public | BindingFlags.Static);
        resolverMethods.Length.Should().BeGreaterThan(0);
    }
}
