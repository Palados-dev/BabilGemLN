namespace BabilDoc.Core.Services;

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;

public sealed record PersistedQueueJob(
    string SourcePath,
    string OutputPath,
    string Status,
    double Progress,
    string UpdatedAtUtc);

public sealed record StudioSessionState(
    string LastProjectBdocPath,
    string LastOpenedSourcePath,
    int ActivePageIndex,
    double ZoomFactor,
    string ViewMode,
    string ThemePreset,
    string ActiveNavSection);

public sealed record RecentProjectEntry(
    string BdocPath,
    string Title,
    string SourcePath,
    int LastPageIndex,
    int TotalPages,
    int TranslatedBlocks,
    int TotalBlocks,
    string LastOpenedUtc);

/// <summary>
/// Thread-safe SQLite WAL persistence for studio session restoration, queue resume, recent projects, and automatic DB backups.
/// </summary>
public sealed class StudioSessionStore
{
    private readonly string _dbPath;
    private readonly string _backupDir;
    private readonly string _connectionString;
    private readonly object _lock = new();

    public StudioSessionStore(string? customDbPath = null)
    {
        _dbPath = customDbPath ?? Path.Combine(PortableSandboxManager.DataDir, "babil_studio.db");
        _backupDir = Path.Combine(Path.GetDirectoryName(_dbPath) ?? PortableSandboxManager.DataDir, "backups");
        Directory.CreateDirectory(Path.GetDirectoryName(_dbPath) ?? PortableSandboxManager.DataDir);
        Directory.CreateDirectory(_backupDir);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();

        InitializeSchema();
    }

    private void InitializeSchema()
    {
        lock (_lock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA busy_timeout = 5000;

                CREATE TABLE IF NOT EXISTS session_kv (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS queue_jobs (
                    source_path TEXT PRIMARY KEY,
                    output_path TEXT NOT NULL,
                    status TEXT NOT NULL,
                    progress REAL NOT NULL DEFAULT 0,
                    updated_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS recent_projects (
                    bdoc_path TEXT PRIMARY KEY,
                    title TEXT NOT NULL,
                    source_path TEXT NOT NULL,
                    last_opened TEXT NOT NULL,
                    last_page_index INTEGER NOT NULL DEFAULT 0,
                    total_pages INTEGER NOT NULL DEFAULT 1,
                    translated_blocks INTEGER NOT NULL DEFAULT 0,
                    total_blocks INTEGER NOT NULL DEFAULT 0
                );
                """;
            cmd.ExecuteNonQuery();

            // Safe forward migration for existing databases created before reading progress columns existed.
            TryAddColumn(conn, "recent_projects", "last_page_index", "INTEGER NOT NULL DEFAULT 0");
            TryAddColumn(conn, "recent_projects", "total_pages", "INTEGER NOT NULL DEFAULT 1");
            TryAddColumn(conn, "recent_projects", "translated_blocks", "INTEGER NOT NULL DEFAULT 0");
            TryAddColumn(conn, "recent_projects", "total_blocks", "INTEGER NOT NULL DEFAULT 0");
        }
    }

    private static void TryAddColumn(SqliteConnection conn, string table, string col, string definition)
    {
        try
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {col} {definition};";
            alter.ExecuteNonQuery();
        }
        catch (SqliteException)
        {
            // Column already exists.
        }
    }

    public void SaveSession(StudioSessionState state)
    {
        lock (_lock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var tx = conn.BeginTransaction();
            string now = DateTime.UtcNow.ToString("O");

            UpsertKv(conn, tx, "last_project_bdoc", state.LastProjectBdocPath ?? string.Empty, now);
            UpsertKv(conn, tx, "last_opened_source", state.LastOpenedSourcePath ?? string.Empty, now);
            UpsertKv(conn, tx, "active_page_index", state.ActivePageIndex.ToString(), now);
            UpsertKv(conn, tx, "zoom_factor", state.ZoomFactor.ToString("F2", System.Globalization.CultureInfo.InvariantCulture), now);
            UpsertKv(conn, tx, "view_mode", state.ViewMode ?? "translated", now);
            UpsertKv(conn, tx, "theme_preset", state.ThemePreset ?? "babil_aurora", now);
            UpsertKv(conn, tx, "active_nav_section", state.ActiveNavSection ?? "editor", now);

            tx.Commit();
        }
    }

    public StudioSessionState LoadSession()
    {
        lock (_lock)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT key, value FROM session_kv;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                map[reader.GetString(0)] = reader.GetString(1);
            }

            int pageIdx = map.TryGetValue("active_page_index", out var p) && int.TryParse(p, out var pi) ? pi : 0;
            double zoom = map.TryGetValue("zoom_factor", out var z) &&
                          double.TryParse(z, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var zv)
                ? Math.Clamp(zv, 0.25, 4.0)
                : 1.0;

            return new StudioSessionState(
                map.GetValueOrDefault("last_project_bdoc", string.Empty),
                map.GetValueOrDefault("last_opened_source", string.Empty),
                pageIdx,
                zoom,
                map.GetValueOrDefault("view_mode", "translated"),
                map.GetValueOrDefault("theme_preset", "babil_aurora"),
                map.GetValueOrDefault("active_nav_section", "editor"));
        }
    }

    public void SaveQueue(IEnumerable<PersistedQueueJob> jobs)
    {
        lock (_lock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var tx = conn.BeginTransaction();

            using (var clear = conn.CreateCommand())
            {
                clear.Transaction = tx;
                clear.CommandText = "DELETE FROM queue_jobs;";
                clear.ExecuteNonQuery();
            }

            string now = DateTime.UtcNow.ToString("O");
            foreach (var job in jobs)
            {
                using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO queue_jobs (source_path, output_path, status, progress, updated_at)
                    VALUES (@src, @out, @status, @prog, @now)
                    ON CONFLICT(source_path) DO UPDATE SET output_path=@out, status=@status, progress=@prog, updated_at=@now;
                    """;
                ins.Parameters.AddWithValue("@src", job.SourcePath);
                ins.Parameters.AddWithValue("@out", job.OutputPath ?? string.Empty);
                ins.Parameters.AddWithValue("@status", job.Status ?? "Bekliyor");
                ins.Parameters.AddWithValue("@prog", job.Progress);
                ins.Parameters.AddWithValue("@now", now);
                ins.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public List<PersistedQueueJob> LoadQueue()
    {
        lock (_lock)
        {
            var result = new List<PersistedQueueJob>();
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT source_path, output_path, status, progress, updated_at FROM queue_jobs ORDER BY rowid ASC;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add(new PersistedQueueJob(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetDouble(3),
                    reader.GetString(4)));
            }
            return result;
        }
    }

    public void RecordRecentProject(
        string bdocPath,
        string title,
        string sourcePath,
        int lastPageIndex = 0,
        int totalPages = 1,
        int translatedBlocks = 0,
        int totalBlocks = 0)
    {
        if (string.IsNullOrWhiteSpace(bdocPath)) return;
        lock (_lock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO recent_projects (bdoc_path, title, source_path, last_opened, last_page_index, total_pages, translated_blocks, total_blocks)
                VALUES (@bdoc, @title, @src, @now, @page, @totalPages, @trBlocks, @totalBlocks)
                ON CONFLICT(bdoc_path) DO UPDATE SET
                    title=@title,
                    source_path=@src,
                    last_opened=@now,
                    last_page_index=@page,
                    total_pages=@totalPages,
                    translated_blocks=@trBlocks,
                    total_blocks=@totalBlocks;
                """;
            cmd.Parameters.AddWithValue("@bdoc", bdocPath);
            cmd.Parameters.AddWithValue("@title", title);
            cmd.Parameters.AddWithValue("@src", sourcePath ?? string.Empty);
            cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("@page", Math.Max(0, lastPageIndex));
            cmd.Parameters.AddWithValue("@totalPages", Math.Max(1, totalPages));
            cmd.Parameters.AddWithValue("@trBlocks", Math.Max(0, translatedBlocks));
            cmd.Parameters.AddWithValue("@totalBlocks", Math.Max(0, totalBlocks));
            cmd.ExecuteNonQuery();
        }
    }

    public List<RecentProjectEntry> LoadRecentProjects(int limit = 40)
    {
        lock (_lock)
        {
            var result = new List<RecentProjectEntry>();
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT bdoc_path, title, source_path, last_page_index, total_pages, translated_blocks, total_blocks, last_opened
                FROM recent_projects
                ORDER BY last_opened DESC
                LIMIT @limit;
                """;
            cmd.Parameters.AddWithValue("@limit", Math.Max(1, limit));
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add(new RecentProjectEntry(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt32(3),
                    Math.Max(1, reader.GetInt32(4)),
                    reader.GetInt32(5),
                    reader.GetInt32(6),
                    reader.GetString(7)));
            }
            return result;
        }
    }

    public void RemoveRecentProject(string bdocPath)
    {
        if (string.IsNullOrWhiteSpace(bdocPath)) return;
        lock (_lock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM recent_projects WHERE bdoc_path = @bdoc;";
            cmd.Parameters.AddWithValue("@bdoc", bdocPath);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Creates a consistent SQLite backup copy inside AppRoot/data/backups so session state survives unexpected shutdowns.
    /// </summary>
    public string CreateBackup()
    {
        lock (_lock)
        {
            Directory.CreateDirectory(_backupDir);
            string backupFile = Path.Combine(_backupDir, "babil_studio_latest.db");
            using var src = new SqliteConnection(_connectionString);
            using var dst = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backupFile }.ToString());
            src.Open();
            dst.Open();
            src.BackupDatabase(dst);
            return backupFile;
        }
    }

    private static void UpsertKv(SqliteConnection conn, SqliteTransaction tx, string key, string value, string now)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO session_kv (key, value, updated_at)
            VALUES (@k, @v, @t)
            ON CONFLICT(key) DO UPDATE SET value = @v, updated_at = @t;
            """;
        cmd.Parameters.AddWithValue("@k", key);
        cmd.Parameters.AddWithValue("@v", value);
        cmd.Parameters.AddWithValue("@t", now);
        cmd.ExecuteNonQuery();
    }
}
