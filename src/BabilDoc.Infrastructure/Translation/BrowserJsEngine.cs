namespace BabilDoc.Infrastructure.Translation;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Services;

/// <summary>
/// Primary document translation engine managing dual offscreen Chromium CDP instances (GoogleTranslate.js / YandexTranslate.js)
/// with bracket batching and automated fallback.
/// </summary>
public sealed class BrowserJsEngine : ITranslationEngine, IAsyncDisposable
{
    public string SubEngine { get; set; }
    public string Name => SubEngine == "yandex_chrome" ? "browser_yandex" : "browser_js";

    public bool IsAvailable
    {
        get
        {
            string nodePath = Path.Combine(PortableSandboxManager.RuntimeDir, "node", "node.exe");
            bool hasNode = File.Exists(nodePath) || IsInPath("node.exe");
            if (!hasNode)
            {
                return false;
            }

            string browserPath = BrowserServiceInstance.LocateBrowserExecutable(Service1.BrowserPreference, Service1.CustomBrowserPath);
            return !string.IsNullOrEmpty(browserPath);
        }
    }

    public BrowserServiceInstance Service1 { get; }
    public BrowserServiceInstance Service2 { get; }

    private readonly ITranslationEngine? _fallbackEngine;

    public BrowserJsEngine(
        ITranslationEngine? fallbackEngine = null,
        string subEngine = "google",
        string browserPreference = "auto",
        string customBrowserPath = "",
        bool daemonMode = true,
        int timeoutSeconds = 18)
    {
        SubEngine = subEngine;
        Service1 = new BrowserServiceInstance("S1", 9222, "BabelChrome")
        {
            BrowserPreference = browserPreference,
            CustomBrowserPath = customBrowserPath,
            DaemonMode = daemonMode,
            TimeoutSeconds = timeoutSeconds
        };
        Service2 = new BrowserServiceInstance("S2", 9223, "BabelChrome_S2")
        {
            BrowserPreference = browserPreference,
            CustomBrowserPath = customBrowserPath,
            DaemonMode = daemonMode,
            TimeoutSeconds = timeoutSeconds
        };
        _fallbackEngine = fallbackEngine;
    }

    public async Task<bool> InitializeAsync(CancellationToken ct = default)
    {
        if (!IsAvailable)
        {
            return false;
        }
        return await Service1.StartAsync(SubEngine, "auto", "tr", ct).ConfigureAwait(false);
    }

    public async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var sw = Stopwatch.StartNew();
        try
        {
            var translated = await TranslateBatchAsync(request.Texts, request.SourceLanguage, request.TargetLanguage, ct).ConfigureAwait(false);
            sw.Stop();
            return new TranslationResult
            {
                RequestId = request.RequestId,
                IsSuccess = true,
                TranslatedTexts = translated,
                EngineUsed = Name,
                ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            if (_fallbackEngine != null && _fallbackEngine.IsAvailable)
            {
                return await _fallbackEngine.TranslateAsync(request, ct).ConfigureAwait(false);
            }
            return new TranslationResult
            {
                RequestId = request.RequestId,
                IsSuccess = false,
                TranslatedTexts = request.Texts,
                ErrorMessage = ex.Message,
                EngineUsed = Name,
                ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds
            };
        }
    }

    public async Task<IReadOnlyList<string>> TranslateBatchAsync(IReadOnlyList<string> texts, string sourceLang, string targetLang, CancellationToken ct = default)
    {
        if (texts == null || texts.Count == 0)
        {
            return Array.Empty<string>();
        }

        var finalResults = texts.ToArray();
        var nonBlank = texts
            .Select((t, i) => (Index: i, Text: t))
            .Where(x => !string.IsNullOrWhiteSpace(x.Text))
            .ToList();

        if (nonBlank.Count == 0)
        {
            return finalResults;
        }

        // Group items up to 1800 chars (max 6 paragraphs) to prevent Google/Yandex Web UI truncation or bracket drops.
        var batches = PackBatches(nonBlank, maxChars: 1800, maxItems: 6);
        foreach (var batch in batches)
        {
            ct.ThrowIfCancellationRequested();

            if (batch.Count == 1)
            {
                finalResults[batch[0].Index] = await TranslateSingleOrChunkedAsync(batch[0].Text, sourceLang, targetLang, ct).ConfigureAwait(false);
                continue;
            }

            var batchTexts = batch.Select(x => x.Text).ToList();
            string combined = BracketBatchHelper.FormatBracketBatch(batchTexts);

            try
            {
                string translatedCombined = await TranslateSingleWithFallbackAsync(combined, sourceLang, targetLang, ct).ConfigureAwait(false);
                var parsed = BracketBatchHelper.ParseBracketBatch(translatedCombined, batchTexts.Count, batchTexts);
                for (int i = 0; i < batch.Count; i++)
                {
                    finalResults[batch[i].Index] = parsed[i];
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Debug.WriteLine($"BrowserJs batch failed: {ex.Message}. Falling back to per-item translation.");
                foreach (var item in batch)
                {
                    ct.ThrowIfCancellationRequested();
                    finalResults[item.Index] = await TranslateSingleOrChunkedAsync(item.Text, sourceLang, targetLang, ct).ConfigureAwait(false);
                }
            }
        }

        return finalResults;
    }

    private async Task<string> TranslateSingleOrChunkedAsync(string text, string sourceLang, string targetLang, CancellationToken ct)
    {
        if (text.Length <= 4200)
        {
            return await TranslateSingleWithFallbackAsync(text, sourceLang, targetLang, ct).ConfigureAwait(false);
        }

        var chunks = ChunkText(text, 4200);
        var translatedChunks = new List<string>(chunks.Count);
        foreach (var chunk in chunks)
        {
            ct.ThrowIfCancellationRequested();
            translatedChunks.Add(await TranslateSingleWithFallbackAsync(chunk, sourceLang, targetLang, ct).ConfigureAwait(false));
        }
        return string.Join(string.Empty, translatedChunks);
    }

    private async Task<string> TranslateSingleWithFallbackAsync(string text, string sourceLang, string targetLang, CancellationToken ct)
    {
        try
        {
            if (!Service1.IsRunning || Service1.CurrentEngine != SubEngine)
            {
                bool started = await Service1.StartAsync(SubEngine, sourceLang, targetLang, ct).ConfigureAwait(false);
                if (!started)
                {
                    throw new InvalidOperationException($"Failed to start browser service ({SubEngine}).");
                }
            }

            return await Service1.TranslateAsync(text, sourceLang, targetLang, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Debug.WriteLine($"Service1 translation failed: {ex.Message}. Attempting fallback...");
            if (_fallbackEngine != null && _fallbackEngine.IsAvailable)
            {
                var fallbackBatch = await _fallbackEngine.TranslateBatchAsync([text], sourceLang, targetLang, ct).ConfigureAwait(false);
                return fallbackBatch[0];
            }
            throw;
        }
    }

    public async Task<string> TranslateStageAsync(int stage, string text, string sourceLang, string targetLang, string subEngine = "google", CancellationToken ct = default)
    {
        var targetSvc = stage == 2 ? Service2 : Service1;
        if (!targetSvc.IsRunning || targetSvc.CurrentEngine != subEngine)
        {
            await targetSvc.StartAsync(subEngine, sourceLang, targetLang, ct).ConfigureAwait(false);
        }
        return await targetSvc.TranslateAsync(text, sourceLang, targetLang, ct).ConfigureAwait(false);
    }

    public async Task UnloadAsync()
    {
        await Service1.StopAsync(force: false).ConfigureAwait(false);
        await Service2.StopAsync(force: false).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await Service1.DisposeAsync().ConfigureAwait(false);
        await Service2.DisposeAsync().ConfigureAwait(false);
    }

    private static List<List<(int Index, string Text)>> PackBatches(List<(int Index, string Text)> items, int maxChars, int maxItems)
    {
        var batches = new List<List<(int Index, string Text)>>();
        var current = new List<(int Index, string Text)>();
        int currentLen = 0;

        foreach (var item in items)
        {
            int projected = currentLen + item.Text.Length + 12;
            if (current.Count > 0 && (projected > maxChars || current.Count >= maxItems))
            {
                batches.Add(current);
                current = new List<(int Index, string Text)>();
                currentLen = 0;
            }

            current.Add(item);
            currentLen += item.Text.Length + 12;
        }

        if (current.Count > 0)
        {
            batches.Add(current);
        }

        return batches;
    }

    private static List<string> ChunkText(string text, int maxChunkSize)
    {
        var list = new List<string>();
        for (int i = 0; i < text.Length; i += maxChunkSize)
        {
            list.Add(text.Substring(i, Math.Min(maxChunkSize, text.Length - i)));
        }
        return list;
    }

    private static bool IsInPath(string exeName)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
        {
            return false;
        }

        foreach (var p in pathEnv.Split(Path.PathSeparator))
        {
            try
            {
                if (File.Exists(Path.Combine(p, exeName)))
                {
                    return true;
                }
            }
            catch
            {
                // Skip invalid PATH entries.
            }
        }
        return false;
    }
}
