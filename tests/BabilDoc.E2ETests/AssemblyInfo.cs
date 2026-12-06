using Xunit;

// PortableSandboxManager redirects process-wide environment variables (TEMP, APPDATA, LOCALAPPDATA).
// Test classes must execute sequentially to prevent race conditions on static sandbox paths.
[assembly: CollectionBehavior(CollectionBehavior.CollectionPerAssembly, DisableTestParallelization = true)]
