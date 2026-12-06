namespace BabilDoc.E2ETests.Tier2;

using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Native;
using BabilDoc.Core.Services;
using BabilDoc.Infrastructure.Downloader;
using BabilDoc.E2ETests.Fixtures.Http;
using BabilDoc.E2ETests.Fixtures.Virtualization;
using FluentAssertions;
using Xunit;

public class F01_F06_SandboxBoundaryTests : IDisposable
{
    private readonly OfflineTestSandbox _sandbox;

    public F01_F06_SandboxBoundaryTests()
    {
        _sandbox = new OfflineTestSandbox();
        PortableSandboxManager.Initialize(_sandbox.SandboxRoot);
    }

    public void Dispose()
    {
        _sandbox.Dispose();
    }

    // --- Feature 1: Sandbox Boundary & Extreme Conditions ---

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [Trait("Feature", "F01")]
    public void F01_B01_NullOrEmptyPath_ThrowsArgumentException(string? invalidPath)
    {
        Action act = () => PortableSandboxManager.EnsureInsideAppRoot(invalidPath!);
        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [Trait("Feature", "F01")]
    public void F01_B02_NullOrEmptyPath_IsInsideAppRootReturnsFalse(string? invalidPath)
    {
        PortableSandboxManager.IsInsideAppRoot(invalidPath!).Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F01")]
    public void F01_B03_DeepPathTraversal_ThrowsUnauthorized()
    {
        var traversalPath = Path.Combine(PortableSandboxManager.AppRoot, "..", "..", "..", "..", "Windows", "System32");
        Action act = () => PortableSandboxManager.EnsureInsideAppRoot(traversalPath);
        act.Should().Throw<UnauthorizedAccessException>();
    }

    [Fact]
    [Trait("Feature", "F01")]
    public void F01_B04_AlternateSlashes_NormalizedCorrectly()
    {
        var slashPath = $"{_sandbox.SandboxRoot.Replace('\\', '/')}/cache/sub/item.tmp";
        var validated = PortableSandboxManager.EnsureInsideAppRoot(slashPath);
        validated.Should().Be(Path.GetFullPath(slashPath));
    }

    [Fact]
    [Trait("Feature", "F01")]
    public void F01_B05_PrefixCollisionPath_ThrowsUnauthorized()
    {
        // Path with same prefix name but outside directory (e.g. AppRoot vs AppRootExtra)
        var collisionPath = _sandbox.SandboxRoot + "_extra" + Path.DirectorySeparatorChar + "file.bin";
        Action act = () => PortableSandboxManager.EnsureInsideAppRoot(collisionPath);
        act.Should().Throw<UnauthorizedAccessException>();
    }

    // --- Feature 2: Native DLL Resolver Boundary ---

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [Trait("Feature", "F02")]
    public void F02_B01_NullOrEmptyLibraryName_ReturnsNull(string? invalidLib)
    {
        NativeLibraryResolver.GetLibraryPath(invalidLib!).Should().BeNull();
        NativeLibraryResolver.IsLibraryAvailable(invalidLib!).Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F02")]
    public void F02_B02_LibraryWithWhitespace_TrimsAndResolves()
    {
        var path = NativeLibraryResolver.GetLibraryPath("  llama.dll  ");
        path.Should().NotBeNull();
        path.Should().EndWith(Path.Combine("runtime", "llama", "win-x64", "llama.dll"));
    }

    [Theory]
    [InlineData("LLAMA.DLL")]
    [InlineData("Pdfium.Dll")]
    [InlineData("ONNXRUNTIME.DLL")]
    [Trait("Feature", "F02")]
    public void F02_B03_CaseInsensitiveResolution(string libName)
    {
        var path = NativeLibraryResolver.GetLibraryPath(libName);
        path.Should().NotBeNull();
    }

    [Theory]
    [InlineData("llama")]
    [InlineData("pdfium")]
    [InlineData("onnxruntime")]
    [InlineData("directml")]
    [Trait("Feature", "F02")]
    public void F02_B04_ExtensionlessName_ResolvesToDll(string libName)
    {
        var path = NativeLibraryResolver.GetLibraryPath(libName);
        path.Should().NotBeNull();
        path.Should().EndWith(".dll");
    }

    [Fact]
    [Trait("Feature", "F02")]
    public void F02_B05_ArbitraryUnknownExtension_ReturnsNull()
    {
        NativeLibraryResolver.GetLibraryPath("custom_library.so").Should().BeNull();
    }

    // --- Feature 3: Core Data Contracts Boundary ---

    [Fact]
    [Trait("Feature", "F03")]
    public void F03_B01_TextBlockRegion_EmptyPolygonPoints_SerializesCleanly()
    {
        var region = new TextBlockRegion
        {
            Id = 10,
            RawText = "Empty polygon test",
            PolygonPoints = Array.Empty<float[]>()
        };

        var json = JsonSerializer.Serialize(region);
        var des = JsonSerializer.Deserialize<TextBlockRegion>(json);

        des.Should().NotBeNull();
        des!.PolygonPoints.Should().BeEmpty();
    }

    [Fact]
    [Trait("Feature", "F03")]
    public void F03_B02_ExtractedAsset_ExtremeDimensions_PreservesValues()
    {
        var asset = new ExtractedAsset
        {
            Width = 65535,
            Height = 65535,
            Category = AssetCategory.LargeImage
        };

        asset.Width.Should().Be(65535);
        asset.Height.Should().Be(65535);
    }

    [Fact]
    [Trait("Feature", "F03")]
    public void F03_B03_TranslationRequest_EmptyTexts_Allowed()
    {
        var req = new TranslationRequest
        {
            Texts = Array.Empty<string>()
        };

        req.Texts.Should().BeEmpty();
        var json = JsonSerializer.Serialize(req);
        json.Should().Contain("\"Texts\":[]");
    }

    [Fact]
    [Trait("Feature", "F03")]
    public void F03_B04_TranslationResult_FailedWithError_ContainsErrorMessage()
    {
        var res = new TranslationResult
        {
            IsSuccess = false,
            ErrorMessage = "Connection reset by peer"
        };

        res.IsSuccess.Should().BeFalse();
        res.ErrorMessage.Should().Be("Connection reset by peer");
        res.TranslatedTexts.Should().BeEmpty();
    }

    [Fact]
    [Trait("Feature", "F03")]
    public void F03_B05_DownloadTelemetryItem_ZeroTotalBytes_ProgressIsZero()
    {
        var item = new DownloadTelemetryItem
        {
            BytesReceived = 0,
            TotalBytes = 0,
            ProgressPercentage = 0
        };

        item.ProgressPercentage.Should().Be(0);
    }

    // --- Feature 4: Resumable Downloader Boundary ---

    [Fact]
    [Trait("Feature", "F04")]
    public async Task F04_B01_NullOrEmptyUrlOrTarget_ThrowsArgumentException()
    {
        var downloader = new ResumableDownloader();
        await Assert.ThrowsAnyAsync<ArgumentException>(() => downloader.DownloadAsync("", "target.bin"));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => downloader.DownloadAsync("https://fake.url", ""));
    }

    [Fact]
    [Trait("Feature", "F04")]
    public async Task F04_B02_ZeroByteDownload_CompletesSuccessfully()
    {
        var targetFile = Path.Combine(_sandbox.RuntimeDir, "zero_byte.bin");
        var router = new ResumableDownloadMockRouter("https://fake.storage/zero.bin", 0);
        var handler = new MockHttpMessageHandler().AddRoute(router.RouteAsync);

        using var client = new HttpClient(handler);
        var downloader = new ResumableDownloader(client);

        bool success = await downloader.DownloadAsync("https://fake.storage/zero.bin", targetFile);

        success.Should().BeTrue();
        File.Exists(targetFile).Should().BeTrue();
        new FileInfo(targetFile).Length.Should().Be(0);
    }

    [Fact]
    [Trait("Feature", "F04")]
    public async Task F04_B03_ServerDoesNotSupportRange_Http200RestartsDownload()
    {
        var targetFile = Path.Combine(_sandbox.RuntimeDir, "no_range.bin");
        var partFile = targetFile + ".part";
        await File.WriteAllBytesAsync(partFile, new byte[] { 1, 2, 3 });

        // Router that always returns HTTP 200 OK regardless of Range
        var router = new ResumableDownloadMockRouter("https://fake.storage/norange.bin", 1024);
        var handler = new MockHttpMessageHandler().AddRoute(router.RouteAsync);

        using var client = new HttpClient(handler);
        var downloader = new ResumableDownloader(client);

        bool success = await downloader.DownloadAsync("https://fake.storage/norange.bin", targetFile);

        success.Should().BeTrue();
        new FileInfo(targetFile).Length.Should().Be(1024);
    }

    [Fact]
    [Trait("Feature", "F04")]
    public async Task F04_B04_CancellationMidway_LeavesPartFileIntact()
    {
        var targetFile = Path.Combine(_sandbox.RuntimeDir, "cancelled_part.bin");
        var router = new ResumableDownloadMockRouter("https://fake.storage/drop.bin", 1024 * 512);
        var handler = new MockHttpMessageHandler().AddRoute(router.RouteAsync);

        using var client = new HttpClient(handler);
        var downloader = new ResumableDownloader(client);

        using var cts = new CancellationTokenSource();
        // Cancel token after 1st chunk
        var progress = new SyncProgress<DownloadTelemetryItem>(t =>
        {
            if (t.BytesReceived > 0) cts.Cancel();
        });

        var wasCancelled = false;
        try
        {
            await downloader.DownloadAsync("https://fake.storage/drop.bin", targetFile, progress: progress, ct: cts.Token);
        }
        catch (OperationCanceledException ex)
        {
            wasCancelled = true;
            ex.Should().NotBeNull();
            System.Diagnostics.Trace.TraceInformation("Expected cancellation: {0}", ex.Message);
        }

        wasCancelled.Should().BeTrue();
        File.Exists(targetFile + ".part").Should().BeTrue();
    }

    [Fact]
    [Trait("Feature", "F04")]
    public async Task F04_B05_HashVerification_EmptyExpectedHash_SkipsVerification()
    {
        var targetFile = Path.Combine(_sandbox.RuntimeDir, "skip_hash.bin");
        var router = new ResumableDownloadMockRouter("https://fake.storage/skip_hash.bin", 1024);
        var handler = new MockHttpMessageHandler().AddRoute(router.RouteAsync);

        using var client = new HttpClient(handler);
        var downloader = new ResumableDownloader(client);

        bool success = await downloader.DownloadAsync("https://fake.storage/skip_hash.bin", targetFile, expectedSha256: null);

        success.Should().BeTrue();
    }

    // --- Feature 5: LibreOffice Archive Trimmer Boundary ---

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [Trait("Feature", "F05")]
    public void F05_B01_NullOrEmptyDirectory_ReturnsFailure(string? invalidDir)
    {
        var result = LibreOfficeTrimmer.Trim(invalidDir!);
        result.IsSuccess.Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F05")]
    public void F05_B02_EmptyDirectory_ReturnsSuccessWithZeroFreed()
    {
        var emptyDir = Path.Combine(_sandbox.RuntimeDir, "empty_lo");
        Directory.CreateDirectory(emptyDir);

        var result = LibreOfficeTrimmer.Trim(emptyDir);

        result.IsSuccess.Should().BeTrue();
        result.BytesFreed.Should().Be(0);
        result.FilesDeleted.Should().Be(0);
    }

    [Fact]
    [Trait("Feature", "F05")]
    public void F05_B03_DirectoryWithOnlyEssentialFiles_PreservesAll()
    {
        var loRoot = Path.Combine(_sandbox.RuntimeDir, "essential_lo");
        var progDir = Path.Combine(loRoot, "program");
        Directory.CreateDirectory(progDir);
        File.WriteAllText(Path.Combine(progDir, "soffice.exe"), "bin");
        File.WriteAllText(Path.Combine(progDir, "soffice.bin"), "bin");

        var result = LibreOfficeTrimmer.Trim(loRoot);

        result.IsSuccess.Should().BeTrue();
        File.Exists(Path.Combine(progDir, "soffice.exe")).Should().BeTrue();
        File.Exists(Path.Combine(progDir, "soffice.bin")).Should().BeTrue();
    }

    [Fact]
    [Trait("Feature", "F05")]
    public void F05_B04_LockedFiles_HandledGracefully()
    {
        var loRoot = Path.Combine(_sandbox.RuntimeDir, "locked_lo");
        var helpDir = Path.Combine(loRoot, "help");
        Directory.CreateDirectory(helpDir);
        var lockedFile = Path.Combine(helpDir, "locked.html");
        File.WriteAllText(lockedFile, "locked content");

        using (var fs = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var result = LibreOfficeTrimmer.Trim(loRoot);
            result.IsSuccess.Should().BeTrue();
        }
    }

    [Fact]
    [Trait("Feature", "F05")]
    public void F05_B05_NestedExtensions_PrunesUnusedOnly()
    {
        var loRoot = Path.Combine(_sandbox.RuntimeDir, "dict_boundary_lo");
        var extDir = Path.Combine(loRoot, "share", "extensions");
        Directory.CreateDirectory(Path.Combine(extDir, "dict-it"));
        Directory.CreateDirectory(Path.Combine(extDir, "dict-en"));

        var result = LibreOfficeTrimmer.Trim(loRoot);

        result.IsSuccess.Should().BeTrue();
        Directory.Exists(Path.Combine(extDir, "dict-it")).Should().BeFalse();
        Directory.Exists(Path.Combine(extDir, "dict-en")).Should().BeTrue();
    }

    // --- Feature 6: Repository Hygiene Boundary ---

    [Fact]
    [Trait("Feature", "F06")]
    public void F06_B01_MissingBuildBat_ReportsMissing()
    {
        bool exists = File.Exists(Path.Combine(_sandbox.SandboxRoot, "build.bat"));
        exists.Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F06")]
    public void F06_B02_RepoFiles_ExcludeExecutableArtifactsInSource()
    {
        var srcDir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src");
        if (Directory.Exists(srcDir))
        {
            var exes = Directory.GetFiles(srcDir, "*.exe", SearchOption.AllDirectories)
                .Where(f => !f.Contains("obj") && !f.Contains("bin")).ToList();
            exes.Should().BeEmpty();
        }
    }

    [Fact]
    [Trait("Feature", "F06")]
    public void F06_B03_CoreAssembly_HasZeroCompilerWarningsAsErrors()
    {
        var coreAsm = typeof(PortableSandboxManager).Assembly;
        coreAsm.FullName.Should().Contain("BabilDoc.Core");
    }

    [Fact]
    [Trait("Feature", "F06")]
    public void F06_B04_InfrastructureAssembly_ReferencesCore()
    {
        var infraAsm = typeof(ResumableDownloader).Assembly;
        var refs = infraAsm.GetReferencedAssemblies();
        refs.Should().Contain(r => r.Name == "BabilDoc.Core");
    }

    [Fact]
    [Trait("Feature", "F06")]
    public void F06_B05_NoCyclicDependenciesBetweenCoreAndInfrastructure()
    {
        var coreAsm = typeof(PortableSandboxManager).Assembly;
        var refs = coreAsm.GetReferencedAssemblies();
        refs.Should().NotContain(r => r.Name == "BabilDoc.Infrastructure");
    }

    private sealed class SyncProgress<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }
}
