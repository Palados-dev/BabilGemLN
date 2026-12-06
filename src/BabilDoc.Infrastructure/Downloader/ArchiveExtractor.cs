namespace BabilDoc.Infrastructure.Downloader;

using System;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Safely extracts .zip, .nupkg, and .tgz/.tar.gz archives into isolated target folders with path-traversal protection.
/// </summary>
public static class ArchiveExtractor
{
    public static async Task ExtractAsync(
        string archivePath,
        string destinationDir,
        bool stripSingleRootFolder = false,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDir);

        Directory.CreateDirectory(destinationDir);
        string lower = archivePath.ToLowerInvariant();

        if (lower.EndsWith(".zip", StringComparison.Ordinal) || lower.EndsWith(".nupkg", StringComparison.Ordinal))
        {
            ExtractZipSafe(archivePath, destinationDir, stripSingleRootFolder);
            return;
        }

        if (lower.EndsWith(".tgz", StringComparison.Ordinal) || lower.EndsWith(".tar.gz", StringComparison.Ordinal))
        {
            await ExtractTarGzSafeAsync(archivePath, destinationDir, ct).ConfigureAwait(false);
            return;
        }

        throw new NotSupportedException($"Unsupported archive format: {Path.GetFileName(archivePath)}");
    }

    private static void ExtractZipSafe(string archivePath, string destinationDir, bool stripSingleRootFolder)
    {
        string fullDest = Path.GetFullPath(destinationDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(archivePath);

        string? commonPrefix = null;
        if (stripSingleRootFolder)
        {
            var topDirs = archive.Entries
                .Select(e => e.FullName.Replace('\\', '/').Split('/')[0])
                .Where(s => !string.IsNullOrEmpty(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (topDirs.Count == 1)
            {
                commonPrefix = topDirs[0] + "/";
            }
        }

        foreach (var entry in archive.Entries)
        {
            string relName = entry.FullName.Replace('\\', '/');
            if (!string.IsNullOrEmpty(commonPrefix) && relName.StartsWith(commonPrefix, StringComparison.OrdinalIgnoreCase))
            {
                relName = relName[commonPrefix.Length..];
            }

            if (string.IsNullOrWhiteSpace(relName) || relName.EndsWith('/'))
            {
                continue;
            }

            string targetPath = Path.GetFullPath(Path.Combine(destinationDir, relName.Replace('/', Path.DirectorySeparatorChar)));
            if (!targetPath.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException($"Zip slip path blocked: {entry.FullName}");
            }

            string? parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            entry.ExtractToFile(targetPath, overwrite: true);
        }
    }

    private static async Task ExtractTarGzSafeAsync(string archivePath, string destinationDir, CancellationToken ct)
    {
        string fullDest = Path.GetFullPath(destinationDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        await using var fs = File.OpenRead(archivePath);
        await using var gz = new GZipStream(fs, CompressionMode.Decompress);
        await using var reader = new TarReader(gz);

        TarEntry? entry;
        while ((entry = await reader.GetNextEntryAsync(copyData: false, ct).ConfigureAwait(false)) != null)
        {
            if (entry.EntryType is TarEntryType.Directory or TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes)
            {
                continue;
            }

            string relName = entry.Name.TrimStart('.', '/', '\\');
            if (string.IsNullOrWhiteSpace(relName))
            {
                continue;
            }

            string targetPath = Path.GetFullPath(Path.Combine(destinationDir, relName.Replace('/', Path.DirectorySeparatorChar)));
            if (!targetPath.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException($"Tar slip path blocked: {entry.Name}");
            }

            string? parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            await entry.ExtractToFileAsync(targetPath, overwrite: true, ct).ConfigureAwait(false);
        }
    }
}
