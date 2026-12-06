namespace BabilDoc.UnitTests.Translation;

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using BabilDoc.Infrastructure.Translation;
using Xunit;

public class GoogleFastApiEngineTests
{
    private sealed class DelegatingMockHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Handler { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.OK);
        public List<string> RequestedUrls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUrls.Add(request.RequestUri?.ToString() ?? string.Empty);
            return Task.FromResult(Handler(request));
        }
    }

    [Fact]
    public async Task TranslateSingleAsync_SuccessfulHttp200_ReturnsTranslatedText()
    {
        var mockHandler = new DelegatingMockHandler
        {
            Handler = req =>
            {
                string json = "[[[\"Merhaba Dünya\",\"Hello World\",null,null,10]],null,\"tr\"]";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
            }
        };

        using var engine = new GoogleFastApiEngine(mockHandler);
        string result = await engine.TranslateSingleAsync("Hello World", "en", "tr");

        Assert.Equal("Merhaba Dünya", result);
        Assert.Single(mockHandler.RequestedUrls);
        Assert.Contains("client=dict-chrome-ex", mockHandler.RequestedUrls[0]);
    }

    [Fact]
    public async Task TranslateSingleAsync_MultiSegmentResponse_ConcatenatesAllSegments()
    {
        var mockHandler = new DelegatingMockHandler
        {
            Handler = req =>
            {
                string json = "[[[\"Part 1 \",\"P1\",null,null,10],[\"Part 2\",\"P2\",null,null,10]],null,\"tr\"]";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
            }
        };

        using var engine = new GoogleFastApiEngine(mockHandler);
        string result = await engine.TranslateSingleAsync("P1 P2", "en", "tr");

        Assert.Equal("Part 1 Part 2", result);
    }

    [Fact]
    public async Task TokenRotation_OnHttp429_RotatesToNextToken()
    {
        int callCount = 0;
        var mockHandler = new DelegatingMockHandler
        {
            Handler = req =>
            {
                callCount++;
                if (callCount == 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                }
                string json = "[[[\"Başarılı\",\"Success\",null,null,10]],null,\"tr\"]";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
            }
        };

        using var engine = new GoogleFastApiEngine(mockHandler);
        string result = await engine.TranslateSingleAsync("Success", "en", "tr");

        Assert.Equal("Başarılı", result);
        Assert.Equal(2, mockHandler.RequestedUrls.Count);
        Assert.Contains("client=dict-chrome-ex", mockHandler.RequestedUrls[0]);
        Assert.Contains("client=tw-ob", mockHandler.RequestedUrls[1]);
    }

    [Fact]
    public async Task StickyToken_PreservesSuccessfulTokenAcrossCalls()
    {
        int callCount = 0;
        var mockHandler = new DelegatingMockHandler
        {
            Handler = req =>
            {
                callCount++;
                if (callCount == 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                }
                string json = "[[[\"Çeviri\",\"Text\",null,null,10]],null,\"tr\"]";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
            }
        };

        using var engine = new GoogleFastApiEngine(mockHandler);
        // Call 1: fails on dict-chrome-ex, rotates to tw-ob and succeeds
        await engine.TranslateSingleAsync("Text 1", "en", "tr");
        // Call 2: should start directly with tw-ob
        await engine.TranslateSingleAsync("Text 2", "en", "tr");

        Assert.Equal(3, mockHandler.RequestedUrls.Count);
        Assert.Contains("client=dict-chrome-ex", mockHandler.RequestedUrls[0]);
        Assert.Contains("client=tw-ob", mockHandler.RequestedUrls[1]);
        Assert.Contains("client=tw-ob", mockHandler.RequestedUrls[2]);
    }

    [Fact]
    public async Task AllTokensFail_FallsBackToWebRpcEngine()
    {
        var fastApiHandler = new DelegatingMockHandler
        {
            Handler = _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        };

        var webRpcHandler = new DelegatingMockHandler
        {
            Handler = _ =>
            {
                string rpcBody = ")]}'\n\n[[\"wrb.fr\",\"MkEWBc\",\"[null,[[null,null,null,null,null,[[\\\"Web RPC Sonucu\\\",\\\"source\\\",null,null,null]]]]]\",null,null,null,\"generic\"]]";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(rpcBody) };
            }
        };

        using var webRpcEngine = new GoogleWebRpcEngine(webRpcHandler);
        using var fastApiEngine = new GoogleFastApiEngine(fastApiHandler, fallbackEngine: webRpcEngine);

        string result = await fastApiEngine.TranslateSingleAsync("Test input", "en", "tr");

        Assert.Equal("Web RPC Sonucu", result);
        Assert.Equal(4, fastApiHandler.RequestedUrls.Count); // all 4 tokens attempted
        Assert.Single(webRpcHandler.RequestedUrls);
    }

    [Fact]
    public async Task AllTokensFail_NoFallback_ThrowsHttpRequestException()
    {
        var mockHandler = new DelegatingMockHandler
        {
            Handler = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        };

        using var engine = new GoogleFastApiEngine(mockHandler);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            engine.TranslateSingleAsync("Will Fail", "en", "tr"));
    }

    [Fact]
    public async Task TranslateBatchAsync_MultipleItems_UsesBracketBatching()
    {
        var mockHandler = new DelegatingMockHandler
        {
            Handler = req =>
            {
                string json = "[[[\"[1] Bir\\n\\n[2] İki\",\"[1] One\\n\\n[2] Two\",null,null,10]],null,\"tr\"]";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
            }
        };

        using var engine = new GoogleFastApiEngine(mockHandler);
        var results = await engine.TranslateBatchAsync(new[] { "One", "Two" }, "en", "tr");

        Assert.Equal(2, results.Count);
        Assert.Equal("Bir", results[0]);
        Assert.Equal("İki", results[1]);
    }

    [Fact]
    public async Task TranslateAsync_ReturnsTranslationResultWithTiming()
    {
        var mockHandler = new DelegatingMockHandler
        {
            Handler = _ =>
            {
                string json = "[[[\"Merhaba\",\"Hello\",null,null,10]],null,\"tr\"]";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
            }
        };

        using var engine = new GoogleFastApiEngine(mockHandler);
        var request = new TranslationRequest
        {
            Texts = new[] { "Hello" },
            SourceLanguage = "en",
            TargetLanguage = "tr"
        };

        var result = await engine.TranslateAsync(request);

        Assert.True(result.IsSuccess);
        Assert.Equal("google_fast_api", result.EngineUsed);
        Assert.Single(result.TranslatedTexts);
        Assert.Equal("Merhaba", result.TranslatedTexts[0]);
        Assert.True(result.ElapsedMilliseconds >= 0);
    }
}
