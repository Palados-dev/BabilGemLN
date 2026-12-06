namespace BabilDoc.Core.Services;

/// <summary>
/// Enforces single-root portable sandbox isolation, directory confinement, and process environment redirection.
/// </summary>
public static class PortableSandboxManager
{
    private static readonly object SyncRoot = new();
    private static readonly Dictionary<string, string?> OriginalEnvVars = new();
    private static string _appRoot = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public static string AppRoot
    {
        get
        {
            lock (SyncRoot)
            {
                return _appRoot;
            }
        }
        private set
        {
            lock (SyncRoot)
            {
                _appRoot = value;
            }
        }
    }

    public static string ConfigDir => Path.Combine(AppRoot, "config");
    public static string DataDir => Path.Combine(AppRoot, "data");
    public static string CacheDir => Path.Combine(AppRoot, "cache");
    public static string RuntimeDir => Path.Combine(AppRoot, "runtime");
    public static string ModelsDir => Path.Combine(AppRoot, "models");
    public static string ProfilesDir => Path.Combine(AppRoot, "profiles");
    public static string ProjectsDir => Path.Combine(AppRoot, "projects");
    public static string ExportsDir => Path.Combine(AppRoot, "exports");
    public static string LogsDir => Path.Combine(AppRoot, "logs");
    public static string TempDir => Path.Combine(CacheDir, "temp");
    public static string NpmCacheDir => Path.Combine(CacheDir, "npm");
    public static string AppDataDir => Path.Combine(DataDir, "appdata");
    public static string LocalAppDataDir => Path.Combine(DataDir, "localappdata");
    public static string HuggingFaceHomeDir => Path.Combine(CacheDir, "huggingface");

    private static string? _externalModelsDir;

    /// <summary>
    /// Optional read-only external models folder (for example, shared with BabilGemV5Lite).
    /// </summary>
    public static string? ExternalModelsDir
    {
        get
        {
            lock (SyncRoot)
            {
                return _externalModelsDir;
            }
        }
        set
        {
            lock (SyncRoot)
            {
                _externalModelsDir = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            }
        }
    }

    /// <summary>
    /// Initializes the single-root sandbox, creates isolated directories, and redirects environment variables.
    /// </summary>
    /// <param name="customAppRoot">Optional custom root for testing or portable relocations.</param>
    public static void Initialize(string? customAppRoot = null)
    {
        lock (SyncRoot)
        {
            if (OriginalEnvVars.Count == 0)
            {
                OriginalEnvVars["TMP"] = Environment.GetEnvironmentVariable("TMP");
                OriginalEnvVars["TEMP"] = Environment.GetEnvironmentVariable("TEMP");
                OriginalEnvVars["APPDATA"] = Environment.GetEnvironmentVariable("APPDATA");
                OriginalEnvVars["LOCALAPPDATA"] = Environment.GetEnvironmentVariable("LOCALAPPDATA");
                OriginalEnvVars["HF_HOME"] = Environment.GetEnvironmentVariable("HF_HOME");
                OriginalEnvVars["XDG_CACHE_HOME"] = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
                OriginalEnvVars["NPM_CONFIG_CACHE"] = Environment.GetEnvironmentVariable("NPM_CONFIG_CACHE");
                OriginalEnvVars["NPM_CONFIG_PREFIX"] = Environment.GetEnvironmentVariable("NPM_CONFIG_PREFIX");
                OriginalEnvVars["PUPPETEER_SKIP_DOWNLOAD"] = Environment.GetEnvironmentVariable("PUPPETEER_SKIP_DOWNLOAD");
            }

            var targetRoot = string.IsNullOrWhiteSpace(customAppRoot)
                ? AppContext.BaseDirectory
                : customAppRoot;

            AppRoot = Path.GetFullPath(targetRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            // Ensure isolated folder hierarchy exists
            Directory.CreateDirectory(AppRoot);
            Directory.CreateDirectory(ConfigDir);
            Directory.CreateDirectory(DataDir);
            Directory.CreateDirectory(CacheDir);
            Directory.CreateDirectory(RuntimeDir);
            Directory.CreateDirectory(ModelsDir);
            Directory.CreateDirectory(ProfilesDir);
            Directory.CreateDirectory(ProjectsDir);
            Directory.CreateDirectory(ExportsDir);
            Directory.CreateDirectory(LogsDir);
            Directory.CreateDirectory(TempDir);
            Directory.CreateDirectory(NpmCacheDir);
            Directory.CreateDirectory(AppDataDir);
            Directory.CreateDirectory(LocalAppDataDir);
            Directory.CreateDirectory(HuggingFaceHomeDir);

            // Strictly override process environment variables to isolated subdirectories
            Environment.SetEnvironmentVariable("TMP", TempDir, EnvironmentVariableTarget.Process);
            Environment.SetEnvironmentVariable("TEMP", TempDir, EnvironmentVariableTarget.Process);
            Environment.SetEnvironmentVariable("APPDATA", AppDataDir, EnvironmentVariableTarget.Process);
            Environment.SetEnvironmentVariable("LOCALAPPDATA", LocalAppDataDir, EnvironmentVariableTarget.Process);
            Environment.SetEnvironmentVariable("HF_HOME", HuggingFaceHomeDir, EnvironmentVariableTarget.Process);
            Environment.SetEnvironmentVariable("XDG_CACHE_HOME", CacheDir, EnvironmentVariableTarget.Process);
            Environment.SetEnvironmentVariable("NPM_CONFIG_CACHE", NpmCacheDir, EnvironmentVariableTarget.Process);
            Environment.SetEnvironmentVariable("NPM_CONFIG_PREFIX", Path.Combine(RuntimeDir, "node"), EnvironmentVariableTarget.Process);
            Environment.SetEnvironmentVariable("PUPPETEER_SKIP_DOWNLOAD", "1", EnvironmentVariableTarget.Process);
        }
    }

    /// <summary>
    /// Constructs a normalized path inside AppRoot and verifies boundary confinement.
    /// </summary>
    public static string GetIsolatedPath(params string[] subpaths)
    {
        var combined = Path.Combine([AppRoot, ..subpaths]);
        return EnsureInsideAppRoot(combined);
    }

    /// <summary>
    /// Verifies that the specified path is strictly confined within AppRoot. Throws if outside.
    /// </summary>
    public static string EnsureInsideAppRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Path cannot be null or empty.", nameof(path));
        }

        var fullPath = Path.GetFullPath(path);
        var normalizedRoot = Path.GetFullPath(AppRoot);

        if (!IsSubpathOf(fullPath, normalizedRoot))
        {
            throw new UnauthorizedAccessException($"Access outside AppRoot sandbox is denied: '{path}' -> '{fullPath}' is not within '{normalizedRoot}'");
        }

        return fullPath;
    }

    /// <summary>
    /// Checks whether the path resides within AppRoot without throwing exceptions.
    /// </summary>
    public static bool IsInsideAppRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var fullPath = Path.GetFullPath(path);
            var normalizedRoot = Path.GetFullPath(AppRoot);
            return IsSubpathOf(fullPath, normalizedRoot);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Resets sandbox AppRoot to AppContext.BaseDirectory and restores original process environment variables.
    /// </summary>
    public static void Reset()
    {
        lock (SyncRoot)
        {
            AppRoot = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            foreach (var (k, v) in OriginalEnvVars)
            {
                Environment.SetEnvironmentVariable(k, v, EnvironmentVariableTarget.Process);
            }
        }
    }

    private static bool IsSubpathOf(string candidatePath, string basePath)
    {
        var fullCandidate = Path.GetFullPath(candidatePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullBase = Path.GetFullPath(basePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.Equals(fullCandidate, fullBase, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefix = fullBase + Path.DirectorySeparatorChar;
        return fullCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}
