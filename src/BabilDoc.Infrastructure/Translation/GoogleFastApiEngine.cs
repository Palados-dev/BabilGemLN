namespace BabilDoc.Infrastructure.Translation;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;

/// <summary>
/// Ultra-fast HTTP API translation engine using Google translate_a/single with client token rotation and connection pooling.
/// </summary>
public sealed class GoogleFastApiEngine : ITranslationEngine, IDisposable
{
    private static readonly string[] ClientTokens = ["dict-chrome-ex", "tw-ob", "at", "it"];
    private readonly HttpClient _httpClient;
    private readonly bool _disposeClient;
    private readonly object _tokenLock = new();
    private string _activeToken = "dict-chrome-ex";
    private GoogleWebRpcEngine? _fallbackEngine;

    public string Name => "google_fast_api";
    public bool IsAvailable => true;

    public GoogleWebRpcEngine? FallbackEngine
    {
        get => _fallbackEngine;
        set => _fallbackEngine = value;
    }

    public GoogleFastApiEngine(HttpMessageHandler? handler = null, bool disposeHandler = true, GoogleWebRpcEngine? fallbackEngine = null)
    {
        _fallbackEngine = fallbackEngine;
        if (handler != null)
        {
            _httpClient = new HttpClient(handler, disposeHandler);
            _disposeClient = true;
        }
        else
        {
            var socketsHandler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(15),
                MaxConnectionsPerServer = 30,
                ConnectTimeout = TimeSpan.FromSeconds(5)
            };
            _httpClient = new HttpClient(socketsHandler, disposeHandler: true);
            _disposeClient = true;
        }

        _httpClient.Timeout = TimeSpan.FromSeconds(8);
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "*/*");
    }

    /// <inheritdoc/>
    public Task<bool> InitializeAsync(CancellationToken ct = default) => Task.FromResult(true);

    /// <inheritdoc/>
    public Task UnloadAsync() => Task.CompletedTask;

    /// <summary>
    /// Translates a single string with token rotation across ["dict-chrome-ex", "tw-ob", "at", "it"].
    /// </summary>
    public async Task<string> TranslateSingleAsync(string text, string sourceLang, string targetLang, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text ?? string.Empty;
        }

        string sl = string.IsNullOrWhiteSpace(sourceLang) ? "auto" : sourceLang;
        string tl = string.IsNullOrWhiteSpace(targetLang) ? "tr" : targetLang;

        List<string> tokensToTry;
        lock (_tokenLock)
        {
            tokensToTry = [_activeToken, .. ClientTokens.Where(t => t != _activeToken)];
        }

        string? lastError = null;

        foreach (var token in tokensToTry)
        {
            ct.ThrowIfCancellationRequested();
            string url = $"https://translate.googleapis.com/translate_a/single?client={Uri.EscapeDataString(token)}&sl={Uri.EscapeDataString(sl)}&tl={Uri.EscapeDataString(tl)}&dt=t&q={Uri.EscapeDataString(text)}";

            try
            {
                using var response = await _httpClient.GetAsync(url, ct).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    string translated = ParseSingleResponse(body);
                    if (!string.IsNullOrEmpty(translated))
                    {
                        lock (_tokenLock)
                        {
                            _activeToken = token;
                        }
                        return translated;
                    }
                }
                else
                {
                    lastError = $"HTTP {(int)response.StatusCode}";
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastError = ex.Message;
                Debug.WriteLine($"Token {token} failed: {ex.Message}");
            }
        }

        // Automated fallback to Web RPC
        if (_fallbackEngine != null)
        {
            return await _fallbackEngine.TranslateSingleAsync(text, sl, tl, allowFallback: false, ct).ConfigureAwait(false);
        }

        throw new HttpRequestException($"GoogleFastApiEngine: All client tokens exhausted. Last error: {lastError}");
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> TranslateBatchAsync(IReadOnlyList<string> texts, string sourceLang, string targetLang, CancellationToken ct = default)
    {
        if (texts == null || texts.Count == 0)
        {
            return Array.Empty<string>();
        }

        var nonIndexed = texts.Select((t, i) => (Index: i, Text: t)).ToList();
        var nonBlank = nonIndexed.Where(x => !string.IsNullOrWhiteSpace(x.Text)).ToList();

        if (nonBlank.Count == 0)
        {
            return texts.ToArray();
        }

        if (nonBlank.Count == 1)
        {
            var single = nonBlank[0];
            string res = await TranslateSingleAsync(single.Text, sourceLang, targetLang, ct).ConfigureAwait(false);
            var results = texts.ToArray();
            results[single.Index] = res;
            return results;
        }

        // Attempt bracket batch translation
        try
        {
            var batchTexts = nonBlank.Select(x => x.Text).ToList();
            string combined = BracketBatchHelper.FormatBracketBatch(batchTexts);
            string translatedCombined = await TranslateSingleAsync(combined, sourceLang, targetLang, ct).ConfigureAwait(false);
            var parsed = BracketBatchHelper.ParseBracketBatch(translatedCombined, batchTexts.Count, batchTexts);

            var finalResults = texts.ToArray();
            for (int i = 0; i < nonBlank.Count; i++)
            {
                finalResults[nonBlank[i].Index] = parsed[i];
            }
            return finalResults;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Bracket batching failed in GoogleFastApiEngine: {ex.Message}. Falling back to concurrent requests.");
            // Fallback to concurrent single requests throttled by semaphore
            using var throttle = new SemaphoreSlim(6, 6);
            var finalResults = texts.ToArray();

            var tasks = nonBlank.Select(async item =>
            {
                await throttle.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    string tr = await TranslateSingleAsync(item.Text, sourceLang, targetLang, ct).ConfigureAwait(false);
                    finalResults[item.Index] = tr;
                }
                finally
                {
                    throttle.Release();
                }
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);
            return finalResults;
        }
    }

    /// <inheritdoc/>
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
            return new TranslationResult
            {
                RequestId = request.RequestId,
                IsSuccess = false,
                TranslatedTexts = request.Texts,
                EngineUsed = Name,
                ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
                ErrorMessage = ex.Message
            };
        }
    }

    private static string ParseSingleResponse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            {
                return string.Empty;
            }

            var first = doc.RootElement[0];
            if (first.ValueKind != JsonValueKind.Array)
            {
                return string.Empty;
            }

            var sb = new StringBuilder();
            foreach (var seg in first.EnumerateArray())
            {
                if (seg.ValueKind == JsonValueKind.Array && seg.GetArrayLength() > 0)
                {
                    string? s = seg[0].GetString();
                    if (!string.IsNullOrEmpty(s))
                    {
                        sb.Append(s);
                    }
                }
            }

            return sb.ToString();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Error parsing translate_a/single JSON: {ex.Message}");
            return string.Empty;
        }
    }

    public void Dispose()
    {
        if (_disposeClient)
        {
            _httpClient.Dispose();
        }
    }
}
