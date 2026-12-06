namespace BabilDoc.E2ETests.Fixtures.Http;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// In-memory delegating HTTP message handler for completely offline, deterministic E2E testing.
/// Intercepts requests to Google Fast API, Google Web RPC batchexecute, and Resumable Downloader.
/// </summary>
public sealed class MockHttpMessageHandler : HttpMessageHandler
{
    private readonly List<Func<HttpRequestMessage, Task<HttpResponseMessage?>>> _routes = new();
    public ConcurrentBag<HttpRequestMessage> RecordedRequests { get; } = new();

    public MockHttpMessageHandler AddRoute(Func<HttpRequestMessage, Task<HttpResponseMessage?>> router)
    {
        _routes.Add(router);
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        RecordedRequests.Add(request);

        foreach (var route in _routes)
        {
            var response = await route(request);
            if (response != null)
            {
                return response;
            }
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent($"[MockHttpMessageHandler] No route found for {request.Method} {request.RequestUri}")
        };
    }
}

/// <summary>
/// Mocks Google Fast API (translate_a/single) with client token rotation and rate limit injection.
/// </summary>
public sealed class GoogleFastApiMockRouter
{
    private readonly object _lock = new();
    private readonly HashSet<string> _exhaustedClients = new();
    private readonly Dictionary<string, string> _translations = new();

    public List<string> ObservedClientTokens { get; } = new();
    public int SimulatedFailuresBeforeSuccess { get; set; } = 0;
    private int _failureCount = 0;

    public GoogleFastApiMockRouter AddTranslation(string source, string target)
    {
        lock (_lock)
        {
            _translations[source] = target;
        }
        return this;
    }

    public Task<HttpResponseMessage?> RouteAsync(HttpRequestMessage request)
    {
        if (request.RequestUri == null || !request.RequestUri.AbsoluteUri.Contains("translate.googleapis.com/translate_a/single"))
        {
            return Task.FromResult<HttpResponseMessage?>(null);
        }

        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
        string client = query["client"] ?? "unknown";
        string sourceText = query["q"] ?? "";
        string targetLang = query["tl"] ?? "tr";

        lock (_lock)
        {
            ObservedClientTokens.Add(client);

            if (_failureCount < SimulatedFailuresBeforeSuccess)
            {
                _failureCount++;
                _exhaustedClients.Add(client);
                var rateLimitResp = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("Too Many Requests - Rate limited token")
                };
                return Task.FromResult<HttpResponseMessage?>(rateLimitResp);
            }

            string translated = _translations.TryGetValue(sourceText, out var tr) ? tr : $"[TR: {sourceText}]";
            string json = $"[[[\"{EscapeJson(translated)}\",\"{EscapeJson(sourceText)}\",null,null,10]],null,\"{targetLang}\"]";

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            return Task.FromResult<HttpResponseMessage?>(response);
        }
    }

    private static string EscapeJson(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r");
}

/// <summary>
/// Mocks Google Web RPC batchexecute (MkEWBc) with bracket batching parsing and anti-XSSI header.
/// </summary>
public sealed class GoogleWebRpcMockRouter
{
    private readonly object _lock = new();
    public List<string> ReceivedBatchItems { get; } = new();

    public async Task<HttpResponseMessage?> RouteAsync(HttpRequestMessage request)
    {
        if (request.RequestUri == null || !request.RequestUri.AbsoluteUri.Contains("batchexecute"))
        {
            return null;
        }

        if (request.Content == null) return null;
        string body = await request.Content.ReadAsStringAsync();

        var parsedParams = System.Web.HttpUtility.ParseQueryString(body);
        string? fReq = parsedParams["f.req"] ?? body;

        if (!fReq.Contains("MkEWBc"))
        {
            return null;
        }

        var bracketMatches = Regex.Matches(fReq, @"(?:\n|\\n)?\[(\d+)\](?:\n|\\n)(.*?)(?=(?:\n|\\n)?\[\d+\]|$)", RegexOptions.Singleline);
        var translatedSb = new StringBuilder();

        lock (_lock)
        {
            if (bracketMatches.Count > 0)
            {
                foreach (Match match in bracketMatches)
                {
                    int idx = int.Parse(match.Groups[1].Value);
                    string text = match.Groups[2].Value.Trim().Replace("\\n", " ");
                    ReceivedBatchItems.Add(text);
                    translatedSb.Append($"[{idx}]\\n[TR: {text}]\\n\\n");
                }
            }
            else
            {
                translatedSb.Append("[TR: Single Sentence]");
            }
        }

        string translatedBatchStr = translatedSb.ToString().TrimEnd();
        // Quote and control character escaping prevents malformed inner JSON payloads on batch items containing quotes
        string escapedBatchStr = EscapeJson(translatedBatchStr);
        string innerPayload = $"[null,[[null,null,null,null,null,[[\"{escapedBatchStr}\",\"source\",null,null,null]]]]]";
        string rpcResponse = $")]}}'\n\n[[\"wrb.fr\",\"MkEWBc\",{JsonSerializer.Serialize(innerPayload)},null,null,null,\"generic\"]]";

        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(rpcResponse, Encoding.UTF8, "text/plain")
        };
        return response;
    }

    private static string EscapeJson(string s) =>
        s.Replace("\\", "\\\\")
         .Replace("\"", "\\\"")
         .Replace("\n", "\\n")
         .Replace("\r", "\\r")
         .Replace("\t", "\\t");
}

/// <summary>
/// Mocks HTTP Range resumable downloads with .part file support and connection drop simulation.
/// </summary>
public sealed class ResumableDownloadMockRouter
{
    private readonly byte[] _fullPayload;
    public string TargetUrl { get; }
    public bool SimulateDropOnFirstAttempt { get; set; } = false;
    private bool _hasDroppedOnce = false;

    public ResumableDownloadMockRouter(string targetUrl, int totalPayloadSize)
    {
        TargetUrl = targetUrl;
        _fullPayload = new byte[totalPayloadSize];
        for (int i = 0; i < totalPayloadSize; i++)
        {
            _fullPayload[i] = (byte)(i % 256);
        }
    }

    public Task<HttpResponseMessage?> RouteAsync(HttpRequestMessage request)
    {
        if (request.RequestUri == null || !request.RequestUri.AbsoluteUri.StartsWith(TargetUrl, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult<HttpResponseMessage?>(null);
        }

        long totalSize = _fullPayload.Length;
        long startByte = 0;

        if (request.Headers.Range != null && request.Headers.Range.Ranges.Count > 0)
        {
            var range = request.Headers.Range.Ranges.GetEnumerator();
            if (range.MoveNext() && range.Current.From.HasValue)
            {
                startByte = range.Current.From.Value;
            }
        }

        // Return HTTP 416 Range Not Satisfiable on out-of-bounds startByte or EOF check
        if (startByte < 0 || startByte >= totalSize)
        {
            var rangeNotSat = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                Content = new ByteArrayContent(Array.Empty<byte>())
            };
            rangeNotSat.Content.Headers.ContentRange = new ContentRangeHeaderValue(totalSize);
            return Task.FromResult<HttpResponseMessage?>(rangeNotSat);
        }

        if (SimulateDropOnFirstAttempt && !_hasDroppedOnce)
        {
            _hasDroppedOnce = true;
            long partialDropSize = Math.Min(256 * 1024, totalSize - startByte);
            var partialBytes = new byte[partialDropSize];
            Array.Copy(_fullPayload, startByte, partialBytes, 0, partialDropSize);

            var dropResp = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(partialBytes)
            };
            dropResp.Content.Headers.ContentRange = new ContentRangeHeaderValue(startByte, startByte + partialDropSize - 1, totalSize);
            dropResp.Content.Headers.ContentLength = partialDropSize;

            return Task.FromResult<HttpResponseMessage?>(dropResp);
        }

        long remaining = totalSize - startByte;
        var slice = new byte[remaining];
        Array.Copy(_fullPayload, startByte, slice, 0, remaining);

        var response = new HttpResponseMessage(startByte > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(slice)
        };

        if (startByte > 0)
        {
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(startByte, totalSize - 1, totalSize);
        }
        response.Content.Headers.ContentLength = remaining;

        return Task.FromResult<HttpResponseMessage?>(response);
    }
}
