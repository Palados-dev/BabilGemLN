namespace BabilDoc.Core.Services;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

/// <summary>
/// High-throughput local SQLite translation memory cache with SHA-256 source hashing and WAL mode.
/// </summary>
public sealed class TranslationMemoryService : ITranslationMemoryService
{
    private static readonly Regex WhitespaceCollapseRegex = new(@"\s+", RegexOptions.Compiled);
    private readonly string _connectionString;
    private readonly string _dbPath;
    private readonly object _initLock = new();
    private bool _initialized;

    public TranslationMemoryService(string? customDbPath = null)
    {
        _dbPath = customDbPath ?? Path.Combine(PortableSandboxManager.DataDir, "translation_memory.db");
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        };
        _connectionString = builder.ToString();
        EnsureInitialized();
    }

    /// <summary>
    /// Computes deterministic SHA-256 hash for normalized source text and target language pair.
    /// </summary>
    public static string ComputeSourceHash(string text, string targetLang)
    {
        string normalized = WhitespaceCollapseRegex.Replace((text ?? string.Empty).Trim(), " ");
        string key = $"{normalized}@@{(targetLang ?? string.Empty).ToLowerInvariant()}";
        byte[] hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    private void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }

        lock (_initLock)
        {
            if (_initialized)
            {
                return;
            }

            string? dir = Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            try
            {
                InitializeSchema();
            }
            catch (SqliteException ex)
            {
                Debug.WriteLine($"Corrupted SQLite database detected at {_dbPath}: {ex.Message}. Recreating...");
                SqliteConnection.ClearAllPools();
                if (File.Exists(_dbPath))
                {
                    try
                    {
                        File.Delete(_dbPath);
                    }
                    catch (IOException ioEx)
                    {
                        Debug.WriteLine($"Failed to delete corrupted DB file: {ioEx.Message}");
                    }
                }
                InitializeSchema();
            }

            _initialized = true;
        }
    }

    private void InitializeSchema()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var walCmd = conn.CreateCommand();
        walCmd.CommandText = "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA busy_timeout = 5000;";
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

    /// <inheritdoc/>
    public async Task StoreAsync(string sourceText, string targetLang, string translatedText, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sourceText) || string.IsNullOrWhiteSpace(targetLang))
        {
            return;
        }

        EnsureInitialized();
        string hash = ComputeSourceHash(sourceText, targetLang);

        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO translation_memory (source_hash, source_text, target_lang, translated_text, created_at)
            VALUES (@hash, @source, @lang, @translated, @created)
            ON CONFLICT(source_hash) DO UPDATE SET translated_text = @translated, created_at = @created;
            """;
        cmd.Parameters.AddWithValue("@hash", hash);
        cmd.Parameters.AddWithValue("@source", sourceText);
        cmd.Parameters.AddWithValue("@lang", targetLang);
        cmd.Parameters.AddWithValue("@translated", translatedText ?? string.Empty);
        cmd.Parameters.AddWithValue("@created", DateTime.UtcNow.ToString("O"));

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task StoreBatchAsync(IReadOnlyList<string> sourceTexts, string targetLang, IReadOnlyList<string> translatedTexts, CancellationToken ct = default)
    {
        if (sourceTexts == null || translatedTexts == null || sourceTexts.Count == 0 || string.IsNullOrWhiteSpace(targetLang))
        {
            return;
        }

        EnsureInitialized();
        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        using var trans = conn.BeginTransaction();

        int count = Math.Min(sourceTexts.Count, translatedTexts.Count);
        string now = DateTime.UtcNow.ToString("O");

        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            string src = sourceTexts[i];
            string tr = translatedTexts[i];
            if (string.IsNullOrWhiteSpace(src))
            {
                continue;
            }

            string hash = ComputeSourceHash(src, targetLang);
            using var cmd = conn.CreateCommand();
            cmd.Transaction = trans;
            cmd.CommandText = """
                INSERT INTO translation_memory (source_hash, source_text, target_lang, translated_text, created_at)
                VALUES (@hash, @source, @lang, @translated, @created)
                ON CONFLICT(source_hash) DO UPDATE SET translated_text = @translated, created_at = @created;
                """;
            cmd.Parameters.AddWithValue("@hash", hash);
            cmd.Parameters.AddWithValue("@source", src);
            cmd.Parameters.AddWithValue("@lang", targetLang);
            cmd.Parameters.AddWithValue("@translated", tr ?? string.Empty);
            cmd.Parameters.AddWithValue("@created", now);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        trans.Commit();
    }

    /// <inheritdoc/>
    public async Task<string?> LookupAsync(string sourceText, string targetLang, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sourceText) || string.IsNullOrWhiteSpace(targetLang))
        {
            return null;
        }

        EnsureInitialized();
        string hash = ComputeSourceHash(sourceText, targetLang);

        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT translated_text FROM translation_memory WHERE source_hash = @hash LIMIT 1;";
        cmd.Parameters.AddWithValue("@hash", hash);

        var val = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return val as string;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<int, string>> LookupBatchAsync(IReadOnlyList<string> texts, string targetLang, CancellationToken ct = default)
    {
        var hits = new Dictionary<int, string>();
        if (texts == null || texts.Count == 0 || string.IsNullOrWhiteSpace(targetLang))
        {
            return hits;
        }

        EnsureInitialized();
        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        for (int i = 0; i < texts.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            string t = texts[i];
            if (string.IsNullOrWhiteSpace(t))
            {
                continue;
            }

            string hash = ComputeSourceHash(t, targetLang);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT translated_text FROM translation_memory WHERE source_hash = @hash LIMIT 1;";
            cmd.Parameters.AddWithValue("@hash", hash);

            var val = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (val is string s)
            {
                hits[i] = s;
            }
        }

        return hits;
    }

    public int GetEntryCount()
    {
        EnsureInitialized();
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM translation_memory;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public void ClearAll()
    {
        EnsureInitialized();
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM translation_memory;";
        cmd.ExecuteNonQuery();
    }
}
