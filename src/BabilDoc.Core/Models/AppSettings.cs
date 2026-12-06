namespace BabilDoc.Core.Models;

/// <summary>
/// Portable studio configuration persisted inside AppRoot/config/settings.json.
/// </summary>
public sealed class AppSettings
{
    public string PrimaryEngine { get; set; } = "browser_google";
    public string FallbackEngine { get; set; } = "gtranslate_google";
    public string SourceLanguage { get; set; } = "auto";
    public string TargetLanguage { get; set; } = "tr";

    public bool UseDualStage { get; set; }
    public string Stage1Engine { get; set; } = "browser_google";
    public string Stage2Engine { get; set; } = "gtranslate_google";
    public string Stage1TargetLang { get; set; } = "en";

    public bool UseGlossary { get; set; } = true;
    public bool UseTranslationMemory { get; set; } = true;

    /// <summary>
    /// Browser preference for CDP translation: "auto" (Chrome -> Edge), "chrome", "edge", or "custom".
    /// </summary>
    public string BrowserPreference { get; set; } = "auto";
    public string CustomBrowserPath { get; set; } = string.Empty;
    public bool BrowserDaemonMode { get; set; } = true;
    public int BrowserTimeoutSeconds { get; set; } = 18;

    /// <summary>
    /// Optional read-only shared models directory (e.g., BabilGemV5Lite/models).
    /// </summary>
    public string ExternalModelsDirectory { get; set; } = string.Empty;
    public string ActiveLocalModel { get; set; } = "Hy-MT3-1.8B-Q4_K_M.gguf";
    public int LocalGpuLayers { get; set; } = -1;
    public int LocalContextSize { get; set; } = 4096;

    /// <summary>
    /// Document processing options.
    /// PdfLayoutMode: "flow_book" (PDF -> Flow DOCX/EPUB -> Clean Paginated PDF) or "coordinate_fit" (Fixed Box + Font Fit).
    /// </summary>
    public string PdfLayoutMode { get; set; } = "flow_book";
    public string UiLanguage { get; set; } = "tr"; // tr | en
    public bool PdfMatchUiTheme { get; set; }
    public string PdfCustomInkHex { get; set; } = string.Empty;
    public bool GenerateBilingualPdf { get; set; }
    public bool EnableTypographyFitting { get; set; } = true;
    public bool EnableExportCompression { get; set; } = false;
    public bool ConvertPngToJpegOnExport { get; set; } = true;
    public int ExportJpegQuality { get; set; } = 75;
    public int ExportMaxImagePx { get; set; } = 1600;
    public string DefaultExportDirectory { get; set; } = string.Empty;
}
