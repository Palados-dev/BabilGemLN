using System.Reflection;
using System.Runtime.InteropServices;
using BabilDoc.Core.Native;
using BabilDoc.Core.Services;

namespace BabilDoc.UnitTests;

public class NativeLibraryResolverTests : IDisposable
{
    private readonly string _testSandboxRoot;

    public NativeLibraryResolverTests()
    {
        _testSandboxRoot = Path.Combine(Path.GetTempPath(), "BabilDoc_NativeTest_" + Guid.NewGuid().ToString("N"));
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

    [Theory]
    [InlineData("llama.dll", @"runtime\llama\win-x64\llama.dll")]
    [InlineData("llama", @"runtime\llama\win-x64\llama.dll")]
    [InlineData("ggml-vulkan.dll", @"runtime\llama\win-x64\ggml-vulkan.dll")]
    [InlineData("onnxruntime.dll", @"runtime\onnx\win-x64\onnxruntime.dll")]
    [InlineData("directml.dll", @"runtime\onnx\win-x64\DirectML.dll")]
    [InlineData("pdfium.dll", @"runtime\pdfium\win-x64\pdfium.dll")]
    public void GetLibraryPath_MapsKnownLibrariesToRuntimeSubfolders(string libName, string expectedRelPath)
    {
        var resolvedPath = NativeLibraryResolver.GetLibraryPath(libName);

        Assert.NotNull(resolvedPath);
        var expectedPath = Path.Combine(PortableSandboxManager.AppRoot, expectedRelPath);
        Assert.Equal(expectedPath, resolvedPath);
    }

    [Fact]
    public void IsLibraryAvailable_WhenFileMissing_ReturnsFalse()
    {
        Assert.False(NativeLibraryResolver.IsLibraryAvailable("llama.dll"));
        Assert.False(NativeLibraryResolver.IsLibraryAvailable("onnxruntime.dll"));
        Assert.False(NativeLibraryResolver.IsLibraryAvailable("pdfium.dll"));
    }

    [Fact]
    public void IsLibraryAvailable_WhenFilePresent_ReturnsTrue()
    {
        var libPath = NativeLibraryResolver.GetLibraryPath("pdfium.dll");
        Assert.NotNull(libPath);

        Directory.CreateDirectory(Path.GetDirectoryName(libPath)!);
        File.WriteAllBytes(libPath, [0x4D, 0x5A]); // Dummy PE header

        Assert.True(NativeLibraryResolver.IsLibraryAvailable("pdfium.dll"));
    }

    [Fact]
    public void ResolveLibrary_WhenFileMissing_ReturnsIntPtrZeroWithoutThrowing()
    {
        // Must never throw DllNotFoundException or crash the process
        var handle = NativeLibraryResolver.ResolveLibrary("non_existent_library.dll", Assembly.GetExecutingAssembly(), null);
        Assert.Equal(IntPtr.Zero, handle);

        var llamaHandle = NativeLibraryResolver.ResolveLibrary("llama.dll", Assembly.GetExecutingAssembly(), null);
        Assert.Equal(IntPtr.Zero, llamaHandle);
    }

    [Fact]
    public void Register_RegistersWithoutException()
    {
        var currentAssembly = Assembly.GetExecutingAssembly();
        var ex = Record.Exception(() => NativeLibraryResolver.Register(currentAssembly));
        Assert.Null(ex);
    }
}
