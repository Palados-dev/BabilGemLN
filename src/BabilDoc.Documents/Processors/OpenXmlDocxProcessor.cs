namespace BabilDoc.Documents.Processors;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using BabilDoc.Documents.Typography;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

/// <summary>
/// Translates .docx documents natively via DocumentFormat.OpenXml while preserving styles, tables, headers, footers, hyperlinks, and images.
/// </summary>
public sealed class OpenXmlDocxProcessor : IDocumentProcessor
{
    private readonly TypographyFitter _typographyFitter = new();

    public bool EnableTypographyFitting { get; set; } = true;
    public IReadOnlyList<string> SupportedExtensions { get; } = [".docx"];

    public async Task<bool> ProcessDocumentAsync(
        string sourcePath,
        string targetPath,
        TranslationRequest translationOptions,
        ITranslationEngine engine,
        IProgress<float>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentNullException.ThrowIfNull(translationOptions);
        ArgumentNullException.ThrowIfNull(engine);

        string? outDir = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        File.Copy(sourcePath, targetPath, overwrite: true);
        progress?.Report(0.05f);

        using var wordDoc = WordprocessingDocument.Open(targetPath, isEditable: true);
        var mainPart = wordDoc.MainDocumentPart;
        if (mainPart?.Document?.Body == null)
        {
            return false;
        }

        // Collect all translatable paragraphs across body, tables, headers, and footers.
        var allParagraphs = new List<Paragraph>();
        allParagraphs.AddRange(mainPart.Document.Body.Descendants<Paragraph>());

        foreach (var headerPart in mainPart.HeaderParts)
        {
            if (headerPart.Header != null)
            {
                allParagraphs.AddRange(headerPart.Header.Descendants<Paragraph>());
            }
        }

        foreach (var footerPart in mainPart.FooterParts)
        {
            if (footerPart.Footer != null)
            {
                allParagraphs.AddRange(footerPart.Footer.Descendants<Paragraph>());
            }
        }

        var targets = new List<(Paragraph Para, string OriginalText)>();
        foreach (var p in allParagraphs)
        {
            string text = ExtractParagraphText(p);
            if (!string.IsNullOrWhiteSpace(text))
            {
                targets.Add((p, text));
            }
        }

        if (targets.Count > 0)
        {
            var sourceTexts = targets.Select(t => t.OriginalText).ToList();
            var translatedTexts = await SubtitleAndTextProcessor.TranslateChunkedAsync(
                sourceTexts,
                translationOptions,
                engine,
                progress,
                ct).ConfigureAwait(false);

            for (int i = 0; i < targets.Count; i++)
            {
                var (para, origText) = targets[i];
                string translated = translatedTexts[i];
                ApplyTranslatedTextToParagraph(para, translated);

                if (EnableTypographyFitting && origText.Length > 0 && translated.Length > origText.Length)
                {
                    _typographyFitter.FitParagraph(para, translated.Length, origText.Length);
                }
            }
        }

        if (EnableTypographyFitting)
        {
            foreach (var table in mainPart.Document.Body.Descendants<Table>())
            {
                _typographyFitter.FitTable(table);
            }
        }

        mainPart.Document.Save();
        foreach (var hp in mainPart.HeaderParts) hp.Header?.Save();
        foreach (var fp in mainPart.FooterParts) fp.Footer?.Save();

        progress?.Report(1.0f);
        return true;
    }

    private static string ExtractParagraphText(Paragraph paragraph)
    {
        var texts = paragraph.Descendants<Text>().Select(t => t.Text);
        return string.Concat(texts).Trim();
    }

    private static void ApplyTranslatedTextToParagraph(Paragraph paragraph, string translatedText)
    {
        // Preserve hyperlinks and embedded drawings/images by only replacing Text nodes in non-drawing runs.
        var runsWithText = paragraph.Descendants<Run>()
            .Where(r => r.Elements<Text>().Any() && !r.Descendants<Drawing>().Any())
            .ToList();

        if (runsWithText.Count == 0)
        {
            return;
        }

        var firstRun = runsWithText[0];
        var firstText = firstRun.Elements<Text>().First();
        firstText.Text = translatedText;
        firstText.Space = SpaceProcessingModeValues.Preserve;

        // Clear extra text nodes in first run.
        foreach (var extraText in firstRun.Elements<Text>().Skip(1).ToList())
        {
            extraText.Remove();
        }

        // Empty text from subsequent runs while leaving non-text elements (e.g. breaks, tabs) untouched.
        foreach (var run in runsWithText.Skip(1))
        {
            foreach (var t in run.Elements<Text>().ToList())
            {
                t.Text = string.Empty;
            }
        }
    }
}
