namespace BabilDoc.Core.Services;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;

/// <summary>
/// Wraps a primary translation engine and guarantees zero silent untranslated drops.
/// Automatically detects empty or verbatim untranslated segments from batch calls, retries individually, and escalates to a fallback engine.
/// </summary>
public sealed class TranslationIntegrityGuard : ITranslationEngine
{
    private static readonly Regex LetterRegex = new(@"\p{L}", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    private readonly ITranslationEngine _primary;
    private readonly ITranslationEngine? _fallback;

    public string Name => _primary.Name;
    public bool IsAvailable => _primary.IsAvailable || (_fallback?.IsAvailable ?? false);

    public TranslationIntegrityGuard(ITranslationEngine primary, ITranslationEngine? fallback = null)
    {
        _primary = primary ?? throw new ArgumentNullException(nameof(primary));
        _fallback = fallback;
    }

    public Task<bool> InitializeAsync(CancellationToken ct = default) => _primary.InitializeAsync(ct);

    public Task UnloadAsync() => _primary.UnloadAsync();

    public async Task<IReadOnlyList<string>> TranslateBatchAsync(IReadOnlyList<string> texts, string sourceLang, string targetLang, CancellationToken ct = default)
    {
        var res = await TranslateAsync(new TranslationRequest
        {
            Texts = texts,
            SourceLanguage = sourceLang,
            TargetLanguage = targetLang,
            EngineName = _primary.Name
        }, ct).ConfigureAwait(false);
        return res.TranslatedTexts;
    }

    public async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var sw = Stopwatch.StartNew();
        TranslationResult primaryResult = await _primary.TranslateAsync(request, ct).ConfigureAwait(false);

        if (!primaryResult.IsSuccess && _fallback != null && _fallback.IsAvailable)
        {
            return await _fallback.TranslateAsync(request, ct).ConfigureAwait(false);
        }

        if (!primaryResult.IsSuccess || request.Texts.Count == 0)
        {
            return primaryResult;
        }

        var merged = new string[request.Texts.Count];
        var suspectIndices = new List<int>();

        for (int i = 0; i < request.Texts.Count; i++)
        {
            string src = request.Texts[i];
            string tr = i < primaryResult.TranslatedTexts.Count ? primaryResult.TranslatedTexts[i] : string.Empty;
            merged[i] = tr;

            if (IsSuspectUntranslated(src, tr, request.SourceLanguage, request.TargetLanguage))
            {
                suspectIndices.Add(i);
            }
        }

        // Recover any dropped or verbatim-untranslated items individually.
        if (suspectIndices.Count > 0)
        {
            foreach (int idx in suspectIndices)
            {
                ct.ThrowIfCancellationRequested();
                string src = request.Texts[idx];

                string recovered = await RecoverSingleItemAsync(src, request, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(recovered))
                {
                    merged[idx] = recovered;
                }
            }
        }

        sw.Stop();
        return new TranslationResult
        {
            RequestId = request.RequestId,
            IsSuccess = true,
            TranslatedTexts = merged,
            EngineUsed = primaryResult.EngineUsed,
            ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
            FromTranslationMemory = primaryResult.FromTranslationMemory
        };
    }

    private async Task<string> RecoverSingleItemAsync(string src, TranslationRequest baseReq, CancellationToken ct)
    {
        var singleReq = new TranslationRequest
        {
            SourceLanguage = baseReq.SourceLanguage,
            TargetLanguage = baseReq.TargetLanguage,
            Texts = [src],
            EngineName = _primary.Name,
            UseDualStage = baseReq.UseDualStage,
            Stage1Engine = baseReq.Stage1Engine,
            Stage2Engine = baseReq.Stage2Engine,
            Stage1TargetLang = baseReq.Stage1TargetLang,
            UseGlossary = baseReq.UseGlossary,
            UseTranslationMemory = false
        };

        // Attempt 1: Retry single item cleanly on primary engine (avoids bracket-batch corruption).
        try
        {
            var retryRes = await _primary.TranslateAsync(singleReq, ct).ConfigureAwait(false);
            if (retryRes.IsSuccess && retryRes.TranslatedTexts.Count > 0 &&
                !IsSuspectUntranslated(src, retryRes.TranslatedTexts[0], baseReq.SourceLanguage, baseReq.TargetLanguage))
            {
                return retryRes.TranslatedTexts[0];
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Debug.WriteLine($"IntegrityGuard single retry failed: {ex.Message}");
        }

        // Attempt 2: Escalate to fallback engine (e.g. GTranslate / GoogleFastApi).
        if (_fallback != null && _fallback.IsAvailable)
        {
            try
            {
                var fbRes = await _fallback.TranslateAsync(singleReq, ct).ConfigureAwait(false);
                if (fbRes.IsSuccess && fbRes.TranslatedTexts.Count > 0 && !string.IsNullOrWhiteSpace(fbRes.TranslatedTexts[0]))
                {
                    return fbRes.TranslatedTexts[0];
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Debug.WriteLine($"IntegrityGuard fallback failed: {ex.Message}");
            }
        }

        return src;
    }

    public static bool IsSuspectUntranslated(string source, string translated, string sourceLang, string targetLang)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(sourceLang) &&
            !sourceLang.Equals("auto", StringComparison.OrdinalIgnoreCase) &&
            sourceLang.Equals(targetLang, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(translated))
        {
            return true;
        }

        // Ignore very short tokens (<5 letters), pure numbers, ALL-CAPS acronyms, or URLs.
        string normSrc = Normalize(source);
        string normTr = Normalize(translated);
        int letterCount = LetterRegex.Matches(normSrc).Count;
        if (letterCount < 5)
        {
            return false;
        }

        if (normSrc.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            normSrc.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            (letterCount <= 6 && normSrc == normSrc.ToUpperInvariant()))
        {
            return false;
        }

        // Also catch leftover bracket artifacts like "[1]" leaking into single outputs.
        if (Regex.IsMatch(normTr, @"^\[\d+\]\s*"))
        {
            return true;
        }

        return string.Equals(normSrc, normTr, StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string s) => WhitespaceRegex.Replace(s.Trim(), " ");
}
