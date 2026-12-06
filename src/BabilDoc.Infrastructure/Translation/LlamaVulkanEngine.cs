namespace BabilDoc.Infrastructure.Translation;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Native;
using BabilDoc.Core.Services;

/// <summary>
/// Vulkan GPU-accelerated local GGUF inference engine powered by isolated portable llama-server.exe.
/// Supports Hy-MT3/Hy-MT2, Gemma 4 (reasoning_budget=0), and PLaMo 3 Translate without fragile C ABI P/Invoke structs.
/// </summary>
public sealed class LlamaVulkanEngine : ITranslationEngine, IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly HttpClient _httpClient;
    private Process? _serverProcess;
    private int _serverPort;
    private string _currentModelPath = string.Empty;
    private string _currentModelName = string.Empty;
    private string _currentModelFamily = string.Empty;
    private int _gpuLayers;
    private long _vramMb;
    private bool _isLoaded;

    public string Name => "llama_vulkan";

    public bool IsAvailable =>
        !string.IsNullOrEmpty(LocateLlamaServerExecutable()) &&
        GetAvailableModelFiles().Count > 0;

    public bool IsLoaded => _isLoaded && _serverProcess != null && !_serverProcess.HasExited;
    public string LoadedModelName => _currentModelName;
    public string LoadedModelPath => _currentModelPath;
    public int GpuLayers => _gpuLayers;
    public long DetectedVramMb => _vramMb;
    public int ServerPort => _serverPort;

    public LlamaVulkanEngine(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
    }

    public static string LocateLlamaServerExecutable()
    {
        var candidates = new[]
        {
            Path.Combine(PortableSandboxManager.RuntimeDir, "llama", "win-x64", "llama-server.exe"),
            Path.Combine(PortableSandboxManager.RuntimeDir, "llama", "llama-server.exe")
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path))
            {
                return path;
            }
        }

        return string.Empty;
    }

    public static string DetectModelFamily(string? modelName)
    {
        var name = (modelName ?? string.Empty).ToLowerInvariant();
        if (name.Contains("hy-mt") || name.Contains("hy_mt") || name.Contains("hymt"))
        {
            return name.Contains("7b") ? "hy_mt_7b" : "hy_mt_1_8b";
        }
        if (name.Contains("gemma"))
        {
            return "gemma";
        }
        if (name.Contains("plamo"))
        {
            return "plamo";
        }
        if (name.Contains("qwen"))
        {
            return "qwen";
        }
        return "hy_mt_1_8b";
    }

    public static double GetModelParameterSize(string? modelName)
    {
        var lower = (modelName ?? string.Empty).ToLowerInvariant();
        var family = DetectModelFamily(modelName);
        return family switch
        {
            "hy_mt_1_8b" => 1.8,
            "hy_mt_7b" => 7.0,
            "gemma" => lower.Contains("e4b") ? 4.0 : 2.0,
            "plamo" => lower.Contains("0.8b") ? 0.8 : 2.0,
            _ => 1.8
        };
    }

    public static int CalculateGpuLayers(long vramMb, double modelSizeB)
    {
        if (vramMb <= 0)
        {
            return 0;
        }

        if (modelSizeB <= 2.0 && vramMb >= 4096)
        {
            return -1;
        }

        int layers = (int)(vramMb / 160);
        return Math.Clamp(layers, 0, 36);
    }

    /// <summary>
    /// Enumerates .gguf files across AppRoot/models and the optional shared ExternalModelsDir.
    /// </summary>
    public static IReadOnlyList<string> GetAvailableModelFiles()
    {
        var candidates = new List<string>();
        var searchDirs = new List<string>
        {
            Path.Combine(PortableSandboxManager.ModelsDir, "llm"),
            PortableSandboxManager.ModelsDir
        };

        if (!string.IsNullOrWhiteSpace(PortableSandboxManager.ExternalModelsDir) &&
            Directory.Exists(PortableSandboxManager.ExternalModelsDir))
        {
            searchDirs.Add(PortableSandboxManager.ExternalModelsDir);
        }

        foreach (var dir in searchDirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*.gguf", SearchOption.AllDirectories))
                {
                    if (!file.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                    {
                        candidates.Add(file);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error scanning model directory {dir}: {ex.Message}");
            }
        }

        return candidates.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<bool> InitializeAsync(CancellationToken ct = default)
    {
        await _semaphore.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsLoaded)
            {
                return true;
            }

            var models = GetAvailableModelFiles();
            if (models.Count == 0)
            {
                return false;
            }

            return await LoadModelInternalAsync(models[0], null, 4096, ct).ConfigureAwait(false);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task<bool> LoadModelAsync(string? modelNameOrPath = null, int? gpuLayers = null, int nCtx = 4096, CancellationToken ct = default)
    {
        await _semaphore.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await LoadModelInternalAsync(modelNameOrPath, gpuLayers, nCtx, ct).ConfigureAwait(false);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private async Task<bool> LoadModelInternalAsync(string? modelNameOrPath, int? gpuLayers, int nCtx, CancellationToken ct)
    {
        string? resolvedPath = ResolveModelPath(modelNameOrPath);
        if (resolvedPath == null || !File.Exists(resolvedPath))
        {
            return false;
        }

        if (IsLoaded && string.Equals(_currentModelPath, resolvedPath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        StopServerProcess();

        // Repair Hy-MT2 EOS token metadata in-place if needed.
        GgufHeaderRepair.ScanAndRepairGgufEos(resolvedPath);

        _vramMb = VramDetector.GetDedicatedVramMb();
        _currentModelName = Path.GetFileName(resolvedPath);
        _currentModelFamily = DetectModelFamily(_currentModelName);
        double modelSize = GetModelParameterSize(_currentModelName);
        _gpuLayers = gpuLayers ?? CalculateGpuLayers(_vramMb, modelSize);
        _currentModelPath = resolvedPath;

        string serverExe = LocateLlamaServerExecutable();
        if (string.IsNullOrEmpty(serverExe))
        {
            _isLoaded = false;
            return false;
        }

        _serverPort = AllocateFreeTcpPort();
        string nglArg = _gpuLayers < 0 ? "999" : _gpuLayers.ToString();
        string extraArgs = _currentModelFamily == "gemma" ? " --reasoning-budget 0" : string.Empty;

        var psi = new ProcessStartInfo
        {
            FileName = serverExe,
            Arguments = $"--model \"{resolvedPath}\" --host 127.0.0.1 --port {_serverPort} --ctx-size {nCtx} --n-gpu-layers {nglArg}{extraArgs}",
            WorkingDirectory = Path.GetDirectoryName(serverExe) ?? PortableSandboxManager.RuntimeDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        try
        {
            _serverProcess = Process.Start(psi);
            if (_serverProcess == null)
            {
                return false;
            }

            // Drain stdout/stderr asynchronously to prevent child process pipe deadlock.
            _serverProcess.BeginOutputReadLine();
            _serverProcess.BeginErrorReadLine();

            bool healthy = await WaitForServerHealthAsync(_serverPort, TimeSpan.FromSeconds(45), ct).ConfigureAwait(false);
            if (!healthy)
            {
                StopServerProcess();
                return false;
            }

            _isLoaded = true;
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to start llama-server.exe: {ex.Message}");
            StopServerProcess();
            return false;
        }
    }

    public async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var sw = Stopwatch.StartNew();
        try
        {
            if (!IsLoaded)
            {
                bool initOk = await InitializeAsync(ct).ConfigureAwait(false);
                if (!initOk)
                {
                    return new TranslationResult
                    {
                        RequestId = request.RequestId,
                        IsSuccess = false,
                        TranslatedTexts = request.Texts,
                        EngineUsed = Name,
                        ErrorMessage = "Failed to initialize llama-server.exe or locate local GGUF model."
                    };
                }
            }

            var results = await TranslateBatchAsync(request.Texts, request.SourceLanguage, request.TargetLanguage, ct).ConfigureAwait(false);
            sw.Stop();

            return new TranslationResult
            {
                RequestId = request.RequestId,
                IsSuccess = true,
                TranslatedTexts = results,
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

    public async Task<IReadOnlyList<string>> TranslateBatchAsync(IReadOnlyList<string> texts, string sourceLang, string targetLang, CancellationToken ct = default)
    {
        if (texts == null || texts.Count == 0)
        {
            return Array.Empty<string>();
        }

        await _semaphore.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var output = new List<string>(texts.Count);
            foreach (var t in texts)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(t))
                {
                    output.Add(t);
                    continue;
                }

                if (!IsLoaded)
                {
                    throw new InvalidOperationException("Local LLM server is not running.");
                }

                string translated = await QueryLlamaServerAsync(t, sourceLang, targetLang, ct).ConfigureAwait(false);
                output.Add(LlmOutputCleaner.Clean(translated));
            }

            return output;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private async Task<string> QueryLlamaServerAsync(string text, string sourceLang, string targetLang, CancellationToken ct)
    {
        string targetName = LlmPromptFormatter.GetLanguageName(targetLang);
        string userPrompt = _currentModelFamily switch
        {
            "gemma" => $"Translate the following text into natural {targetName}. Preserve any placeholders like [[GLOSS_0]] verbatim. Output ONLY the translation with no explanations:\n\n{text}",
            "plamo" => $"Translate to {targetName} (output translation only):\n{text}",
            _ => $"Translate the following segment into {targetName}, without additional explanation.\n\n{text}"
        };

        var payload = new Dictionary<string, object>
        {
            ["model"] = _currentModelName,
            ["messages"] = new object[]
            {
                new { role = "user", content = userPrompt }
            },
            ["temperature"] = 0.15,
            ["top_p"] = 0.9,
            ["max_tokens"] = Math.Clamp(text.Length * 2 + 128, 256, 2048),
            ["stream"] = false
        };

        if (_currentModelFamily == "gemma")
        {
            payload["chat_template_kwargs"] = new Dictionary<string, object> { ["enable_thinking"] = false };
        }

        string json = JsonSerializer.Serialize(payload);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var resp = await _httpClient.PostAsync($"http://127.0.0.1:{_serverPort}/v1/chat/completions", content, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        var choices = doc.RootElement.GetProperty("choices");
        if (choices.GetArrayLength() > 0)
        {
            string? translated = choices[0].GetProperty("message").GetProperty("content").GetString();
            if (!string.IsNullOrWhiteSpace(translated))
            {
                return translated;
            }
        }

        return text;
    }

    private async Task<bool> WaitForServerHealthAsync(int port, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (_serverProcess == null || _serverProcess.HasExited)
            {
                return false;
            }

            try
            {
                using var resp = await _httpClient.GetAsync($"http://127.0.0.1:{port}/health", ct).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.OK)
                {
                    return true;
                }
            }
            catch
            {
                // Server still loading GGUF weights.
            }

            await Task.Delay(300, ct).ConfigureAwait(false);
        }

        return false;
    }

    public async Task UnloadAsync()
    {
        await _semaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            StopServerProcess();
            _isLoaded = false;
            _currentModelPath = string.Empty;
            _currentModelName = string.Empty;
            _gpuLayers = 0;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private void StopServerProcess()
    {
        if (_serverProcess != null)
        {
            try
            {
                if (!_serverProcess.HasExited)
                {
                    _serverProcess.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignore race on process exit.
            }
            _serverProcess.Dispose();
            _serverProcess = null;
        }
    }

    private static int AllocateFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string? ResolveModelPath(string? modelNameOrPath)
    {
        if (!string.IsNullOrWhiteSpace(modelNameOrPath) && File.Exists(modelNameOrPath))
        {
            return modelNameOrPath;
        }

        var available = GetAvailableModelFiles();
        if (string.IsNullOrWhiteSpace(modelNameOrPath))
        {
            return available.FirstOrDefault();
        }

        return available.FirstOrDefault(p =>
            string.Equals(Path.GetFileName(p), modelNameOrPath, StringComparison.OrdinalIgnoreCase) ||
            p.Contains(modelNameOrPath, StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        StopServerProcess();
        _semaphore.Dispose();
    }
}
