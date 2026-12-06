using BabilDoc.Core.Services;

namespace BabilDoc.UnitTests;

public class PortableSandboxManagerTests : IDisposable
{
    private readonly string _testSandboxRoot;

    public PortableSandboxManagerTests()
    {
        _testSandboxRoot = Path.Combine(Path.GetTempPath(), "BabilDoc_SandboxTest_" + Guid.NewGuid().ToString("N"));
        PortableSandboxManager.Initialize(_testSandboxRoot);
    }

    public void Dispose()
    {
        try
        {
            PortableSandboxManager.Reset();
            if (Directory.Exists(_testSandboxRoot))
            {
                Directory.Delete(_testSandboxRoot, recursive: true);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Cleanup warning for '{0}': {1}", _testSandboxRoot, ex.Message);
        }
    }

    [Fact]
    public void Initialize_OverridesEnvironmentVariables_ToIsolatedSubfolders()
    {
        Assert.Equal(PortableSandboxManager.TempDir, Environment.GetEnvironmentVariable("TMP"));
        Assert.Equal(PortableSandboxManager.TempDir, Environment.GetEnvironmentVariable("TEMP"));
        Assert.Equal(PortableSandboxManager.AppDataDir, Environment.GetEnvironmentVariable("APPDATA"));
        Assert.Equal(PortableSandboxManager.LocalAppDataDir, Environment.GetEnvironmentVariable("LOCALAPPDATA"));
        Assert.Equal(PortableSandboxManager.HuggingFaceHomeDir, Environment.GetEnvironmentVariable("HF_HOME"));
    }

    [Fact]
    public void Initialize_CreatesRequiredSubdirectories()
    {
        Assert.True(Directory.Exists(PortableSandboxManager.DataDir));
        Assert.True(Directory.Exists(PortableSandboxManager.CacheDir));
        Assert.True(Directory.Exists(PortableSandboxManager.RuntimeDir));
        Assert.True(Directory.Exists(PortableSandboxManager.ModelsDir));
        Assert.True(Directory.Exists(PortableSandboxManager.LogsDir));
        Assert.True(Directory.Exists(PortableSandboxManager.TempDir));
        Assert.True(Directory.Exists(PortableSandboxManager.AppDataDir));
        Assert.True(Directory.Exists(PortableSandboxManager.LocalAppDataDir));
        Assert.True(Directory.Exists(PortableSandboxManager.HuggingFaceHomeDir));
    }

    [Fact]
    public void GetIsolatedPath_ReturnsPathInsideAppRoot()
    {
        var isolatedPath = PortableSandboxManager.GetIsolatedPath("models", "llm", "model.gguf");

        Assert.True(PortableSandboxManager.IsInsideAppRoot(isolatedPath));
        Assert.StartsWith(PortableSandboxManager.AppRoot, isolatedPath, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("model.gguf", isolatedPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EnsureInsideAppRoot_WhenTraversingOutside_ThrowsUnauthorizedAccessException()
    {
        var outsideRelative = Path.Combine(PortableSandboxManager.AppRoot, "..", "..", "system_breach.txt");

        Assert.Throws<UnauthorizedAccessException>(() =>
        {
            PortableSandboxManager.EnsureInsideAppRoot(outsideRelative);
        });

        var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrEmpty(windowsDir))
        {
            Assert.Throws<UnauthorizedAccessException>(() =>
            {
                PortableSandboxManager.EnsureInsideAppRoot(Path.Combine(windowsDir, "notepad.exe"));
            });
        }
    }

    [Fact]
    public void IsInsideAppRoot_ReturnsCorrectConfinementStatus()
    {
        var inside = Path.Combine(PortableSandboxManager.AppRoot, "cache", "sample.tmp");
        var outside = Path.GetFullPath(Path.Combine(PortableSandboxManager.AppRoot, "..", "outside_file.txt"));
        var systemOutside = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "notepad.exe");

        Assert.True(PortableSandboxManager.IsInsideAppRoot(inside));
        Assert.False(PortableSandboxManager.IsInsideAppRoot(outside));
        Assert.False(PortableSandboxManager.IsInsideAppRoot(systemOutside));
        Assert.False(PortableSandboxManager.IsInsideAppRoot(string.Empty));
    }
}
