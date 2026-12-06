namespace BabilDoc.Infrastructure.Storage;

using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// Prunes telemetry, crash dumps, and oversized HTTP cache while preserving cookies and GPU shader caches.
/// </summary>
public static class ChromeProfileCleaner
{
    private static readonly string[] SafeRemoveDirs =
    [
        "optimization_guide_model_store",
        "OptimizationGuideModelsManifest",
        "component_crx_cache",
        "Crashpad",
        "BrowserMetrics"
    ];

    private static readonly string[] RootShaderDirs =
    [
        "GrShaderCache",
        "ShaderCache",
        "GPUPersistentCache"
    ];

    private static readonly string[] DefaultShaderDirs =
    [
        "GPUCache",
        "DawnWebGPUCache",
        "DawnGraphiteCache"
    ];

    /// <summary>
    /// Performs maintenance on a Chrome user data directory.
    /// Preserves cookies and shader caches by default.
    /// </summary>
    public static void MaintainChromeProfile(string profileDir, bool preserveShaderCaches = true)
    {
        if (string.IsNullOrWhiteSpace(profileDir) || !Directory.Exists(profileDir))
        {
            return;
        }

        try
        {
            // 1. Remove telemetry and ML bloat directories
            foreach (var dirName in SafeRemoveDirs)
            {
                var target = Path.Combine(profileDir, dirName);
                if (Directory.Exists(target))
                {
                    try
                    {
                        Directory.Delete(target, recursive: true);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"Failed to delete bloat dir {target}: {ex.Message}");
                    }
                }
            }

            // 2. Remove shader caches if explicitly requested
            if (!preserveShaderCaches)
            {
                foreach (var dirName in RootShaderDirs)
                {
                    var target = Path.Combine(profileDir, dirName);
                    if (Directory.Exists(target))
                    {
                        try
                        {
                            Directory.Delete(target, recursive: true);
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"Failed to delete shader dir {target}: {ex.Message}");
                        }
                    }
                }
            }

            // 3. Remove .pma, metrics, and 0-byte temporary files in profile root
            try
            {
                var files = Directory.GetFiles(profileDir);
                foreach (var file in files)
                {
                    var name = Path.GetFileName(file);
                    if (name.EndsWith(".pma", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("BrowserMetrics", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("CrashpadMetrics", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            File.Delete(file);
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"Failed to delete metrics file {file}: {ex.Message}");
                        }
                    }
                    else if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            if (new FileInfo(file).Length == 0)
                            {
                                File.Delete(file);
                            }
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"Failed to inspect/delete tmp file {file}: {ex.Message}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error enumerating profile root files: {ex.Message}");
            }

            // 4. Maintenance on Default subfolder
            var defaultDir = Path.Combine(profileDir, "Default");
            if (Directory.Exists(defaultDir))
            {
                if (!preserveShaderCaches)
                {
                    foreach (var sub in DefaultShaderDirs)
                    {
                        var target = Path.Combine(defaultDir, sub);
                        if (Directory.Exists(target))
                        {
                            try
                            {
                                Directory.Delete(target, recursive: true);
                            }
                            catch (Exception ex)
                            {
                                Debug.WriteLine($"Failed to delete default shader dir {target}: {ex.Message}");
                            }
                        }
                    }
                }

                // HTTP cache limit enforcement (35 MB cap)
                var cacheDir = Path.Combine(defaultDir, "Cache");
                if (Directory.Exists(cacheDir))
                {
                    try
                    {
                        long size = 0;
                        foreach (var f in Directory.GetFiles(cacheDir, "*", SearchOption.AllDirectories))
                        {
                            size += new FileInfo(f).Length;
                        }
                        if (size > 35L * 1024 * 1024)
                        {
                            Directory.Delete(cacheDir, recursive: true);
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"Failed to check or prune HTTP cache: {ex.Message}");
                    }
                }

                // Preferences crash flag reset & corrupt recovery
                var prefFile = Path.Combine(defaultDir, "Preferences");
                if (File.Exists(prefFile))
                {
                    try
                    {
                        string json = File.ReadAllText(prefFile);
                        JsonNode? rootNode = null;
                        try
                        {
                            rootNode = JsonNode.Parse(json);
                        }
                        catch (JsonException)
                        {
                            rootNode = new JsonObject();
                        }

                        if (rootNode is JsonObject rootObj)
                        {
                            if (!rootObj.ContainsKey("profile") || rootObj["profile"] is not JsonObject)
                            {
                                rootObj["profile"] = new JsonObject();
                            }
                            var profObj = rootObj["profile"]!.AsObject();
                            profObj["exit_type"] = "Normal";
                            profObj["exited_cleanly"] = true;

                            File.WriteAllText(prefFile, rootObj.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"Failed to sanitize Preferences: {ex.Message}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Unhandled exception in MaintainChromeProfile: {ex.Message}");
        }
    }

    /// <summary>
    /// Explicitly purges GPU shader caches across BabelChrome and BabelChrome_S2 profiles.
    /// </summary>
    public static int ClearShaderCaches(string baseProfilesDir)
    {
        if (string.IsNullOrWhiteSpace(baseProfilesDir) || !Directory.Exists(baseProfilesDir))
        {
            return 0;
        }

        int count = 0;
        foreach (var profileName in new[] { "BabelChrome", "BabelChrome_S2" })
        {
            var profDir = Path.Combine(baseProfilesDir, profileName);
            if (!Directory.Exists(profDir))
            {
                continue;
            }

            foreach (var dir in RootShaderDirs)
            {
                var target = Path.Combine(profDir, dir);
                if (Directory.Exists(target))
                {
                    try
                    {
                        Directory.Delete(target, true);
                        count++;
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"Failed to delete root shader dir: {ex.Message}");
                    }
                }
            }

            foreach (var sub in DefaultShaderDirs)
            {
                var target = Path.Combine(profDir, "Default", sub);
                if (Directory.Exists(target))
                {
                    try
                    {
                        Directory.Delete(target, true);
                        count++;
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"Failed to delete default shader dir: {ex.Message}");
                    }
                }
            }
        }
        return count;
    }
}
