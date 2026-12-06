namespace BabilDoc.UnitTests.Translation;

using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Native;
using BabilDoc.Infrastructure.Storage;
using BabilDoc.Infrastructure.Translation;
using Xunit;

public class BrowserJsEngineTests : IDisposable
{
    private readonly string _testProfileDir;

    public BrowserJsEngineTests()
    {
        _testProfileDir = Path.Combine(Path.GetTempPath(), "babil_test_profile_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testProfileDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testProfileDir))
            {
                Directory.Delete(_testProfileDir, recursive: true);
            }
        }
        catch { }
    }

    private sealed class FallbackStubEngine : ITranslationEngine
    {
        public string Name => "fallback_stub";
        public bool IsAvailable => true;
        public int FallbackCallCount { get; private set; }

        public Task<bool> InitializeAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task UnloadAsync() => Task.CompletedTask;

        public Task<IReadOnlyList<string>> TranslateBatchAsync(IReadOnlyList<string> texts, string sourceLang, string targetLang, CancellationToken ct = default)
        {
            FallbackCallCount++;
            var list = new List<string>();
            foreach (var t in texts) list.Add($"Fallback({t})");
            return Task.FromResult<IReadOnlyList<string>>(list);
        }

        public async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken ct = default)
        {
            var res = await TranslateBatchAsync(request.Texts, request.SourceLanguage, request.TargetLanguage, ct);
            return new TranslationResult
            {
                RequestId = request.RequestId,
                IsSuccess = true,
                TranslatedTexts = res,
                EngineUsed = Name
            };
        }
    }

    [Fact]
    public void PortConfiguration_Service1AndService2_PortsAndProfiles()
    {
        var engine = new BrowserJsEngine();

        Assert.Equal(9222, engine.Service1.Port);
        Assert.Equal("BabelChrome", engine.Service1.ProfileFolder);
        Assert.Equal(9223, engine.Service2.Port);
        Assert.Equal("BabelChrome_S2", engine.Service2.ProfileFolder);
        Assert.NotEqual(engine.Service1.ProfilePath, engine.Service2.ProfilePath);
    }

    [Fact]
    public void WindowInterop_Flags_AreCorrectHexValues()
    {
        Assert.Equal(0x00000080L, WindowInterop.WS_EX_TOOLWINDOW);
        Assert.Equal(0x00040000L, WindowInterop.WS_EX_APPWINDOW);
        Assert.Equal(0x00000020U, WindowInterop.NORMAL_PRIORITY_CLASS);
        Assert.Equal(4, WindowInterop.ProcessPowerThrottling);
    }

    [Fact]
    public void ChromeProfileCleaner_PrunesPmaAndCrashFiles()
    {
        var crashDir = Path.Combine(_testProfileDir, "Crashpad");
        Directory.CreateDirectory(crashDir);
        var pmaFile = Path.Combine(_testProfileDir, "metrics.pma");
        var reportFile = Path.Combine(crashDir, "crash.dmp");
        File.WriteAllText(pmaFile, "dummy metrics");
        File.WriteAllText(reportFile, "crash dump");

        ChromeProfileCleaner.MaintainChromeProfile(_testProfileDir, preserveShaderCaches: true);

        Assert.False(File.Exists(pmaFile));
        Assert.False(Directory.Exists(crashDir));
    }

    [Fact]
    public void ChromeProfileCleaner_PreservesCookiesAndShaderCaches()
    {
        var defaultDir = Path.Combine(_testProfileDir, "Default", "Network");
        var shaderDir = Path.Combine(_testProfileDir, "GrShaderCache");
        Directory.CreateDirectory(defaultDir);
        Directory.CreateDirectory(shaderDir);

        var cookiesFile = Path.Combine(defaultDir, "Cookies");
        var shaderFile = Path.Combine(shaderDir, "compiled.bin");
        File.WriteAllText(cookiesFile, "active cookies");
        File.WriteAllText(shaderFile, "vulkan shader bytecode");

        ChromeProfileCleaner.MaintainChromeProfile(_testProfileDir, preserveShaderCaches: true);

        Assert.True(File.Exists(cookiesFile));
        Assert.True(File.Exists(shaderFile));
    }

    [Fact]
    public void ChromeProfileCleaner_SanitizesPreferencesExitType()
    {
        var defaultDir = Path.Combine(_testProfileDir, "Default");
        Directory.CreateDirectory(defaultDir);
        var prefFile = Path.Combine(defaultDir, "Preferences");

        var root = new JsonObject
        {
            ["profile"] = new JsonObject
            {
                ["exit_type"] = "Crashed",
                ["exited_cleanly"] = false
            }
        };
        File.WriteAllText(prefFile, root.ToJsonString());

        ChromeProfileCleaner.MaintainChromeProfile(_testProfileDir, preserveShaderCaches: true);

        string updatedJson = File.ReadAllText(prefFile);
        var updatedRoot = JsonNode.Parse(updatedJson);
        Assert.NotNull(updatedRoot);
        Assert.Equal("Normal", updatedRoot!["profile"]?["exit_type"]?.ToString());
        Assert.True(updatedRoot["profile"]?["exited_cleanly"]?.GetValue<bool>());
    }

    [Fact]
    public void ChromeProfileCleaner_CorruptedPreferences_RecoversCleanJson()
    {
        var defaultDir = Path.Combine(_testProfileDir, "Default");
        Directory.CreateDirectory(defaultDir);
        var prefFile = Path.Combine(defaultDir, "Preferences");
        File.WriteAllText(prefFile, "{ this is not valid json! *#@ }");

        ChromeProfileCleaner.MaintainChromeProfile(_testProfileDir, preserveShaderCaches: true);

        string recoveredJson = File.ReadAllText(prefFile);
        var node = JsonNode.Parse(recoveredJson);
        Assert.NotNull(node);
        Assert.Equal("Normal", node!["profile"]?["exit_type"]?.ToString());
    }

    [Fact]
    public async Task BrowserJsEngine_FallbackInvocation_WhenServiceFails()
    {
        var fallback = new FallbackStubEngine();
        await using var engine = new BrowserJsEngine(
            fallbackEngine: fallback,
            browserPreference: "custom",
            customBrowserPath: Path.Combine(_testProfileDir, "missing_browser.exe"));

        var request = new TranslationRequest
        {
            Texts = new[] { "Browser text" },
            SourceLanguage = "ja",
            TargetLanguage = "tr"
        };

        // Service1 will fail because Chrome/Node are not running in headless unit test environment
        // The engine must intercept the failure and seamlessly delegate to fallback
        var result = await engine.TranslateAsync(request);

        Assert.True(result.IsSuccess);
        Assert.Equal(1, fallback.FallbackCallCount);
        Assert.Equal("Fallback(Browser text)", result.TranslatedTexts[0]);
    }
}
