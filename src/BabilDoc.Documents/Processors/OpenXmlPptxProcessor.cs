namespace BabilDoc.Documents.Processors;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using DocumentFormat.OpenXml.Packaging;
using A = DocumentFormat.OpenXml.Drawing;

/// <summary>
/// Translates .pptx presentations natively via DocumentFormat.OpenXml across all slides and speaker notes.
/// </summary>
public sealed class OpenXmlPptxProcessor : IDocumentProcessor
{
    public bool EnableTypographyFitting { get; set; } = true;
    public IReadOnlyList<string> SupportedExtensions { get; } = [".pptx"];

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

        using var pptDoc = PresentationDocument.Open(targetPath, isEditable: true);
        var presPart = pptDoc.PresentationPart;
        if (presPart == null)
        {
            return false;
        }

        var targets = new List<(A.Paragraph Paragraph, string OriginalText)>();
        foreach (var slidePart in presPart.SlideParts)
        {
            if (slidePart.Slide != null)
            {
                CollectDrawingParagraphs(slidePart.Slide.Descendants<A.Paragraph>(), targets);
            }

            if (slidePart.NotesSlidePart?.NotesSlide != null)
            {
                CollectDrawingParagraphs(slidePart.NotesSlidePart.NotesSlide.Descendants<A.Paragraph>(), targets);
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
                ApplyTranslatedText(para, translated, origText.Length);
            }
        }

        foreach (var slidePart in presPart.SlideParts)
        {
            slidePart.Slide?.Save();
            slidePart.NotesSlidePart?.NotesSlide?.Save();
        }

        progress?.Report(1.0f);
        return true;
    }

    private static void CollectDrawingParagraphs(
        IEnumerable<A.Paragraph> paragraphs,
        List<(A.Paragraph Paragraph, string OriginalText)> targets)
    {
        foreach (var p in paragraphs)
        {
            string combined = string.Concat(p.Elements<A.Run>().Select(r => r.Text?.Text ?? string.Empty)).Trim();
            if (!string.IsNullOrWhiteSpace(combined))
            {
                targets.Add((p, combined));
            }
        }
    }

    private void ApplyTranslatedText(A.Paragraph paragraph, string translated, int originalLength)
    {
        var runs = paragraph.Elements<A.Run>().Where(r => r.Text != null).ToList();
        if (runs.Count == 0)
        {
            return;
        }

        runs[0].Text!.Text = translated;

        if (EnableTypographyFitting && originalLength > 0 && translated.Length > originalLength * 1.25)
        {
            var rPr = runs[0].RunProperties;
            if (rPr?.FontSize?.HasValue == true)
            {
                // PowerPoint font sizes are stored in hundredths of a point (1200 = 12pt).
                int origSize = rPr.FontSize.Value;
                double ratio = (double)translated.Length / originalLength;
                int shrunk = (int)Math.Round(origSize / Math.Min(1.35, Math.Sqrt(ratio)));
                int floor = Math.Max(650, (int)Math.Round(origSize * 0.72));
                rPr.FontSize = Math.Max(floor, shrunk);
            }
        }

        foreach (var extraRun in runs.Skip(1))
        {
            extraRun.Text!.Text = string.Empty;
        }
    }
}
