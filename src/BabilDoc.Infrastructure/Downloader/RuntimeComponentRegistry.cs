namespace BabilDoc.Infrastructure.Downloader;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BabilDoc.Core.Services;

/// <summary>
/// Additional file item for multi-file component manifests (such as PP-OCRv6 model sets).
/// </summary>
public sealed record ComponentFileEntry(string DownloadUrl, string LocalRelativePath);

/// <summary>
/// Manifest description for a downloadable runtime binary or AI model component.
/// </summary>
public sealed class RuntimeComponentManifest
{
    public required string ComponentKey { get; init; }
    public required string Title { get; init; }
    public required string Category { get; init; }
    public required string DownloadUrl { get; init; }
    public required string LocalRelativePath { get; init; }
    public string? ExtractTargetRelativeDir { get; init; }
    public bool StripArchiveRootFolder { get; init; }
    public IReadOnlyList<ComponentFileEntry> AdditionalFiles { get; init; } = Array.Empty<ComponentFileEntry>();
    public string? ExpectedSha256 { get; init; }
    public long SizeBytes { get; init; }
    public bool IsOptional { get; init; }
    public string Description { get; init; } = string.Empty;

    public string GetFullPath() => Path.Combine(PortableSandboxManager.AppRoot, LocalRelativePath);

    /// <summary>
    /// Checks local AppRoot installation and, for AI models, optional shared ExternalModelsDir.
    /// </summary>
    public bool IsInstalled()
    {
        var fullPath = GetFullPath();
        if (File.Exists(fullPath) || Directory.Exists(fullPath))
        {
            return AdditionalFiles.All(f => File.Exists(Path.Combine(PortableSandboxManager.AppRoot, f.LocalRelativePath)));
        }

        if (string.Equals(Category, "Model", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(PortableSandboxManager.ExternalModelsDir) &&
            Directory.Exists(PortableSandboxManager.ExternalModelsDir))
        {
            string fileName = Path.GetFileName(LocalRelativePath);
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                try
                {
                    bool found = Directory.EnumerateFiles(
                        PortableSandboxManager.ExternalModelsDir,
                        fileName,
                        SearchOption.AllDirectories).Any();
                    if (found)
                    {
                        return true;
                    }
                }
                catch
                {
                    // Ignore inaccessible external directories.
                }
            }
        }

        return false;
    }
}

/// <summary>
/// Registry defining verified manifests for native runtimes, OCR/inpaint models, and local translation LLMs.
/// </summary>
public static class RuntimeComponentRegistry
{
    private const string BabilHfBase = "https://huggingface.co/Maverick21125/BabilGemV5Lite-Models/resolve/main";

    private static readonly Dictionary<string, string> KeyAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["hy-mt2-1.8b-gguf"] = "hy-mt3-1.8b-gguf",
        ["hy-mt2-7b-gguf"] = "hy-mt3-7b-gguf",
        ["llama-server-vulkan"] = "llama-vulkan-win64"
    };

    private static readonly List<RuntimeComponentManifest> Components =
    [
        new()
        {
            ComponentKey = "nodejs-portable",
            Title = "Node.js v22 LTS Portable + puppeteer-core",
            Category = "Runtime",
            DownloadUrl = "https://nodejs.org/dist/v22.14.0/node-v22.14.0-win-x64.zip",
            LocalRelativePath = @"runtime\node\node.exe",
            ExtractTargetRelativeDir = @"runtime\node",
            StripArchiveRootFolder = true,
            SizeBytes = 32L * 1024 * 1024,
            Description = "Isolated Node.js runtime + puppeteer-core for GoogleTranslate.js and YandexTranslate.js."
        },
        new()
        {
            ComponentKey = "llama-vulkan-win64",
            Title = "llama.cpp Vulkan Server (win-x64)",
            Category = "Runtime",
            DownloadUrl = "https://github.com/ggml-org/llama.cpp/releases/latest/download/llama-bin-win-vulkan-x64.zip",
            LocalRelativePath = @"runtime\llama\win-x64\llama-server.exe",
            ExtractTargetRelativeDir = @"runtime\llama\win-x64",
            SizeBytes = 55L * 1024 * 1024,
            IsOptional = true,
            Description = "Vulkan GPU-accelerated local inference server supporting Hy-MT3, Gemma 4, and PLaMo 3."
        },
        new()
        {
            ComponentKey = "onnx-directml-win64",
            Title = "ONNX Runtime DirectML (win-x64)",
            Category = "Runtime",
            DownloadUrl = "https://api.nuget.org/v3-flatcontainer/microsoft.ml.onnxruntime.directml/1.20.1/microsoft.ml.onnxruntime.directml.1.20.1.nupkg",
            LocalRelativePath = @"runtime\onnx\win-x64\onnxruntime.dll",
            ExtractTargetRelativeDir = @"runtime\onnx",
            SizeBytes = 24L * 1024 * 1024,
            IsOptional = true,
            Description = "DirectML GPU inference engine for PP-OCRv6, AOT-GAN, and LaMa."
        },
        new()
        {
            ComponentKey = "pdfium-win64",
            Title = "PDFium Native Library (win-x64)",
            Category = "Runtime",
            DownloadUrl = "https://github.com/bblanchon/pdfium-binaries/releases/latest/download/pdfium-win-x64.tgz",
            LocalRelativePath = @"runtime\pdfium\win-x64\pdfium.dll",
            ExtractTargetRelativeDir = @"runtime\pdfium\win-x64",
            SizeBytes = 18L * 1024 * 1024,
            IsOptional = true,
            Description = "Google PDFium renderer and embedded raster asset extractor."
        },
        new()
        {
            ComponentKey = "libreoffice-portable",
            Title = "LibreOffice Portable (Optional Office->PDF)",
            Category = "Runtime",
            DownloadUrl = "https://download.documentfoundation.org/libreoffice/portable/24.8.4/LibreOfficePortable_24.8.4_MultilingualStandard.paf.exe",
            LocalRelativePath = @"runtime\libreoffice\program\soffice.exe",
            SizeBytes = 210L * 1024 * 1024,
            IsOptional = true,
            Description = "Optional headless converter for exporting translated Office documents directly to PDF."
        },
        new()
        {
            ComponentKey = "ppocr-v6-models",
            Title = "PP-OCRv6 Medium ONNX Models",
            Category = "Model",
            DownloadUrl = $"{BabilHfBase}/PP-OCRv6_medium_det_infer.onnx?download=true",
            LocalRelativePath = @"models\ocr\PP-OCRv6_medium_det_infer.onnx",
            AdditionalFiles =
            [
                new($"{BabilHfBase}/PP-OCRv6_medium_rec_infer.onnx?download=true", @"models\ocr\PP-OCRv6_medium_rec_infer.onnx"),
                new($"{BabilHfBase}/PP-OCRv6_keys.txt?download=true", @"models\ocr\PP-OCRv6_keys.txt")
            ],
            SizeBytes = 32L * 1024 * 1024,
            IsOptional = true,
            Description = "DirectML PP-OCRv6 text detection, recognition, and dictionary files."
        },
        new()
        {
            ComponentKey = "aot-gan-onnx",
            Title = "AOT-GAN Inpainting Model (aot.onnx)",
            Category = "Model",
            DownloadUrl = $"{BabilHfBase}/aot.onnx?download=true",
            LocalRelativePath = @"models\inpaint\aot.onnx",
            SizeBytes = 58L * 1024 * 1024,
            IsOptional = true,
            Description = "DirectML 512x512 text-mask background reconstruction model."
        },
        new()
        {
            ComponentKey = "lama-dml-onnx",
            Title = "LaMa DirectML Inpainting Model (lama_dml_opt.onnx)",
            Category = "Model",
            DownloadUrl = $"{BabilHfBase}/lama_dml_opt.onnx?download=true",
            LocalRelativePath = @"models\inpaint\lama_dml_opt.onnx",
            SizeBytes = 198L * 1024 * 1024,
            IsOptional = true,
            Description = "High-quality LaMa DirectML background reconstruction model for complex graphics."
        },
        new()
        {
            ComponentKey = "hy-mt3-1.8b-gguf",
            Title = "Hy-MT3 1.8B (Q4_K_M) Local Model",
            Category = "Model",
            DownloadUrl = "https://huggingface.co/tencent/Hy-MT3-1.8B-GGUF/resolve/main/Hy-MT3-1.8B-Q4_K_M.gguf?download=true",
            LocalRelativePath = @"models\llm\Hy-MT3-1.8B-Q4_K_M.gguf",
            SizeBytes = 1348432160L,
            IsOptional = true,
            Description = "Fast 102-language offline translation model (~1.8 GB VRAM)."
        },
        new()
        {
            ComponentKey = "hy-mt3-7b-gguf",
            Title = "Hy-MT3 7B (Q4_K_M) Local Model",
            Category = "Model",
            DownloadUrl = "https://huggingface.co/tencent/Hy-MT3-7B-GGUF/resolve/main/Hy-MT3-7B-Q4_K_M.gguf?download=true",
            LocalRelativePath = @"models\llm\Hy-MT3-7B-Q4_K_M.gguf",
            SizeBytes = 5145531232L,
            IsOptional = true,
            Description = "High-accuracy context-aware offline translation model (~5.8 GB VRAM)."
        },
        new()
        {
            ComponentKey = "gemma-4-e2b-gguf",
            Title = "Gemma 4 E2B-it (Q4_K_S) Local Model",
            Category = "Model",
            DownloadUrl = "https://huggingface.co/TheStageAI/gemma-4-E2B-it-GGUF/resolve/main/gemma-4-E2B-it-S-TS-Q4_K_S.gguf",
            LocalRelativePath = @"models\llm\gemma-4-E2B-it-S-TS-Q4_K_S.gguf",
            SizeBytes = 2577743872L,
            IsOptional = true,
            Description = "Google Gemma 4 E2B multilingual model with reasoning_budget=0 support (~3.0 GB VRAM)."
        },
        new()
        {
            ComponentKey = "gemma-4-e4b-gguf",
            Title = "Gemma 4 E4B-it (Q4_K_S) Local Model",
            Category = "Model",
            DownloadUrl = "https://huggingface.co/TheStageAI/gemma-4-E4B-it-GGUF/resolve/main/gemma-4-E4B-it-S-TS-Q4_K_S.gguf",
            LocalRelativePath = @"models\llm\gemma-4-E4B-it-S-TS-Q4_K_S.gguf",
            SizeBytes = 4026531840L,
            IsOptional = true,
            Description = "Google Gemma 4 E4B high-accuracy natural translation model (~4.5 GB VRAM)."
        },
        new()
        {
            ComponentKey = "plamo-3-0.8b-gguf",
            Title = "PLaMo 3 Translate 0.8B (Q4_K_M)",
            Category = "Model",
            DownloadUrl = "https://huggingface.co/pfnet/plamo-3-translate-0.8b-GGUF/resolve/main/plamo-3-translate-0.8b-Q4_K_M.gguf?download=true",
            LocalRelativePath = @"models\llm\plamo-3-translate-0.8b-Q4_K_M.gguf",
            SizeBytes = 573126848L,
            IsOptional = true,
            Description = "Ultra-lightweight JA<->EN local translation model (~1.0 GB VRAM)."
        },
        new()
        {
            ComponentKey = "plamo-3-2b-gguf",
            Title = "PLaMo 3 Translate 2B (Q4_K_M)",
            Category = "Model",
            DownloadUrl = "https://huggingface.co/pfnet/plamo-3-translate-2b-GGUF/resolve/main/plamo-3-translate-2b-Q4_K_M.gguf?download=true",
            LocalRelativePath = @"models\llm\plamo-3-translate-2b-Q4_K_M.gguf",
            SizeBytes = 1807203040L,
            IsOptional = true,
            Description = "High-quality JA<->EN and multilingual local translation model (~2.3 GB VRAM)."
        }
    ];

    public static IReadOnlyList<RuntimeComponentManifest> GetAllComponents() => Components.AsReadOnly();

    public static RuntimeComponentManifest? GetComponent(string componentKey)
    {
        if (string.IsNullOrWhiteSpace(componentKey))
        {
            return null;
        }

        string resolved = KeyAliases.TryGetValue(componentKey, out var alias) ? alias : componentKey;
        return Components.FirstOrDefault(c => string.Equals(c.ComponentKey, resolved, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsComponentInstalled(string componentKey)
    {
        var comp = GetComponent(componentKey);
        return comp != null && comp.IsInstalled();
    }

    public static IEnumerable<RuntimeComponentManifest> GetMissingComponents(bool includeOptional = false)
    {
        return Components.Where(c => (!c.IsOptional || includeOptional) && !c.IsInstalled());
    }
}
