namespace BabilDoc.Infrastructure.Translation;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using BabilDoc.Core.Native;
using BabilDoc.Core.Services;
using BabilDoc.Infrastructure.Storage;

/// <summary>
/// Manages a single offscreen Chromium (Chrome or Edge) CDP translation daemon + Node.js puppeteer-core runner.
/// Never uses headless mode so Google/Yandex Translate serve full-quality neural translation models.
/// </summary>
public sealed class BrowserServiceInstance : IAsyncDisposable
{
    public string Name { get; }
    public int Port { get; }
    public string ProfileFolder { get; }
    public string ProfilePath => Path.Combine(PortableSandboxManager.ProfilesDir, ProfileFolder);

    public string BrowserPreference { get; set; } = "auto";
    public string CustomBrowserPath { get; set; } = string.Empty;
    public bool DaemonMode { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 18;

    public bool IsRunning { get; private set; }
    public bool IsStarting { get; private set; }
    public string? CurrentEngine { get; private set; }
    public string? CurrentSourceLang { get; private set; }
    public string? CurrentTargetLang { get; private set; }
    public string? ActiveBrowserPath { get; private set; }

    private Process? _chromeProc;
    private Process? _nodeProc;
    private StreamWriter? _nodeStdin;
    private Channel<string>? _stdoutChannel;
    private CancellationTokenSource? _readerCts;
    private readonly SemaphoreSlim _ipcLock = new(1, 1);
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    public BrowserServiceInstance(string name, int port, string profileFolder)
    {
        Name = name;
        Port = port;
        ProfileFolder = profileFolder;
    }

    public static bool IsCdpPortReady(int port)
    {
        try
        {
            using var client = new TcpClient();
            var connectTask = client.ConnectAsync("127.0.0.1", port);
            return connectTask.Wait(150) && client.Connected;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Port {port} probe failed: {ex.Message}");
            return false;
        }
    }

    public async Task<bool> StartAsync(string engine, string srcLang, string targetLang, CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsRunning && CurrentEngine == engine && _nodeProc != null && !_nodeProc.HasExited)
            {
                if (srcLang != CurrentSourceLang || targetLang != CurrentTargetLang)
                {
                    await ChangeLanguageAsync(srcLang, targetLang, ct).ConfigureAwait(false);
                }
                return true;
            }

            if (IsStarting)
            {
                return false;
            }
            IsStarting = true;

            await TerminateNodeProcessAsync().ConfigureAwait(false);

            Directory.CreateDirectory(ProfilePath);
            ChromeProfileCleaner.MaintainChromeProfile(ProfilePath, preserveShaderCaches: true);

            string scriptName = engine == "yandex_chrome" ? "YandexTranslate.js" : "GoogleTranslate.js";
            string targetUrl = engine == "yandex_chrome"
                ? $"https://translate.yandex.com/?source_lang={srcLang}&target_lang={targetLang}"
                : $"https://translate.google.com/?hl=en&sl={srcLang}&tl={targetLang}&op=translate";

            if (!IsCdpPortReady(Port))
            {
                string browserExe = LocateBrowserExecutable(BrowserPreference, CustomBrowserPath);
                if (string.IsNullOrEmpty(browserExe))
                {
                    IsStarting = false;
                    return false;
                }

                ActiveBrowserPath = browserExe;
                string position = Port == 9222 ? "-32000,-32000" : "-31000,-31000";
                var browserPsi = new ProcessStartInfo
                {
                    FileName = browserExe,
                    Arguments = $"{targetUrl} --window-position={position} --window-size=1280,800 --remote-debugging-port={Port} --user-data-dir=\"{ProfilePath}\" --no-first-run --no-default-browser-check --disable-session-crashed-bubble --disable-infobars --disk-cache-size=20971520 --media-cache-size=10485760 --disable-component-update --disable-background-timer-throttling --disable-backgrounding-occluded-windows --disable-features=CalculateNativeWinOcclusion,IntensiveWakeUpThrottling,HighEfficiencyModeAvailable,BatterySaverModeAvailable,FreezingOnBatterySaver,FreezingOnMemorySaver,ProactiveTabDiscarding,BackForwardCache --disable-renderer-backgrounding --disable-hang-monitor --disable-ipc-flooding-protection",
                    UseShellExecute = false,
                    CreateNoWindow = false
                };

                try
                {
                    _chromeProc = Process.Start(browserPsi);
                    if (_chromeProc != null && OperatingSystem.IsWindows())
                    {
                        WindowInterop.DisableProcessEcoQoS(_chromeProc.Handle);
                        if (DaemonMode)
                        {
                            _ = WindowInterop.ApplyDaemonWatcherAsync(_chromeProc.Id, CancellationToken.None);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Failed to launch browser daemon on port {Port}: {ex.Message}");
                    IsStarting = false;
                    return false;
                }

                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (DateTime.UtcNow < deadline)
                {
                    if (IsCdpPortReady(Port))
                    {
                        break;
                    }
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }

                if (!IsCdpPortReady(Port))
                {
                    IsStarting = false;
                    return false;
                }
            }

            string nodeExe = LocateNodeExecutable();
            string scriptPath = LocateScriptPath(scriptName);
            if (!File.Exists(scriptPath))
            {
                IsStarting = false;
                return false;
            }

            int jsTimeoutMs = Math.Clamp(TimeoutSeconds, 6, 45) * 1000;
            var nodePsi = new ProcessStartInfo
            {
                FileName = nodeExe,
                Arguments = $"\"{scriptPath}\" {srcLang} {targetLang} {Port} {jsTimeoutMs}",
                WorkingDirectory = Path.GetDirectoryName(scriptPath) ?? AppContext.BaseDirectory,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardInputEncoding = Encoding.UTF8,
                CreateNoWindow = true
            };

            var nodeModulePaths = new[]
            {
                Path.Combine(PortableSandboxManager.RuntimeDir, "node", "node_modules"),
                Path.Combine(PortableSandboxManager.AppRoot, "node_modules"),
                Path.Combine(AppContext.BaseDirectory, "node_modules")
            };
            var existingModules = new List<string>();
            foreach (var dir in nodeModulePaths)
            {
                if (Directory.Exists(dir))
                {
                    existingModules.Add(dir);
                }
            }
            if (existingModules.Count > 0)
            {
                nodePsi.EnvironmentVariables["NODE_PATH"] = string.Join(Path.PathSeparator, existingModules);
            }

            _stdoutChannel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleWriter = true, SingleReader = true });
            _readerCts = new CancellationTokenSource();

            try
            {
                _nodeProc = Process.Start(nodePsi);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to start Node process for {scriptName}: {ex.Message}");
                IsStarting = false;
                return false;
            }

            if (_nodeProc == null)
            {
                IsStarting = false;
                return false;
            }

            _nodeStdin = _nodeProc.StandardInput;
            _ = Task.Run(() => ReadStdoutLoopAsync(_nodeProc.StandardOutput, _stdoutChannel.Writer, _readerCts.Token));

            var readyDeadline = DateTime.UtcNow.AddSeconds(45);
            bool ready = false;
            while (DateTime.UtcNow < readyDeadline)
            {
                if (_nodeProc.HasExited)
                {
                    break;
                }

                using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                pollCts.CancelAfter(TimeSpan.FromMilliseconds(250));
                try
                {
                    if (await _stdoutChannel.Reader.WaitToReadAsync(pollCts.Token).ConfigureAwait(false))
                    {
                        while (_stdoutChannel.Reader.TryRead(out var line))
                        {
                            if (line.Contains("__READY__", StringComparison.Ordinal))
                            {
                                ready = true;
                                break;
                            }
                        }
                        if (ready)
                        {
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Continue waiting until readyDeadline.
                }
            }

            if (ready)
            {
                IsRunning = true;
                CurrentEngine = engine;
                CurrentSourceLang = srcLang;
                CurrentTargetLang = targetLang;
                IsStarting = false;
                return true;
            }

            await TerminateNodeProcessAsync().ConfigureAwait(false);
            IsStarting = false;
            IsRunning = false;
            return false;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task<string> TranslateAsync(string text, string srcLang, string targetLang, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        if (!IsRunning || _nodeProc == null || _nodeProc.HasExited)
        {
            bool started = await StartAsync(CurrentEngine ?? "google", srcLang, targetLang, ct).ConfigureAwait(false);
            if (!started)
            {
                throw new InvalidOperationException($"Browser service {Name} is not running and could not be started.");
            }
        }

        await _ipcLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (srcLang != CurrentSourceLang || targetLang != CurrentTargetLang)
            {
                await ChangeLanguageAsync(srcLang, targetLang, ct).ConfigureAwait(false);
            }

            while (_stdoutChannel != null && _stdoutChannel.Reader.TryRead(out _)) { }

            string sentText = text.Replace("\r\n", "\n").Replace("\n", "\\n");
            await _nodeStdin!.WriteLineAsync(sentText).ConfigureAwait(false);
            await _nodeStdin.FlushAsync().ConfigureAwait(false);

            int waitSeconds = Math.Clamp(TimeoutSeconds + 4, 10, 55);
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(waitSeconds));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            while (!linkedCts.IsCancellationRequested)
            {
                string line = await _stdoutChannel!.Reader.ReadAsync(linkedCts.Token).ConfigureAwait(false);
                string trimmed = line.Trim();

                if (trimmed.Contains("Connecting to", StringComparison.Ordinal) ||
                    trimmed.Contains("__READY__", StringComparison.Ordinal) ||
                    trimmed.Contains("DevTools listening", StringComparison.Ordinal) ||
                    trimmed.Contains("__PONG__", StringComparison.Ordinal) ||
                    trimmed.Contains("__AWAKE__", StringComparison.Ordinal) ||
                    trimmed.Contains("__LANG_CHANGED__", StringComparison.Ordinal) ||
                    trimmed.Contains("EMPTY_INPUT", StringComparison.Ordinal))
                {
                    continue;
                }

                return trimmed.Replace("\\n", "\n");
            }

            throw new TimeoutException($"BrowserJs translation timed out on {Name}.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try
            {
                if (_nodeStdin != null)
                {
                    await _nodeStdin.WriteLineAsync("__WAKE__").ConfigureAwait(false);
                    await _nodeStdin.FlushAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to send __WAKE__: {ex.Message}");
            }
            throw new TimeoutException($"BrowserJs translation timed out on {Name}.");
        }
        finally
        {
            _ipcLock.Release();
        }
    }

    public async Task ChangeLanguageAsync(string srcLang, string targetLang, CancellationToken ct = default)
    {
        if (_nodeStdin == null)
        {
            return;
        }

        await _nodeStdin.WriteLineAsync($"CHANGELANG@@{srcLang}@@{targetLang}").ConfigureAwait(false);
        await _nodeStdin.FlushAsync().ConfigureAwait(false);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, cts.Token);

        try
        {
            while (!linkedCts.IsCancellationRequested && _stdoutChannel != null)
            {
                string line = await _stdoutChannel.Reader.ReadAsync(linkedCts.Token).ConfigureAwait(false);
                if (line.Contains("__LANG_CHANGED__", StringComparison.Ordinal))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException ex)
        {
            Debug.WriteLine($"Language change timed out or cancelled: {ex.Message}");
        }

        CurrentSourceLang = srcLang;
        CurrentTargetLang = targetLang;
    }

    public async Task StopAsync(bool force = false)
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            IsRunning = false;
            IsStarting = false;
            CurrentEngine = null;

            await TerminateNodeProcessAsync().ConfigureAwait(false);

            if (_chromeProc != null && !_chromeProc.HasExited)
            {
                try
                {
                    _chromeProc.Kill(entireProcessTree: true);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Failed to terminate browser process: {ex.Message}");
                }
                _chromeProc.Dispose();
                _chromeProc = null;
            }

            ChromeProfileCleaner.MaintainChromeProfile(ProfilePath, preserveShaderCaches: true);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task TerminateNodeProcessAsync()
    {
        if (_nodeProc != null)
        {
            try
            {
                if (!_nodeProc.HasExited && _nodeStdin != null)
                {
                    await _nodeStdin.WriteLineAsync("__exit__").ConfigureAwait(false);
                    await _nodeStdin.FlushAsync().ConfigureAwait(false);
                    using var waitCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
                    try
                    {
                        await _nodeProc.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Force kill below.
                    }
                }
            }
            catch
            {
                // Process already exited.
            }

            _readerCts?.Cancel();
            try
            {
                if (!_nodeProc.HasExited)
                {
                    _nodeProc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignore race on exit.
            }
            _nodeProc.Dispose();
            _nodeProc = null;
            _nodeStdin = null;
        }
    }

    private static async Task ReadStdoutLoopAsync(StreamReader reader, ChannelWriter<string> writer, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line == null)
                {
                    break;
                }
                writer.TryWrite(line);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Stdout reader exited: {ex.Message}");
        }
        finally
        {
            writer.TryComplete();
        }
    }

    /// <summary>
    /// Locates Chrome or Edge based on user preference. Chrome is prioritized first in "auto" mode, with Edge as fallback.
    /// </summary>
    public static string LocateBrowserExecutable(string preference = "auto", string? customPath = null)
    {
        if (string.Equals(preference, "custom", StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath) ? customPath : string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath))
        {
            return customPath;
        }

        var chromeCandidates = new[]
        {
            Path.Combine(PortableSandboxManager.RuntimeDir, "chrome", "chrome.exe"),
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe")
        };

        var edgeCandidates = new[]
        {
            Path.Combine(PortableSandboxManager.RuntimeDir, "edge", "msedge.exe"),
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe"
        };

        IEnumerable<string> ordered = (preference ?? "auto").ToLowerInvariant() switch
        {
            "chrome" => chromeCandidates,
            "edge" => edgeCandidates,
            _ => [.. chromeCandidates, .. edgeCandidates]
        };

        foreach (var candidate in ordered)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return string.Empty;
    }

    private static string LocateScriptPath(string scriptName)
    {
        var candidates = new[]
        {
            Path.Combine(PortableSandboxManager.AppRoot, "scripts", scriptName),
            Path.Combine(AppContext.BaseDirectory, "scripts", scriptName),
            Path.Combine(AppContext.BaseDirectory, "Scripts", scriptName)
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path))
            {
                return path;
            }
        }

        return candidates[0];
    }

    private static string LocateNodeExecutable()
    {
        string portable = Path.Combine(PortableSandboxManager.RuntimeDir, "node", "node.exe");
        if (File.Exists(portable))
        {
            return portable;
        }
        return "node.exe";
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(force: true).ConfigureAwait(false);
        _ipcLock.Dispose();
        _lifecycleLock.Dispose();
    }
}
