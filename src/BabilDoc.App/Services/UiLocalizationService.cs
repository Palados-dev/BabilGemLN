namespace BabilDoc.App.Services;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Services;
using BabilDoc.Documents.Processors;

/// <summary>
/// Dynamic WPF UI localization engine supporting Turkish (native) + English (TR->EN) + additional Google-supported languages
/// via a high-quality TR -> EN -> XX pivot chain, with portable per-language JSON caching in AppRoot/config/.
/// </summary>
public sealed class UiLocalizationService
{
    public static UiLocalizationService Current { get; private set; } = new();

    public static readonly IReadOnlyList<(string Code, string Display)> SupportedUiLanguages =
    [
        ("tr", "Türkçe (Varsayılan)"),
        ("en", "English"),
        ("de", "Deutsch (German)"),
        ("fr", "Français (French)"),
        ("es", "Español (Spanish)"),
        ("pt", "Português (Portuguese)"),
        ("it", "Italiano (Italian)"),
        ("ru", "Русский (Russian)"),
        ("ja", "日本語 (Japanese)"),
        ("ko", "한국어 (Korean)"),
        ("zh-CN", "简体中文 (Chinese)"),
        ("ar", "العربية (Arabic)")
    ];

    public const string DisclaimerKeyEn = "Built-in machine translation may not be 100% accurate.";
    public const string DisclaimerKeyTr = "Dahili makine çevirisi yüzde yüz doğru olmayabilir.";

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private static readonly HashSet<string> SkipExact = new(StringComparer.OrdinalIgnoreCase)
    {
        "BabilGemLN", "STUDIO", "Aurora Obsidian", "Midnight OLED", "Emerald Studio", "Nordic Light",
        "PDFium", "B", "I", "A-", "A+", "+", "-", "<", ">", "✕", "─", "□", "100%", "11.0 pt", "1.50x"
    };

    /// <summary>
    /// Dynamic ViewModel / DataTemplate strings that are generated from code rather than static XAML nodes.
    /// </summary>
    private static readonly string[] DynamicPhraseKeys =
    [
        "Kurulu",
        "Eksik (Opsiyonel)",
        "Eksik (Gerekli)",
        "İndir / Kur",
        "Geri Dön",
        "İlk An (Orijinal Belge)",
        "Otomatik Çeviri",
        "Anlık Kayıt",
        "Okumaya Devam Et",
        "Projeyi Aç",
        "PNG Çıkart",
        "Sayfa",
        "paragraf çevrildi",
        "Henüz çevrilmedi",
        "Devam",
        "Çevrildi",
        "blok",
        "Tarama",
        "Boş",
        "Gömülü Görsel",
        "Simge / Logo",
        "Okuma Modu",
        "Editöre Dön",
        "Belge açık değil",
        "BabilGemLN Hazır",
        "Altyazı",
        "Altyazıya Devam Et",
        "satır",
        "satır çevrildi",
        "İlk An (Orijinal Altyazı)",
        "Altyazı Çevirisi",
        "Düzenlemek için listeden bir altyazı satırı seçin",
        DisclaimerKeyTr
    ];

    private static readonly Dictionary<string, string> BuiltInFallbackEn = new(StringComparer.Ordinal)
    {
        ["Aç"] = "Open",
        ["Orijinal"] = "Original",
        ["Çeviri & Editör"] = "Translation & Editor",
        ["Yan Yana"] = "Side by Side",
        ["Okuma Modu"] = "Reading Mode",
        ["Editöre Dön"] = "Back to Editor",
        ["Dışa Aktar"] = "Export",
        ["Editör"] = "Editor",
        ["Kitaplık"] = "Library",
        ["Kuyruk"] = "Queue",
        ["Varlıklar"] = "Assets",
        ["Modeller"] = "Models",
        ["Ayarlar"] = "Settings",
        ["Konsol"] = "Console",
        ["Sayfalar"] = "Pages",
        ["Elementler"] = "Elements",
        ["Tam Çeviri"] = "Full Translation",
        ["Tıklayınca Çevir"] = "Click to Translate",
        ["UI Uyumu"] = "UI Match",
        ["Yazı:"] = "Ink:",
        ["Sığdır"] = "Fit",
        ["Çık"] = "Exit",
        ["Seç"] = "Select",
        ["Alan Inpaint"] = "Region Inpaint",
        ["Bu Sayfayı Çevir"] = "Translate Page",
        ["Tüm Belgeyi Çevir"] = "Translate Document",
        ["Kurulu"] = "Installed",
        ["Eksik (Opsiyonel)"] = "Missing (Optional)",
        ["Eksik (Gerekli)"] = "Missing (Required)",
        ["İndir / Kur"] = "Download / Install",
        ["Geri Dön"] = "Restore",
        ["İlk An (Orijinal Belge)"] = "Initial State (Original Document)",
        ["Otomatik Çeviri"] = "Automatic Translation",
        ["Anlık Kayıt"] = "Snapshot",
        ["Okumaya Devam Et"] = "Resume Reading",
        ["Projeyi Aç"] = "Open Project",
        ["PNG Çıkart"] = "Export PNG",
        ["Sayfa"] = "Page",
        ["paragraf çevrildi"] = "paragraphs translated",
        ["Henüz çevrilmedi"] = "Not translated yet",
        ["Devam"] = "Cont.",
        ["Çevrildi"] = "Translated",
        ["blok"] = "blocks",
        ["Tarama"] = "Scanned",
        ["Boş"] = "Empty",
        ["Gömülü Görsel"] = "Embedded Image",
        ["Simge / Logo"] = "Icon / Logo",
        ["Belge açık değil"] = "No document open",
        ["BabilGemLN Hazır"] = "BabilGemLN Ready",
        [DisclaimerKeyTr] = DisclaimerKeyEn
    };

    private readonly Dictionary<DependencyObject, string> _origTextMap = new();
    private readonly Dictionary<DependencyObject, string> _origTooltipMap = new();
    private readonly Dictionary<DataGridColumn, string> _origColumnHeaderMap = new();
    private readonly Dictionary<string, Dictionary<string, string>> _langCaches = new(StringComparer.OrdinalIgnoreCase);
    private bool _captured;

    public string ActiveLanguageCode { get; private set; } = "tr";

    public UiLocalizationService()
    {
        Current = this;
        LoadCache("en");
    }

    public void CaptureOriginalTurkishStrings(DependencyObject root)
    {
        if (_captured) return;
        WalkLogicalTree(root, CaptureNode);
        _captured = true;
    }

    public string T(string turkishKey)
    {
        if (string.IsNullOrWhiteSpace(turkishKey)) return turkishKey;
        if (string.Equals(ActiveLanguageCode, "tr", StringComparison.OrdinalIgnoreCase))
        {
            return turkishKey;
        }

        var cache = GetOrLoadCache(ActiveLanguageCode);
        if (cache.TryGetValue(turkishKey, out var hit) && !string.IsNullOrWhiteSpace(hit))
        {
            return hit;
        }

        if (string.Equals(ActiveLanguageCode, "en", StringComparison.OrdinalIgnoreCase) &&
            BuiltInFallbackEn.TryGetValue(turkishKey, out var builtIn))
        {
            return builtIn;
        }

        return turkishKey;
    }

    /// <summary>
    /// Localizes a dynamic snapshot label such as "İlk An (Orijinal Belge)", "Sayfa 2 Çevirisi", or "Anlık Kayıt #2".
    /// </summary>
    public string LocalizeDynamicText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || string.Equals(ActiveLanguageCode, "tr", StringComparison.OrdinalIgnoreCase))
        {
            return raw;
        }

        if (raw.Equals("Ilk An (Orijinal Belge)", StringComparison.OrdinalIgnoreCase) ||
            raw.Equals("İlk An (Orijinal Belge)", StringComparison.OrdinalIgnoreCase))
        {
            return T("İlk An (Orijinal Belge)");
        }

        if (raw.StartsWith("Anlık Kayıt #", StringComparison.OrdinalIgnoreCase))
        {
            return $"{T("Anlık Kayıt")} #{raw["Anlık Kayıt #".Length..]}";
        }

        return T(raw);
    }

    public void RestoreTurkish()
    {
        ActiveLanguageCode = "tr";
        foreach (var (obj, orig) in _origTextMap)
        {
            SetElementText(obj, orig);
        }
        foreach (var (obj, origTip) in _origTooltipMap)
        {
            if (obj is FrameworkElement fe) fe.ToolTip = origTip;
        }
        foreach (var (col, origHeader) in _origColumnHeaderMap)
        {
            col.Header = origHeader;
        }
    }

    /// <summary>
    /// Translates the full UI into the requested language using TR -> EN (for English) or TR -> EN -> XX pivot (for all other languages).
    /// </summary>
    public async Task ApplyLanguageAsync(
        DependencyObject root,
        string targetLangCode,
        ITranslationEngine engine,
        string activeEngineKey,
        IEnumerable<string>? extraDynamicStrings = null,
        bool forceRetranslate = false,
        CancellationToken ct = default)
    {
        CaptureOriginalTurkishStrings(root);
        string lang = string.IsNullOrWhiteSpace(targetLangCode) ? "tr" : targetLangCode.Trim();

        if (string.Equals(lang, "tr", StringComparison.OrdinalIgnoreCase))
        {
            RestoreTurkish();
            return;
        }

        // Collect every static XAML string + dynamic ViewModel phrase + component description.
        var allTurkishKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in _origTextMap.Values) allTurkishKeys.Add(s);
        foreach (var s in _origTooltipMap.Values) allTurkishKeys.Add(s);
        foreach (var s in _origColumnHeaderMap.Values) allTurkishKeys.Add(s);
        foreach (var s in DynamicPhraseKeys) allTurkishKeys.Add(s);
        if (extraDynamicStrings != null)
        {
            foreach (var s in extraDynamicStrings)
            {
                if (ShouldTranslate(s)) allTurkishKeys.Add(s);
            }
        }

        // Stage 1: Ensure high-quality English pivot cache (TR -> EN) is populated first.
        var enCache = GetOrLoadCache("en");
        if (forceRetranslate && string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase))
        {
            enCache.Clear();
        }

        // Seed exact built-in dictionary terms for clean technical UI terms when missing.
        foreach (var kv in BuiltInFallbackEn)
        {
            enCache.TryAdd(kv.Key, kv.Value);
        }

        var missingEn = allTurkishKeys.Where(k => !enCache.ContainsKey(k)).ToList();
        if (missingEn.Count > 0)
        {
            await TranslateBatchIntoCacheAsync(missingEn, missingEn, "tr", "en", activeEngineKey, engine, enCache, ct);
            SaveCache("en", enCache);
        }

        // Stage 2: If target is a third language XX (e.g. de, fr, es, ja, ru, ko, zh-CN, ar), pivot strictly EN -> XX!
        if (!string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase))
        {
            var targetCache = GetOrLoadCache(lang);
            if (forceRetranslate)
            {
                targetCache.Clear();
            }

            var missingTargetKeys = allTurkishKeys.Where(k => !targetCache.ContainsKey(k)).ToList();
            if (missingTargetKeys.Count > 0)
            {
                // Pivot source inputs are the English strings (TR -> EN -> XX for much higher quality!).
                var englishPivotInputs = missingTargetKeys
                    .Select(k => enCache.TryGetValue(k, out var enVal) && !string.IsNullOrWhiteSpace(enVal) ? enVal : k)
                    .ToList();

                await TranslateBatchIntoCacheAsync(missingTargetKeys, englishPivotInputs, "en", lang, activeEngineKey, engine, targetCache, ct);
                SaveCache(lang, targetCache);
            }
        }

        ActiveLanguageCode = lang;

        // Apply localized strings live across all captured static XAML elements.
        foreach (var (obj, orig) in _origTextMap)
        {
            SetElementText(obj, T(orig));
        }
        foreach (var (obj, origTip) in _origTooltipMap)
        {
            if (obj is FrameworkElement fe) fe.ToolTip = T(origTip);
        }
        foreach (var (col, origHeader) in _origColumnHeaderMap)
        {
            col.Header = T(origHeader);
        }
    }

    private static async Task TranslateBatchIntoCacheAsync(
        List<string> cacheKeys,
        List<string> sourceInputs,
        string sourceLang,
        string targetLang,
        string engineKey,
        ITranslationEngine engine,
        Dictionary<string, string> targetCache,
        CancellationToken ct)
    {
        try
        {
            var req = new TranslationRequest
            {
                SourceLanguage = sourceLang,
                TargetLanguage = targetLang,
                EngineName = engineKey,
                UseGlossary = false,
                UseTranslationMemory = true
            };

            var translated = await Task.Run(() =>
                SubtitleAndTextProcessor.TranslateChunkedAsync(sourceInputs, req, engine, null, ct, chunkSize: 16), ct);

            for (int i = 0; i < cacheKeys.Count && i < translated.Count; i++)
            {
                string tr = translated[i]?.Trim() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(tr))
                {
                    targetCache[cacheKeys[i]] = tr;
                }
            }
        }
        catch
        {
            // Keep existing cache/fallback gracefully if completely offline.
        }
    }

    private void CaptureNode(object node)
    {
        if (node is DependencyObject dobj)
        {
            if (dobj is TextBlock tb)
            {
                if (!BindingOperations.IsDataBound(tb, TextBlock.TextProperty) &&
                    ShouldTranslate(tb.Text) &&
                    tb.Name != "MachineTranslationNoticeText" &&
                    tb.Name != "ActiveDocTitleText" &&
                    tb.Name != "BrowserStatusBadge" &&
                    tb.Name != "EmptyStateBrowserHint" &&
                    tb.Name != "PageCounterText" &&
                    tb.Name != "ReadingPageCounterText" &&
                    tb.Name != "ReadingPreTranslateBadge" &&
                    tb.Name != "ZoomPercentText" &&
                    tb.Name != "InspectorFontSizeLabel" &&
                    tb.Name != "InspectorLineHeightLabel" &&
                    tb.Name != "TmDbStatsLabel" &&
                    tb.Name != "AssetsCountLabel")
                {
                    _origTextMap.TryAdd(tb, tb.Text);
                }
            }
            else if (dobj is ContentControl cc && cc is not Window)
            {
                if (!BindingOperations.IsDataBound(cc, ContentControl.ContentProperty) &&
                    cc.Content is string s &&
                    ShouldTranslate(s))
                {
                    _origTextMap.TryAdd(cc, s);
                }
            }

            if (dobj is FrameworkElement fe && fe.ToolTip is string tip && ShouldTranslate(tip))
            {
                _origTooltipMap.TryAdd(fe, tip);
            }

            if (dobj is DataGrid dg)
            {
                foreach (var col in dg.Columns)
                {
                    if (col.Header is string header && ShouldTranslate(header))
                    {
                        _origColumnHeaderMap.TryAdd(col, header);
                    }
                }
            }
        }
    }

    private static void SetElementText(DependencyObject obj, string text)
    {
        if (obj is TextBlock tb) tb.Text = text;
        else if (obj is ContentControl cc) cc.Content = text;
    }

    private static void WalkLogicalTree(object? node, Action<object> visitor)
    {
        if (node == null) return;
        visitor(node);

        if (node is DependencyObject dobj)
        {
            foreach (object child in LogicalTreeHelper.GetChildren(dobj))
            {
                WalkLogicalTree(child, visitor);
            }
        }
    }

    private static bool ShouldTranslate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string trimmed = text.Trim();
        if (trimmed.Length <= 1) return false;
        if (SkipExact.Contains(trimmed)) return false;
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return false;
        if (!trimmed.Any(char.IsLetter)) return false;
        return true;
    }

    private Dictionary<string, string> GetOrLoadCache(string langCode)
    {
        if (_langCaches.TryGetValue(langCode, out var existing)) return existing;
        LoadCache(langCode);
        return _langCaches[langCode];
    }

    private static string GetCachePath(string langCode) =>
        Path.Combine(PortableSandboxManager.ConfigDir, $"ui_lang_{langCode.ToLowerInvariant().Replace('-', '_')}.json");

    private void LoadCache(string langCode)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            string path = GetCachePath(langCode);
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
                if (loaded != null) dict = new Dictionary<string, string>(loaded, StringComparer.Ordinal);
            }
        }
        catch { }
        _langCaches[langCode] = dict;
    }

    private static void SaveCache(string langCode, Dictionary<string, string> cache)
    {
        try
        {
            Directory.CreateDirectory(PortableSandboxManager.ConfigDir);
            File.WriteAllText(GetCachePath(langCode), JsonSerializer.Serialize(cache, JsonOpts));
        }
        catch { }
    }
}
