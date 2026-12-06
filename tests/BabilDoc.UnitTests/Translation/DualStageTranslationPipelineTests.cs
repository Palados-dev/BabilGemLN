namespace BabilDoc.UnitTests.Translation;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Models;
using BabilDoc.Core.Services;
using Xunit;

public class DualStageTranslationPipelineTests : IDisposable
{
    private readonly string _testDbPath;

    public DualStageTranslationPipelineTests()
    {
        _testDbPath = Path.Combine(Path.GetTempPath(), "babil_test_dual_tm_" + Guid.NewGuid().ToString("N") + ".db");
    }

    public void Dispose()
    {
        try
        {
            if (File.Exists(_testDbPath))
            {
                File.Delete(_testDbPath);
            }
        }
        catch { }
    }

    private sealed class FakeTranslationEngine : ITranslationEngine
    {
        public string Name { get; }
        public bool IsAvailable { get; set; } = true;
        public int CallCount { get; private set; }
        public bool ShouldFail { get; set; }
        public string FailureMessage { get; set; } = "Injected error";
        public Func<string, string, string, string>? TranslateFn { get; set; }

        public FakeTranslationEngine(string name) => Name = name;

        public Task<bool> InitializeAsync(CancellationToken ct = default) => Task.FromResult(true);

        public Task UnloadAsync() => Task.CompletedTask;

        public Task<IReadOnlyList<string>> TranslateBatchAsync(IReadOnlyList<string> texts, string sourceLang, string targetLang, CancellationToken ct = default)
        {
            CallCount++;
            if (ShouldFail) throw new InvalidOperationException(FailureMessage);

            var list = texts.Select(t => TranslateFn != null ? TranslateFn(t, sourceLang, targetLang) : $"[{Name}:{t}]").ToList();
            return Task.FromResult<IReadOnlyList<string>>(list);
        }

        public async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken ct = default)
        {
            try
            {
                var translated = await TranslateBatchAsync(request.Texts, request.SourceLanguage, request.TargetLanguage, ct);
                return new TranslationResult
                {
                    RequestId = request.RequestId,
                    IsSuccess = true,
                    TranslatedTexts = translated,
                    EngineUsed = Name,
                    ElapsedMilliseconds = 10
                };
            }
            catch (Exception ex)
            {
                return new TranslationResult
                {
                    RequestId = request.RequestId,
                    IsSuccess = false,
                    TranslatedTexts = request.Texts,
                    EngineUsed = Name,
                    ErrorMessage = ex.Message
                };
            }
        }
    }

    [Fact]
    public async Task TranslateAsync_SequentialDualStage_ExecutesStage1ThenStage2()
    {
        var stage1 = new FakeTranslationEngine("engine_s1")
        {
            TranslateFn = (text, sl, tl) => $"S1({text})"
        };
        var stage2 = new FakeTranslationEngine("engine_s2")
        {
            TranslateFn = (text, sl, tl) => $"S2({text})"
        };

        var pipeline = new DualStageTranslationPipeline(stage1, stage2);
        var request = new TranslationRequest
        {
            Texts = new[] { "こんにちは" },
            SourceLanguage = "ja",
            TargetLanguage = "tr",
            UseDualStage = true,
            Stage1TargetLang = "en"
        };

        var result = await pipeline.TranslateAsync(request);

        Assert.True(result.IsSuccess);
        Assert.Single(result.TranslatedTexts);
        Assert.Equal("S2(S1(こんにちは))", result.TranslatedTexts[0]);
        Assert.Equal("engine_s1+engine_s2", result.EngineUsed);
        Assert.Equal(1, stage1.CallCount);
        Assert.Equal(1, stage2.CallCount);
    }

    [Fact]
    public async Task TranslateAsync_SourceEqualsIntermediateTarget_SkipsStage1()
    {
        var stage1 = new FakeTranslationEngine("engine_s1");
        var stage2 = new FakeTranslationEngine("engine_s2")
        {
            TranslateFn = (text, sl, tl) => $"S2({text})"
        };

        var pipeline = new DualStageTranslationPipeline(stage1, stage2);
        var request = new TranslationRequest
        {
            Texts = new[] { "Hello world" },
            SourceLanguage = "en",
            TargetLanguage = "tr",
            UseDualStage = true,
            Stage1TargetLang = "en"
        };

        var result = await pipeline.TranslateAsync(request);

        Assert.True(result.IsSuccess);
        Assert.Equal("S2(Hello world)", result.TranslatedTexts[0]);
        Assert.Equal(0, stage1.CallCount); // Skipped Stage 1
        Assert.Equal(1, stage2.CallCount);
    }

    [Fact]
    public async Task TranslateAsync_Stage1Fails_HaltsImmediately()
    {
        var stage1 = new FakeTranslationEngine("engine_s1")
        {
            ShouldFail = true,
            FailureMessage = "Stage 1 model crashed"
        };
        var stage2 = new FakeTranslationEngine("engine_s2");

        var pipeline = new DualStageTranslationPipeline(stage1, stage2);
        var request = new TranslationRequest
        {
            Texts = new[] { "Text" },
            SourceLanguage = "ja",
            TargetLanguage = "tr",
            UseDualStage = true,
            Stage1TargetLang = "en"
        };

        var result = await pipeline.TranslateAsync(request);

        Assert.False(result.IsSuccess);
        Assert.Contains("Stage 1 (engine_s1) failed", result.ErrorMessage);
        Assert.Equal(1, stage1.CallCount);
        Assert.Equal(0, stage2.CallCount); // Stage 2 was never invoked
    }

    [Fact]
    public async Task TranslateAsync_Stage2Fails_ReturnsIntermediateTextWithError()
    {
        var stage1 = new FakeTranslationEngine("engine_s1")
        {
            TranslateFn = (text, sl, tl) => "Intermediate English"
        };
        var stage2 = new FakeTranslationEngine("engine_s2")
        {
            ShouldFail = true,
            FailureMessage = "Stage 2 timeout"
        };

        var pipeline = new DualStageTranslationPipeline(stage1, stage2);
        var request = new TranslationRequest
        {
            Texts = new[] { "Original JA" },
            SourceLanguage = "ja",
            TargetLanguage = "tr",
            UseDualStage = true,
            Stage1TargetLang = "en"
        };

        var result = await pipeline.TranslateAsync(request);

        Assert.False(result.IsSuccess);
        Assert.Contains("Stage 2 (engine_s2) failed", result.ErrorMessage);
        Assert.Equal("Intermediate English", result.TranslatedTexts[0]); // Returns Stage 1 output
    }

    [Fact]
    public async Task TranslateAsync_TelemetryRecorded_RaisesEventWithTimingsAndEngineNames()
    {
        var stage1 = new FakeTranslationEngine("engine_s1");
        var stage2 = new FakeTranslationEngine("engine_s2");

        var pipeline = new DualStageTranslationPipeline(stage1, stage2);
        DualStageTelemetry? captured = null;
        pipeline.TelemetryRecorded += t => captured = t;

        var request = new TranslationRequest
        {
            Texts = new[] { "Sample" },
            SourceLanguage = "ja",
            TargetLanguage = "tr",
            UseDualStage = true,
            Stage1TargetLang = "en"
        };

        await pipeline.TranslateAsync(request);

        Assert.NotNull(captured);
        Assert.Equal("engine_s1", captured!.Stage1EngineName);
        Assert.Equal("engine_s2", captured.Stage2EngineName);
        Assert.Equal("ja", captured.SourceLang);
        Assert.Equal("en", captured.IntermediateLang);
        Assert.Equal("tr", captured.TargetLang);
        Assert.True(captured.TotalElapsedMs >= captured.Stage1ElapsedMs + captured.Stage2ElapsedMs);
    }

    [Fact]
    public async Task TranslateAsync_TranslationMemoryFullHit_ReturnsWithoutCallingEngines()
    {
        var stage1 = new FakeTranslationEngine("engine_s1");
        var stage2 = new FakeTranslationEngine("engine_s2");
        var tm = new TranslationMemoryService(_testDbPath);
        await tm.StoreAsync("Pre-cached term", "tr", "Önceden önbelleğe alınmış terim");

        var pipeline = new DualStageTranslationPipeline(stage1, stage2, tmService: tm);
        var request = new TranslationRequest
        {
            Texts = new[] { "Pre-cached term" },
            SourceLanguage = "ja",
            TargetLanguage = "tr",
            UseDualStage = true,
            UseTranslationMemory = true
        };

        var result = await pipeline.TranslateAsync(request);

        Assert.True(result.IsSuccess);
        Assert.True(result.FromTranslationMemory);
        Assert.Equal("Önceden önbelleğe alınmış terim", result.TranslatedTexts[0]);
        Assert.Equal(0, stage1.CallCount); // Neither engine was invoked
        Assert.Equal(0, stage2.CallCount);
    }
}
