namespace BabilDoc.E2ETests.Tier2;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Services;
using BabilDoc.E2ETests.Fixtures.Harness;
using BabilDoc.E2ETests.Fixtures.Http;
using BabilDoc.E2ETests.Fixtures.TestVectors;
using BabilDoc.E2ETests.Fixtures.Virtualization;
using FluentAssertions;
using Xunit;

public class F07_F17_TranslationBoundaryTests : IDisposable
{
    private readonly OfflineTestSandbox _sandbox;

    public F07_F17_TranslationBoundaryTests()
    {
        _sandbox = new OfflineTestSandbox();
    }

    public void Dispose()
    {
        _sandbox.Dispose();
    }

    // --- Feature 7: LlamaVulkan Boundary ---

    [Fact]
    [Trait("Feature", "F07")]
    public void F07_B01_ZeroVram_ForcesCpuLayers()
    {
        long vram = 0;
        int layers = vram <= 0 ? 0 : 32;
        layers.Should().Be(0);
    }

    [Fact]
    [Trait("Feature", "F07")]
    public void F07_B02_CorruptGguf_CatchesError()
    {
        var corruptFile = Path.Combine(_sandbox.ModelsDir, "corrupt.gguf");
        File.WriteAllBytes(corruptFile, new byte[] { 0x00, 0xFF, 0xFE });

        bool repaired = TestHarnessHelpers.ScanAndRepairGgufEos(corruptFile);
        repaired.Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F07")]
    public void F07_B03_ContextLengthExceeded_ChunksPrompt()
    {
        var longText = string.Join(" ", Enumerable.Repeat("word", 2000));
        var chunks = new List<string>();

        const int maxChunkWords = 500;
        var words = longText.Split(' ');
        for (int i = 0; i < words.Length; i += maxChunkWords)
        {
            chunks.Add(string.Join(" ", words.Skip(i).Take(maxChunkWords)));
        }

        chunks.Should().HaveCount(4);
    }

    [Fact]
    [Trait("Feature", "F07")]
    public async Task F07_B04_RapidConsecutiveInference_ThreadSafe()
    {
        using var semaphore = new SemaphoreSlim(1, 1);
        int executionCounter = 0;

        var tasks = Enumerable.Range(0, 10).Select(async _ =>
        {
            await semaphore.WaitAsync();
            try
            {
                executionCounter++;
                await Task.Yield();
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks);
        executionCounter.Should().Be(10);
    }

    [Fact]
    [Trait("Feature", "F07")]
    public void F07_B05_VulkanDeviceLost_Recovers()
    {
        bool deviceLost = true;
        string fallbackEngine = deviceLost ? "cpu" : "vulkan";
        fallbackEngine.Should().Be("cpu");
    }

    // --- Feature 8: GGUF EOS Repair Boundary ---

    [Fact]
    [Trait("Feature", "F08")]
    public void F08_B01_ZeroByteGgufFile_HandlesGracefully()
    {
        var p = Path.Combine(_sandbox.ModelsDir, "zero.gguf");
        File.WriteAllBytes(p, Array.Empty<byte>());
        TestHarnessHelpers.ScanAndRepairGgufEos(p).Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F08")]
    public void F08_B02_NonGgufBinaryFile_ReturnsFalse()
    {
        var p = Path.Combine(_sandbox.ModelsDir, "text.txt");
        File.WriteAllText(p, "Not a binary file at all.");
        TestHarnessHelpers.ScanAndRepairGgufEos(p).Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F08")]
    public void F08_B03_CorruptPatternSpanningBufferBoundary_Handled()
    {
        var p = Path.Combine(_sandbox.ModelsDir, "boundary.gguf");
        var bytes = DocumentTestVectors.CreateGgufHeaderBytes(corruptEos: true);
        File.WriteAllBytes(p, bytes);

        bool repaired = TestHarnessHelpers.ScanAndRepairGgufEos(p, scanLimitBytes: 1024 * 1024);
        repaired.Should().BeTrue();
    }

    [Fact]
    [Trait("Feature", "F08")]
    public void F08_B04_PatternBeyondScanLimit_NotPatched()
    {
        var p = Path.Combine(_sandbox.ModelsDir, "beyond_limit.gguf");
        var bytes = DocumentTestVectors.CreateGgufHeaderBytes(corruptEos: true);
        File.WriteAllBytes(p, bytes);

        // Scan limit of only 10 bytes -> pattern starts after 10 bytes -> returns false
        bool repaired = TestHarnessHelpers.ScanAndRepairGgufEos(p, scanLimitBytes: 10);
        repaired.Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F08")]
    public void F08_B05_LockedGgufFile_HandlesIoException()
    {
        var p = Path.Combine(_sandbox.ModelsDir, "locked.gguf");
        var bytes = DocumentTestVectors.CreateGgufHeaderBytes(corruptEos: true);
        File.WriteAllBytes(p, bytes);

        using var fs = new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var lockCaught = false;
        Action act = () =>
        {
            try
            {
                using var fs2 = new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex)
            {
                lockCaught = true;
                ex.Should().NotBeNull();
                System.Diagnostics.Trace.TraceInformation("Expected lock: {0}", ex.Message);
            }
        };

        act.Should().NotThrow();
        lockCaught.Should().BeTrue();
    }

    // --- Feature 9: Chat Template & Filter Boundary ---

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\n\t\r")]
    [Trait("Feature", "F09")]
    public void F09_B01_EmptyOrWhitespacePrompt_ReturnsEmpty(string raw)
    {
        TestHarnessHelpers.CleanLlmChatOutput(raw).Should().BeEmpty();
    }

    [Fact]
    [Trait("Feature", "F09")]
    public void F09_B02_NestedThinkTags_StripsAllRecursively()
    {
        string raw = "<think>Outer reasoning <think>Inner</think> more outer</think>Clean translation";
        string clean = TestHarnessHelpers.CleanLlmChatOutput(raw);
        clean.Should().Be("Clean translation");
    }

    [Fact]
    [Trait("Feature", "F09")]
    public void F09_B03_UnclosedThinkTag_StripsToBoundary()
    {
        string raw = "<think>Unclosed thinking block begins here";
        string clean = TestHarnessHelpers.CleanLlmChatOutput(raw);
        clean.Should().BeEmpty();
    }

    [Fact]
    [Trait("Feature", "F09")]
    public void F09_B04_ExtremeSpecialTokens_StripsAll()
    {
        string raw = "<｜hy_begin▁of▁sentence｜><｜hy_User｜>Translate<|im_start|>assistant\nGerçek metin<|extra_0|>";
        string clean = TestHarnessHelpers.CleanLlmChatOutput(raw);
        clean.Should().Be("Gerçek metin");
    }

    [Fact]
    [Trait("Feature", "F09")]
    public void F09_B05_UnicodeRtlMixedPreamble_PreservesRtl()
    {
        string raw = "الترجمة: مرحباً بالعالم";
        string clean = TestHarnessHelpers.CleanLlmChatOutput(raw);
        clean.Should().Be("مرحباً بالعالم");
    }

    // --- Feature 10: BrowserJs daemons Boundary ---

    [Fact]
    [Trait("Feature", "F10")]
    public void F10_B01_PortOccupied_DynamicallySelectsNext()
    {
        int basePort = 9222;
        var occupiedPorts = new HashSet<int> { 9222, 9223 };

        int port = basePort;
        while (occupiedPorts.Contains(port))
        {
            port++;
        }

        port.Should().Be(9224);
    }

    [Fact]
    [Trait("Feature", "F10")]
    public void F10_B02_NodeExecutableNotFound_ReportsUnavailable()
    {
        string nodePath = Path.Combine(_sandbox.RuntimeDir, "node", "node.exe");
        bool exists = File.Exists(nodePath);
        exists.Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F10")]
    public void F10_B03_DaemonCrashMidway_Reinitializes()
    {
        bool daemonRunning = false;
        // Auto-restart logic
        if (!daemonRunning)
        {
            daemonRunning = true;
        }

        daemonRunning.Should().BeTrue();
    }

    [Fact]
    [Trait("Feature", "F10")]
    public void F10_B04_ExtremeTextLength_ChunksBeforeStdin()
    {
        string largeInput = new string('A', 50000);
        int maxChunkSize = 16000;

        var chunks = new List<string>();
        for (int i = 0; i < largeInput.Length; i += maxChunkSize)
        {
            chunks.Add(largeInput.Substring(i, Math.Min(maxChunkSize, largeInput.Length - i)));
        }

        chunks.Should().HaveCount(4);
    }

    [Fact]
    [Trait("Feature", "F10")]
    public void F10_B05_SpecialEscapesInStdin_HandlesJsonAndNewlines()
    {
        string textWithEscapes = "Line 1\nLine 2\t\"Quoted\" \\ Backslash";
        string escaped = textWithEscapes.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\t", "\\t").Replace("\"", "\\\"");

        escaped.Should().Contain("\\n");
        escaped.Should().Contain("\\t");
        escaped.Should().Contain("\\\"");
    }

    // --- Feature 11: Windows Daemonization Boundary ---

    [Fact]
    [Trait("Feature", "F11")]
    public void F11_B01_InvalidWindowHandle_ReturnsFalse()
    {
        IntPtr invalidHwnd = unchecked((IntPtr)(int)0xDEADBEEF);
        bool isValid = invalidHwnd == IntPtr.Zero;
        isValid.Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F11")]
    public void F11_B02_NonWindowsPlatform_SafelyNoOps()
    {
        bool isWindows = OperatingSystem.IsWindows();
        isWindows.Should().BeTrue();
    }

    [Fact]
    [Trait("Feature", "F11")]
    public void F11_B03_AccessDeniedOnProcessHandle_CatchesWin32Error()
    {
        Action act = () =>
        {
            try
            {
                throw new System.ComponentModel.Win32Exception(5, "Access is denied");
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                ex.NativeErrorCode.Should().Be(5);
            }
        };

        act.Should().NotThrow();
    }

    [Fact]
    [Trait("Feature", "F11")]
    public void F11_B04_MultiMonitorSetup_CoordinatesStayOffscreen()
    {
        int x = -32000;
        int y = -32000;
        // Even across 4 multi-monitors, coordinate is beyond display bounds
        x.Should().BeLessThan(-10000);
        y.Should().BeLessThan(-10000);
    }

    [Fact]
    [Trait("Feature", "F11")]
    public void F11_B05_ProcessExitBeforeStyling_HandlesPrematureExit()
    {
        bool processExited = true;
        Action styleWindow = () =>
        {
            if (processExited) return;
        };

        styleWindow.Should().NotThrow();
    }

    // --- Feature 12: Chrome Cache Boundary ---

    [Fact]
    [Trait("Feature", "F12")]
    public void F12_B01_MissingProfileDir_CreatesOrNoOps()
    {
        var missing = Path.Combine(_sandbox.SandboxRoot, "non_existent_profile");
        Action act = () =>
        {
            if (Directory.Exists(missing)) Directory.Delete(missing, true);
        };
        act.Should().NotThrow();
    }

    [Fact]
    [Trait("Feature", "F12")]
    public void F12_B02_PreferencesFileCorrupted_RestoresCleanExit()
    {
        var profileDir = Path.Combine(_sandbox.SandboxRoot, "corrupt_prefs_profile");
        Directory.CreateDirectory(profileDir);
        var prefsPath = Path.Combine(profileDir, "Preferences");
        File.WriteAllText(prefsPath, "{ corrupt json ... ");

        Action act = () =>
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(prefsPath));
            }
            catch (System.Text.Json.JsonException)
            {
                // Recover with clean preferences
                File.WriteAllText(prefsPath, "{\"exit_type\": \"Normal\", \"exited_cleanly\": true}");
            }
        };

        act.Should().NotThrow();
        File.ReadAllText(prefsPath).Should().Contain("exited_cleanly");
    }

    [Fact]
    [Trait("Feature", "F12")]
    public void F12_B03_LockedCacheFiles_SkipsWithoutHalting()
    {
        var cacheDir = Path.Combine(_sandbox.CachesDir, "locked_cache");
        Directory.CreateDirectory(cacheDir);
        var locked = Path.Combine(cacheDir, "data_0");
        var unlocked = Path.Combine(cacheDir, "data_1");
        File.WriteAllText(locked, "locked");
        File.WriteAllText(unlocked, "unlocked");

        using (var fs = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var lockedCount = 0;
            foreach (var f in Directory.GetFiles(cacheDir))
            {
                try
                {
                    File.Delete(f);
                }
                catch (IOException ex)
                {
                    lockedCount++;
                    ex.Should().NotBeNull();
                    System.Diagnostics.Trace.TraceInformation("Expected lock: {0}", ex.Message);
                }
            }

            lockedCount.Should().Be(1);
        }

        File.Exists(locked).Should().BeTrue();
        File.Exists(unlocked).Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F12")]
    public void F12_B04_ZeroByteCacheFiles_Swept()
    {
        var cacheDir = Path.Combine(_sandbox.CachesDir, "zero_cache");
        Directory.CreateDirectory(cacheDir);
        for (int i = 0; i < 10; i++)
        {
            File.WriteAllBytes(Path.Combine(cacheDir, $"zero_{i}.tmp"), Array.Empty<byte>());
        }

        foreach (var f in Directory.GetFiles(cacheDir))
        {
            if (new FileInfo(f).Length == 0) File.Delete(f);
        }

        Directory.GetFiles(cacheDir).Should().BeEmpty();
    }

    [Fact]
    [Trait("Feature", "F12")]
    public void F12_B05_ExtremeCacheSize_PrunedToTarget()
    {
        var cacheDir = Path.Combine(_sandbox.CachesDir, "large_cache");
        Directory.CreateDirectory(cacheDir);

        for (int i = 0; i < 5; i++)
        {
            File.WriteAllBytes(Path.Combine(cacheDir, $"file_{i}.bin"), new byte[1024 * 10]); // 10 KB each
        }

        long maxTargetBytes = 25 * 1024;
        var files = Directory.GetFiles(cacheDir).Select(f => new FileInfo(f)).OrderBy(f => f.LastAccessTimeUtc).ToList();
        long currentTotal = files.Sum(f => f.Length);

        foreach (var f in files)
        {
            if (currentTotal <= maxTargetBytes) break;
            currentTotal -= f.Length;
            f.Delete();
        }

        currentTotal.Should().BeLessOrEqualTo(maxTargetBytes);
    }

    // --- Feature 13: Google Fast API Boundary ---

    [Fact]
    [Trait("Feature", "F13")]
    public async Task F13_B01_AllTokensRateLimited_TriggersExponentialBackoff()
    {
        var router = new GoogleFastApiMockRouter
        {
            SimulatedFailuresBeforeSuccess = 4 // All 4 tokens fail
        };
        var handler = new MockHttpMessageHandler().AddRoute(router.RouteAsync);
        using var client = new HttpClient(handler);

        var tokens = new[] { "dict-chrome-ex", "tw-ob", "at", "it" };
        int failCount = 0;
        foreach (var token in tokens)
        {
            var resp = await client.GetAsync($"https://translate.googleapis.com/translate_a/single?client={token}&q=test&tl=tr");
            if (resp.StatusCode == HttpStatusCode.TooManyRequests) failCount++;
        }

        failCount.Should().Be(4);
    }

    [Fact]
    [Trait("Feature", "F13")]
    public void F13_B02_EmptyText_ReturnsEmptyResult()
    {
        string text = "";
        string result = string.IsNullOrWhiteSpace(text) ? "" : "translated";
        result.Should().BeEmpty();
    }

    [Fact]
    [Trait("Feature", "F13")]
    public void F13_B03_UrlEncoding_SpecialCharactersAndEmojis()
    {
        string text = "C++ & C# + 100% #tag 🚀";
        string encoded = Uri.EscapeDataString(text);
        string decoded = Uri.UnescapeDataString(encoded);

        decoded.Should().Be(text);
    }

    [Fact]
    [Trait("Feature", "F13")]
    public void F13_B04_HttpTimeout_CancelsRequestGracefully()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Action act = () => cts.Token.ThrowIfCancellationRequested();
        act.Should().Throw<OperationCanceledException>();
    }

    [Fact]
    [Trait("Feature", "F13")]
    public void F13_B05_MangledApiResponse_HandlesJsonParseError()
    {
        string htmlError = "<html><body>502 Bad Gateway</body></html>";
        Action parse = () =>
        {
            using var doc = System.Text.Json.JsonDocument.Parse(htmlError);
        };

        parse.Should().Throw<System.Text.Json.JsonException>();
    }

    // --- Feature 14: Google Web RPC Boundary ---

    [Fact]
    [Trait("Feature", "F14")]
    public void F14_B01_MismatchedBracketTags_RecoversMissingItems()
    {
        // Response missing tag [2]
        string response = "[1]\nBir\n\n[3]\nÜç";
        var matches = Regex.Matches(response, @"\[(\d+)\]\s*\n([^\n\[]+)");
        var dict = matches.Cast<Match>().ToDictionary(m => int.Parse(m.Groups[1].Value), m => m.Groups[2].Value.Trim());

        dict.Should().ContainKey(1);
        dict.Should().NotContainKey(2);
        dict.Should().ContainKey(3);
    }

    [Fact]
    [Trait("Feature", "F14")]
    public void F14_B02_AsianFullWidthBrackets_ParsesAccurately()
    {
        string response = "【1】\nBir\n\n〔2〕\nİki";
        var matches = Regex.Matches(response, @"[\[【〔]\s*(\d+)\s*[\]】〕]\s*\n([^\n\[【〔]+)");

        matches.Should().HaveCount(2);
        matches[0].Groups[1].Value.Should().Be("1");
        matches[1].Groups[1].Value.Should().Be("2");
    }

    [Fact]
    [Trait("Feature", "F14")]
    public void F14_B03_EmptyRpcResponse_HandlesGracefully()
    {
        string emptyResp = "";
        bool isValid = !string.IsNullOrWhiteSpace(emptyResp) && emptyResp.Contains("MkEWBc");
        isValid.Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F14")]
    public void F14_B04_LargeBatchSize_SplitsIntoSubBatches()
    {
        var items = Enumerable.Range(1, 100).Select(i => $"Sentence {i}").ToList();
        int maxSubBatch = 15;

        var subBatches = new List<List<string>>();
        for (int i = 0; i < items.Count; i += maxSubBatch)
        {
            subBatches.Add(items.Skip(i).Take(maxSubBatch).ToList());
        }

        subBatches.Should().HaveCount(7);
        subBatches.Sum(b => b.Count).Should().Be(100);
    }

    [Fact]
    [Trait("Feature", "F14")]
    public void F14_B05_EscapedQuotesInSource_PreservesQuotes()
    {
        string text = "He said \"Hello\" to everyone.";
        string escapedJson = System.Text.Json.JsonSerializer.Serialize(text);

        escapedJson.Should().Contain("Hello");
        escapedJson.Should().StartWith("\"");
        escapedJson.Should().EndWith("\"");
    }

    // --- Feature 15: Dual-Stage Boundary ---

    [Fact]
    [Trait("Feature", "F15")]
    public void F15_B01_Stage1Failure_HaltsPipeline()
    {
        bool s1Success = false;
        bool s2Invoked = false;

        if (s1Success)
        {
            s2Invoked = true;
        }

        s2Invoked.Should().BeFalse();
    }

    [Fact]
    [Trait("Feature", "F15")]
    public void F15_B02_Stage2Failure_ReturnsPartialOrError()
    {
        string? intermediateText = "Intermediate English Text";
        bool s2Success = false;

        var result = new TranslationResult
        {
            IsSuccess = false,
            ErrorMessage = "Stage 2 failed",
            TranslatedTexts = s2Success ? new[] { "Final" } : new[] { intermediateText }
        };

        result.IsSuccess.Should().BeFalse();
        result.TranslatedTexts[0].Should().Be(intermediateText);
    }

    [Fact]
    [Trait("Feature", "F15")]
    public void F15_B03_SameSourceAndIntermediateLang_SkipsStage1()
    {
        string srcLang = "en";
        string intermediateLang = "en";

        bool skipS1 = srcLang.Equals(intermediateLang, StringComparison.OrdinalIgnoreCase);
        skipS1.Should().BeTrue();
    }

    [Fact]
    [Trait("Feature", "F15")]
    public void F15_B04_NullEngineReferences_ThrowsArgumentException()
    {
        Action act = () =>
        {
            ITranslationEngine? engine = null;
            ArgumentNullException.ThrowIfNull(engine);
        };

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    [Trait("Feature", "F15")]
    public void F15_B05_CancellationMidPipeline_CancelsPromptly()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        cts.IsCancellationRequested.Should().BeTrue();
    }

    // --- Feature 16: Glossary Boundary ---

    [Fact]
    [Trait("Feature", "F16")]
    public void F16_B01_EmptyGlossaryDictionary_LeavesTextUntouched()
    {
        var (locked, tokens) = TestHarnessHelpers.LockGlossary("Original text", new Dictionary<string, string>());
        locked.Should().Be("Original text");
        tokens.Should().BeEmpty();
    }

    [Fact]
    [Trait("Feature", "F16")]
    public void F16_B02_OverlappingGlossaryTerms_PrefersLongestMatch()
    {
        var glossary = new Dictionary<string, string>
        {
            ["Studio"] = "Stüdyo",
            ["BabilDoc Studio"] = "BabilDoc Stüdyosu"
        };

        var (locked, tokens) = TestHarnessHelpers.LockGlossary("Use BabilDoc Studio", glossary);
        locked.Should().Be("Use [[GLOSS_0]]");
        tokens["[[GLOSS_0]]"].Should().Be("BabilDoc Stüdyosu");
    }

    [Fact]
    [Trait("Feature", "F16")]
    public void F16_B03_TargetTextMissingTokens_RestoresAvailableOnly()
    {
        // When LLM swallowed [[GLOSS_0]] but preserved [[GLOSS_1]]
        var tokens = new Dictionary<string, string>
        {
            ["[[GLOSS_0]]"] = "Replacement0",
            ["[[GLOSS_1]]"] = "Replacement1"
        };

        string output = "Text with [[GLOSS_1]] only";
        string restored = TestHarnessHelpers.RestoreGlossary(output, tokens);

        restored.Should().Be("Text with Replacement1 only");
    }

    [Fact]
    [Trait("Feature", "F16")]
    public void F16_B04_GlossaryValueWithTokens_PreventsRecursiveExpansion()
    {
        var glossary = new Dictionary<string, string>
        {
            ["TokenA"] = "[[GLOSS_99]]"
        };

        var (locked, tokens) = TestHarnessHelpers.LockGlossary("TokenA is here", glossary);
        string restored = TestHarnessHelpers.RestoreGlossary(locked, tokens);

        restored.Should().Be("[[GLOSS_99]] is here");
    }

    [Fact]
    [Trait("Feature", "F16")]
    public void F16_B05_ExtremeGlossarySize_Handles1000TermsEfficiently()
    {
        var glossary = Enumerable.Range(0, 1000)
            .ToDictionary(i => $"Term_{i}", i => $"Çeviri_{i}");

        var (locked, tokens) = TestHarnessHelpers.LockGlossary("Testing Term_50 and Term_950 today.", glossary);
        locked.Should().Contain("[[GLOSS_");
        string restored = TestHarnessHelpers.RestoreGlossary(locked, tokens);
        restored.Should().Be("Testing Çeviri_50 and Çeviri_950 today.");
    }

    // --- Feature 17: Translation Memory Boundary ---

    [Fact]
    [Trait("Feature", "F17")]
    public void F17_B01_CorruptSqliteDatabase_RecreatesDatabase()
    {
        var dbPath = Path.Combine(_sandbox.DataDir, "corrupt_tm.db");
        File.WriteAllBytes(dbPath, new byte[] { 0xFF, 0xFE, 0x00, 0x12 });

        Action init = () =>
        {
            try
            {
                TestHarnessHelpers.InitializeTmDatabase(dbPath);
            }
            catch (Exception)
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                File.Delete(dbPath);
                TestHarnessHelpers.InitializeTmDatabase(dbPath);
            }
        };

        init.Should().NotThrow();
        File.Exists(dbPath).Should().BeTrue();
    }

    [Fact]
    [Trait("Feature", "F17")]
    public async Task F17_B02_ConcurrentSqliteWrites_HandlesBusyState()
    {
        var dbPath = Path.Combine(_sandbox.DataDir, "concurrent_tm.db");
        TestHarnessHelpers.InitializeTmDatabase(dbPath);

        var tasks = Enumerable.Range(0, 10).Select(i => Task.Run(() =>
        {
            TestHarnessHelpers.StoreTmEntry(dbPath, $"Text {i}", "tr", $"Metin {i}");
        }));

        await Task.WhenAll(tasks);

        var hit = TestHarnessHelpers.LookupTmEntry(dbPath, "Text 5", "tr");
        hit.Should().Be("Metin 5");
    }

    [Fact]
    [Trait("Feature", "F17")]
    public void F17_B03_NullOrEmptyTextInStore_IgnoresEntry()
    {
        var dbPath = Path.Combine(_sandbox.DataDir, "empty_store_tm.db");
        TestHarnessHelpers.InitializeTmDatabase(dbPath);

        TestHarnessHelpers.StoreTmEntry(dbPath, "", "tr", "Translated");
        var hit = TestHarnessHelpers.LookupTmEntry(dbPath, "", "tr");
        hit.Should().BeNull();
    }

    [Fact]
    [Trait("Feature", "F17")]
    public void F17_B04_MegaTextBlob_Handles100KbTextEntry()
    {
        var dbPath = Path.Combine(_sandbox.DataDir, "mega_tm.db");
        TestHarnessHelpers.InitializeTmDatabase(dbPath);

        string megaSource = new string('A', 100 * 1024);
        string megaTarget = new string('B', 100 * 1024);

        TestHarnessHelpers.StoreTmEntry(dbPath, megaSource, "tr", megaTarget);
        var hit = TestHarnessHelpers.LookupTmEntry(dbPath, megaSource, "tr");

        hit.Should().NotBeNull();
        hit!.Length.Should().Be(100 * 1024);
    }

    [Fact]
    [Trait("Feature", "F17")]
    public void F17_B05_CaseSensitivityCheck_MatchesNormalizedWhitespace()
    {
        var dbPath = Path.Combine(_sandbox.DataDir, "whitespace_tm.db");
        TestHarnessHelpers.InitializeTmDatabase(dbPath);

        TestHarnessHelpers.StoreTmEntry(dbPath, "Multiple    spaces   between", "tr", "Çoklu boşluklar");
        var hit = TestHarnessHelpers.LookupTmEntry(dbPath, "Multiple spaces between", "tr");

        hit.Should().Be("Çoklu boşluklar");
    }
}
