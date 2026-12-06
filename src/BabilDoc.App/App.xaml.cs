namespace BabilDoc.App;

using System.Windows;
using BabilDoc.Core.Native;
using BabilDoc.Core.Services;
using BabilDoc.Infrastructure.Translation;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // Enforce single-root portable sandbox before any service or library initializes.
        PortableSandboxManager.Initialize();
        NativeLibraryResolver.Register(typeof(PortableSandboxManager).Assembly);
        NativeLibraryResolver.Register(typeof(LlamaVulkanEngine).Assembly);

        base.OnStartup(e);
    }
}
