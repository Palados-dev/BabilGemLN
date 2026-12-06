namespace BabilDoc.Documents;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Models;
using BabilDoc.Core.Project;
using BabilDoc.Core.Services;
using BabilDoc.Documents.Export;
using BabilDoc.Documents.Processors;
using BabilDoc.Documents.Subtitles;

/// <summary>
/// Routes supported document extensions (.pdf, .docx, .pptx, .xlsx, .ass, .ssa, .srt, .vtt, .txt, .md)
/// to their concrete pure-C# processor and loads editable Studio projects.
/// </summary>
public sealed class DocumentProcessorRouter
{
    public PdfDocumentProcessor PdfProcessor { get; } = new();
    private readonly OpenXmlDocxProcessor _docxProcessor = new();
    private readonly OpenXmlPptxProcessor _pptxProcessor = new();
    private readonly OpenXmlXlsxProcessor _xlsxProcessor = new();
    private readonly AssSubtitleProcessor _assProcessor = new();
    private readonly SubtitleAndTextProcessor _textProcessor = new();

    private readonly IReadOnlyList<IDocumentProcessor> _allProcessors;

    public DocumentProcessorRouter()
    {
        _allProcessors = [PdfProcessor, _docxProcessor, _pptxProcessor, _xlsxProcessor, _assProcessor, _textProcessor];
    }

    public IReadOnlyList<string> SupportedExtensions =>
        _allProcessors.SelectMany(p => p.SupportedExtensions).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public bool IsSupported(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        string ext = Path.GetExtension(filePath);
        return SupportedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase) ||
               ext.Equals(".bdoc", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".epub", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".html", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".htm", StringComparison.OrdinalIgnoreCase);
    }

    public IDocumentProcessor? ResolveProcessor(string filePath, AppSettings? settings = null)
    {
        if (settings != null)
        {
            PdfProcessor.GenerateBilingualPdf = settings.GenerateBilingualPdf;
            PdfProcessor.EnableTypographyFitting = settings.EnableTypographyFitting;
            PdfProcessor.LayoutMode = string.Equals(settings.PdfLayoutMode, "coordinate_fit", StringComparison.OrdinalIgnoreCase)
                ? PdfLayoutMode.CoordinateFit
                : PdfLayoutMode.FlowBook;
            _docxProcessor.EnableTypographyFitting = settings.EnableTypographyFitting;
            _pptxProcessor.EnableTypographyFitting = settings.EnableTypographyFitting;
        }

        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        return _allProcessors.FirstOrDefault(p => p.SupportedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase));
    }

    public BabilDocumentProject LoadEditableProject(string filePath, string sourceLang, string targetLang)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext == ".bdoc")
        {
            var loaded = BabilDocumentProject.LoadFromBdoc(filePath);
            if (SubtitleProjectService.NeedsLegacySubtitleMigration(loaded))
            {
                if (loaded.OriginalFileBytes.Length > 0)
                {
                    return SubtitleProjectService.LoadSubtitleProjectFromBytes(
                        loaded.OriginalFileBytes,
                        loaded.Title,
                        loaded.SourcePath,
                        loaded.SourceExtension,
                        loaded.SourceLanguage,
                        loaded.TargetLanguage);
                }
                if (File.Exists(loaded.SourcePath))
                {
                    return SubtitleProjectService.LoadSubtitleProject(loaded.SourcePath, loaded.SourceLanguage, loaded.TargetLanguage);
                }
            }
            return loaded;
        }

        if (SubtitleProjectService.IsSubtitleExtension(ext))
        {
            return SubtitleProjectService.LoadSubtitleProject(filePath, sourceLang, targetLang);
        }

        if (ext == ".pdf")
        {
            return PdfProcessor.LoadProject(filePath, sourceLang, targetLang);
        }

        if (ext == ".docx")
        {
            return FlowDocumentConverter.LoadDocxToProject(filePath, sourceLang, targetLang);
        }

        if (ext == ".epub")
        {
            return FlowDocumentConverter.LoadEpubToProject(filePath, sourceLang, targetLang);
        }

        if (ext == ".html" || ext == ".htm")
        {
            return FlowDocumentConverter.LoadHtmlToProject(filePath, sourceLang, targetLang);
        }

        if (ext == ".pptx")
        {
            return FlowDocumentConverter.LoadPptxToProject(filePath, sourceLang, targetLang);
        }

        // Load plain text/subtitle/markdown files as an editable single-page block project for Studio editing.
        var project = BabilDocumentProject.CreateFromSourceFile(filePath, sourceLang, targetLang);
        var page = new DocumentPageModel { PageIndex = 0, WidthPt = 595, HeightPt = 842 };
        string content = File.ReadAllText(filePath);
        string[] paragraphs = content.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        double y = 40;
        foreach (string para in paragraphs)
        {
            page.TextBlocks.Add(new EditableTextBlock
            {
                PageIndex = 0,
                Left = 45,
                Top = y,
                Width = 505,
                Height = 36,
                OriginalLeft = 45,
                OriginalTop = y,
                OriginalWidth = 505,
                OriginalHeight = 36,
                OriginalText = para.Trim(),
                FontSizePt = 11,
                OriginalFontSizePt = 11
            });
            y += 46;
        }
        project.Pages.Add(page);
        project.CaptureSnapshot("Ilk An (Orijinal Belge)");
        return project;
    }

    public static string BuildDefaultTargetPath(string sourcePath, string targetLang, AppSettings? settings = null)
    {
        string exportDir = !string.IsNullOrWhiteSpace(settings?.DefaultExportDirectory)
            ? settings.DefaultExportDirectory
            : PortableSandboxManager.ExportsDir;

        Directory.CreateDirectory(exportDir);

        string name = Path.GetFileNameWithoutExtension(sourcePath);
        string ext = Path.GetExtension(sourcePath);
        string suffix = settings?.GenerateBilingualPdf == true && ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
            ? $"_{targetLang}_bilingual"
            : $"_{targetLang}";

        return Path.Combine(exportDir, $"{name}{suffix}{ext}");
    }

    public async Task<(bool Success, string OutputPath)> ProcessFileAsync(
        string sourcePath,
        string? explicitTargetPath,
        TranslationRequest request,
        ITranslationEngine engine,
        AppSettings? settings = null,
        IProgress<float>? progress = null,
        CancellationToken ct = default)
    {
        var processor = ResolveProcessor(sourcePath, settings)
            ?? throw new NotSupportedException($"Unsupported document format: '{Path.GetExtension(sourcePath)}'");

        string targetPath = string.IsNullOrWhiteSpace(explicitTargetPath)
            ? BuildDefaultTargetPath(sourcePath, request.TargetLanguage, settings)
            : explicitTargetPath;

        bool ok = await processor.ProcessDocumentAsync(sourcePath, targetPath, request, engine, progress, ct).ConfigureAwait(false);
        return (ok, targetPath);
    }
}
