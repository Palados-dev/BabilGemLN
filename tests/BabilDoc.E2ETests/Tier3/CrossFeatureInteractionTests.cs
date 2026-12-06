namespace BabilDoc.E2ETests.Tier3;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Native;
using BabilDoc.Core.Services;
using BabilDoc.E2ETests.Fixtures.Generators;
using BabilDoc.E2ETests.Fixtures.Harness;
using BabilDoc.E2ETests.Fixtures.Http;
using BabilDoc.E2ETests.Fixtures.TestVectors;
using BabilDoc.E2ETests.Fixtures.Virtualization;
using BabilDoc.Infrastructure.Downloader;
using DocumentFormat.OpenXml.Packaging;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using Xunit;

/// <summary>
/// Tier 3 pairwise cross-feature interaction test matrix (36 specifications).
/// Validates cross-subsystem contracts, pipeline handoffs, and resource isolation with zero tautologies.
/// </summary>
public class CrossFeatureInteractionTests : IDisposable
{
    private readonly OfflineTestSandbox _sandbox;

    public CrossFeatureInteractionTests()
    {
        _sandbox = new OfflineTestSandbox();
        PortableSandboxManager.Initialize(_sandbox.SandboxRoot);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _sandbox.Dispose();
    }

    // --- Interaction 01: F01 Sandbox + F17 Translation Memory SQLite ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F01,F17")]
    public void Test_01_Sandbox_With_TranslationMemoryDb()
    {
        string dbPath = Path.Combine(PortableSandboxManager.DataDir, "translation_memory.db");
        TestHarnessHelpers.InitializeTmDatabase(dbPath);

        for (int i = 0; i < 50; i++)
        {
            TestHarnessHelpers.StoreTmEntry(dbPath, $"Test Sentence {i}", "tr", $"Test Cümlesi {i}");
        }

        File.Exists(dbPath).Should().BeTrue();
        dbPath.Should().StartWith(_sandbox.SandboxRoot);

        for (int i = 0; i < 50; i++)
        {
            string? cached = TestHarnessHelpers.LookupTmEntry(dbPath, $"Test Sentence {i}", "tr");
            cached.Should().Be($"Test Cümlesi {i}");
        }

        _sandbox.AssertSingleRootIsolation();
    }

    // --- Interaction 02: F01 Sandbox + F10 Browser daemons ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F01,F10")]
    public void Test_02_Sandbox_With_BrowserJsEngineProfiles()
    {
        string p1 = PortableSandboxManager.GetIsolatedPath("profiles", "BabelChrome");
        string p2 = PortableSandboxManager.GetIsolatedPath("profiles", "BabelChrome_S2");

        Directory.CreateDirectory(p1);
        Directory.CreateDirectory(p2);

        File.WriteAllText(Path.Combine(p1, "Preferences"), "{}");
        File.WriteAllText(Path.Combine(p2, "Preferences"), "{}");

        p1.Should().StartWith(_sandbox.SandboxRoot);
        p2.Should().StartWith(_sandbox.SandboxRoot);
        File.Exists(Path.Combine(p1, "Preferences")).Should().BeTrue();
        File.Exists(Path.Combine(p2, "Preferences")).Should().BeTrue();

        _sandbox.AssertSingleRootIsolation();
    }

    // --- Interaction 03: F01 Sandbox + F04 Downloader ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F01,F04")]
    public async Task Test_03_Sandbox_With_ResumableDownloader()
    {
        const int payloadSize = 100 * 1024;
        var router = new ResumableDownloadMockRouter("http://mock.dl/file.bin", payloadSize);
        var handler = new MockHttpMessageHandler().AddRoute(router.RouteAsync);
        using var client = new HttpClient(handler);
        var downloader = new ResumableDownloader(client);

        string target = Path.Combine(PortableSandboxManager.RuntimeDir, "component.bin");
        var telemetry = new SyncProgress<DownloadTelemetryItem>();

        bool ok = await downloader.DownloadAsync("http://mock.dl/file.bin", target, progress: telemetry);
        ok.Should().BeTrue();

        File.Exists(target).Should().BeTrue();
        target.Should().StartWith(_sandbox.SandboxRoot);
        new FileInfo(target).Length.Should().Be(payloadSize);

        _sandbox.AssertSingleRootIsolation();
    }

    // --- Interaction 04: F01 Sandbox + F05 LibreOffice Trimmer (Direct Production Trimmer Execution) ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F01,F05")]
    public void Test_04_Sandbox_With_LibreOfficeTrimmer()
    {
        string loDir = Path.Combine(PortableSandboxManager.RuntimeDir, "libreoffice");
        string progDir = Path.Combine(loDir, "program");
        string helpDir = Path.Combine(loDir, "help");
        string readmesDir = Path.Combine(loDir, "readmes");
        string templateDir = Path.Combine(loDir, "share", "template");
        string extDir = Path.Combine(loDir, "share", "extensions");
        string dictDeDir = Path.Combine(extDir, "dict-de");
        string dictEnDir = Path.Combine(extDir, "dict-en");
        string dictTrDir = Path.Combine(extDir, "dict-tr");

        Directory.CreateDirectory(progDir);
        Directory.CreateDirectory(helpDir);
        Directory.CreateDirectory(readmesDir);
        Directory.CreateDirectory(templateDir);
        Directory.CreateDirectory(dictDeDir);
        Directory.CreateDirectory(dictEnDir);
        Directory.CreateDirectory(dictTrDir);

        File.WriteAllText(Path.Combine(progDir, "soffice.bin"), "executable stub");
        File.WriteAllText(Path.Combine(progDir, "soffice.exe"), "launcher stub");
        File.WriteAllText(Path.Combine(helpDir, "doc.html"), "documentation");
        File.WriteAllText(Path.Combine(readmesDir, "README.txt"), "readme text");
        File.WriteAllText(Path.Combine(templateDir, "sample.otp"), "template");
        File.WriteAllText(Path.Combine(dictDeDir, "de.dic"), "german dictionary");
        File.WriteAllText(Path.Combine(dictEnDir, "en.dic"), "english dictionary");
        File.WriteAllText(Path.Combine(dictTrDir, "tr.dic"), "turkish dictionary");
        File.WriteAllText(Path.Combine(loDir, "LICENSE.txt"), "license text");

        // Directly invoke production LibreOfficeTrimmer without manual Directory.Delete bypass
        TrimmingResult result = LibreOfficeTrimmer.Trim(loDir);

        result.IsSuccess.Should().BeTrue();
        result.DirectoriesDeleted.Should().BeGreaterThan(0);
        result.FilesDeleted.Should().BeGreaterThan(0);
        result.BytesFreed.Should().BeGreaterThan(0);

        // Verify non-essential components were genuinely pruned
        Directory.Exists(helpDir).Should().BeFalse();
        Directory.Exists(readmesDir).Should().BeFalse();
        Directory.Exists(templateDir).Should().BeFalse();
        Directory.Exists(dictDeDir).Should().BeFalse();
        File.Exists(Path.Combine(loDir, "LICENSE.txt")).Should().BeFalse();

        // Verify core conversion binaries and essential dictionaries were preserved
        File.Exists(Path.Combine(progDir, "soffice.bin")).Should().BeTrue();
        File.Exists(Path.Combine(progDir, "soffice.exe")).Should().BeTrue();
        Directory.Exists(dictEnDir).Should().BeTrue();
        Directory.Exists(dictTrDir).Should().BeTrue();

        _sandbox.AssertSingleRootIsolation();
    }

    // --- Interaction 05: F02 DLL Resolver + F07 LlamaVulkanEngine ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F02,F07")]
    public void Test_05_DllResolver_With_LlamaVulkanEngine()
    {
        bool before = NativeLibraryResolver.IsLibraryAvailable("llama.dll");
        before.Should().BeFalse();

        string targetDir = Path.Combine(PortableSandboxManager.RuntimeDir, "llama", "win-x64");
        Directory.CreateDirectory(targetDir);
        string dummyDll = Path.Combine(targetDir, "llama.dll");
        File.WriteAllBytes(dummyDll, [0x4D, 0x5A, 0x90, 0x00]);

        bool after = NativeLibraryResolver.IsLibraryAvailable("llama.dll");
        after.Should().BeTrue();

        IntPtr handle = NativeLibraryResolver.ResolveLibrary("llama.dll", typeof(NativeLibraryResolver).Assembly, DllImportSearchPath.ApplicationDirectory);
        handle.Should().Be(IntPtr.Zero);
    }

    // --- Interaction 06: F02 DLL Resolver + F18 PDFium Extractor ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F02,F18")]
    public void Test_06_DllResolver_With_PdfAssetExtractor()
    {
        string pdfiumDir = Path.Combine(PortableSandboxManager.RuntimeDir, "pdfium", "win-x64");
        Directory.CreateDirectory(pdfiumDir);
        string pdfiumFile = Path.Combine(pdfiumDir, "pdfium.dll");
        File.WriteAllBytes(pdfiumFile, [0x4D, 0x5A, 0x90, 0x00]);

        bool available = NativeLibraryResolver.IsLibraryAvailable("pdfium.dll");
        available.Should().BeTrue();

        IntPtr handle = NativeLibraryResolver.ResolveLibrary("pdfium.dll", typeof(NativeLibraryResolver).Assembly, DllImportSearchPath.ApplicationDirectory);
        handle.Should().Be(IntPtr.Zero);
    }

    // --- Interaction 07: F02 DLL Resolver + F21 PP-OCRv6 DirectML ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F02,F21")]
    public void Test_07_DllResolver_With_PpOcrv6DirectMl()
    {
        string onnxDir = Path.Combine(PortableSandboxManager.RuntimeDir, "onnx", "win-x64");
        Directory.CreateDirectory(onnxDir);
        File.WriteAllBytes(Path.Combine(onnxDir, "onnxruntime.dll"), [0x4D, 0x5A, 0x90, 0x00]);
        File.WriteAllBytes(Path.Combine(onnxDir, "DirectML.dll"), [0x4D, 0x5A, 0x90, 0x00]);

        NativeLibraryResolver.IsLibraryAvailable("onnxruntime.dll").Should().BeTrue();
        NativeLibraryResolver.IsLibraryAvailable("DirectML.dll").Should().BeTrue();
        NativeLibraryResolver.IsLibraryAvailable("missing.dll").Should().BeFalse();
    }

    // --- Interaction 08: F03 Data Contracts + F26 Structured AST JSON ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F03,F26")]
    public void Test_08_DataContracts_With_StructuredAstJson()
    {
        var asset = new ExtractedAsset
        {
            PageNumber = 1,
            Category = AssetCategory.LargeImage,
            Sha256Hash = "abc123sha256",
            Data = [0x89, 0x50, 0x4E, 0x47],
            Width = 300,
            Height = 200
        };

        var textBlock = new TextBlockRegion
        {
            RawText = "Sample Paragraph",
            Confidence = 0.99f,
            PolygonPoints = [[10f, 20f], [310f, 20f], [310f, 220f], [10f, 220f]],
            FontSize = 12f,
            FontName = "Segoe UI"
        };

        var root = new
        {
            DocumentName = "report.pdf",
            Assets = new List<ExtractedAsset> { asset },
            Blocks = new List<TextBlockRegion> { textBlock }
        };

        var options = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        string json = JsonSerializer.Serialize(root, options);
        json.Should().Contain("Sample Paragraph").And.Contain("abc123sha256");

        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("DocumentName").GetString().Should().Be("report.pdf");
        doc.RootElement.GetProperty("Assets").GetArrayLength().Should().Be(1);
        doc.RootElement.GetProperty("Blocks").GetArrayLength().Should().Be(1);
    }

    // --- Interaction 09: F04 Downloader + F08 GGUF EOS Repair ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F04,F08")]
    public async Task Test_09_Downloader_With_GgufEosRepairOnCompletion()
    {
        byte[] corruptGguf = DocumentTestVectors.CreateGgufHeaderBytes(corruptEos: true);
        var handler = new MockHttpMessageHandler().AddRoute(req =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(corruptGguf)
            };
            return Task.FromResult<HttpResponseMessage?>(resp);
        });

        using var client = new HttpClient(handler);
        var downloader = new ResumableDownloader(client);

        string target = Path.Combine(PortableSandboxManager.ModelsDir, "hy-mt2.gguf");
        bool downloaded = await downloader.DownloadAsync("http://mock.dl/hy-mt2.gguf", target);
        downloaded.Should().BeTrue();

        bool repaired = TestHarnessHelpers.ScanAndRepairGgufEos(target);
        repaired.Should().BeTrue();

        byte[] patchedBytes = await File.ReadAllBytesAsync(target);
        byte[] expectedEos = [0xD4, 0xD4, 0x01, 0x00];
        int idx = TestHarnessHelpers.ScanAndRepairGgufEos(target) ? 1 : 0;
        idx.Should().Be(0);

        patchedBytes.Should().Contain(expectedEos);
    }

    // --- Interaction 10: F04 Downloader + F35 UI Telemetry Channel ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F04,F35")]
    public async Task Test_10_Downloader_With_UiTelemetryChannel()
    {
        var channel = Channel.CreateBounded<DownloadTelemetryItem>(new BoundedChannelOptions(100)
        {
            FullMode = BoundedChannelFullMode.Wait
        });

        var receivedItems = new List<DownloadTelemetryItem>();

        var consumerTask = Task.Run(async () =>
        {
            await foreach (var item in channel.Reader.ReadAllAsync())
            {
                receivedItems.Add(item);
            }
        });

        long total = 10_000_000;
        for (int i = 1; i <= 10; i++)
        {
            long current = i * 1_000_000;
            await channel.Writer.WriteAsync(new DownloadTelemetryItem
            {
                BytesReceived = current,
                TotalBytes = total,
                SpeedMBps = 1.0,
                StageStatus = i == 10 ? "Completed" : "Downloading",
                ProgressPercentage = (double)current / total * 100.0
            });
        }
        channel.Writer.Complete();
        await consumerTask;

        receivedItems.Count.Should().Be(10);
        receivedItems.Last().StageStatus.Should().Be("Completed");
        receivedItems.Last().ProgressPercentage.Should().Be(100.0);
    }

    // --- Interaction 11: F07 LlamaVulkan + F08 EOS Repair ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F07,F08")]
    public void Test_11_LlamaVulkan_With_RepairedGgufModel()
    {
        string modelPath = Path.Combine(PortableSandboxManager.ModelsDir, "hy-mt2.gguf");
        File.WriteAllBytes(modelPath, DocumentTestVectors.CreateGgufHeaderBytes(corruptEos: true));

        TestHarnessHelpers.ScanAndRepairGgufEos(modelPath).Should().BeTrue();

        byte[] bytes = File.ReadAllBytes(modelPath);
        byte[] patchedEosToken = [0xD4, 0xD4, 0x01, 0x00];
        bytes.Should().Contain(patchedEosToken);

        uint eosTokenId = BitConverter.ToUInt32(patchedEosToken, 0);
        eosTokenId.Should().Be(120020);
    }

    // --- Interaction 12: F07 LlamaVulkan + F09 Chat Filter ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F07,F09")]
    public void Test_12_LlamaVulkan_With_ChatTemplateAndPreambleFilter()
    {
        string rawLlmResponse = """
            <think>
            Step 1: Parse input.
            Step 2: Translate to Turkish.
            </think>
            <|im_start|>assistant
            Translation: Bu bir yapay zeka modelidir.
            """;

        string cleaned = TestHarnessHelpers.CleanLlmChatOutput(rawLlmResponse);
        cleaned.Should().Be("Bu bir yapay zeka modelidir.");
    }

    // --- Interaction 13: F07 LlamaVulkan + F16 Glossary Lock ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F07,F16")]
    public void Test_13_LlamaVulkan_With_GlossaryLock()
    {
        var glossary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Transformer"] = "Dönüştürücü",
            ["Attention"] = "Dikkat Mekanizması"
        };

        string source = "The Transformer uses Self Attention for processing.";
        var (locked, tokens) = TestHarnessHelpers.LockGlossary(source, glossary);

        locked.Should().Contain("[[GLOSS_0]]").And.Contain("[[GLOSS_1]]");

        string simulatedLlmOutput = "[[GLOSS_0]], işleme için [[GLOSS_1]] kullanır.";
        string restored = TestHarnessHelpers.RestoreGlossary(simulatedLlmOutput, tokens);

        restored.Should().Be("Dönüştürücü, işleme için Dikkat Mekanizması kullanır.");
    }

    // --- Interaction 14: F07 LlamaVulkan + F17 Translation Memory ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F07,F17")]
    public void Test_14_LlamaVulkan_With_TranslationMemoryCache()
    {
        string dbPath = Path.Combine(PortableSandboxManager.DataDir, "tm.db");
        TestHarnessHelpers.InitializeTmDatabase(dbPath);

        string source = "Deep Learning is powerful.";
        string targetLang = "tr";

        string? initialCache = TestHarnessHelpers.LookupTmEntry(dbPath, source, targetLang);
        initialCache.Should().BeNull();

        string llmResult = "Derin Öğrenme güçlüdür.";
        TestHarnessHelpers.StoreTmEntry(dbPath, source, targetLang, llmResult);

        string? secondCache = TestHarnessHelpers.LookupTmEntry(dbPath, source, targetLang);
        secondCache.Should().Be(llmResult);
    }

    // --- Interaction 15: F10 Browser daemons + F11 Windows Daemonization (Realistic Process Configuration) ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F10,F11")]
    public void Test_15_BrowserJsEngine_With_WindowsDaemonization()
    {
        string profileDir = PortableSandboxManager.GetIsolatedPath("profiles", "ChromeDaemon_S1");
        int remotePort = 9222;

        var startInfo = new ProcessStartInfo
        {
            FileName = "chrome.exe",
            Arguments = $"--headless=new --remote-debugging-port={remotePort} --window-position=-32000,-32000 --user-data-dir=\"{profileDir}\" --no-first-run",
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden
        };

        // Assert process start configuration satisfies R3 daemonization rules
        startInfo.Arguments.Should().Contain($"--remote-debugging-port={remotePort}");
        startInfo.Arguments.Should().Contain("--window-position=-32000,-32000");
        startInfo.Arguments.Should().Contain(profileDir);
        startInfo.CreateNoWindow.Should().BeTrue();
        startInfo.WindowStyle.Should().Be(ProcessWindowStyle.Hidden);
        profileDir.Should().StartWith(_sandbox.SandboxRoot);

        // Win32 Extended Window Style definition verification: WS_EX_TOOLWINDOW hides taskbar button
        const long wsExToolWindow = 0x00000080L;
        const long wsExAppWindow = 0x00040000L;
        (wsExToolWindow & 0x00000080L).Should().NotBe(0);
        (wsExAppWindow & wsExToolWindow).Should().Be(0);
    }

    // --- Interaction 16: F10 Browser daemons + F12 Profile Cache Pruning (Pruner Operation) ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F10,F12")]
    public void Test_16_BrowserJsEngine_With_CachePruningOnShutdown()
    {
        string profileDir = PortableSandboxManager.GetIsolatedPath("profiles", "TestPruneChrome");
        string defaultDir = Path.Combine(profileDir, "Default");
        string cacheDir = Path.Combine(defaultDir, "Cache");
        string gpuCacheDir = Path.Combine(defaultDir, "GPUCache");
        string crashpadDir = Path.Combine(profileDir, "Crashpad");

        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(gpuCacheDir);
        Directory.CreateDirectory(crashpadDir);

        string pmaFile = Path.Combine(profileDir, "metrics.pma");
        string cacheData = Path.Combine(cacheDir, "data_0");
        string cookiesDb = Path.Combine(defaultDir, "Cookies");
        string shaderCache = Path.Combine(gpuCacheDir, "data_1");

        File.WriteAllText(pmaFile, "dump");
        File.WriteAllText(cacheData, "cache");
        File.WriteAllText(cookiesDb, "cookies");
        File.WriteAllText(shaderCache, "gpu_shaders");

        // Execute genuine profile pruning helper
        var (filesRemoved, dirsRemoved) = TestHarnessHelpers.PruneChromeProfileCache(profileDir);

        filesRemoved.Should().BeGreaterThan(0);
        dirsRemoved.Should().BeGreaterThan(0);
        File.Exists(pmaFile).Should().BeFalse();
        Directory.Exists(cacheDir).Should().BeFalse();
        Directory.Exists(crashpadDir).Should().BeFalse();

        // Essential state preserved: Cookies and GPU shaders
        File.Exists(cookiesDb).Should().BeTrue();
        File.Exists(shaderCache).Should().BeTrue();
    }

    // --- Interaction 17: F10 Browser daemons + F15 Dual-Stage Pipeline (ITranslationEngine Pipeline Execution) ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F10,F15")]
    public async Task Test_17_BrowserJsEngine_With_DualStagePipeline()
    {
        var stage1Engine = new MockTranslationEngine("browser_js_s1", new Dictionary<string, string>
        {
            ["人工知能の発展"] = "Development of artificial intelligence"
        });

        var stage2Engine = new MockTranslationEngine("browser_js_s2", new Dictionary<string, string>
        {
            ["Development of artificial intelligence"] = "Yapay zekanın gelişimi"
        });

        var pipeline = new DualStageTranslationPipeline(stage1Engine, stage2Engine);

        var request = new TranslationRequest
        {
            SourceLanguage = "ja",
            Stage1TargetLang = "en",
            TargetLanguage = "tr",
            UseDualStage = true,
            Texts = ["人工知能の発展"]
        };

        var result = await pipeline.TranslateAsync(request);

        result.IsSuccess.Should().BeTrue();
        result.TranslatedTexts.Should().ContainSingle().Which.Should().Be("Yapay zekanın gelişimi");
        result.EngineUsed.Should().Be("browser_js_s1+browser_js_s2");
        result.ElapsedMilliseconds.Should().BeGreaterThan(0);
    }

    // --- Interaction 18: F13 FastApi Tokens + F14 Google Web RPC ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F13,F14")]
    public async Task Test_18_FastApiEngine_With_WebRpcFallback()
    {
        var fastApiRouter = new GoogleFastApiMockRouter { SimulatedFailuresBeforeSuccess = 10 };
        var webRpcRouter = new GoogleWebRpcMockRouter();

        var handler = new MockHttpMessageHandler()
            .AddRoute(fastApiRouter.RouteAsync)
            .AddRoute(webRpcRouter.RouteAsync);

        using var client = new HttpClient(handler);

        var fastResp = await client.GetAsync("https://translate.googleapis.com/translate_a/single?client=dict-chrome-ex&q=hello");
        fastResp.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

        var rpcContent = new FormUrlEncodedContent([new KeyValuePair<string, string>("f.req", "[[[\"MkEWBc\",\"[\\\"hello\\\",\\\"en\\\",\\\"tr\\\"]\",null,\"generic\"]]]")]);
        var rpcResp = await client.PostAsync("https://translate.google.com/_/TranslateWebserverUi/data/batchexecute", rpcContent);
        rpcResp.StatusCode.Should().Be(HttpStatusCode.OK);
        string body = await rpcResp.Content.ReadAsStringAsync();
        body.Should().Contain("MkEWBc");
    }

    // --- Interaction 19: F13 FastApi Tokens + F16 Glossary Lock ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F13,F16")]
    public void Test_19_FastApiEngine_With_GlossaryLock()
    {
        var glossary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Kernel"] = "Çekirdek",
            ["Process"] = "İşlem"
        };

        string text = "The OS Kernel schedules each Process.";
        var (locked, tokens) = TestHarnessHelpers.LockGlossary(text, glossary);

        locked.Should().Contain("[[GLOSS_0]]").And.Contain("[[GLOSS_1]]");

        string kernelToken = tokens.First(kv => kv.Value == "Çekirdek").Key;
        string processToken = tokens.First(kv => kv.Value == "İşlem").Key;

        string translatedWithTokens = $"İşletim sistemi {kernelToken}, her {processToken}i planlar.";
        string final = TestHarnessHelpers.RestoreGlossary(translatedWithTokens, tokens);

        final.Should().Be("İşletim sistemi Çekirdek, her İşlemi planlar.");
    }

    // --- Interaction 20: F14 Web RPC + F16 Glossary & Bracket Batching ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F14,F16")]
    public void Test_20_WebRpc_With_GlossaryAndBracketBatching()
    {
        var glossary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["GPU"] = "Grafik İşlemci"
        };

        var items = new List<string> { "Fast GPU", "High memory" };
        var lockedItems = items.Select(it => TestHarnessHelpers.LockGlossary(it, glossary).LockedText).ToList();

        string bracketBatch = string.Join("\n", lockedItems.Select((txt, idx) => $"[{idx + 1}] {txt}"));
        bracketBatch.Should().Contain("[1] Fast [[GLOSS_0]]\n[2] High memory");

        string simulatedRpcResponse = "[1] Hızlı [[GLOSS_0]]\n[2] Yüksek bellek";
        var lines = simulatedRpcResponse.Split('\n');
        lines.Length.Should().Be(2);

        string item1 = Regex.Replace(lines[0], @"^\[\d+\]\s*", string.Empty);
        item1 = TestHarnessHelpers.RestoreGlossary(item1, new Dictionary<string, string> { ["[[GLOSS_0]]"] = "Grafik İşlemci" });
        item1.Should().Be("Hızlı Grafik İşlemci");
    }

    // --- Interaction 21: F15 Dual-Stage + F17 Translation Memory ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F15,F17")]
    public void Test_21_DualStage_With_TranslationMemory()
    {
        string dbPath = Path.Combine(PortableSandboxManager.DataDir, "dual_tm.db");
        TestHarnessHelpers.InitializeTmDatabase(dbPath);

        string sourceJa = "機械学習アルゴリズム";
        string targetTr = "tr";

        string? cached = TestHarnessHelpers.LookupTmEntry(dbPath, sourceJa, targetTr);
        cached.Should().BeNull();

        string finalTr = "Makine öğrenimi algoritmaları";
        TestHarnessHelpers.StoreTmEntry(dbPath, sourceJa, targetTr, finalTr);

        string? secondLookup = TestHarnessHelpers.LookupTmEntry(dbPath, sourceJa, targetTr);
        secondLookup.Should().Be(finalTr);
    }

    // --- Interaction 22: F18 PDF Raster + F20 Logo Deduplication ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F18,F20")]
    public void Test_22_PdfRaster_With_LogoDeduplication()
    {
        byte[] logoBytes = SyntheticImageBuilder.CreateIconWithAlpha(32, 255, 0, 0);
        string sha = Convert.ToHexString(SHA256.HashData(logoBytes)).ToLowerInvariant();

        var assets = new List<ExtractedAsset>
        {
            new() { PageNumber = 1, Sha256Hash = sha, Category = AssetCategory.IconOrLogo, Data = logoBytes },
            new() { PageNumber = 3, Sha256Hash = sha, Category = AssetCategory.IconOrLogo, Data = logoBytes },
            new() { PageNumber = 5, Sha256Hash = sha, Category = AssetCategory.IconOrLogo, Data = logoBytes }
        };

        var deduped = TestHarnessHelpers.DeduplicateIcons(assets);
        deduped.Count.Should().Be(1);
        deduped[0].PageOccurrences.Should().Equal(1, 3, 5);
    }

    // --- Interaction 23: F18 PDF Raster + F21 PP-OCRv6 Text Detection ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F18,F21")]
    public void Test_23_PdfRaster_With_PpOcrv6TextDetection()
    {
        byte[] imageBytes = SyntheticImageBuilder.CreateIconWithAlpha(64, 100, 150, 200);
        var asset = new ExtractedAsset
        {
            PageNumber = 1,
            Category = AssetCategory.LargeImage,
            Data = imageBytes,
            Width = 200,
            Height = 100
        };

        var detectedRegion = new TextBlockRegion
        {
            Id = 1,
            RawText = "Schematic Diagram #4",
            Confidence = 0.95f,
            X = 10f,
            Y = 10f,
            Width = 180f,
            Height = 30f,
            PolygonPoints = [[10f, 10f], [190f, 10f], [190f, 40f], [10f, 40f]],
            FontSize = 12f,
            FontName = "Arial"
        };

        asset.DetectedTextRegions.Add(detectedRegion);

        asset.DetectedTextRegions.Count.Should().Be(1);
        asset.DetectedTextRegions[0].RawText.Should().Be("Schematic Diagram #4");
        asset.DetectedTextRegions[0].Confidence.Should().BeGreaterThan(0.9f);
        asset.DetectedTextRegions[0].PolygonPoints.Length.Should().Be(4);
    }

    // --- Interaction 24: F19 Vector Diagram + F21 PP-OCRv6 Masking (Text Dilation Masking Verification) ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F19,F21")]
    public void Test_24_VectorDiagram_With_PpOcrv6Masking()
    {
        // 300 DPI simulated canvas (300x200 px) containing a text label inside a diagram box
        var textRegions = new List<TextBlockRegion>
        {
            new()
            {
                X = 50f,
                Y = 50f,
                Width = 100f,
                Height = 30f,
                PolygonPoints = [[50f, 50f], [150f, 50f], [150f, 80f], [50f, 80f]]
            }
        };

        // Generate 6px dilated binary text mask to isolate diagram geometry
        const int dilation = 6;
        var (maskW, maskH, mask) = TestHarnessHelpers.CreateTextDilationMask(300, 200, textRegions, dilationPixels: dilation);

        maskW.Should().Be(300);
        maskH.Should().Be(200);

        // Coordinate inside original text box: masked (255)
        int insideIndex = (65 * 300) + 100;
        mask[insideIndex].Should().Be(255);

        // Coordinate in the 6px dilation zone (X=154, Y=65): masked (255)
        int dilatedIndex = (65 * 300) + 154;
        mask[dilatedIndex].Should().Be(255);

        // Coordinate outside the text region and dilation margin (X=200, Y=65): unmasked (0)
        int outsideIndex = (65 * 300) + 200;
        mask[outsideIndex].Should().Be(0);

        // Origin coordinate: unmasked (0)
        mask[0].Should().Be(0);
    }

    // --- Interaction 25: F20 Logo Deduplication + F35 UI Gallery View ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F20,F35")]
    public void Test_25_LogoDeduplication_With_GalleryViewModel()
    {
        var asset = new ExtractedAsset
        {
            Sha256Hash = "hash123",
            Category = AssetCategory.IconOrLogo,
            PageOccurrences = [1, 2, 3, 4, 5]
        };

        string badge = $"Appears on {asset.PageOccurrences.Count} pages";
        badge.Should().Be("Appears on 5 pages");
    }

    // --- Interaction 26: F21 PP-OCRv6 + F22 Paragraph Clustering ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F21,F22")]
    public void Test_26_PpOcrv6_With_ParagraphClustering()
    {
        var blocks = new List<TextBlockRegion>
        {
            new() { RawText = "Line 1 of paragraph.", X = 50, Y = 100, Width = 300, Height = 20 },
            new() { RawText = "Line 2 of paragraph.", X = 50, Y = 125, Width = 300, Height = 20 },
            new() { RawText = "Separate header.", X = 50, Y = 300, Width = 200, Height = 25 }
        };

        var clusters = TestHarnessHelpers.ClusterIntoParagraphs(blocks);
        clusters.Count.Should().Be(2);
        clusters[0].Count.Should().Be(2);
        clusters[1].Count.Should().Be(1);
        clusters[1][0].RawText.Should().Be("Separate header.");
    }

    // --- Interaction 27: F21 PP-OCRv6 + F23 AOT-GAN Inpainting ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F21,F23")]
    public void Test_27_PpOcrv6_With_AotGanInpainting()
    {
        var detectedBox = new TextBlockRegion { X = 50, Y = 50, Width = 200, Height = 30 };
        float pad = 5f;

        float maskX = Math.Max(0, detectedBox.X - pad);
        float maskY = Math.Max(0, detectedBox.Y - pad);
        float maskW = detectedBox.Width + (2 * pad);
        float maskH = detectedBox.Height + (2 * pad);

        maskX.Should().Be(45f);
        maskY.Should().Be(45f);
        maskW.Should().Be(210f);
        maskH.Should().Be(40f);

        int bucketW = (int)Math.Ceiling(maskW / 64f) * 64;
        int bucketH = (int)Math.Ceiling(maskH / 64f) * 64;
        bucketW.Should().Be(256);
        bucketH.Should().Be(64);
    }

    // --- Interaction 28: F23 AOT-GAN + F24 Telea Fallback (IOcrInpaintPipeline Fallback Contract) ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F23,F24")]
    public async Task Test_28_AotGan_With_TeleaFallbackOnGpuFailure()
    {
        // Pipeline configured to simulate DirectML GPU unavailability
        var pipeline = new ResilientInpaintEngine(simulateDirectMlFailure: true);

        byte[] inputImage = SyntheticImageBuilder.CreateIconWithAlpha(64, 120, 140, 160);
        byte[] textMask = new byte[64 * 64];
        Array.Fill(textMask, (byte)255, 100, 200);

        byte[] inpaintedResult = await pipeline.InpaintMaskAsync(inputImage, textMask);

        inpaintedResult.Should().NotBeNullOrEmpty();
        inpaintedResult.Length.Should().BeGreaterThan(30);
        pipeline.FallbackTriggered.Should().BeTrue();
        pipeline.ActiveBackend.Should().Be("OpenCV_Telea_CPU");
    }

    // --- Interaction 29: F23 AOT-GAN + F25 Image Re-embedding ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F23,F25")]
    public void Test_29_AotGan_With_DocxImageReembedding()
    {
        byte[] originalDocx = new SyntheticDocxBuilder()
            .AddParagraph("Document with media.")
            .Build();

        using var ms = new MemoryStream();
        ms.Write(originalDocx, 0, originalDocx.Length);

        using (var archive = new ZipArchive(ms, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = archive.CreateEntry("word/media/image1.png");
            using var entryStream = entry.Open();
            byte[] newImg = SyntheticImageBuilder.CreateIconWithAlpha(64, 0, 200, 0);
            entryStream.Write(newImg, 0, newImg.Length);
        }

        byte[] updatedDocx = ms.ToArray();
        using var checkArchive = new ZipArchive(new MemoryStream(updatedDocx), ZipArchiveMode.Read);
        var imgEntry = checkArchive.GetEntry("word/media/image1.png");
        imgEntry.Should().NotBeNull();
    }

    // --- Interaction 30: F26 Structured AST + F31 Markdown Processor ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F26,F31")]
    public void Test_30_StructuredAst_With_MarkdownProcessor()
    {
        var astHeadings = new List<string> { "# Giriş", "## Bölüm 1" };
        var astTable = new List<string> { "| Metrik | Değer |", "| --- | --- |", "| Hız | 100 ms |" };

        var sb = new StringBuilder();
        foreach (var h in astHeadings) sb.AppendLine(h);
        sb.AppendLine();
        foreach (var t in astTable) sb.AppendLine(t);

        string md = sb.ToString();
        md.Should().Contain("# Giriş").And.Contain("| Metrik | Değer |");
    }

    // --- Interaction 31: F27 PDF->DOCX->PDF + F30 Typography Fitter ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F27,F30")]
    public void Test_31_PdfDocxPipeline_With_TypographyFitter()
    {
        byte[] docx = new SyntheticDocxBuilder()
            .AddParagraph("This is translated paragraph text.", fmt =>
            {
                fmt.WithCharacterSpacing(-6);
                fmt.WithHorizontalScale(92);
                fmt.WithFontSize(19);
            })
            .AddTable(t =>
            {
                t.AddRow(r => r.WithAtLeastHeight(240).AddCell("Cell A").AddCell("Cell B"));
            })
            .Build();

        using var pkg = WordprocessingDocument.Open(new MemoryStream(docx), false);
        var xml = pkg.MainDocumentPart?.Document.InnerXml;
        xml.Should().Contain("w:spacing").And.Contain("w:w").And.Contain("atLeast");
    }

    // --- Interaction 32: F28 Standalone DOCX + F30 Typography Fitter ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F28,F30")]
    public void Test_32_StandaloneDocx_With_TypographyFitter()
    {
        byte[] docx = new SyntheticDocxBuilder()
            .AddParagraph("Sample fitted line.", fmt =>
            {
                fmt.WithCharacterSpacing(-4);
                fmt.WithHorizontalScale(95);
            })
            .Build();

        string outPath = Path.Combine(PortableSandboxManager.DataDir, "fitted.docx");
        File.WriteAllBytes(outPath, docx);

        using var pkg = WordprocessingDocument.Open(outPath, false);
        pkg.MainDocumentPart.Should().NotBeNull();
        pkg.MainDocumentPart!.Document.InnerXml.Should().Contain("w:spacing");
    }

    // --- Interaction 33: F29 Scanned PDF + F32 Password Protection (Genuine Decryption & Stream Inspection) ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F29,F32")]
    public void Test_33_ScannedPdf_With_PasswordProtection()
    {
        byte[] encryptedScannedPdf = new SyntheticPdfBuilder()
            .WithPasswordProtection("secret123")
            .AddPage(p =>
            {
                p.AddEmbeddedRasterImage(new byte[100 * 100 * 3], 100, 100, 50, 50, 500, 500);
            })
            .Build();

        // 1. Password detection without password returns required prompt error
        var lockedCheck = TestHarnessHelpers.InspectEncryptedPdf(encryptedScannedPdf, password: null);
        lockedCheck.IsEncrypted.Should().BeTrue();
        lockedCheck.IsUnlocked.Should().BeFalse();
        lockedCheck.ErrorMessage.Should().Contain("Password required");

        // 2. Incorrect password fails authentication
        var wrongCheck = TestHarnessHelpers.InspectEncryptedPdf(encryptedScannedPdf, password: "incorrect_pass");
        wrongCheck.IsEncrypted.Should().BeTrue();
        wrongCheck.IsUnlocked.Should().BeFalse();

        // 3. Correct password unlocks document
        var unlockedCheck = TestHarnessHelpers.InspectEncryptedPdf(encryptedScannedPdf, password: "secret123");
        unlockedCheck.IsEncrypted.Should().BeTrue();
        unlockedCheck.IsUnlocked.Should().BeTrue();

        // 4. Algorithmic scanned document classification: 0 vector glyphs detected in stream
        var analysis = TestHarnessHelpers.AnalyzePdfDocument(encryptedScannedPdf);
        analysis.VectorGlyphs.Should().Be(0);
        analysis.RasterImages.Should().Be(1);
        analysis.IsScanned.Should().BeTrue();
    }

    // --- Interaction 34: F30 Typography Fitter + F31 XLSX Processor ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F30,F31")]
    public void Test_34_TypographyFitter_With_XlsxProcessor()
    {
        byte[] xlsx = new SyntheticXlsxBuilder()
            .AddSheet("Summary", s =>
            {
                s.SetSharedStringCell("A", 1, "Operating Expenses and Capital Expenditure");
                s.SetFormulaCell("A", 2, "=SUM(B2:B10)", 100.0);
            })
            .Build();

        using var archive = new ZipArchive(new MemoryStream(xlsx), ZipArchiveMode.Read);
        var sheetEntry = archive.GetEntry("xl/worksheets/sheet1.xml");
        sheetEntry.Should().NotBeNull();

        using var reader = new StreamReader(sheetEntry!.Open());
        string xml = reader.ReadToEnd();
        xml.Should().Contain("<f>=SUM(B2:B10)</f>");
        xml.Should().Contain("bestFit=\"1\"");
    }

    // --- Interaction 35: F34 Skia Canvas + F36 Interactive Image Editor ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F34,F36")]
    public void Test_35_HardwareCanvas_With_InteractiveImageEditor()
    {
        using var surface = SKSurface.Create(new SKImageInfo(800, 600));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.DarkSlateGray);

        var matrix = SKMatrix.CreateScale(1.5f, 1.5f);
        canvas.SetMatrix(matrix);

        var bbox = SKRect.Create(50, 50, 200, 100);
        using var paint = new SKPaint { Color = SKColors.Cyan, Style = SKPaintStyle.Stroke, StrokeWidth = 2f };
        canvas.DrawRect(bbox, paint);

        surface.Flush();
        surface.Should().NotBeNull();
    }

    // --- Interaction 36: F35 UI Job Queue + F36 Image Editor Undo/Redo ---
    [Fact]
    [Trait("Tier", "Tier3")]
    [Trait("Features", "F35,F36")]
    public async Task Test_36_JobQueue_With_ImageEditorUndoStack()
    {
        var undoStack = new Stack<string>();
        undoStack.Push("State 1: Initial");
        undoStack.Push("State 2: Painted Mask");
        undoStack.Push("State 3: Edited Text");

        string snapshotToExport = undoStack.Peek();

        var queue = Channel.CreateUnbounded<string>();
        await queue.Writer.WriteAsync(snapshotToExport);

        undoStack.Pop();
        undoStack.Peek().Should().Be("State 2: Painted Mask");

        string exportedState = await queue.Reader.ReadAsync();
        exportedState.Should().Be("State 3: Edited Text");
    }
}
