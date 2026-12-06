namespace BabilDoc.Infrastructure.Downloader;

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Services;

/// <summary>
/// Orchestrates downloading, archive extraction, and portable post-install steps (such as puppeteer-core) for registered components.
/// </summary>
public sealed class ComponentInstaller
{
    private readonly ResumableDownloader _downloader;
    private readonly HttpClient _httpClient;

    public ComponentInstaller(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? new HttpClient();
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "BabilDoc-Studio/1.0");
        _downloader = new ResumableDownloader(_httpClient);
    }

    public async Task<bool> InstallAsync(
        RuntimeComponentManifest component,
        IProgress<DownloadTelemetryItem>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(component);

        string downloadUrl = await ResolveDynamicReleaseUrlAsync(component, ct).ConfigureAwait(false);
        bool isArchive = IsArchiveUrl(downloadUrl);

        if (isArchive)
        {
            string archiveFileName = Path.GetFileName(new Uri(downloadUrl).AbsolutePath);
            string tempArchive = Path.Combine(PortableSandboxManager.TempDir, $"{component.ComponentKey}_{archiveFileName}");

            bool ok = await _downloader.DownloadAsync(
                downloadUrl,
                tempArchive,
                component.ComponentKey,
                component.Title,
                component.ExpectedSha256,
                progress,
                ct).ConfigureAwait(false);

            if (!ok)
            {
                return false;
            }

            string extractDir = string.IsNullOrWhiteSpace(component.ExtractTargetRelativeDir)
                ? Path.GetDirectoryName(component.GetFullPath()) ?? PortableSandboxManager.RuntimeDir
                : Path.Combine(PortableSandboxManager.AppRoot, component.ExtractTargetRelativeDir);

            progress?.Report(new DownloadTelemetryItem
            {
                ComponentKey = component.ComponentKey,
                Title = component.Title,
                SourceUrl = downloadUrl,
                LocalTargetPath = extractDir,
                ProgressPercentage = 95,
                StageStatus = "Extracting"
            });

            await ArchiveExtractor.ExtractAsync(tempArchive, extractDir, component.StripArchiveRootFolder, ct).ConfigureAwait(false);
            FlattenExpectedBinaryIfNested(extractDir, component);

            try
            {
                File.Delete(tempArchive);
            }
            catch
            {
                // Ignore temp cleanup failure.
            }

            if (string.Equals(component.ComponentKey, "nodejs-portable", StringComparison.OrdinalIgnoreCase))
            {
                await InstallPuppeteerCorePortableAsync(extractDir, component, progress, ct).ConfigureAwait(false);
            }

            progress?.Report(new DownloadTelemetryItem
            {
                ComponentKey = component.ComponentKey,
                Title = component.Title,
                SourceUrl = downloadUrl,
                LocalTargetPath = component.GetFullPath(),
                ProgressPercentage = 100,
                StageStatus = "Completed"
            });
            return component.IsInstalled();
        }

        // Direct single or multi-file download
        bool primaryOk = await _downloader.DownloadAsync(
            downloadUrl,
            component.GetFullPath(),
            component.ComponentKey,
            component.Title,
            component.ExpectedSha256,
            progress,
            ct).ConfigureAwait(false);

        if (!primaryOk)
        {
            return false;
        }

        foreach (var extra in component.AdditionalFiles)
        {
            string extraTarget = Path.Combine(PortableSandboxManager.AppRoot, extra.LocalRelativePath);
            bool extraOk = await _downloader.DownloadAsync(
                extra.DownloadUrl,
                extraTarget,
                component.ComponentKey,
                $"{component.Title} ({Path.GetFileName(extraTarget)})",
                null,
                progress,
                ct).ConfigureAwait(false);

            if (!extraOk)
            {
                return false;
            }
        }

        return true;
    }

    private async Task<string> ResolveDynamicReleaseUrlAsync(RuntimeComponentManifest component, CancellationToken ct)
    {
        // llama.cpp release filenames contain build numbers (e.g. llama-b5200-bin-win-vulkan-x64.zip), so query GitHub latest API.
        if (string.Equals(component.ComponentKey, "llama-vulkan-win64", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var resp = await _httpClient.GetAsync("https://api.github.com/repos/ggml-org/llama.cpp/releases/latest", ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("assets", out var assets))
                    {
                        foreach (var asset in assets.EnumerateArray())
                        {
                            string? name = asset.GetProperty("name").GetString();
                            string? url = asset.GetProperty("browser_download_url").GetString();
                            if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(url) &&
                                name.Contains("win-vulkan-x64", StringComparison.OrdinalIgnoreCase) &&
                                name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                            {
                                return url;
                            }
                        }
                    }
                }
            }
            catch
            {
                // Fall back to static manifest URL if offline or rate-limited.
            }
        }

        return component.DownloadUrl;
    }

    private static void FlattenExpectedBinaryIfNested(string extractDir, RuntimeComponentManifest component)
    {
        string expectedFull = component.GetFullPath();
        if (File.Exists(expectedFull))
        {
            return;
        }

        string expectedName = Path.GetFileName(expectedFull);
        string? found = Directory.EnumerateFiles(extractDir, expectedName, SearchOption.AllDirectories).FirstOrDefault();
        if (found == null)
        {
            return;
        }

        string sourceFolder = Path.GetDirectoryName(found)!;
        string targetFolder = Path.GetDirectoryName(expectedFull)!;
        Directory.CreateDirectory(targetFolder);

        foreach (string file in Directory.EnumerateFiles(sourceFolder))
        {
            string dest = Path.Combine(targetFolder, Path.GetFileName(file));
            if (!string.Equals(file, dest, StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(file, dest, overwrite: true);
            }
        }
    }

    private static async Task InstallPuppeteerCorePortableAsync(
        string nodeDir,
        RuntimeComponentManifest component,
        IProgress<DownloadTelemetryItem>? progress,
        CancellationToken ct)
    {
        string npmCmd = Path.Combine(nodeDir, "npm.cmd");
        if (!File.Exists(npmCmd))
        {
            return;
        }

        progress?.Report(new DownloadTelemetryItem
        {
            ComponentKey = component.ComponentKey,
            Title = component.Title,
            SourceUrl = "npm:puppeteer-core",
            LocalTargetPath = Path.Combine(nodeDir, "node_modules"),
            ProgressPercentage = 97,
            StageStatus = "Installing puppeteer-core"
        });

        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"\"{npmCmd}\" install --no-save --no-audit --no-fund --prefix \"{nodeDir}\" puppeteer-core\"",
            WorkingDirectory = nodeDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.EnvironmentVariables["PATH"] = nodeDir + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        psi.EnvironmentVariables["PUPPETEER_SKIP_DOWNLOAD"] = "1";
        psi.EnvironmentVariables["NPM_CONFIG_CACHE"] = PortableSandboxManager.NpmCacheDir;
        psi.EnvironmentVariables["APPDATA"] = PortableSandboxManager.AppDataDir;
        psi.EnvironmentVariables["LOCALAPPDATA"] = PortableSandboxManager.LocalAppDataDir;

        using var proc = Process.Start(psi);
        if (proc != null)
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
    }

    private static bool IsArchiveUrl(string url)
    {
        string path = new Uri(url).AbsolutePath.ToLowerInvariant();
        return path.EndsWith(".zip", StringComparison.Ordinal) ||
               path.EndsWith(".tgz", StringComparison.Ordinal) ||
               path.EndsWith(".tar.gz", StringComparison.Ordinal) ||
               path.EndsWith(".nupkg", StringComparison.Ordinal);
    }
}
