namespace BabilDoc.Core.Services;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Models;

/// <summary>
/// Orchestrates single or dual-stage translation (e.g. JA -> EN -> TR) with partial Translation Memory caching and Glossary locking.
/// </summary>
public sealed class DualStageTranslationPipeline : ITranslationEngine
{
    private readonly ITranslationEngine _stage1Engine;
    private readonly ITranslationEngine _stage2Engine;
    private readonly IGlossaryService? _glossaryService;
    private readonly ITranslationMemoryService? _tmService;
    private IReadOnlyDictionary<string, string>? _activeGlossary;

    public string Name => "dual_stage_pipeline";
    public bool IsAvailable => _stage1Engine.IsAvailable && _stage2Engine.IsAvailable;

    public event Action<DualStageTelemetry>? TelemetryRecorded;

    public DualStageTranslationPipeline(
        ITranslationEngine stage1Engine,
        ITranslationEngine stage2Engine,
        IGlossaryService? glossaryService = null,
        ITranslationMemoryService? tmService = null,
        IReadOnlyDictionary<string, string>? activeGlossary = null)
    {
        _stage1Engine = stage1Engine ?? throw new ArgumentNullException(nameof(stage1Engine));
        _stage2Engine = stage2Engine ?? throw new ArgumentNullException(nameof(stage2Engine));
        _glossaryService = glossaryService;
        _tmService = tmService;
        _activeGlossary = activeGlossary;
    }

    public void SetGlossary(IReadOnlyDictionary<string, string>? glossary)
    {
        _activeGlossary = glossary;
    }

    public async Task<bool> InitializeAsync(CancellationToken ct = default)
    {
        return await _stage1Engine.InitializeAsync(ct).ConfigureAwait(false);
    }

    public async Task UnloadAsync()
    {
        await _stage1Engine.UnloadAsync().ConfigureAwait(false);
        await _stage2Engine.UnloadAsync().ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> TranslateBatchAsync(IReadOnlyList<string> texts, string sourceLang, string targetLang, CancellationToken ct = default)
    {
        var req = new TranslationRequest
        {
            Texts = texts,
            SourceLanguage = sourceLang,
            TargetLanguage = targetLang,
            UseDualStage = true,
            Stage1TargetLang = "en"
        };
        var res = await TranslateAsync(req, ct).ConfigureAwait(false);
        return res.TranslatedTexts;
    }

    public async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var totalSw = Stopwatch.StartNew();
        string sourceLang = request.SourceLanguage;
        string targetLang = request.TargetLanguage;
        string intermediateLang = string.IsNullOrWhiteSpace(request.Stage1TargetLang) ? "en" : request.Stage1TargetLang;

        bool runDualStage = request.UseDualStage && !sourceLang.Equals(intermediateLang, StringComparison.OrdinalIgnoreCase);
        ITranslationEngine singleTargetEngine = request.UseDualStage ? _stage2Engine : _stage1Engine;
        string engineLabel = runDualStage ? $"{_stage1Engine.Name}+{_stage2Engine.Name}" : singleTargetEngine.Name;
        string tmEngineScope = !string.IsNullOrWhiteSpace(request.EngineName)
            ? (runDualStage ? $"{request.Stage1Engine}->{request.Stage2Engine}" : request.EngineName)
            : engineLabel;

        // 1. Check Engine-Scoped Translation Memory DB (supports both full and partial cache hits).
        var finalOutputs = new string[request.Texts.Count];
        var missedIndices = new List<int>();
        var missedTexts = new List<string>();

        if (request.UseTranslationMemory && _tmService != null && request.Texts.Count > 0)
        {
            var tmHits = await _tmService.LookupBatchAsync(request.Texts, targetLang, tmEngineScope, ct).ConfigureAwait(false);
            // Also check legacy/untagged TM entries only for indices missed by engine-scoped lookup (never cross-reads other engines).
            IReadOnlyDictionary<int, string>? legacyHits = tmHits.Count < request.Texts.Count
                ? await _tmService.LookupBatchAsync(request.Texts, targetLang, ct).ConfigureAwait(false)
                : null;

            for (int i = 0; i < request.Texts.Count; i++)
            {
                string? cached = null;
                if (tmHits.TryGetValue(i, out var engineCached))
                {
                    cached = engineCached;
                }
                else if (legacyHits != null && legacyHits.TryGetValue(i, out var untaggedCached))
                {
                    cached = untaggedCached;
                }

                if (cached != null &&
                    !TranslationIntegrityGuard.IsSuspectUntranslated(request.Texts[i], cached, sourceLang, targetLang))
                {
                    finalOutputs[i] = cached;
                }
                else
                {
                    missedIndices.Add(i);
                    missedTexts.Add(request.Texts[i]);
                }
            }

            if (missedIndices.Count == 0)
            {
                totalSw.Stop();
                return new TranslationResult
                {
                    RequestId = request.RequestId,
                    IsSuccess = true,
                    TranslatedTexts = finalOutputs,
                    EngineUsed = engineLabel,
                    ElapsedMilliseconds = totalSw.Elapsed.TotalMilliseconds,
                    FromTranslationMemory = true
                };
            }
        }
        else
        {
            for (int i = 0; i < request.Texts.Count; i++)
            {
                missedIndices.Add(i);
                missedTexts.Add(request.Texts[i]);
            }
        }

        // 2. Apply Glossary locking before sending missed texts to engines.
        IReadOnlyList<string> engineInputs = missedTexts;
        IReadOnlyList<IReadOnlyDictionary<string, string>>? tokenMaps = null;

        if (request.UseGlossary && _glossaryService != null && _activeGlossary != null && _activeGlossary.Count > 0)
        {
            var locked = _glossaryService.LockBatch(missedTexts, _activeGlossary);
            engineInputs = locked.Select(x => x.LockedText).ToList();
            tokenMaps = locked.Select(x => x.TokenMap).ToList();
        }

        // 3. Execute single-stage or dual-stage translation.
        IReadOnlyList<string> translatedMissed;
        if (!runDualStage)
        {
            var singleReq = new TranslationRequest
            {
                RequestId = request.RequestId,
                SourceLanguage = sourceLang,
                TargetLanguage = targetLang,
                Texts = engineInputs,
                EngineName = singleTargetEngine.Name,
                UseGlossary = false,
                UseTranslationMemory = false
            };

            var singleRes = await singleTargetEngine.TranslateAsync(singleReq, ct).ConfigureAwait(false);
            if (!singleRes.IsSuccess)
            {
                totalSw.Stop();
                return new TranslationResult
                {
                    RequestId = request.RequestId,
                    IsSuccess = false,
                    TranslatedTexts = request.Texts,
                    EngineUsed = singleTargetEngine.Name,
                    ElapsedMilliseconds = totalSw.Elapsed.TotalMilliseconds,
                    ErrorMessage = singleRes.ErrorMessage
                };
            }

            translatedMissed = singleRes.TranslatedTexts;
        }
        else
        {
            var s1Sw = Stopwatch.StartNew();
            var s1Req = new TranslationRequest
            {
                RequestId = request.RequestId,
                SourceLanguage = sourceLang,
                TargetLanguage = intermediateLang,
                Texts = engineInputs,
                EngineName = _stage1Engine.Name,
                UseGlossary = false,
                UseTranslationMemory = false
            };

            var s1Res = await _stage1Engine.TranslateAsync(s1Req, ct).ConfigureAwait(false);
            s1Sw.Stop();

            if (!s1Res.IsSuccess)
            {
                totalSw.Stop();
                return new TranslationResult
                {
                    RequestId = request.RequestId,
                    IsSuccess = false,
                    TranslatedTexts = request.Texts,
                    EngineUsed = _stage1Engine.Name,
                    ElapsedMilliseconds = totalSw.Elapsed.TotalMilliseconds,
                    ErrorMessage = $"Stage 1 ({_stage1Engine.Name}) failed: {s1Res.ErrorMessage}"
                };
            }

            if (!_stage2Engine.IsAvailable)
            {
                await _stage2Engine.InitializeAsync(ct).ConfigureAwait(false);
            }

            var s2Sw = Stopwatch.StartNew();
            var s2Req = new TranslationRequest
            {
                RequestId = request.RequestId,
                SourceLanguage = intermediateLang,
                TargetLanguage = targetLang,
                Texts = s1Res.TranslatedTexts,
                EngineName = _stage2Engine.Name,
                UseGlossary = false,
                UseTranslationMemory = false
            };

            var s2Res = await _stage2Engine.TranslateAsync(s2Req, ct).ConfigureAwait(false);
            s2Sw.Stop();

            TelemetryRecorded?.Invoke(new DualStageTelemetry(
                s1Sw.Elapsed.TotalMilliseconds,
                s2Sw.Elapsed.TotalMilliseconds,
                s1Sw.Elapsed.TotalMilliseconds + s2Sw.Elapsed.TotalMilliseconds,
                _stage1Engine.Name,
                _stage2Engine.Name,
                sourceLang,
                intermediateLang,
                targetLang));

            if (!s2Res.IsSuccess)
            {
                totalSw.Stop();
                return new TranslationResult
                {
                    RequestId = request.RequestId,
                    IsSuccess = false,
                    TranslatedTexts = s1Res.TranslatedTexts,
                    EngineUsed = $"{_stage1Engine.Name}->{_stage2Engine.Name}",
                    ElapsedMilliseconds = totalSw.Elapsed.TotalMilliseconds,
                    ErrorMessage = $"Stage 2 ({_stage2Engine.Name}) failed: {s2Res.ErrorMessage}"
                };
            }

            translatedMissed = s2Res.TranslatedTexts;
        }

        // 4. Restore locked glossary terms.
        if (tokenMaps != null && _glossaryService != null)
        {
            translatedMissed = _glossaryService.RestoreBatch(translatedMissed, tokenMaps);
        }

        // 5. Merge missed translations with TM hits and persist new pairs.
        for (int i = 0; i < missedIndices.Count; i++)
        {
            finalOutputs[missedIndices[i]] = i < translatedMissed.Count ? translatedMissed[i] : missedTexts[i];
        }

        if (request.UseTranslationMemory && _tmService != null && missedTexts.Count > 0)
        {
            var validSources = new List<string>();
            var validTargets = new List<string>();
            for (int i = 0; i < missedTexts.Count; i++)
            {
                string tr = i < translatedMissed.Count ? translatedMissed[i] : string.Empty;
                if (!TranslationIntegrityGuard.IsSuspectUntranslated(missedTexts[i], tr, sourceLang, targetLang))
                {
                    validSources.Add(missedTexts[i]);
                    validTargets.Add(tr);
                }
            }

            if (validSources.Count > 0)
            {
                await _tmService.StoreBatchAsync(validSources, targetLang, tmEngineScope, validTargets, ct).ConfigureAwait(false);
            }
        }

        totalSw.Stop();
        return new TranslationResult
        {
            RequestId = request.RequestId,
            IsSuccess = true,
            TranslatedTexts = finalOutputs,
            EngineUsed = engineLabel,
            ElapsedMilliseconds = totalSw.Elapsed.TotalMilliseconds
        };
    }
}
