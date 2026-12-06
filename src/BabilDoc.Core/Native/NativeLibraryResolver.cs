using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using BabilDoc.Core.Services;

namespace BabilDoc.Core.Native;

/// <summary>
/// Intercepts native library loads for llama, ONNX DirectML, and PDFium to ensure graceful handling when binaries are absent.
/// </summary>
public static class NativeLibraryResolver
{
    private static readonly ConcurrentDictionary<string, string> LibraryRelativePaths = new(StringComparer.OrdinalIgnoreCase)
    {
        ["llama"] = @"runtime\llama\win-x64\llama.dll",
        ["llama.dll"] = @"runtime\llama\win-x64\llama.dll",
        ["ggml-vulkan"] = @"runtime\llama\win-x64\ggml-vulkan.dll",
        ["ggml-vulkan.dll"] = @"runtime\llama\win-x64\ggml-vulkan.dll",
        ["ggml"] = @"runtime\llama\win-x64\ggml.dll",
        ["ggml.dll"] = @"runtime\llama\win-x64\ggml.dll",
        ["onnxruntime"] = @"runtime\onnx\win-x64\onnxruntime.dll",
        ["onnxruntime.dll"] = @"runtime\onnx\win-x64\onnxruntime.dll",
        ["directml"] = @"runtime\onnx\win-x64\DirectML.dll",
        ["directml.dll"] = @"runtime\onnx\win-x64\DirectML.dll",
        ["pdfium"] = @"runtime\pdfium\win-x64\pdfium.dll",
        ["pdfium.dll"] = @"runtime\pdfium\win-x64\pdfium.dll"
    };

    private static readonly ConcurrentDictionary<Assembly, bool> RegisteredAssemblies = new();

    /// <summary>
    /// Registers the DllImportResolver for the target assembly.
    /// </summary>
    public static void Register(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        if (RegisteredAssemblies.TryAdd(assembly, true))
        {
            NativeLibrary.SetDllImportResolver(assembly, ResolveLibrary);
        }
    }

    /// <summary>
    /// Resolves native library handle without throwing exceptions if missing.
    /// </summary>
    public static IntPtr ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        try
        {
            var libPath = GetLibraryPath(libraryName);
            if (libPath == null || !File.Exists(libPath))
            {
                return IntPtr.Zero;
            }

            return NativeLibrary.TryLoad(libPath, out var handle) ? handle : IntPtr.Zero;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    /// <summary>
    /// Returns the full target path where the library is expected under AppRoot.
    /// </summary>
    public static string? GetLibraryPath(string libName)
    {
        if (string.IsNullOrWhiteSpace(libName))
        {
            return null;
        }

        var normalizedName = Path.GetFileName(libName).Trim();

        if (LibraryRelativePaths.TryGetValue(normalizedName, out var relPath))
        {
            return Path.Combine(PortableSandboxManager.AppRoot, relPath);
        }

        var baseName = Path.GetFileNameWithoutExtension(normalizedName);
        if (LibraryRelativePaths.TryGetValue(baseName, out var relPathWithoutExt))
        {
            return Path.Combine(PortableSandboxManager.AppRoot, relPathWithoutExt);
        }

        return null;
    }

    /// <summary>
    /// Checks whether the specified native library file exists in its designated runtime directory.
    /// </summary>
    public static bool IsLibraryAvailable(string libName)
    {
        var path = GetLibraryPath(libName);
        return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
    }
}
