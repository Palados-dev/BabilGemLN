namespace BabilDoc.Infrastructure.Downloader;

/// <summary>
/// Summary statistics of a completed directory trimming operation.
/// </summary>
public sealed class TrimmingResult
{
    public long BytesFreed { get; set; }
    public int FilesDeleted { get; set; }
    public int DirectoriesDeleted { get; set; }
    public int SkippedFiles { get; set; }
    public int SkippedDirectories { get; set; }
    public bool IsSuccess { get; set; } = true;
    public string? ErrorMessage { get; set; }
    public List<string> Warnings { get; } = new();
}

/// <summary>
/// Trims extracted portable LibreOffice distribution down to core conversion binaries (~150 MB).
/// Removes help documentation, excess language dictionaries, templates, and readmes.
/// </summary>
public static class LibreOfficeTrimmer
{
    private static readonly HashSet<string> PreservedDictionaries = new(StringComparer.OrdinalIgnoreCase)
    {
        "dict-en",
        "dict-tr",
        "dict-universal",
        "en",
        "tr"
    };

    /// <summary>
    /// Trims non-essential components from the portable LibreOffice directory.
    /// </summary>
    /// <param name="libreOfficeRoot">Root path containing the portable LibreOffice files.</param>
    public static TrimmingResult Trim(string libreOfficeRoot)
    {
        var result = new TrimmingResult();

        if (string.IsNullOrWhiteSpace(libreOfficeRoot) || !Directory.Exists(libreOfficeRoot))
        {
            result.IsSuccess = false;
            result.ErrorMessage = $"Directory does not exist: '{libreOfficeRoot}'";
            return result;
        }

        try
        {
            // 1. Remove documentation and help folders
            var helpRelativePaths = new[]
            {
                "help",
                @"share\help",
                @"App\libreoffice\help",
                @"App\libreoffice\share\help",
                "readmes",
                @"share\readme",
                @"share\readmes",
                @"App\libreoffice\readmes",
                @"share\template",
                @"App\libreoffice\share\template"
            };

            foreach (var relPath in helpRelativePaths)
            {
                var targetDir = Path.Combine(libreOfficeRoot, relPath);
                DeleteDirectorySafely(targetDir, result);
            }

            // 2. Prune excess language dictionaries
            var extensionSearchDirs = new[]
            {
                Path.Combine(libreOfficeRoot, @"share\extensions"),
                Path.Combine(libreOfficeRoot, @"App\libreoffice\share\extensions")
            };

            foreach (var extDir in extensionSearchDirs)
            {
                if (!Directory.Exists(extDir))
                {
                    continue;
                }

                foreach (var subDir in Directory.GetDirectories(extDir, "dict-*"))
                {
                    var dirName = Path.GetFileName(subDir);
                    if (!ShouldKeepDictionary(dirName))
                    {
                        DeleteDirectorySafely(subDir, result);
                    }
                }
            }

            // 3. Delete non-essential loose text / readme files
            var looseFilePatterns = new[] { "README*", "LICENSE*", "*.txt", "*.html" };
            foreach (var pattern in looseFilePatterns)
            {
                foreach (var file in Directory.GetFiles(libreOfficeRoot, pattern, SearchOption.TopDirectoryOnly))
                {
                    DeleteFileSafely(file, result);
                }
            }
        }
        catch (Exception ex)
        {
            result.IsSuccess = false;
            result.ErrorMessage = ex.Message;
        }

        return result;
    }

    private static bool ShouldKeepDictionary(string dirName)
    {
        foreach (var preserved in PreservedDictionaries)
        {
            if (dirName.StartsWith(preserved, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static void DeleteDirectorySafely(string dirPath, TrimmingResult result)
    {
        if (!Directory.Exists(dirPath))
        {
            return;
        }

        try
        {
            var dirInfo = new DirectoryInfo(dirPath);
            var files = dirInfo.GetFiles("*", SearchOption.AllDirectories);
            long bytes = 0;
            foreach (var f in files)
            {
                try
                {
                    bytes += f.Length;
                }
                catch (Exception ex)
                {
                    result.SkippedFiles++;
                    result.Warnings.Add($"Failed to query file length for '{f.FullName}': {ex.Message}");
                    System.Diagnostics.Trace.TraceWarning("Failed to query file length for '{0}': {1}", f.FullName, ex.Message);
                }
            }

            dirInfo.Delete(recursive: true);
            result.BytesFreed += bytes;
            result.FilesDeleted += files.Length;
            result.DirectoriesDeleted++;
        }
        catch (Exception ex)
        {
            result.SkippedDirectories++;
            result.Warnings.Add($"Failed to delete directory '{dirPath}': {ex.Message}");
            System.Diagnostics.Trace.TraceWarning("Failed to delete directory '{0}': {1}", dirPath, ex.Message);
        }
    }

    private static void DeleteFileSafely(string filePath, TrimmingResult result)
    {
        if (!File.Exists(filePath))
        {
            return;
        }

        try
        {
            var fileInfo = new FileInfo(filePath);
            var len = fileInfo.Length;
            fileInfo.Delete();
            result.BytesFreed += len;
            result.FilesDeleted++;
        }
        catch (Exception ex)
        {
            result.SkippedFiles++;
            result.Warnings.Add($"Failed to delete file '{filePath}': {ex.Message}");
            System.Diagnostics.Trace.TraceWarning("Failed to delete file '{0}': {1}", filePath, ex.Message);
        }
    }
}
