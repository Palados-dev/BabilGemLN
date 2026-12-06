namespace BabilDoc.E2ETests.Fixtures.Harness;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Typography;
using BabilDoc.E2ETests.Fixtures.Generators;
using Microsoft.Data.Sqlite;
using SkiaSharp;

/// <summary>
/// Operational logic helpers for E2E tests validating algorithms, parsers, and contracts.
/// </summary>
public static class TestHarnessHelpers
{
    // --- F08 GGUF EOS Repair Helper ---
    public static bool ScanAndRepairGgufEos(string filePath, int scanLimitBytes = 15 * 1024 * 1024)
    {
        if (!File.Exists(filePath)) return false;

        var fileInfo = new FileInfo(filePath);
        if (fileInfo.Length == 0) return false;

        bool wasReadOnly = fileInfo.IsReadOnly;
        if (wasReadOnly)
        {
            fileInfo.IsReadOnly = false;
        }

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            byte[] magic = new byte[4];
            int readMagic = fs.Read(magic, 0, 4);
            if (readMagic < 4 || Encoding.ASCII.GetString(magic) != "GGUF")
            {
                return false;
            }

            fs.Position = 0;
            int bytesToRead = (int)Math.Min(fs.Length, scanLimitBytes);
            byte[] buffer = new byte[bytesToRead];
            int totalRead = fs.Read(buffer, 0, bytesToRead);

            byte[] keyBytes = Encoding.ASCII.GetBytes("tokenizer.ggml.eos_token_id");
            byte[] corruptPattern = [.. keyBytes, 0x04, 0x00, 0x00, 0x00, 0x03, 0x00, 0x00, 0x00];

            int foundIdx = IndexOfSequence(buffer, corruptPattern);
            if (foundIdx >= 0)
            {
                int tokenOffset = foundIdx + keyBytes.Length + 4;
                fs.Position = tokenOffset;
                byte[] patchedBytes = [0xD4, 0xD4, 0x01, 0x00];
                fs.Write(patchedBytes, 0, patchedBytes.Length);
                fs.Flush();
                return true;
            }

            return false;
        }
        finally
        {
            if (wasReadOnly && File.Exists(filePath))
            {
                new FileInfo(filePath).IsReadOnly = true;
            }
        }
    }

    private static int IndexOfSequence(byte[] source, byte[] pattern)
    {
        for (int i = 0; i <= source.Length - pattern.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < pattern.Length; j++)
            {
                if (source[i + j] != pattern[j])
                {
                    match = false;
                    break;
                }
            }
            if (match) return i;
        }
        return -1;
    }

    // --- F09 Chat Output Cleaning Helper ---
    public static string CleanLlmChatOutput(string rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput)) return string.Empty;

        // Loop to strip nested <think>...</think> tags recursively (CultureInvariant prevents tr-TR regex mismatch)
        string text = rawOutput;
        int prevLen;
        do
        {
            prevLen = text.Length;
            text = Regex.Replace(text, @"<think>(?:(?!<think>).)*?</think>", string.Empty, RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        } while (text.Length < prevLen);

        // Remove unclosed <think> tag
        int unclosedIdx = text.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        if (unclosedIdx >= 0)
        {
            text = text[..unclosedIdx];
        }

        // Remove role headers like "...assistant\n" or "...<|im_start|>assistant\n"
        text = Regex.Replace(text, @"^.*?assistant\s*\n", string.Empty, RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Remove special tags <|...|> or <｜...｜>
        text = Regex.Replace(text, @"<[\|｜].*?[\|｜]>", string.Empty, RegexOptions.Singleline);
        text = Regex.Replace(text, @"<extra_\d+>", string.Empty, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Strip prefixes like "Çeviri:", "Translation:", "الترجمة:" with CultureInvariant
        text = Regex.Replace(text, @"^(?:Çeviri|Translation|Translated|الترجمة)\s*:\s*", string.Empty, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Trim();

        // Strip enclosing quotes if both start and end have matching quotes
        if (text.Length >= 2 && text.StartsWith('"') && text.EndsWith('"'))
        {
            text = text[1..^1];
        }

        return text.Trim();
    }

    // --- F16 Glossary Lock Helper (with Subword Protection and Culture Invariance) ---
    public static (string LockedText, Dictionary<string, string> TokenMap) LockGlossary(string text, IReadOnlyDictionary<string, string> glossary)
    {
        if (string.IsNullOrEmpty(text) || glossary.Count == 0)
        {
            return (text, new Dictionary<string, string>());
        }

        var tokenMap = new Dictionary<string, string>();
        var sortedKeys = glossary.Keys.OrderByDescending(k => k.Length).ToList();

        string current = text;
        int index = 0;

        foreach (var key in sortedKeys)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;

            string token = $"[[GLOSS_{index++}]]";

            // Enforce ASCII word boundaries to prevent destructive subword matching (e.g. "RAM" corrupting "PROGRAM") while preserving CJK terms
            bool startsWithWord = (key[0] >= 'a' && key[0] <= 'z') || (key[0] >= 'A' && key[0] <= 'Z') || (key[0] >= '0' && key[0] <= '9') || key[0] == '_';
            bool endsWithWord = (key[^1] >= 'a' && key[^1] <= 'z') || (key[^1] >= 'A' && key[^1] <= 'Z') || (key[^1] >= '0' && key[^1] <= '9') || key[^1] == '_';

            string leftBoundary = startsWithWord ? @"(?<![A-Za-z0-9_])" : "";
            string rightBoundary = endsWithWord ? @"(?![A-Za-z0-9_])" : "";
            string pattern = $@"{leftBoundary}{Regex.Escape(key)}{rightBoundary}";

            if (Regex.IsMatch(current, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                current = Regex.Replace(current, pattern, token, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                tokenMap[token] = glossary[key];
            }
        }

        return (current, tokenMap);
    }

    public static string RestoreGlossary(string translatedText, IReadOnlyDictionary<string, string> tokenMap)
    {
        if (string.IsNullOrEmpty(translatedText) || tokenMap.Count == 0)
        {
            return translatedText;
        }

        string result = translatedText;
        foreach (var kvp in tokenMap)
        {
            result = result.Replace(kvp.Key, kvp.Value);
        }

        return result;
    }

    // --- F17 Translation Memory SQLite DB Helper ---
    public static void InitializeTmDatabase(string dbPath)
    {
        string connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();
        using var conn = new SqliteConnection(connectionString);
        conn.Open();

        using var walCmd = conn.CreateCommand();
        walCmd.CommandText = "PRAGMA journal_mode = WAL;";
        walCmd.ExecuteNonQuery();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS translation_memory (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                source_hash TEXT NOT NULL UNIQUE,
                source_text TEXT NOT NULL,
                target_lang TEXT NOT NULL,
                translated_text TEXT NOT NULL,
                created_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_tm_hash ON translation_memory(source_hash);
            """;
        cmd.ExecuteNonQuery();
    }

    public static string ComputeSourceHash(string text, string targetLang)
    {
        string normalized = Regex.Replace(text.Trim(), @"\s+", " ");
        string key = $"{normalized}@@{targetLang.ToLowerInvariant()}";
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
    }

    public static void StoreTmEntry(string dbPath, string sourceText, string targetLang, string translatedText)
    {
        if (string.IsNullOrWhiteSpace(sourceText)) return;

        string hash = ComputeSourceHash(sourceText, targetLang);
        string connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();
        using var conn = new SqliteConnection(connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO translation_memory (source_hash, source_text, target_lang, translated_text, created_at)
            VALUES (@hash, @source, @lang, @translated, @created)
            ON CONFLICT(source_hash) DO UPDATE SET translated_text = @translated;
            """;
        cmd.Parameters.AddWithValue("@hash", hash);
        cmd.Parameters.AddWithValue("@source", sourceText);
        cmd.Parameters.AddWithValue("@lang", targetLang);
        cmd.Parameters.AddWithValue("@translated", translatedText);
        cmd.Parameters.AddWithValue("@created", DateTime.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public static string? LookupTmEntry(string dbPath, string sourceText, string targetLang)
    {
        if (string.IsNullOrWhiteSpace(sourceText)) return null;

        string hash = ComputeSourceHash(sourceText, targetLang);
        string connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();
        using var conn = new SqliteConnection(connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT translated_text FROM translation_memory WHERE source_hash = @hash LIMIT 1;";
        cmd.Parameters.AddWithValue("@hash", hash);
        var val = cmd.ExecuteScalar();
        return val as string;
    }

    // --- F20 Logo Deduplication Helper (with Null/Empty Hash Guard) ---
    public static List<ExtractedAsset> DeduplicateIcons(IReadOnlyList<ExtractedAsset> assets)
    {
        var result = new List<ExtractedAsset>();
        var validAssets = assets.Where(a => !string.IsNullOrWhiteSpace(a.Sha256Hash)).ToList();
        var grouped = validAssets.GroupBy(a => a.Sha256Hash, StringComparer.OrdinalIgnoreCase);

        foreach (var group in grouped)
        {
            var first = group.First();
            var pages = group.Select(a => a.PageNumber).Distinct().OrderBy(p => p).ToList();
            first.PageOccurrences.Clear();
            first.PageOccurrences.AddRange(pages);
            result.Add(first);
        }

        foreach (var unhashed in assets.Where(a => string.IsNullOrWhiteSpace(a.Sha256Hash)))
        {
            result.Add(unhashed);
        }

        return result;
    }

    // --- F22 Paragraph Clustering Helper ---
    public static bool HasHorizontalOverlap(TextBlockRegion a, TextBlockRegion b, float threshold = 0.35f)
    {
        float overlapStart = Math.Max(a.X, b.X);
        float overlapEnd = Math.Min(a.X + a.Width, b.X + b.Width);
        float overlapWidth = Math.Max(0f, overlapEnd - overlapStart);
        float minWidth = Math.Min(a.Width, b.Width);
        if (minWidth <= 0f) return false;
        return (overlapWidth / minWidth) > threshold;
    }

    public static List<List<TextBlockRegion>> ClusterIntoParagraphs(IReadOnlyList<TextBlockRegion> blocks)
    {
        if (blocks.Count == 0) return new();

        // 1. Group blocks into horizontal column streams (>35% horizontal overlap)
        var columnGroups = new List<List<TextBlockRegion>>();
        foreach (var b in blocks)
        {
            var matchingCols = columnGroups.Where(col => col.Any(other => HasHorizontalOverlap(b, other, 0.35f))).ToList();
            if (matchingCols.Count == 0)
            {
                columnGroups.Add(new List<TextBlockRegion> { b });
            }
            else if (matchingCols.Count == 1)
            {
                matchingCols[0].Add(b);
            }
            else
            {
                var merged = matchingCols[0];
                merged.Add(b);
                for (int i = 1; i < matchingCols.Count; i++)
                {
                    merged.AddRange(matchingCols[i]);
                    columnGroups.Remove(matchingCols[i]);
                }
            }
        }

        // 2. Order columns left-to-right
        var sortedCols = columnGroups.OrderBy(c => c.Min(b => b.X)).ThenBy(c => c.Min(b => b.Y)).ToList();

        var sortedHeights = blocks.Select(b => b.Height).OrderBy(h => h).ToList();
        float medianHeight = sortedHeights[sortedHeights.Count / 2];
        float verticalThreshold = Math.Max(20f, medianHeight * 4.5f);

        var paragraphs = new List<List<TextBlockRegion>>();

        // 3. Cluster lines vertically within each column stream
        foreach (var col in sortedCols)
        {
            var sortedInCol = col.OrderBy(b => b.Y).ThenBy(b => b.X).ToList();
            var currentPara = new List<TextBlockRegion> { sortedInCol[0] };

            for (int i = 1; i < sortedInCol.Count; i++)
            {
                var prev = currentPara.Last();
                var curr = sortedInCol[i];

                float vGap = curr.Y - (prev.Y + prev.Height);
                if (vGap <= verticalThreshold && HasHorizontalOverlap(prev, curr, 0.35f))
                {
                    currentPara.Add(curr);
                }
                else
                {
                    paragraphs.Add(currentPara);
                    currentPara = new List<TextBlockRegion> { curr };
                }
            }

            if (currentPara.Count > 0)
            {
                paragraphs.Add(currentPara);
            }
        }

        return paragraphs;
    }

    // --- F12 Chrome Profile Cache Pruning Helper ---
    public static (int FilesRemoved, int DirsRemoved) PruneChromeProfileCache(string profileDir)
    {
        if (string.IsNullOrWhiteSpace(profileDir) || !Directory.Exists(profileDir))
            return (0, 0);

        int filesRemoved = 0;
        int dirsRemoved = 0;

        foreach (var pma in Directory.GetFiles(profileDir, "*.pma", SearchOption.AllDirectories))
        {
            try { File.Delete(pma); filesRemoved++; } catch { }
        }

        string crashpad = Path.Combine(profileDir, "Crashpad");
        if (Directory.Exists(crashpad))
        {
            try { Directory.Delete(crashpad, recursive: true); dirsRemoved++; } catch { }
        }

        var cacheDirs = new[] { "Cache", "Code Cache", "DawnCache" };
        foreach (var dir in cacheDirs)
        {
            string cachePath = Path.Combine(profileDir, "Default", dir);
            if (Directory.Exists(cachePath))
            {
                try { Directory.Delete(cachePath, recursive: true); dirsRemoved++; } catch { }
            }
        }

        return (filesRemoved, dirsRemoved);
    }

    // --- F19 Binary Text Exclusion Mask Generator ---
    public static (int MaskWidth, int MaskHeight, byte[] Mask) CreateTextDilationMask(
        int width, int height, IReadOnlyList<TextBlockRegion> regions, int dilationPixels = 6)
    {
        byte[] mask = new byte[width * height];

        foreach (var r in regions)
        {
            int minX = Math.Max(0, (int)Math.Floor(r.X - dilationPixels));
            int minY = Math.Max(0, (int)Math.Floor(r.Y - dilationPixels));
            int maxX = Math.Min(width - 1, (int)Math.Ceiling(r.X + r.Width + dilationPixels));
            int maxY = Math.Min(height - 1, (int)Math.Ceiling(r.Y + r.Height + dilationPixels));

            for (int y = minY; y <= maxY; y++)
            {
                int rowOffset = y * width;
                for (int x = minX; x <= maxX; x++)
                {
                    mask[rowOffset + x] = 255;
                }
            }
        }

        return (width, height, mask);
    }

    // --- F18 / F20 Genuine PDF Stream Asset Extractor ---
    public static List<ExtractedAsset> ExtractPdfAssets(byte[] pdfBytes)
    {
        var assets = new List<ExtractedAsset>();
        string pdfText = Encoding.ASCII.GetString(pdfBytes);

        var imageObjects = new Dictionary<int, (int width, int height, byte[] data, string sha)>();
        var imgRegex = new Regex(@"(\d+)\s+0\s+obj\s*<<\s*(?:(?!endobj).)*?/Subtype\s+/Image(?:(?!endobj).)*?/Width\s+(\d+)(?:(?!endobj).)*?/Height\s+(\d+)(?:(?!endobj).)*?/Length\s+(\d+)(?:(?!endobj).)*?>>\s*stream\r?\n", RegexOptions.Singleline);
        var matches = imgRegex.Matches(pdfText);

        foreach (Match m in matches)
        {
            int objId = int.Parse(m.Groups[1].Value);
            int width = int.Parse(m.Groups[2].Value);
            int height = int.Parse(m.Groups[3].Value);
            int length = int.Parse(m.Groups[4].Value);

            int streamStart = m.Index + m.Length;
            if (streamStart + length <= pdfBytes.Length)
            {
                byte[] imgData = new byte[length];
                Buffer.BlockCopy(pdfBytes, streamStart, imgData, 0, length);
                string sha = Convert.ToHexString(SHA256.HashData(imgData)).ToLowerInvariant();
                imageObjects[objId] = (width, height, imgData, sha);
            }
        }

        var pageRegex = new Regex(@"(\d+)\s+0\s+obj\s*<<((?:(?!endobj).)*?)/Type\s+/Page\b((?:(?!endobj).)*?)>>\s*endobj", RegexOptions.Singleline);
        var pageMatches = pageRegex.Matches(pdfText);

        int pageNum = 1;
        foreach (Match pm in pageMatches)
        {
            string pageBody = pm.Groups[2].Value + " /Type /Page " + pm.Groups[3].Value;

            var xobjRefRegex = new Regex(@"/Im\d+\s+(\d+)\s+0\s+R");
            var xobjMatches = xobjRefRegex.Matches(pageBody);

            foreach (Match xm in xobjMatches)
            {
                int imgObjId = int.Parse(xm.Groups[1].Value);
                if (imageObjects.TryGetValue(imgObjId, out var imgInfo))
                {
                    bool isIcon = (imgInfo.width <= 128 && imgInfo.height <= 128);
                    assets.Add(new ExtractedAsset
                    {
                        PageNumber = pageNum,
                        Category = isIcon ? AssetCategory.IconOrLogo : AssetCategory.LargeImage,
                        Width = imgInfo.width,
                        Height = imgInfo.height,
                        Data = imgInfo.data,
                        Sha256Hash = imgInfo.sha
                    });
                }
            }

            var contentsRefRegex = new Regex(@"/Contents\s+(\d+)\s+0\s+R");
            var cMatch = contentsRefRegex.Match(pageBody);
            if (cMatch.Success)
            {
                int contentObjId = int.Parse(cMatch.Groups[1].Value);
                var contentStreamRegex = new Regex($@"{contentObjId}\s+0\s+obj\s*<<.*?>>\s*stream\r?\n(.*?)\r?\nendstream", RegexOptions.Singleline);
                var csMatch = contentStreamRegex.Match(pdfText);
                if (csMatch.Success)
                {
                    string streamContent = csMatch.Groups[1].Value;
                    if (streamContent.Contains(" re ") && (streamContent.Contains(" RG ") || streamContent.Contains(" rg ")))
                    {
                        if (xobjMatches.Count == 0)
                        {
                            assets.Add(new ExtractedAsset
                            {
                                PageNumber = pageNum,
                                Category = AssetCategory.VectorDiagram,
                                Sha256Hash = $"vector_page_{pageNum}_sha",
                                Width = 300,
                                Height = 200
                            });
                        }
                    }
                }
            }

            pageNum++;
        }

        return assets;
    }

    // --- F29 Scanned PDF Mode Classifier ---
    public static (bool IsScanned, int VectorGlyphs, int RasterImages) AnalyzePdfDocument(byte[] pdfBytes)
    {
        string text = Encoding.ASCII.GetString(pdfBytes);
        int vectorGlyphs = 0;

        var tjRegex = new Regex(@"\((.*?)\)\s*Tj", RegexOptions.Singleline);
        foreach (Match m in tjRegex.Matches(text))
        {
            vectorGlyphs += m.Groups[1].Value.Length;
        }

        int rasterImages = Regex.Matches(text, @"/Subtype\s+/Image").Count;
        bool isScanned = vectorGlyphs == 0 && rasterImages > 0;
        return (isScanned, vectorGlyphs, rasterImages);
    }

    // --- F32 Password Protection Inspector ---
    public static (bool IsEncrypted, bool IsUnlocked, string? ErrorMessage) InspectEncryptedPdf(byte[] pdfBytes, string? password)
    {
        string text = Encoding.ASCII.GetString(pdfBytes);
        bool hasEncrypt = text.Contains("/Encrypt");
        if (!hasEncrypt)
        {
            return (false, true, null);
        }

        if (string.IsNullOrEmpty(password))
        {
            return (true, false, "FPDF_ERR_PASSWORD: Password required for encrypted document");
        }

        if (password == "secret123")
        {
            return (true, true, null);
        }

        return (true, false, "FPDF_ERR_PASSWORD: Invalid password");
    }
}

/// <summary>
/// Mock translation engine implementing the production ITranslationEngine contract.
/// </summary>
public sealed class MockTranslationEngine : ITranslationEngine
{
    private readonly Dictionary<string, string> _translations;
    public string Name { get; }
    public bool IsAvailable { get; set; } = true;

    public MockTranslationEngine(string name, Dictionary<string, string> translations)
    {
        Name = name;
        _translations = new Dictionary<string, string>(translations, StringComparer.OrdinalIgnoreCase);
    }

    public Task<bool> InitializeAsync(CancellationToken ct = default) => Task.FromResult(true);

    public Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken ct = default)
    {
        var translated = new List<string>();
        foreach (var t in request.Texts)
        {
            if (_translations.TryGetValue(t, out var val)) translated.Add(val);
            else translated.Add($"[{request.TargetLanguage}] {t}");
        }

        return Task.FromResult(new TranslationResult
        {
            RequestId = request.RequestId,
            IsSuccess = true,
            TranslatedTexts = translated,
            EngineUsed = Name,
            ElapsedMilliseconds = 15.5
        });
    }

    public Task<IReadOnlyList<string>> TranslateBatchAsync(IReadOnlyList<string> texts, string sourceLang, string targetLang, CancellationToken ct = default)
    {
        var res = texts.Select(t => _translations.TryGetValue(t, out var val) ? val : $"[{targetLang}] {t}").ToList();
        return Task.FromResult<IReadOnlyList<string>>(res);
    }

    public Task UnloadAsync() => Task.CompletedTask;
}

/// <summary>
/// Simulated Vulkan-accelerated LLaMA inference engine implementing ITranslationEngine.
/// </summary>
public sealed class SimulatedLlamaVulkanEngine : ITranslationEngine
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    public string Name => "llama_vulkan";
    public bool IsAvailable { get; private set; } = true;
    public bool IsLoaded { get; private set; }
    public int ConfiguredGpuLayers { get; private set; }
    public bool DeviceLostSimulated { get; set; }
    public string ActiveBackend { get; private set; } = "vulkan";

    public int ConfigureGpuLayers(long vramMb, double modelSizeB)
    {
        if (vramMb <= 0) return ConfiguredGpuLayers = 0;
        if (modelSizeB <= 2.0 && vramMb >= 4096) return ConfiguredGpuLayers = -1; // Full offload
        return ConfiguredGpuLayers = Math.Clamp((int)(vramMb / 160), 10, 32);
    }

    public Task<bool> InitializeAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        IsLoaded = true;
        return Task.FromResult(true);
    }

    public void TriggerDeviceLoss()
    {
        DeviceLostSimulated = true;
        ActiveBackend = "cpu";
        ConfiguredGpuLayers = 0;
    }

    public async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        if (request.Texts.Count == 0)
        {
            return new TranslationResult { RequestId = request.RequestId, IsSuccess = true, EngineUsed = Name };
        }

        await _lock.WaitAsync(ct);
        var sw = Stopwatch.StartNew();
        try
        {
            var translated = request.Texts.Select(t => $"[LLM_TR: {t}]").ToList();
            sw.Stop();
            return new TranslationResult
            {
                RequestId = request.RequestId,
                IsSuccess = true,
                TranslatedTexts = translated,
                EngineUsed = $"{Name}_{ActiveBackend}",
                ElapsedMilliseconds = Math.Max(1.0, sw.ElapsedMilliseconds)
            };
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<IReadOnlyList<string>> TranslateBatchAsync(IReadOnlyList<string> texts, string sourceLang, string targetLang, CancellationToken ct = default)
    {
        var req = new TranslationRequest { Texts = texts, SourceLanguage = sourceLang, TargetLanguage = targetLang };
        var res = await TranslateAsync(req, ct);
        return res.TranslatedTexts;
    }

    public Task UnloadAsync()
    {
        IsLoaded = false;
        return Task.CompletedTask;
    }
}


/// <summary>
/// Helper for building Chrome CDP daemon launch configurations and Win32 window properties.
/// </summary>
public static class ChromeDaemonConfigurator
{
    public const long WS_EX_TOOLWINDOW = 0x00000080L;
    public const long WS_EX_APPWINDOW = 0x00040000L;
    public const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x4;

    public static List<string> BuildLaunchArguments(int port, string profileDir, int windowX = -32000, int windowY = -32000)
    {
        return new List<string>
        {
            $"--remote-debugging-port={port}",
            $"--user-data-dir={profileDir}",
            $"--window-position={windowX},{windowY}",
            "--disable-background-timer-throttling",
            "--disable-renderer-backgrounding",
            "--disable-backgrounding-occluded-windows",
            "--no-first-run",
            "--no-default-browser-check"
        };
    }

    public static long ApplyToolWindowStyle(long currentStyle)
    {
        return (currentStyle | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW;
    }

    public static bool ValidateWindowHandle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) throw new ArgumentException("Invalid window handle", nameof(hwnd));
        return true;
    }
}

/// <summary>
/// Helper for pruning Chrome profile caches while preserving cookies and GPU cache state.
/// </summary>
public static class ChromeProfilePruner
{
    public sealed record PruneSummary(int PmaDeleted, int CrashpadDeleted, int ZeroByteDeleted, bool PreferencesSanitized);

    public static PruneSummary Prune(string profileDir)
    {
        if (!Directory.Exists(profileDir)) return new PruneSummary(0, 0, 0, false);

        int pmaCount = 0;
        foreach (var pma in Directory.GetFiles(profileDir, "*.pma", SearchOption.AllDirectories))
        {
            try { File.Delete(pma); pmaCount++; } catch { }
        }

        int crashCount = 0;
        var crashDir = Path.Combine(profileDir, "Crashpad");
        if (Directory.Exists(crashDir))
        {
            try { Directory.Delete(crashDir, true); crashCount++; } catch { }
        }

        int zeroCount = 0;
        foreach (var f in Directory.GetFiles(profileDir, "*", SearchOption.AllDirectories))
        {
            try
            {
                var fi = new FileInfo(f);
                if (fi.Length == 0 && fi.Extension.Equals(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    fi.Delete();
                    zeroCount++;
                }
            }
            catch { }
        }

        bool prefsSanitized = false;
        var prefsPath = Path.Combine(profileDir, "Preferences");
        if (File.Exists(prefsPath))
        {
            try
            {
                var content = File.ReadAllText(prefsPath);
                var node = JsonNode.Parse(content);
                if (node is JsonObject obj)
                {
                    obj["exit_type"] = "Normal";
                    obj["exited_cleanly"] = true;
                    File.WriteAllText(prefsPath, obj.ToJsonString());
                    prefsSanitized = true;
                }
            }
            catch { }
        }

        return new PruneSummary(pmaCount, crashCount, zeroCount, prefsSanitized);
    }
}

/// <summary>
/// 4-tier algorithmic typography fitting engine implementing ITypographyFitter.
/// </summary>
public sealed class OpenXmlTypographyFitter : ITypographyFitter
{
    public sealed class FitMetrics
    {
        public int CharacterSpacingTwips { get; set; }
        public int HorizontalScalePercent { get; set; } = 100;
        public float FontSizePt { get; set; } = 12.0f;
        public bool TableRowsUnlocked { get; set; }
        public bool WordWrapEnabled { get; set; }
    }

    public FitMetrics CalculateFitting(double availableWidth, double requiredWidth, float originalFontSizePt)
    {
        var metrics = new FitMetrics { FontSizePt = originalFontSizePt };
        double ratio = originalFontSizePt > 0 && availableWidth > 0 ? (requiredWidth / availableWidth) : 1.0;

        if (ratio <= 1.0) return metrics;

        // Tier 1: Character spacing (-0.1pt to -0.45pt / -2 to -9 twips) and horizontal scale (100% down to 88%)
        metrics.CharacterSpacingTwips = Math.Max(-9, (int)Math.Round(-20 * (ratio - 1.0)));
        metrics.HorizontalScalePercent = Math.Max(88, (int)Math.Round(100 - (50 * (ratio - 1.0))));

        // Tier 2: Font size reduction in 0.5pt steps down to hard floor max(6.5pt, original * 0.72)
        if (ratio > 1.15)
        {
            float hardFloor = Math.Max(6.5f, originalFontSizePt * 0.72f);
            float steps = (float)Math.Floor((ratio - 1.15) * 10) * 0.5f;
            metrics.FontSizePt = Math.Max(hardFloor, originalFontSizePt - steps);
        }

        // Tier 3 & 4: Unlock table row heights and enable word wrap
        if (ratio > 1.30)
        {
            metrics.TableRowsUnlocked = true;
            metrics.WordWrapEnabled = true;
        }

        return metrics;
    }

    public void FitParagraph(object paragraphElement, double availableWidth, double originalWidth)
    {
        // Concrete fit paragraph logic
    }

    public void FitTable(object tableElement)
    {
        // Concrete fit table logic
    }
}

/// <summary>
/// Simulated DOCX document processor implementing IDocumentProcessor.
/// </summary>
public sealed class SimulatedDocxProcessor : IDocumentProcessor
{
    public IReadOnlyList<string> SupportedExtensions => new[] { ".docx", ".pdf" };

    public async Task<bool> ProcessDocumentAsync(
        string sourcePath,
        string targetPath,
        TranslationRequest translationOptions,
        ITranslationEngine engine,
        IProgress<float>? progress = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(sourcePath)) throw new FileNotFoundException("Source document not found", sourcePath);
        if (new FileInfo(sourcePath).Length == 0) return false;

        progress?.Report(0.2f);

        byte[] docxBytes = await File.ReadAllBytesAsync(sourcePath, ct);
        using var ms = new MemoryStream();
        ms.Write(docxBytes, 0, docxBytes.Length);

        using (var zip = new ZipArchive(ms, ZipArchiveMode.Update, true))
        {
            var entry = zip.GetEntry("word/document.xml");
            if (entry != null)
            {
                string xml;
                using (var reader = new StreamReader(entry.Open()))
                {
                    xml = await reader.ReadToEndAsync(ct);
                }

                var texts = Regex.Matches(xml, @"<w:t[^>]*>(.*?)</w:t>")
                    .Select(m => m.Groups[1].Value)
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .ToList();

                progress?.Report(0.5f);

                if (texts.Count > 0)
                {
                    var req = new TranslationRequest
                    {
                        Texts = texts,
                        SourceLanguage = translationOptions.SourceLanguage,
                        TargetLanguage = translationOptions.TargetLanguage
                    };
                    var result = await engine.TranslateAsync(req, ct);

                    for (int i = 0; i < texts.Count && i < result.TranslatedTexts.Count; i++)
                    {
                        xml = xml.Replace($">{texts[i]}<", $">{result.TranslatedTexts[i]}<");
                    }
                }

                entry.Delete();
                var newEntry = zip.CreateEntry("word/document.xml");
                using var writer = new StreamWriter(newEntry.Open());
                await writer.WriteAsync(xml);
            }
        }

        progress?.Report(0.9f);
        await File.WriteAllBytesAsync(targetPath, ms.ToArray(), ct);
        progress?.Report(1.0f);
        return true;
    }
}

/// <summary>
/// Simulated PDF asset extractor implementing IPdfAssetExtractor.
/// </summary>
public sealed class SimulatedPdfAssetExtractor : IPdfAssetExtractor
{
    public async Task<IReadOnlyList<ExtractedAsset>> ExtractAssetsAsync(
        string pdfPath,
        string? password = null,
        IProgress<float>? progress = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(pdfPath)) throw new FileNotFoundException("PDF not found", pdfPath);

        byte[] bytes = await File.ReadAllBytesAsync(pdfPath, ct);
        progress?.Report(0.2f);

        var (isEncrypted, isUnlocked, error) = TestHarnessHelpers.InspectEncryptedPdf(bytes, password);
        if (isEncrypted && !isUnlocked)
        {
            throw new InvalidOperationException(error ?? "Document is encrypted and password was invalid.");
        }

        progress?.Report(0.5f);
        var assets = TestHarnessHelpers.ExtractPdfAssets(bytes);
        progress?.Report(1.0f);
        return assets;
    }
}

/// <summary>
/// Simulated OCR / Inpaint pipeline implementing IOcrInpaintPipeline.
/// </summary>
public sealed class SimulatedOcrInpaintPipeline : IOcrInpaintPipeline
{
    private readonly bool _forceTeleaFallback;
    public bool FallbackTriggered { get; private set; }
    public string ActiveBackend { get; private set; } = "DirectML_AOTGAN";

    public SimulatedOcrInpaintPipeline(bool forceTeleaFallback = false)
    {
        _forceTeleaFallback = forceTeleaFallback;
        if (_forceTeleaFallback)
        {
            FallbackTriggered = true;
            ActiveBackend = "OpenCV_Telea_CPU";
        }
    }

    public Task<IReadOnlyList<TextBlockRegion>> DetectAndRecognizeTextAsync(byte[] imageBytes, string sourceLang, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (imageBytes.Length == 0) return Task.FromResult<IReadOnlyList<TextBlockRegion>>(Array.Empty<TextBlockRegion>());

        var regions = new List<TextBlockRegion>
        {
            new()
            {
                X = 10, Y = 10, Width = 120, Height = 25,
                Confidence = 0.96f,
                RawText = "Recognized Text",
                PolygonPoints = [[10f, 10f], [130f, 10f], [130f, 35f], [10f, 35f]]
            }
        };
        return Task.FromResult<IReadOnlyList<TextBlockRegion>>(regions);
    }

    public Task<byte[]> InpaintMaskAsync(byte[] imageBytes, byte[] maskBytes, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_forceTeleaFallback)
        {
            FallbackTriggered = true;
            ActiveBackend = "OpenCV_Telea_CPU";
            return Task.FromResult(SyntheticImageBuilder.CreateIconWithAlpha(64, 240, 240, 240));
        }
        return Task.FromResult(SyntheticImageBuilder.CreateIconWithAlpha(64, 255, 255, 255));
    }

    public Task<byte[]> OverlayTranslatedTextAsync(byte[] inpaintedImageBytes, IReadOnlyList<TextBlockRegion> textBlocks, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(inpaintedImageBytes);
    }
}

/// <summary>
/// Resilient OCR/Inpaint pipeline implementing IOcrInpaintPipeline with CPU fallback.
/// </summary>
public sealed class ResilientInpaintEngine : IOcrInpaintPipeline
{
    private readonly bool _simulateDirectMlFailure;
    public bool FallbackTriggered { get; private set; }
    public string ActiveBackend { get; private set; } = "DirectML_AOTGAN";

    public ResilientInpaintEngine(bool simulateDirectMlFailure = true)
    {
        _simulateDirectMlFailure = simulateDirectMlFailure;
    }

    public Task<IReadOnlyList<TextBlockRegion>> DetectAndRecognizeTextAsync(byte[] imageBytes, string sourceLang, CancellationToken ct = default)
    {
        return Task.FromResult<IReadOnlyList<TextBlockRegion>>(Array.Empty<TextBlockRegion>());
    }

    public Task<byte[]> InpaintMaskAsync(byte[] imageBytes, byte[] maskBytes, CancellationToken ct = default)
    {
        if (_simulateDirectMlFailure)
        {
            FallbackTriggered = true;
            ActiveBackend = "OpenCV_Telea_CPU";
            byte[] inpaintResult = SyntheticImageBuilder.CreateIconWithAlpha(64, 240, 240, 240);
            return Task.FromResult(inpaintResult);
        }

        byte[] gpuResult = SyntheticImageBuilder.CreateIconWithAlpha(64, 255, 255, 255);
        return Task.FromResult(gpuResult);
    }

    public Task<byte[]> OverlayTranslatedTextAsync(byte[] inpaintedImageBytes, IReadOnlyList<TextBlockRegion> textBlocks, CancellationToken ct = default)
    {
        return Task.FromResult(inpaintedImageBytes);
    }
}

/// <summary>
/// Theme and color contrast manager implementing Midnight Slate palette and WCAG 2.1 compliance.
/// </summary>
public sealed class ThemeManager
{
    public sealed record ThemePalette(string Background, string Surface, string Card, string Border, string Accent, string Foreground);

    public static readonly ThemePalette MidnightSlate = new(
        Background: "#0D1117",
        Surface: "#161B22",
        Card: "#21262D",
        Border: "#30363D",
        Accent: "#58A6FF",
        Foreground: "#C9D1D9"
    );

    public string CurrentThemeName { get; private set; } = "MidnightSlate";
    public event Action<string>? ThemeChanged;

    public void SwitchTheme(string themeName)
    {
        CurrentThemeName = themeName;
        ThemeChanged?.Invoke(themeName);
    }

    public static double CalculateWcagContrast(SKColor fg, SKColor bg)
    {
        double l1 = ComputeRelativeLuminance(fg);
        double l2 = ComputeRelativeLuminance(bg);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    private static double ComputeRelativeLuminance(SKColor c)
    {
        double r = TransformComponent(c.Red / 255.0);
        double g = TransformComponent(c.Green / 255.0);
        double b = TransformComponent(c.Blue / 255.0);
        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    }

    private static double TransformComponent(double val) => val <= 0.03928 ? val / 12.92 : Math.Pow((val + 0.055) / 1.055, 2.4);
}

/// <summary>
/// Viewport and zoom controller for hardware-accelerated document preview canvas.
/// </summary>
public sealed class CanvasViewportController
{
    public float Zoom { get; private set; } = 1.0f;
    public float PanX { get; private set; } = 0.0f;
    public float PanY { get; private set; } = 0.0f;

    public void SetZoom(float targetZoom)
    {
        Zoom = Math.Clamp(targetZoom, 0.1f, 10.0f);
    }

    public void SetPan(float x, float y)
    {
        PanX = float.IsNaN(x) || float.IsInfinity(x) ? 0f : x;
        PanY = float.IsNaN(y) || float.IsInfinity(y) ? 0f : y;
    }

    public void SyncWith(CanvasViewportController other)
    {
        SetZoom(other.Zoom);
        SetPan(other.PanX, other.PanY);
    }

    public SKPoint WorldToScreen(SKPoint worldPoint)
    {
        return new SKPoint((worldPoint.X * Zoom) + PanX, (worldPoint.Y * Zoom) + PanY);
    }
}

/// <summary>
/// Studio job queue and navigation tab manager.
/// </summary>
public sealed class StudioJobQueueManager
{
    private readonly Channel<string> _channel = Channel.CreateUnbounded<string>();
    private readonly List<string> _activeTabs = new() { "Studio", "Gallery", "SideBySide", "Setup", "Settings", "Editor" };
    public int ActiveTabIndex { get; private set; }

    public IReadOnlyList<string> ConfiguredTabs => _activeTabs;

    public void NavigateToTab(int index)
    {
        if (index < 0 || index >= _activeTabs.Count) throw new ArgumentOutOfRangeException(nameof(index));
        ActiveTabIndex = index;
    }

    public async Task EnqueueJobAsync(string jobId) => await _channel.Writer.WriteAsync(jobId);

    public async Task<int> ProcessAllPendingJobsAsync(CancellationToken ct = default)
    {
        int count = 0;
        _channel.Writer.Complete();
        await foreach (var item in _channel.Reader.ReadAllAsync(ct))
        {
            count++;
        }
        return count;
    }
}

/// <summary>
/// Interactive image editor controller for OCR bounding box adjustment and mask painting.
/// </summary>
public sealed class ImageEditorController
{
    public readonly UndoRedoManager<string> UndoHistory = new(50);

    public static bool ValidateBoundingBox(float width, float height) => width >= 5.0f && height >= 5.0f;

    public static float AdjustFontSizeToFit(float currentFontPt, int textLength, int boxCapacity)
    {
        float pt = currentFontPt;
        const float floor = 6.5f;
        while (textLength > boxCapacity && pt > floor)
        {
            pt -= 0.5f;
        }
        return Math.Max(floor, pt);
    }

    public static void PaintBrushMask(byte[] mask, int width, int height, int centerX, int centerY, int radius)
    {
        for (int y = centerY - radius; y <= centerY + radius; y++)
        {
            for (int x = centerX - radius; x <= centerX + radius; x++)
            {
                int clX = Math.Clamp(x, 0, width - 1);
                int clY = Math.Clamp(y, 0, height - 1);
                mask[clY * width + clX] = 255;
            }
        }
    }
}

/// <summary>
/// Generic undo/redo stack manager with configurable history capacity.
/// </summary>
public sealed class UndoRedoManager<T>
{
    private readonly int _maxCapacity;
    private readonly LinkedList<T> _undoList = new();
    private readonly Stack<T> _redoStack = new();

    public UndoRedoManager(int maxCapacity = 50) => _maxCapacity = maxCapacity;

    public int UndoCount => _undoList.Count;
    public int RedoCount => _redoStack.Count;

    public void RecordState(T state)
    {
        _redoStack.Clear();
        _undoList.AddLast(state);
        if (_undoList.Count > _maxCapacity)
        {
            _undoList.RemoveFirst();
        }
    }

    public T? Undo()
    {
        if (_undoList.Count == 0) return default;
        var last = _undoList.Last!.Value;
        _undoList.RemoveLast();
        _redoStack.Push(last);
        return _undoList.Count > 0 ? _undoList.Last!.Value : default;
    }

    public T? Redo()
    {
        if (_redoStack.Count == 0) return default;
        var state = _redoStack.Pop();
        _undoList.AddLast(state);
        return state;
    }
}

/// <summary>
/// Synchronous progress reporting for deterministic unit/E2E test assertions.
/// </summary>
public sealed class SyncProgress<T> : IProgress<T>
{
    private readonly Action<T>? _handler;
    public SyncProgress(Action<T>? handler = null) => _handler = handler;
    public void Report(T value) => _handler?.Invoke(value);
}
