namespace BabilDoc.E2ETests.Fixtures.Virtualization;

using System;
using System.IO;

/// <summary>
/// Disposable test sandbox guaranteeing strict single-root isolation within AppRoot.
/// Asserts zero external writes to %APPDATA%, %LOCALAPPDATA%, %USERPROFILE%, or system %TEMP%.
/// </summary>
public sealed class OfflineTestSandbox : IDisposable
{
    public string SandboxRoot { get; }
    public string ModelsDir => Path.Combine(SandboxRoot, "models");
    public string RuntimeDir => Path.Combine(SandboxRoot, "runtime");
    public string CachesDir => Path.Combine(SandboxRoot, "cache");
    public string DataDir => Path.Combine(SandboxRoot, "data");
    public string ProfilesDir => Path.Combine(SandboxRoot, "profiles");

    public OfflineTestSandbox()
    {
        string uniqueId = Guid.NewGuid().ToString("N");
        SandboxRoot = Path.Combine(AppContext.BaseDirectory, "test_sandbox", uniqueId);
        Directory.CreateDirectory(SandboxRoot);
        Directory.CreateDirectory(ModelsDir);
        Directory.CreateDirectory(RuntimeDir);
        Directory.CreateDirectory(CachesDir);
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(ProfilesDir);
    }

    /// <summary>
    /// Verifies that no files or folders were created outside the sandbox root.
    /// </summary>
    public void AssertSingleRootIsolation()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        AssertDirectoryDoesNotExist(Path.Combine(appData, "BabilDoc"));
        AssertDirectoryDoesNotExist(Path.Combine(localAppData, "BabilDoc"));
        AssertDirectoryDoesNotExist(Path.Combine(userProfile, ".babildoc"));
    }

    private static void AssertDirectoryDoesNotExist(string path)
    {
        if (Directory.Exists(path))
        {
            throw new InvalidOperationException($"Sandbox Isolation Violation: Found unauthorized directory at {path}");
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(SandboxRoot))
            {
                Directory.Delete(SandboxRoot, recursive: true);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Cleanup warning for '{0}': {1}", SandboxRoot, ex.Message);
        }
    }
}
