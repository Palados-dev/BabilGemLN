namespace BabilDoc.Infrastructure.Translation;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Models;
using BabilDoc.Core.Services;

/// <summary>
/// Central factory and lifecycle manager for all BabilDoc translation engines.
/// </summary>
public sealed class TranslationEngineManager : IAsyncDisposable
{
    public static readonly IReadOnlyList<(string Key, string DisplayName)> SupportedEngines =
    [
        ("browser_google", "Google Translate JS (Chrome/Edge CDP - Ana Motor)"),
        ("browser_yandex", "Yandex Translate JS (Chrome/Edge CDP)"),
        ("gtranslate_google", "GTranslate - Google (Hizli C#)"),
        ("gtranslate_google2", "GTranslate - Google2 (RPC)"),
        ("gtranslate_bing", "GTranslate - Bing"),
        ("gtranslate_microsoft", "GTranslate - Microsoft"),
        ("gtranslate_yandex", "GTranslate - Yandex"),
        ("google_fast_api", "Google Fast HTTP API (Token Rotasyonlu)"),
        ("google_web_rpc", "Google Web RPC (batchexecute)"),
        ("llama_vulkan", "Yerel LLM (Vulkan GGUF: Hy-MT3 / Gemma 4 / PLaMo 3)")
    ];

    private readonly Dictionary<string, ITranslationEngine> _instances = new(StringComparer.OrdinalIgnoreCase);

    public ITranslationEngine GetOrCreateEngine(string engineKey, AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string key = string.IsNullOrWhiteSpace(engineKey) ? "browser_google" : engineKey.Trim();

        if (_instances.TryGetValue(key, out var existing))
        {
            return existing;
        }

        ITranslationEngine fallback = CreateFallbackChain();
        ITranslationEngine created = key.ToLowerInvariant() switch
        {
            "browser_google" or "browser_js" => new BrowserJsEngine(
                fallbackEngine: fallback,
                subEngine: "google",
                browserPreference: settings.BrowserPreference,
                customBrowserPath: settings.CustomBrowserPath,
                daemonMode: settings.BrowserDaemonMode,
                timeoutSeconds: settings.BrowserTimeoutSeconds),

            "browser_yandex" => new BrowserJsEngine(
                fallbackEngine: fallback,
                subEngine: "yandex_chrome",
                browserPreference: settings.BrowserPreference,
                customBrowserPath: settings.CustomBrowserPath,
                daemonMode: settings.BrowserDaemonMode,
                timeoutSeconds: settings.BrowserTimeoutSeconds),

            "gtranslate_google" => new GTranslateEngine(GTranslateEngine.Provider.Google, fallback),
            "gtranslate_google2" => new GTranslateEngine(GTranslateEngine.Provider.Google2, fallback),
            "gtranslate_bing" => new GTranslateEngine(GTranslateEngine.Provider.Bing, fallback),
            "gtranslate_microsoft" => new GTranslateEngine(GTranslateEngine.Provider.Microsoft, fallback),
            "gtranslate_yandex" => new GTranslateEngine(GTranslateEngine.Provider.Yandex, fallback),
            "gtranslate_aggregate" => new GTranslateEngine(GTranslateEngine.Provider.Aggregate, fallback),

            "google_fast_api" => CreateGoogleFastApiWithFallback(),
            "google_web_rpc" => CreateGoogleWebRpcWithFallback(),
            "llama_vulkan" => new LlamaVulkanEngine(),

            _ => new GTranslateEngine(GTranslateEngine.Provider.Google, fallback)
        };

        _instances[key] = created;
        return created;
    }

    public ITranslationEngine CreatePipeline(
        AppSettings settings,
        IGlossaryService glossaryService,
        ITranslationMemoryService tmService,
        IReadOnlyDictionary<string, string>? activeGlossary)
    {
        var fallback = CreateFallbackChain();
        var s1Raw = GetOrCreateEngine(settings.UseDualStage ? settings.Stage1Engine : settings.PrimaryEngine, settings);
        var s1 = new TranslationIntegrityGuard(s1Raw, fallback);
        var s2 = settings.UseDualStage
            ? new TranslationIntegrityGuard(GetOrCreateEngine(settings.Stage2Engine, settings), fallback)
            : s1;

        return new DualStageTranslationPipeline(s1, s2, glossaryService, tmService, activeGlossary);
    }

    /// <summary>
    /// Warms up the selected offscreen Chrome/Edge CDP translation engine asynchronously on a background thread
    /// so startup never blocks or freezes the UI.
    /// </summary>
    public async Task<(bool Ready, string EngineKey)> WarmupBrowserAsync(AppSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string? browserEngineKey = null;
        if (IsBrowserEngineKey(settings.PrimaryEngine))
        {
            browserEngineKey = settings.PrimaryEngine;
        }
        else if (settings.UseDualStage && IsBrowserEngineKey(settings.Stage1Engine))
        {
            browserEngineKey = settings.Stage1Engine;
        }
        else if (settings.UseDualStage && IsBrowserEngineKey(settings.Stage2Engine))
        {
            browserEngineKey = settings.Stage2Engine;
        }

        if (string.IsNullOrEmpty(browserEngineKey))
        {
            return (false, string.Empty);
        }

        try
        {
            var engine = GetOrCreateEngine(browserEngineKey, settings);
            bool ok = await engine.InitializeAsync(ct).ConfigureAwait(false);
            return (ok, browserEngineKey);
        }
        catch
        {
            return (false, browserEngineKey);
        }
    }

    private static bool IsBrowserEngineKey(string? key) =>
        string.Equals(key, "browser_google", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, "browser_yandex", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, "browser_js", StringComparison.OrdinalIgnoreCase);

    private static ITranslationEngine CreateFallbackChain()
    {
        var fast = CreateGoogleFastApiWithFallback();
        return new GTranslateEngine(GTranslateEngine.Provider.Google, fast);
    }

    private static GoogleFastApiEngine CreateGoogleFastApiWithFallback()
    {
        var rpc = new GoogleWebRpcEngine();
        var fast = new GoogleFastApiEngine(fallbackEngine: rpc);
        rpc.FallbackEngine = fast;
        return fast;
    }

    private static GoogleWebRpcEngine CreateGoogleWebRpcWithFallback()
    {
        var fast = new GoogleFastApiEngine();
        var rpc = new GoogleWebRpcEngine(fallbackEngine: fast);
        fast.FallbackEngine = rpc;
        return rpc;
    }

    public async Task UnloadAllAsync()
    {
        foreach (var engine in _instances.Values)
        {
            try
            {
                await engine.UnloadAsync().ConfigureAwait(false);
            }
            catch
            {
                // Continue unloading remaining engines.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await UnloadAllAsync().ConfigureAwait(false);
        foreach (var engine in _instances.Values)
        {
            if (engine is IAsyncDisposable asyncDisp)
            {
                await asyncDisp.DisposeAsync().ConfigureAwait(false);
            }
            else if (engine is IDisposable disp)
            {
                disp.Dispose();
            }
        }
        _instances.Clear();
    }
}
