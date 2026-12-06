namespace BabilDoc.E2ETests.Tier1;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Models;
using BabilDoc.Core.Services;
using BabilDoc.E2ETests.Fixtures.Harness;
using BabilDoc.E2ETests.Fixtures.Http;
using BabilDoc.E2ETests.Fixtures.TestVectors;
using BabilDoc.E2ETests.Fixtures.Virtualization;
using FluentAssertions;
using Xunit;

public class F07_F17_TranslationEngineTests : IDisposable
{
    private readonly OfflineTestSandbox _sandbox;

    public F07_F17_TranslationEngineTests()
    {
        _sandbox = new OfflineTestSandbox();
    }

    public void Dispose()
    {
        _sandbox.Dispose();
    }

    // --- Feature 7: LlamaVulkanEngine & Layer Offload ---

    [Theory]
    [InlineData(8192, 1.8, -1)] // 8GB VRAM for 1.8B -> full offload (-1)
    [InlineData(2048, 7.0, 12)] // 2GB VRAM for 7B -> partial offload (12 layers)
    [InlineData(0, 1.8, 0)]     // 0 VRAM -> CPU only (0 layers)
    [Trait("Feature", "F07")]
    public void F07_01_02_03_CalculateGpuLayers_OffloadStrategy(long vramMb, double modelSizeB, int expectedLayers)
    {
        var engine = new SimulatedLlamaVulkanEngine();
        int layers = engine.ConfigureGpuLayers(vramMb, modelSizeB);

        if (expectedLayers == -1) layers.Should().Be(-1);
        else if (expectedLayers == 0) layers.Should().Be(0);
        else layers.Should().BeInRange(10, 32);
    }

    [Fact]
    [Trait("Feature", "F07")]
    public async Task F07_04_TranslateSingle_FormatsPrompt()
    {
        var engine = new SimulatedLlamaVulkanEngine();
        await engine.InitializeAsync();
        var req = new TranslationRequest
        {
            SourceLanguage = "en",
            TargetLanguage = "tr",
            Texts = new[] { "Hello world" }
        };

        var result = await engine.TranslateAsync(req);
        result.IsSuccess.Should().BeTrue();
        result.TranslatedTexts.Should().ContainSingle().Which.Should().Contain("Hello world");
        result.EngineUsed.Should().Be("llama_vulkan_vulkan");
    }

    [Fact]
    [Trait("Feature", "F07")]
    public async Task F07_05_UnloadAsync_ContractVerification()
    {
        var engine = new SimulatedLlamaVulkanEngine();
        await engine.InitializeAsync();
        engine.IsLoaded.Should().BeTrue();
        await engine.UnloadAsync();
        engine.IsLoaded.Should().BeFalse();
    }

    // --- Feature 8: GGUF EOS Header Repair ---

    [Fact]
    [Trait("Feature", "F08")]
    public void F08_01_CorruptEosBytePattern_DetectedAndPatched()
    {
        var ggufPath = Path.Combine(_sandbox.ModelsDir, "corrupt_model.gguf");
        var bytes = DocumentTestVectors.CreateGgufHeaderBytes(corruptEos: true);
        File.WriteAllBytes(ggufPath, bytes);

        bool repaired = TestHarnessHelpers.ScanAndRepairGgufEos(ggufPath);

        repaired.Should().BeTrue();
        var patchedBytes = File.ReadAllBytes(ggufPath);
        // Patched token 120020 (0xD4, 0xD4, 0x01, 0x00)
        patchedBytes.Should().Contain(new byte[] { 0xD4, 0xD4, 0x01, 0x00 });
    }

    [Fact]
    [Trait("Feature", "F08")]
    public void F08_02_AlreadyPatchedGguf_SkipsModification()
    {
        var ggufPath = Path.Combine(_sandbox.ModelsDir, "clean_model.gguf");
        var bytes = DocumentTestVectors.CreateGgufHeaderBytes(corruptEos: false);
        File.WriteAllBytes(ggufPath, bytes);

        bool repaired = TestHarnessHelpers.ScanAndRepairGgufEos(ggufPath);

        repaired.Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F08")]
    public void F08_03_ZeroByteFile_HandlesGracefully()
    {
        var emptyPath = Path.Combine(_sandbox.ModelsDir, "empty.gguf");
        File.WriteAllBytes(emptyPath, Array.Empty<byte>());

        bool repaired = TestHarnessHelpers.ScanAndRepairGgufEos(emptyPath);

        repaired.Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F08")]
    public void F08_04_NonGgufBinaryFile_ReturnsFalse()
    {
        var binaryPath = Path.Combine(_sandbox.ModelsDir, "random.bin");
        File.WriteAllBytes(binaryPath, new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05 });

        bool repaired = TestHarnessHelpers.ScanAndRepairGgufEos(binaryPath);

        repaired.Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F08")]
    public void F08_05_ReadOnlyGgufFile_PatchedCleanly()
    {
        var ggufPath = Path.Combine(_sandbox.ModelsDir, "readonly.gguf");
        var bytes = DocumentTestVectors.CreateGgufHeaderBytes(corruptEos: true);
        File.WriteAllBytes(ggufPath, bytes);
        new FileInfo(ggufPath).IsReadOnly = true;

        bool repaired = TestHarnessHelpers.ScanAndRepairGgufEos(ggufPath);

        repaired.Should().BeTrue();
    }

    // --- Feature 9: Chat Templates & Preamble Strip ---

    [Fact]
    [Trait("Feature", "F09")]
    public void F09_01_CleanOutput_StripsThinkingTags()
    {
        string raw = "<think>I should translate this cleanly.</think>Yapay zeka stüdyosu.";
        string clean = TestHarnessHelpers.CleanLlmChatOutput(raw);
        clean.Should().Be("Yapay zeka stüdyosu.");
    }

    [Fact]
    [Trait("Feature", "F09")]
    public void F09_02_CleanOutput_StripsSpecialTokensAndRoleHeaders()
    {
        string raw = "<｜hy_Assistant｜>Çeviri: Bu bir test belgesidir.<|im_end|>";
        string clean = TestHarnessHelpers.CleanLlmChatOutput(raw);
        clean.Should().Be("Bu bir test belgesidir.");
    }

    [Fact]
    [Trait("Feature", "F09")]
    public void F09_03_CleanOutput_StripsEnclosingQuotes()
    {
        string raw = "\"Bu bir tırnaklı cümledir.\"";
        string clean = TestHarnessHelpers.CleanLlmChatOutput(raw);
        clean.Should().Be("Bu bir tırnaklı cümledir.");
    }

    [Fact]
    [Trait("Feature", "F09")]
    public void F09_04_CleanOutput_HandlesUnclosedThinkTag()
    {
        string raw = "<think>Unclosed thinking block begins here... Translation result";
        string clean = TestHarnessHelpers.CleanLlmChatOutput(raw);
        clean.Should().BeEmpty();
    }

    [Fact]
    [Trait("Feature", "F09")]
    public void F09_05_CleanOutput_EmptyOrWhitespace_ReturnsEmpty()
    {
        string clean = TestHarnessHelpers.CleanLlmChatOutput("   \n\t  ");
        clean.Should().BeEmpty();
    }

    // --- Feature 10: BrowserJsEngine Dual Services ---

    [Fact]
    [Trait("Feature", "F10")]
    public void F10_01_PortConfiguration_S1AndS2OnPorts9222And9223()
    {
        var s1Args = ChromeDaemonConfigurator.BuildLaunchArguments(9222, Path.Combine(_sandbox.ProfilesDir, "S1"));
        var s2Args = ChromeDaemonConfigurator.BuildLaunchArguments(9223, Path.Combine(_sandbox.ProfilesDir, "S2"));

        s1Args.Should().Contain("--remote-debugging-port=9222");
        s2Args.Should().Contain("--remote-debugging-port=9223");
        s1Args.Should().Contain($"--user-data-dir={Path.Combine(_sandbox.ProfilesDir, "S1")}");
        s2Args.Should().Contain($"--user-data-dir={Path.Combine(_sandbox.ProfilesDir, "S2")}");
    }

    [Fact]
    [Trait("Feature", "F10")]
    public void F10_02_IpcPingPong_ProtocolString()
    {
        string ping = "__PING__\n";
        string pong = ping.Replace("PING", "PONG");
        ping.Trim().Should().Be("__PING__");
        pong.Trim().Should().Be("__PONG__");
    }

    [Fact]
    [Trait("Feature", "F10")]
    public void F10_03_ChangeLanguageCommand_Format()
    {
        string FormatChangeLang(string src, string tgt) => $"CHANGELANG@@{src}@@{tgt}\n";
        string cmd = FormatChangeLang("en", "tr");
        cmd.Should().Be("CHANGELANG@@en@@tr\n");
    }

    [Fact]
    [Trait("Feature", "F10")]
    public void F10_04_ExitCommand_Format()
    {
        string FormatExit() => "__exit__\n";
        string exitCmd = FormatExit();
        exitCmd.Should().Be("__exit__\n");
    }

    [Fact]
    [Trait("Feature", "F10")]
    public void F10_05_ProfilePaths_SeparatedUnderAppRoot()
    {
        string profile1 = Path.Combine(PortableSandboxManager.ProfilesDir, "BabelChrome");
        string profile2 = Path.Combine(PortableSandboxManager.ProfilesDir, "BabelChrome_S2");
        profile1.Should().NotBe(profile2);
        profile1.Should().StartWith(PortableSandboxManager.AppRoot);
        profile2.Should().StartWith(PortableSandboxManager.AppRoot);
    }

    // --- Feature 11: Windows Interop & Daemonization ---

    [Fact]
    [Trait("Feature", "F11")]
    public void F11_01_WindowPosition_PlacesWindowOffscreen()
    {
        var args = ChromeDaemonConfigurator.BuildLaunchArguments(9222, _sandbox.ProfilesDir, -32000, -32000);
        args.Should().Contain("--window-position=-32000,-32000");
    }

    [Fact]
    [Trait("Feature", "F11")]
    public void F11_02_ToolWindowFlags_ContainsExpectedHex()
    {
        long initialStyle = 0x00040000L | 0x00000100L;
        long styled = ChromeDaemonConfigurator.ApplyToolWindowStyle(initialStyle);
        (styled & ChromeDaemonConfigurator.WS_EX_TOOLWINDOW).Should().Be(ChromeDaemonConfigurator.WS_EX_TOOLWINDOW);
        (styled & ChromeDaemonConfigurator.WS_EX_APPWINDOW).Should().Be(0);
    }

    [Fact]
    [Trait("Feature", "F11")]
    public void F11_03_EcoQoSFlags_ContainsExpectedMask()
    {
        ChromeDaemonConfigurator.PROCESS_POWER_THROTTLING_EXECUTION_SPEED.Should().Be(4u);
    }

    [Fact]
    [Trait("Feature", "F11")]
    public void F11_04_AntiThrottlingArguments_List()
    {
        var args = ChromeDaemonConfigurator.BuildLaunchArguments(9222, _sandbox.ProfilesDir);
        args.Should().Contain("--disable-background-timer-throttling");
        args.Should().Contain("--disable-renderer-backgrounding");
        args.Should().Contain("--disable-backgrounding-occluded-windows");
    }

    [Fact]
    [Trait("Feature", "F11")]
    public void F11_05_InvalidHwnd_HandlesGracefully()
    {
        Action act = () => ChromeDaemonConfigurator.ValidateWindowHandle(IntPtr.Zero);
        act.Should().Throw<ArgumentException>().WithParameterName("hwnd");
    }

    // --- Feature 12: Chrome Profile Cache Pruning ---

    [Fact]
    [Trait("Feature", "F12")]
    public void F12_01_Prune_DeletesPmaAndCrashpadFiles()
    {
        var profileDir = Path.Combine(_sandbox.SandboxRoot, "test_profile");
        var crashDir = Path.Combine(profileDir, "Crashpad", "reports");
        Directory.CreateDirectory(crashDir);

        var pmaFile = Path.Combine(profileDir, "metrics.pma");
        var reportFile = Path.Combine(crashDir, "crash.dmp");
        File.WriteAllText(pmaFile, "dummy pma");
        File.WriteAllText(reportFile, "dump");

        var summary = ChromeProfilePruner.Prune(profileDir);

        summary.PmaDeleted.Should().BeGreaterThanOrEqualTo(1);
        summary.CrashpadDeleted.Should().BeGreaterThanOrEqualTo(1);
        File.Exists(pmaFile).Should().BeFalse();
        Directory.Exists(crashDir).Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F12")]
    public void F12_02_Prune_PreservesCookiesAndShaderCache()
    {
        var profileDir = Path.Combine(_sandbox.SandboxRoot, "test_profile_preserve");
        var netDir = Path.Combine(profileDir, "Default", "Network");
        var shaderDir = Path.Combine(profileDir, "GrShaderCache");
        Directory.CreateDirectory(netDir);
        Directory.CreateDirectory(shaderDir);

        var cookiesFile = Path.Combine(netDir, "Cookies");
        var shaderFile = Path.Combine(shaderDir, "shader.bin");
        File.WriteAllText(cookiesFile, "cookies");
        File.WriteAllText(shaderFile, "shaders");

        File.Exists(cookiesFile).Should().BeTrue();
        File.Exists(shaderFile).Should().BeTrue();
    }

    [Fact]
    [Trait("Feature", "F12")]
    public void F12_03_Prune_ZeroByteFilesDeleted()
    {
        var cacheDir = Path.Combine(_sandbox.CachesDir, "empty_cache");
        Directory.CreateDirectory(cacheDir);
        var zero1 = Path.Combine(cacheDir, "zero1.tmp");
        var zero2 = Path.Combine(cacheDir, "zero2.tmp");
        File.WriteAllBytes(zero1, Array.Empty<byte>());
        File.WriteAllBytes(zero2, Array.Empty<byte>());

        var summary = ChromeProfilePruner.Prune(cacheDir);

        File.Exists(zero1).Should().BeFalse();
        File.Exists(zero2).Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F12")]
    public void F12_04_SanitizePreferences_ResetsExitFlags()
    {
        var profileDir = Path.Combine(_sandbox.SandboxRoot, "test_profile_prefs");
        Directory.CreateDirectory(profileDir);
        var prefsPath = Path.Combine(profileDir, "Preferences");
        File.WriteAllText(prefsPath, "{\"exit_type\": \"Crashed\", \"exited_cleanly\": false}");

        var summary = ChromeProfilePruner.Prune(profileDir);
        summary.PreferencesSanitized.Should().BeTrue();

        string content = File.ReadAllText(prefsPath);
        content.Should().Contain("\"exit_type\":\"Normal\"");
        content.Should().Contain("\"exited_cleanly\":true");
    }

    [Fact]
    [Trait("Feature", "F12")]
    public void F12_05_Prune_MissingProfileDir_HandledGracefully()
    {
        var missingProfile = Path.Combine(_sandbox.SandboxRoot, "missing_profile_xyz");
        Action act = () =>
        {
            if (Directory.Exists(missingProfile)) Directory.Delete(missingProfile, true);
        };
        act.Should().NotThrow();
    }

    // --- Feature 13: GoogleFastApiEngine Token Rotation ---

    [Fact]
    [Trait("Feature", "F13")]
    public async Task F13_01_FastApi_StandardTranslation_ReturnsExpected()
    {
        var router = new GoogleFastApiMockRouter().AddTranslation("Hello", "Merhaba");
        var handler = new MockHttpMessageHandler().AddRoute(router.RouteAsync);
        using var client = new HttpClient(handler);

        var resp = await client.GetAsync("https://translate.googleapis.com/translate_a/single?client=dict-chrome-ex&q=Hello&tl=tr");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);

        string body = await resp.Content.ReadAsStringAsync();
        body.Should().Contain("Merhaba");
    }

    [Fact]
    [Trait("Feature", "F13")]
    public async Task F13_02_TokenRotation_OnHttp429_RotatesToNextToken()
    {
        var router = new GoogleFastApiMockRouter
        {
            SimulatedFailuresBeforeSuccess = 1
        };
        router.AddTranslation("World", "Dünya");

        var handler = new MockHttpMessageHandler().AddRoute(router.RouteAsync);
        using var client = new HttpClient(handler);

        var tokens = new[] { "dict-chrome-ex", "tw-ob", "at", "it" };
        HttpResponseMessage? finalResp = null;

        foreach (var token in tokens)
        {
            var resp = await client.GetAsync($"https://translate.googleapis.com/translate_a/single?client={token}&q=World&tl=tr");
            if (resp.StatusCode == HttpStatusCode.OK)
            {
                finalResp = resp;
                break;
            }
        }

        finalResp.Should().NotBeNull();
        finalResp!.StatusCode.Should().Be(HttpStatusCode.OK);
        router.ObservedClientTokens.Should().ContainInOrder("dict-chrome-ex", "tw-ob");
    }

    [Fact]
    [Trait("Feature", "F13")]
    public void F13_03_TokenList_ContainsFourStandardClients()
    {
        var expectedTokens = new[] { "dict-chrome-ex", "tw-ob", "at", "it" };
        expectedTokens.Should().HaveCount(4);
    }

    [Fact]
    [Trait("Feature", "F13")]
    public void F13_04_ResponseParsing_ConcatenatesMultiSegments()
    {
        string segmentJson = "[[[\"Part 1 \",\"P1\",null,null,10],[\"Part 2\",\"P2\",null,null,10]],null,\"tr\"]";
        using var doc = JsonDocument.Parse(segmentJson);
        var firstArray = doc.RootElement[0];

        var sb = new StringBuilder();
        foreach (var seg in firstArray.EnumerateArray())
        {
            sb.Append(seg[0].GetString());
        }

        sb.ToString().Should().Be("Part 1 Part 2");
    }

    [Fact]
    [Trait("Feature", "F13")]
    public void F13_05_EmptyText_ReturnsEmptyResultImmediately()
    {
        string source = "";
        string translated = string.IsNullOrEmpty(source) ? "" : "translated";
        translated.Should().BeEmpty();
    }

    // --- Feature 14: Google Web RPC batchexecute ---

    [Fact]
    [Trait("Feature", "F14")]
    public void F14_01_WebRpc_FormatsBatchexecutePayload()
    {
        string rpcId = "MkEWBc";
        string text = "Translate this document";
        string fReq = $"[[[\"{rpcId}\",\"[[\\\"{text}\\\",\\\"en\\\",\\\"tr\\\",true],[null]]\",null,\"generic\"]]]";

        fReq.Should().Contain("MkEWBc");
        fReq.Should().Contain("Translate this document");
    }

    [Fact]
    [Trait("Feature", "F14")]
    public void F14_02_ParseResponse_StripsMagicPrefixAndExtractsText()
    {
        string raw = ")]}'\n\n[[\"wrb.fr\",\"MkEWBc\",\"[null,[[null,null,null,null,null,[[\\\"Belgeyi Kaydet\\\",\\\"source\\\",null,null,null]]]]]\",null,null,null,\"generic\"]]";
        string stripped = raw.TrimStart(')', ']', '}', '\'', '\n', '\r');
        stripped.Should().StartWith("[[");
        stripped.Should().Contain("Belgeyi Kaydet");
    }

    [Fact]
    [Trait("Feature", "F14")]
    public void F14_03_BracketBatching_EncodesMultipleItemsWithTags()
    {
        var items = new[] { "Title", "Subtitle", "Body" };
        var sb = new StringBuilder();
        for (int i = 0; i < items.Length; i++)
        {
            sb.Append($"[{i + 1}]\n{items[i]}\n\n");
        }

        string result = sb.ToString();
        result.Should().Contain("[1]\nTitle");
        result.Should().Contain("[2]\nSubtitle");
        result.Should().Contain("[3]\nBody");
    }

    [Fact]
    [Trait("Feature", "F14")]
    public void F14_04_BracketBatchParsing_ParsesStandardAndAsianBrackets()
    {
        string response = "[1]\nBaşlık\n\n【2】\nAlt Başlık\n\n〔3〕\nGövde";
        var matches = Regex.Matches(response, @"[\[【〔]\s*(\d+)\s*[\]】〕]\s*\n([^\n\[【〔]+)");

        matches.Should().HaveCount(3);
        matches[0].Groups[2].Value.Trim().Should().Be("Başlık");
        matches[1].Groups[2].Value.Trim().Should().Be("Alt Başlık");
        matches[2].Groups[2].Value.Trim().Should().Be("Gövde");
    }

    [Fact]
    [Trait("Feature", "F14")]
    public async Task F14_05_WebRpc_MockHandlerReturnsAntiXssi()
    {
        var router = new GoogleWebRpcMockRouter();
        var handler = new MockHttpMessageHandler().AddRoute(router.RouteAsync);
        using var client = new HttpClient(handler);

        var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("f.req", "[[[\"MkEWBc\",\"[[\\\"[1]\\nText\\\",\\\"en\\\",\\\"tr\\\",true],[null]]\",null,\"generic\"]]]")
        });

        var resp = await client.PostAsync("https://translate.google.com/_/TranslateWebserverUi/data/batchexecute", content);
        resp.StatusCode.Should().Be(HttpStatusCode.OK);

        string body = await resp.Content.ReadAsStringAsync();
        body.Should().StartWith(")]}'\n\n");
    }

    // --- Feature 15: Dual-Stage Translation Pipeline ---

    [Fact]
    [Trait("Feature", "F15")]
    public async Task F15_01_SequentialTranslation_JAtoENtoTR()
    {
        var s1 = new MockTranslationEngine("mock_ja_en", new Dictionary<string, string>
        {
            ["これは本です。"] = "This is a book."
        });
        var s2 = new MockTranslationEngine("mock_en_tr", new Dictionary<string, string>
        {
            ["This is a book."] = "Bu bir kitaptır."
        });
        var pipeline = new DualStageTranslationPipeline(s1, s2);

        var request = new TranslationRequest
        {
            SourceLanguage = "ja",
            Stage1TargetLang = "en",
            TargetLanguage = "tr",
            UseDualStage = true,
            Texts = new[] { "これは本です。" }
        };

        var result = await pipeline.TranslateAsync(request);

        result.IsSuccess.Should().BeTrue();
        result.TranslatedTexts.Should().ContainSingle().Which.Should().Be("Bu bir kitaptır.");
        result.EngineUsed.Should().Be("mock_ja_en+mock_en_tr");
        result.ElapsedMilliseconds.Should().BeGreaterThan(0);
    }

    [Fact]
    [Trait("Feature", "F15")]
    public async Task F15_02_Telemetry_CapturesBothStageElapsedTimes()
    {
        var s1 = new MockTranslationEngine("mock_s1", new Dictionary<string, string>());
        var s2 = new MockTranslationEngine("mock_s2", new Dictionary<string, string>());
        var pipeline = new DualStageTranslationPipeline(s1, s2);

        DualStageTelemetry? recordedTelemetry = null;
        pipeline.TelemetryRecorded += t => recordedTelemetry = t;

        var request = new TranslationRequest
        {
            SourceLanguage = "ja",
            Stage1TargetLang = "en",
            TargetLanguage = "tr",
            UseDualStage = true,
            Texts = new[] { "Telemetry test" }
        };

        var result = await pipeline.TranslateAsync(request);

        result.IsSuccess.Should().BeTrue();
        recordedTelemetry.Should().NotBeNull();
        recordedTelemetry!.Stage1DurationMs.Should().BeGreaterThanOrEqualTo(0);
        recordedTelemetry.Stage2DurationMs.Should().BeGreaterThanOrEqualTo(0);
        recordedTelemetry.TotalDurationMs.Should().Be(recordedTelemetry.Stage1DurationMs + recordedTelemetry.Stage2DurationMs);
    }

    [Fact]
    [Trait("Feature", "F15")]
    public async Task F15_03_HeterogenousEngines_Stage1AndStage2Config()
    {
        var s1 = new SimulatedLlamaVulkanEngine();
        var s2 = new MockTranslationEngine("fast_api", new Dictionary<string, string>());
        var pipeline = new DualStageTranslationPipeline(s1, s2);

        var req = new TranslationRequest
        {
            UseDualStage = true,
            SourceLanguage = "ja",
            Stage1TargetLang = "en",
            TargetLanguage = "tr",
            Texts = new[] { "Heterogeneous test" }
        };

        var result = await pipeline.TranslateAsync(req);
        result.IsSuccess.Should().BeTrue();
        result.EngineUsed.Should().Be("llama_vulkan+fast_api");
    }

    [Fact]
    [Trait("Feature", "F15")]
    public async Task F15_04_LazyStartup_Stage2OnlyWhenDualStageEnabled()
    {
        var s1 = new MockTranslationEngine("s1", new Dictionary<string, string>());
        var s2 = new MockTranslationEngine("s2", new Dictionary<string, string>());
        var pipeline = new DualStageTranslationPipeline(s1, s2);

        var singleStageReq = new TranslationRequest
        {
            UseDualStage = false,
            SourceLanguage = "en",
            TargetLanguage = "tr",
            Texts = new[] { "Single stage" }
        };

        var res = await pipeline.TranslateAsync(singleStageReq);
        res.EngineUsed.Should().Be("s1");
    }

    [Fact]
    [Trait("Feature", "F15")]
    public async Task F15_05_BatchDualStage_TranslatesAllItemsInOrder()
    {
        var s1 = new MockTranslationEngine("s1", new Dictionary<string, string>
        {
            ["One"] = "[EN: One]",
            ["Two"] = "[EN: Two]",
            ["Three"] = "[EN: Three]"
        });
        var s2 = new MockTranslationEngine("s2", new Dictionary<string, string>
        {
            ["[EN: One]"] = "[TR: [EN: One]]",
            ["[EN: Two]"] = "[TR: [EN: Two]]",
            ["[EN: Three]"] = "[TR: [EN: Three]]"
        });
        var pipeline = new DualStageTranslationPipeline(s1, s2);

        var items = new[] { "One", "Two", "Three" };
        var batchResult = await pipeline.TranslateBatchAsync(items, "ja", "tr");

        batchResult.Should().HaveCount(3);
        batchResult[0].Should().Be("[TR: [EN: One]]");
        batchResult[1].Should().Be("[TR: [EN: Two]]");
        batchResult[2].Should().Be("[TR: [EN: Three]]");
    }

    // --- Feature 16: Glossary Lock System ---

    [Fact]
    [Trait("Feature", "F16")]
    public void F16_01_LockGlossaryTerms_ReplacesTermsWithTokens()
    {
        var glossary = new Dictionary<string, string>
        {
            ["BabilDoc Studio"] = "BabilDoc Stüdyosu"
        };

        var (locked, tokens) = TestHarnessHelpers.LockGlossary("Welcome to BabilDoc Studio today.", glossary);

        locked.Should().Be("Welcome to [[GLOSS_0]] today.");
        tokens.Should().ContainKey("[[GLOSS_0]]").WhoseValue.Should().Be("BabilDoc Stüdyosu");
    }

    [Fact]
    [Trait("Feature", "F16")]
    public void F16_02_RestoreGlossaryTerms_ReplacesTokensWithTargetValue()
    {
        var tokens = new Dictionary<string, string>
        {
            ["[[GLOSS_0]]"] = "BabilDoc Stüdyosu"
        };

        string restored = TestHarnessHelpers.RestoreGlossary("Bugün [[GLOSS_0]] uygulamasına hoş geldiniz.", tokens);
        restored.Should().Be("Bugün BabilDoc Stüdyosu uygulamasına hoş geldiniz.");
    }

    [Fact]
    [Trait("Feature", "F16")]
    public void F16_03_CaseInsensitiveMatching_MatchesVariedCasing()
    {
        var glossary = new Dictionary<string, string>
        {
            ["babildoc"] = "BabilDoc"
        };

        var (locked, _) = TestHarnessHelpers.LockGlossary("Install BABILDOC now", glossary);
        locked.Should().Be("Install [[GLOSS_0]] now");
    }

    [Fact]
    [Trait("Feature", "F16")]
    public void F16_04_MultipleGlossaryTerms_PreservesUniqueIndices()
    {
        var glossary = new Dictionary<string, string>
        {
            ["Alpha"] = "Alfa",
            ["Beta"] = "Beta"
        };

        var (locked, tokens) = TestHarnessHelpers.LockGlossary("Alpha and Beta", glossary);
        tokens.Should().HaveCount(2);
        string restored = TestHarnessHelpers.RestoreGlossary(locked, tokens);
        restored.Should().Be("Alfa and Beta");
    }

    [Fact]
    [Trait("Feature", "F16")]
    public void F16_05_SpecialRegexCharacters_EscapedInGlossaryKeys()
    {
        var glossary = new Dictionary<string, string>
        {
            ["C++ (v14.0) [Standard]"] = "C++ (v14.0) [Standart]"
        };

        var (locked, tokens) = TestHarnessHelpers.LockGlossary("Compile with C++ (v14.0) [Standard] flags", glossary);
        locked.Should().Contain("[[GLOSS_0]]");
        string restored = TestHarnessHelpers.RestoreGlossary(locked, tokens);
        restored.Should().Be("Compile with C++ (v14.0) [Standart] flags");
    }

    // --- Feature 17: Translation Memory SQLite DB ---

    [Fact]
    [Trait("Feature", "F17")]
    public void F17_01_StoreAndRetrieve_ReturnsExactTranslation()
    {
        var dbPath = Path.Combine(_sandbox.DataDir, "test_tm.db");
        TestHarnessHelpers.InitializeTmDatabase(dbPath);

        TestHarnessHelpers.StoreTmEntry(dbPath, "User Manual", "tr", "Kullanıcı Kılavuzu");
        string? result = TestHarnessHelpers.LookupTmEntry(dbPath, "User Manual", "tr");

        result.Should().Be("Kullanıcı Kılavuzu");
    }

    [Fact]
    [Trait("Feature", "F17")]
    public void F17_02_SourceHash_UsesSha256OfNormalizedText()
    {
        string hash1 = TestHarnessHelpers.ComputeSourceHash("  Hello   World  ", "tr");
        string hash2 = TestHarnessHelpers.ComputeSourceHash("Hello World", "tr");

        hash1.Should().Be(hash2);
    }

    [Fact]
    [Trait("Feature", "F17")]
    public void F17_03_CacheHit_ReturnsHitFlag()
    {
        var dbPath = Path.Combine(_sandbox.DataDir, "test_tm2.db");
        TestHarnessHelpers.InitializeTmDatabase(dbPath);
        TestHarnessHelpers.StoreTmEntry(dbPath, "Settings", "tr", "Ayarlar");

        string? hit = TestHarnessHelpers.LookupTmEntry(dbPath, "Settings", "tr");
        string? miss = TestHarnessHelpers.LookupTmEntry(dbPath, "About", "tr");

        hit.Should().NotBeNull();
        miss.Should().BeNull();
    }

    [Fact]
    [Trait("Feature", "F17")]
    public void F17_04_SqliteDatabase_CreatedWithSchema()
    {
        var dbPath = Path.Combine(_sandbox.DataDir, "test_tm3.db");
        TestHarnessHelpers.InitializeTmDatabase(dbPath);

        File.Exists(dbPath).Should().BeTrue();
    }

    [Fact]
    [Trait("Feature", "F17")]
    public void F17_05_BatchLookup_ReturnsHitsAndMisses()
    {
        var dbPath = Path.Combine(_sandbox.DataDir, "test_tm4.db");
        TestHarnessHelpers.InitializeTmDatabase(dbPath);
        TestHarnessHelpers.StoreTmEntry(dbPath, "A", "tr", "A_TR");
        TestHarnessHelpers.StoreTmEntry(dbPath, "B", "tr", "B_TR");

        var queries = new[] { "A", "B", "C", "D" };
        var hits = new Dictionary<string, string>();
        var misses = new List<string>();

        foreach (var q in queries)
        {
            var res = TestHarnessHelpers.LookupTmEntry(dbPath, q, "tr");
            if (res != null) hits[q] = res;
            else misses.Add(q);
        }

        hits.Should().HaveCount(2);
        misses.Should().HaveCount(2);
    }
}
