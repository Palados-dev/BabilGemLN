using System.Text.Json;
using BabilDoc.Core.Contracts;
using BabilDoc.Infrastructure.Downloader;

namespace BabilDoc.UnitTests;

public class ContractsSerializationTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    [Fact]
    public void ExtractedAsset_SerializationRoundtrip_PreservesAllFields()
    {
        var original = new ExtractedAsset
        {
            Id = "asset-001",
            PageNumber = 3,
            Category = AssetCategory.TextBearingImage,
            SourcePath = @"C:\docs\source.pdf",
            Data = [0x01, 0x02, 0x03, 0xFF],
            Width = 1920,
            Height = 1080,
            Sha256Hash = "ABCDEF123456",
            PageOccurrences = [1, 3, 5],
            DetectedTextRegions =
            [
                new TextBlockRegion
                {
                    Id = 1,
                    RawText = "Hello",
                    TranslatedText = "Merhaba",
                    Confidence = 0.98f
                }
            ],
            OcrDetectedText = "Hello World",
            TranslatedText = "Merhaba Dunya",
            InpaintedImageData = [0xAA, 0xBB]
        };

        var json = JsonSerializer.Serialize(original, JsonOptions);
        var deserialized = JsonSerializer.Deserialize<ExtractedAsset>(json, JsonOptions);

        Assert.NotNull(deserialized);
        Assert.Equal(original.Id, deserialized.Id);
        Assert.Equal(original.PageNumber, deserialized.PageNumber);
        Assert.Equal(original.Category, deserialized.Category);
        Assert.Equal(original.SourcePath, deserialized.SourcePath);
        Assert.Equal(original.Data, deserialized.Data);
        Assert.Equal(original.Width, deserialized.Width);
        Assert.Equal(original.Height, deserialized.Height);
        Assert.Equal(original.Sha256Hash, deserialized.Sha256Hash);
        Assert.Equal(original.PageOccurrences, deserialized.PageOccurrences);
        Assert.Single(deserialized.DetectedTextRegions);
        Assert.Equal("Hello", deserialized.DetectedTextRegions[0].RawText);
        Assert.Equal("Merhaba", deserialized.DetectedTextRegions[0].TranslatedText);
        Assert.Equal(original.OcrDetectedText, deserialized.OcrDetectedText);
        Assert.Equal(original.TranslatedText, deserialized.TranslatedText);
        Assert.Equal(original.InpaintedImageData, deserialized.InpaintedImageData);
    }

    [Fact]
    public void TextBlockRegion_SerializationRoundtrip_PreservesAllFields()
    {
        var original = new TextBlockRegion
        {
            Id = 42,
            X = 10.5f,
            Y = 20.5f,
            Width = 150.0f,
            Height = 45.0f,
            PolygonPoints =
            [
                [10.5f, 20.5f],
                [160.5f, 20.5f],
                [160.5f, 65.5f],
                [10.5f, 65.5f]
            ],
            RawText = "Sample Text",
            TranslatedText = "Ornek Metin",
            Confidence = 0.95f,
            FontName = "Liberation Sans",
            FontSize = 14.5f,
            TextColorHex = "#112233",
            BgColorHex = "#FFEECC",
            IsVertical = true
        };

        var json = JsonSerializer.Serialize(original, JsonOptions);
        var deserialized = JsonSerializer.Deserialize<TextBlockRegion>(json, JsonOptions);

        Assert.NotNull(deserialized);
        Assert.Equal(original.Id, deserialized.Id);
        Assert.Equal(original.X, deserialized.X);
        Assert.Equal(original.Y, deserialized.Y);
        Assert.Equal(original.Width, deserialized.Width);
        Assert.Equal(original.Height, deserialized.Height);
        Assert.Equal(4, deserialized.PolygonPoints.Length);
        Assert.Equal(original.RawText, deserialized.RawText);
        Assert.Equal(original.TranslatedText, deserialized.TranslatedText);
        Assert.Equal(original.Confidence, deserialized.Confidence);
        Assert.Equal(original.FontName, deserialized.FontName);
        Assert.Equal(original.FontSize, deserialized.FontSize);
        Assert.Equal(original.TextColorHex, deserialized.TextColorHex);
        Assert.Equal(original.BgColorHex, deserialized.BgColorHex);
        Assert.Equal(original.IsVertical, deserialized.IsVertical);
    }

    [Fact]
    public void TranslationRequest_SerializationRoundtrip_PreservesAllFields()
    {
        var original = new TranslationRequest
        {
            RequestId = "req-999",
            SourceLanguage = "ja",
            TargetLanguage = "tr",
            Texts = ["こんにちは", "さようなら"],
            EngineName = "dual_stage",
            UseDualStage = true,
            Stage1Engine = "llama_vulkan",
            Stage2Engine = "google_fast_api",
            Stage1TargetLang = "en",
            UseGlossary = true,
            UseTranslationMemory = true
        };

        var json = JsonSerializer.Serialize(original, JsonOptions);
        var deserialized = JsonSerializer.Deserialize<TranslationRequest>(json, JsonOptions);

        Assert.NotNull(deserialized);
        Assert.Equal(original.RequestId, deserialized.RequestId);
        Assert.Equal(original.SourceLanguage, deserialized.SourceLanguage);
        Assert.Equal(original.TargetLanguage, deserialized.TargetLanguage);
        Assert.Equal(original.Texts, deserialized.Texts);
        Assert.Equal(original.EngineName, deserialized.EngineName);
        Assert.True(deserialized.UseDualStage);
        Assert.Equal(original.Stage1Engine, deserialized.Stage1Engine);
        Assert.Equal(original.Stage2Engine, deserialized.Stage2Engine);
        Assert.Equal(original.Stage1TargetLang, deserialized.Stage1TargetLang);
        Assert.True(deserialized.UseGlossary);
        Assert.True(deserialized.UseTranslationMemory);
    }

    [Fact]
    public void TranslationResult_SerializationRoundtrip_PreservesAllFields()
    {
        var original = new TranslationResult
        {
            RequestId = "req-999",
            IsSuccess = true,
            TranslatedTexts = ["Merhaba", "Gorusuruz"],
            EngineUsed = "dual_stage",
            ElapsedMilliseconds = 145.8,
            ErrorMessage = null,
            FromTranslationMemory = false
        };

        var json = JsonSerializer.Serialize(original, JsonOptions);
        var deserialized = JsonSerializer.Deserialize<TranslationResult>(json, JsonOptions);

        Assert.NotNull(deserialized);
        Assert.Equal(original.RequestId, deserialized.RequestId);
        Assert.True(deserialized.IsSuccess);
        Assert.Equal(original.TranslatedTexts, deserialized.TranslatedTexts);
        Assert.Equal(original.EngineUsed, deserialized.EngineUsed);
        Assert.Equal(original.ElapsedMilliseconds, deserialized.ElapsedMilliseconds);
        Assert.Null(deserialized.ErrorMessage);
        Assert.False(deserialized.FromTranslationMemory);
    }

    [Fact]
    public void DownloadTelemetryItem_SerializationRoundtrip_PreservesAllFields()
    {
        var original = new DownloadTelemetryItem
        {
            ComponentKey = "hy-mt2-1.8b-gguf",
            Title = "Hy-MT2 1.8B GGUF Model",
            SourceUrl = "https://huggingface.co/fake/model.gguf",
            LocalTargetPath = @"models\llm\hy_mt2.gguf",
            BytesReceived = 500_000_000,
            TotalBytes = 1_250_000_000,
            ProgressPercentage = 40.0,
            SpeedMBps = 15.6,
            EstimatedTimeRemaining = TimeSpan.FromSeconds(48),
            StageStatus = "Downloading"
        };

        var json = JsonSerializer.Serialize(original, JsonOptions);
        var deserialized = JsonSerializer.Deserialize<DownloadTelemetryItem>(json, JsonOptions);

        Assert.NotNull(deserialized);
        Assert.Equal(original.ComponentKey, deserialized.ComponentKey);
        Assert.Equal(original.Title, deserialized.Title);
        Assert.Equal(original.SourceUrl, deserialized.SourceUrl);
        Assert.Equal(original.LocalTargetPath, deserialized.LocalTargetPath);
        Assert.Equal(original.BytesReceived, deserialized.BytesReceived);
        Assert.Equal(original.TotalBytes, deserialized.TotalBytes);
        Assert.Equal(original.ProgressPercentage, deserialized.ProgressPercentage);
        Assert.Equal(original.SpeedMBps, deserialized.SpeedMBps);
        Assert.Equal(original.EstimatedTimeRemaining, deserialized.EstimatedTimeRemaining);
        Assert.Equal(original.StageStatus, deserialized.StageStatus);
    }

    [Fact]
    public void RuntimeComponentRegistry_DefinesAllRequiredComponents()
    {
        var components = RuntimeComponentRegistry.GetAllComponents();
        var keys = components.Select(c => c.ComponentKey).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Contains("llama-vulkan-win64", keys);
        Assert.Contains("onnx-directml-win64", keys);
        Assert.Contains("pdfium-win64", keys);
        Assert.Contains("libreoffice-portable", keys);
        Assert.Contains("nodejs-portable", keys);
        Assert.Contains("ppocr-v6-models", keys);
        Assert.Contains("aot-gan-onnx", keys);
        Assert.Contains("lama-dml-onnx", keys);
        Assert.Contains("hy-mt3-1.8b-gguf", keys);
        Assert.Contains("hy-mt3-7b-gguf", keys);
        Assert.Contains("gemma-4-e2b-gguf", keys);
        Assert.Contains("gemma-4-e4b-gguf", keys);
        Assert.Contains("plamo-3-0.8b-gguf", keys);
        Assert.Contains("plamo-3-2b-gguf", keys);
        Assert.NotNull(RuntimeComponentRegistry.GetComponent("hy-mt2-1.8b-gguf"));
    }
}
