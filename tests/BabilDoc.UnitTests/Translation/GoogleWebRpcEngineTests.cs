namespace BabilDoc.UnitTests.Translation;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using BabilDoc.Infrastructure.Translation;
using Xunit;

public class GoogleWebRpcEngineTests
{
    private sealed class DelegatingMockHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Handler { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.OK);
        public List<string> CapturedBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content != null)
            {
                var body = await request.Content.ReadAsStringAsync(cancellationToken);
                CapturedBodies.Add(body);
            }
            return Handler(request);
        }
    }

    [Fact]
    public async Task TranslateSingleAsync_ValidRpcResponse_ExtractsTranslatedText()
    {
        var mockHandler = new DelegatingMockHandler
        {
            Handler = _ =>
            {
                string rpcBody = ")]}'\n\n[[\"wrb.fr\",\"MkEWBc\",\"[null,[[null,null,null,null,null,[[\\\"Belgeyi Çevir\\\",\\\"Translate document\\\",null,null,null]]]]]\",null,null,null,\"generic\"]]";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(rpcBody) };
            }
        };

        using var engine = new GoogleWebRpcEngine(mockHandler);
        string result = await engine.TranslateSingleAsync("Translate document", "en", "tr");

        Assert.Equal("Belgeyi Çevir", result);
        Assert.Single(mockHandler.CapturedBodies);
        Assert.Contains("MkEWBc", mockHandler.CapturedBodies[0]);
    }

    [Fact]
    public void ParseWebRpcResponse_StripsAntiXssiPrefix_AndExtractsSentences()
    {
        string raw = ")]}'\n\n[[\"wrb.fr\",\"MkEWBc\",\"[null,[[null,null,null,null,null,[[\\\"Cümle 1 \\\",\\\"s1\\\"],[\\\"Cümle 2\\\",\\\"s2\\\"]]]]]\",null,null,null,\"generic\"]]";
        string extracted = GoogleWebRpcEngine.ParseWebRpcResponse(raw);

        Assert.Equal("Cümle 1 Cümle 2", extracted);
    }

    [Fact]
    public void ParseWebRpcResponse_InvalidOrEmpty_ReturnsEmptyString()
    {
        Assert.Equal(string.Empty, GoogleWebRpcEngine.ParseWebRpcResponse(string.Empty));
        Assert.Equal(string.Empty, GoogleWebRpcEngine.ParseWebRpcResponse(null!));
        Assert.Equal(string.Empty, GoogleWebRpcEngine.ParseWebRpcResponse("invalid format without chunks"));
    }

    [Fact]
    public async Task RpcHttpError_FallsBackToFastApiEngine()
    {
        var webRpcHandler = new DelegatingMockHandler
        {
            Handler = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        };

        var fastApiHandler = new DelegatingMockHandler
        {
            Handler = _ =>
            {
                string json = "[[[\"FastApi Kurtarma\",\"Fallback\",null,null,10]],null,\"tr\"]";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
            }
        };

        using var fastApiEngine = new GoogleFastApiEngine(fastApiHandler);
        using var webRpcEngine = new GoogleWebRpcEngine(webRpcHandler, fallbackEngine: fastApiEngine);

        string result = await webRpcEngine.TranslateSingleAsync("Fallback", "en", "tr");

        Assert.Equal("FastApi Kurtarma", result);
    }

    [Fact]
    public async Task RpcHttpError_NoFallback_ThrowsHttpRequestException()
    {
        var webRpcHandler = new DelegatingMockHandler
        {
            Handler = _ => new HttpResponseMessage(HttpStatusCode.BadGateway)
        };

        using var webRpcEngine = new GoogleWebRpcEngine(webRpcHandler);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            webRpcEngine.TranslateSingleAsync("Test", "en", "tr"));
    }

    [Fact]
    public async Task TranslateBatchAsync_BatchesMultipleTextsWithBracketFormat()
    {
        var mockHandler = new DelegatingMockHandler
        {
            Handler = _ =>
            {
                string rpcBody = ")]}'\n\n[[\"wrb.fr\",\"MkEWBc\",\"[null,[[null,null,null,null,null,[[\\\"[1] Başlık\\\\n\\\\n[2] İçerik\\\",\\\"source\\\",null,null,null]]]]]\",null,null,null,\"generic\"]]";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(rpcBody) };
            }
        };

        using var engine = new GoogleWebRpcEngine(mockHandler);
        var results = await engine.TranslateBatchAsync(new[] { "Title", "Content" }, "en", "tr");

        Assert.Equal(2, results.Count);
        Assert.Equal("Başlık", results[0]);
        Assert.Equal("İçerik", results[1]);
    }

    [Fact]
    public async Task TranslateAsync_ReturnsSuccessfulResult()
    {
        var mockHandler = new DelegatingMockHandler
        {
            Handler = _ =>
            {
                string rpcBody = ")]}'\n\n[[\"wrb.fr\",\"MkEWBc\",\"[null,[[null,null,null,null,null,[[\\\"Tamamlandı\\\",\\\"Done\\\",null,null,null]]]]]\",null,null,null,\"generic\"]]";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(rpcBody) };
            }
        };

        using var engine = new GoogleWebRpcEngine(mockHandler);
        var request = new TranslationRequest
        {
            Texts = new[] { "Done" },
            SourceLanguage = "en",
            TargetLanguage = "tr"
        };

        var result = await engine.TranslateAsync(request);

        Assert.True(result.IsSuccess);
        Assert.Equal("google_web_rpc", result.EngineUsed);
        Assert.Single(result.TranslatedTexts);
        Assert.Equal("Tamamlandı", result.TranslatedTexts[0]);
    }
}
