namespace BabilDoc.Infrastructure.Translation;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using GTranslate.Translators;

/// <summary>
/// Pure C# multi-provider translation engine powered by GTranslate (Google, Google2, Bing, Microsoft, Yandex).
/// Acts as the native .NET alternative to Python's translators package.
/// </summary>
public sealed class GTranslateEngine : ITranslationEngine, IDisposable
{
    public enum Provider
    {
        Google,
        Google2,
        Bing,
        Microsoft,
        Yandex,
        Aggregate
    }

    private readonly Provider _provider;
    private readonly ITranslator _translator;
    private readonly ITranslationEngine? _fallbackEngine;
    private bool _disposed;

    public string Name => _provider switch
    {
        Provider.Google => "gtranslate_google",
        Provider.Google2 => "gtranslate_google2",
        Provider.Bing => "gtranslate_bing",
        Provider.Microsoft => "gtranslate_microsoft",
        Provider.Yandex => "gtranslate_yandex",
        Provider.Aggregate => "gtranslate_aggregate",
        _ => "gtranslate_google"
    };

    public bool IsAvailable => !_disposed;

    public GTranslateEngine(Provider provider = Provider.Google, ITranslationEngine? fallbackEngine = null)
    {
        _provider = provider;
        _fallbackEngine = fallbackEngine;
        _translator = provider switch
        {
            Provider.Google => new GoogleTranslator(),
            Provider.Google2 => new GoogleTranslator2(),
            Provider.Bing => new BingTranslator(),
            Provider.Microsoft => new MicrosoftTranslator(),
            Provider.Yandex => new YandexTranslator(),
            Provider.Aggregate => new AggregateTranslator(),
            _ => new GoogleTranslator()
        };
    }

    public Task<bool> InitializeAsync(CancellationToken ct = default) => Task.FromResult(true);

    public Task UnloadAsync() => Task.CompletedTask;

    public async Task<string> TranslateSingleAsync(string text, string sourceLang, string targetLang, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text ?? string.Empty;
        }

        ct.ThrowIfCancellationRequested();
        string? from = NormalizeLanguage(sourceLang, isSource: true);
        string to = NormalizeLanguage(targetLang, isSource: false) ?? "tr";

        try
        {
            var result = await _translator.TranslateAsync(text, to, from).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(result?.Translation))
            {
                return result.Translation;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Debug.WriteLine($"GTranslate ({_provider}) failed: {ex.Message}");
            if (_fallbackEngine != null && _fallbackEngine.IsAvailable)
            {
                var fb = await _fallbackEngine.TranslateBatchAsync([text], sourceLang, targetLang, ct).ConfigureAwait(false);
                return fb[0];
            }
            throw;
        }

        return text;
    }

    public async Task<IReadOnlyList<string>> TranslateBatchAsync(IReadOnlyList<string> texts, string sourceLang, string targetLang, CancellationToken ct = default)
    {
        if (texts == null || texts.Count == 0)
        {
            return Array.Empty<string>();
        }

        var indexed = texts.Select((t, i) => (Index: i, Text: t)).ToList();
        var nonBlank = indexed.Where(x => !string.IsNullOrWhiteSpace(x.Text)).ToList();
        if (nonBlank.Count == 0)
        {
            return texts.ToArray();
        }

        var finalResults = texts.ToArray();

        // Pack into ~3200-character bracket batches to minimize HTTP round-trips.
        var batches = PackByCharacterLimit(nonBlank, maxChars: 3200, maxItems: 15);
        foreach (var batch in batches)
        {
            ct.ThrowIfCancellationRequested();
            if (batch.Count == 1)
            {
                finalResults[batch[0].Index] = await TranslateSingleAsync(batch[0].Text, sourceLang, targetLang, ct).ConfigureAwait(false);
                continue;
            }

            var batchTexts = batch.Select(x => x.Text).ToList();
            try
            {
                string combined = BracketBatchHelper.FormatBracketBatch(batchTexts);
                string translatedCombined = await TranslateSingleAsync(combined, sourceLang, targetLang, ct).ConfigureAwait(false);
                var parsed = BracketBatchHelper.ParseBracketBatch(translatedCombined, batchTexts.Count, batchTexts);

                for (int i = 0; i < batch.Count; i++)
                {
                    finalResults[batch[i].Index] = parsed[i];
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Debug.WriteLine($"GTranslate batch fallback ({_provider}): {ex.Message}");
                foreach (var item in batch)
                {
                    ct.ThrowIfCancellationRequested();
                    finalResults[item.Index] = await TranslateSingleAsync(item.Text, sourceLang, targetLang, ct).ConfigureAwait(false);
                }
            }
        }

        return finalResults;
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

    private static string? NormalizeLanguage(string? code, bool isSource)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return isSource ? null : "tr";
        }

        return code.Trim();
    }

    private static List<List<(int Index, string Text)>> PackByCharacterLimit(
        List<(int Index, string Text)> items,
        int maxChars,
        int maxItems)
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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_translator is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}
