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
/// High-throughput translation engine using Google Web batchexecute RPC protocol (MkEWBc).
/// </summary>
public sealed class GoogleWebRpcEngine : ITranslationEngine, IDisposable
{
    private const string RpcId = "MkEWBc";
    private const string WebRpcUrl = "https://translate.google.com/_/TranslateWebserverUi/data/batchexecute";
    private readonly HttpClient _httpClient;
    private readonly bool _disposeClient;
    private GoogleFastApiEngine? _fallbackEngine;

    public string Name => "google_web_rpc";
    public bool IsAvailable => true;

    public GoogleFastApiEngine? FallbackEngine
    {
        get => _fallbackEngine;
        set => _fallbackEngine = value;
    }

    public GoogleWebRpcEngine(HttpMessageHandler? handler = null, bool disposeHandler = true, GoogleFastApiEngine? fallbackEngine = null)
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
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://translate.google.com/");
    }

    /// <inheritdoc/>
    public Task<bool> InitializeAsync(CancellationToken ct = default) => Task.FromResult(true);

    /// <inheritdoc/>
    public Task UnloadAsync() => Task.CompletedTask;

    /// <summary>
    /// Translates a single text using the batchexecute RPC endpoint with automatic fallback.
    /// </summary>
    public async Task<string> TranslateSingleAsync(string text, string sourceLang, string targetLang, bool allowFallback = true, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text ?? string.Empty;
        }

        string sl = string.IsNullOrWhiteSpace(sourceLang) ? "auto" : sourceLang;
        string tl = string.IsNullOrWhiteSpace(targetLang) ? "tr" : targetLang;

        try
        {
            var innerObj = new object[]
            {
                new object[] { text, sl, tl, true },
                new object?[] { null }
            };
            string innerJson = JsonSerializer.Serialize(innerObj);

            var outerObj = new object[]
            {
                new object[]
                {
                    new object?[] { RpcId, innerJson, null, "generic" }
                }
            };
            string fReq = JsonSerializer.Serialize(outerObj);

            var formContent = new FormUrlEncodedContent([new KeyValuePair<string, string>("f.req", fReq)]);
            using var response = await _httpClient.PostAsync(WebRpcUrl, formContent, ct).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.OK)
            {
                string rawBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                string translated = ParseWebRpcResponse(rawBody);
                if (!string.IsNullOrWhiteSpace(translated))
                {
                    return translated;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && allowFallback && _fallbackEngine != null)
        {
            Debug.WriteLine($"GoogleWebRpcEngine call failed: {ex.Message}. Falling back to FastAPI...");
            return await _fallbackEngine.TranslateSingleAsync(text, sl, tl, ct).ConfigureAwait(false);
        }

        if (allowFallback && _fallbackEngine != null)
        {
            return await _fallbackEngine.TranslateSingleAsync(text, sl, tl, ct).ConfigureAwait(false);
        }

        throw new HttpRequestException("GoogleWebRpcEngine: RPC batchexecute returned empty or invalid response.");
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

        // Split into chunks of up to 15 items per batch
        var chunks = BracketBatchHelper.ChunkTexts(nonBlank.Select(x => x.Text).ToList(), 15);
        var finalResults = texts.ToArray();
        int chunkOffset = 0;

        foreach (var chunk in chunks)
        {
            ct.ThrowIfCancellationRequested();
            string combined = BracketBatchHelper.FormatBracketBatch(chunk);
            try
            {
                string trCombined = await TranslateSingleAsync(combined, sourceLang, targetLang, allowFallback: false, ct).ConfigureAwait(false);
                var parsed = BracketBatchHelper.ParseBracketBatch(trCombined, chunk.Count, chunk);

                for (int i = 0; i < chunk.Count; i++)
                {
                    finalResults[nonBlank[chunkOffset + i].Index] = parsed[i];
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Batch chunk failed in GoogleWebRpcEngine: {ex.Message}. Attempting fallback...");
                if (_fallbackEngine != null)
                {
                    var fallbackResult = await _fallbackEngine.TranslateBatchAsync(chunk, sourceLang, targetLang, ct).ConfigureAwait(false);
                    for (int i = 0; i < chunk.Count; i++)
                    {
                        finalResults[nonBlank[chunkOffset + i].Index] = fallbackResult[i];
                    }
                }
                else
                {
                    throw;
                }
            }

            chunkOffset += chunk.Count;
        }

        return finalResults;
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

    /// <summary>
    /// Parses the raw HTTP response from batchexecute, stripping anti-XSSI prefix and extracting translation sentences.
    /// </summary>
    public static string ParseWebRpcResponse(string respText)
    {
        if (string.IsNullOrWhiteSpace(respText))
        {
            return string.Empty;
        }

        using var reader = new StringReader(respText);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            line = line.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith(")]}'", StringComparison.Ordinal))
            {
                continue;
            }

            // Skip numeric chunk size lines
            if (long.TryParse(line, out _))
            {
                continue;
            }

            try
            {
                using var batchDoc = JsonDocument.Parse(line);
                if (batchDoc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var chunk in batchDoc.RootElement.EnumerateArray())
                {
                    if (chunk.ValueKind == JsonValueKind.Array && chunk.GetArrayLength() >= 3)
                    {
                        string? type = chunk[0].GetString();
                        string? rpc = chunk[1].GetString();

                        if (type == "wrb.fr" && rpc == RpcId)
                        {
                            string? innerStr = chunk[2].GetString();
                            if (string.IsNullOrEmpty(innerStr))
                            {
                                continue;
                            }

                            using var innerDoc = JsonDocument.Parse(innerStr);
                            var root = innerDoc.RootElement;

                            string extracted = TryExtractSentences(root);
                            if (!string.IsNullOrEmpty(extracted))
                            {
                                return extracted;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to parse batchexecute line: {ex.Message}");
            }
        }

        return string.Empty;
    }

    private static string TryExtractSentences(JsonElement root)
    {
        try
        {
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 1)
            {
                var item1 = root[1];
                if (item1.ValueKind == JsonValueKind.Array)
                {
                    foreach (var sub1 in item1.EnumerateArray())
                    {
                        if (sub1.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var sub2 in sub1.EnumerateArray())
                            {
                                if (sub2.ValueKind == JsonValueKind.Array)
                                {
                                    // Check if sub2 contains sentence arrays [[text, src, ...], ...]
                                    var sb = new StringBuilder();
                                    foreach (var sub3 in sub2.EnumerateArray())
                                    {
                                        if (sub3.ValueKind == JsonValueKind.Array && sub3.GetArrayLength() > 0)
                                        {
                                            var first = sub3[0];
                                            if (first.ValueKind == JsonValueKind.String)
                                            {
                                                sb.Append(first.GetString());
                                            }
                                        }
                                    }
                                    if (sb.Length > 0)
                                    {
                                        return sb.ToString();
                                    }

                                    // Deep level traversal
                                    foreach (var sub3 in sub2.EnumerateArray())
                                    {
                                        if (sub3.ValueKind == JsonValueKind.Array)
                                        {
                                            var sbDeep = new StringBuilder();
                                            foreach (var item in sub3.EnumerateArray())
                                            {
                                                if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() > 0)
                                                {
                                                    var first = item[0];
                                                    if (first.ValueKind == JsonValueKind.String)
                                                    {
                                                        sbDeep.Append(first.GetString());
                                                    }
                                                }
                                            }
                                            if (sbDeep.Length > 0)
                                            {
                                                return sbDeep.ToString();
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Error extracting sentences: {ex.Message}");
        }

        return string.Empty;
    }

    public void Dispose()
    {
        if (_disposeClient)
        {
            _httpClient.Dispose();
        }
    }
}
