namespace BabilDoc.Documents.Export;

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Project;
using BabilDoc.Documents.Pdf;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using SkiaSharp;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;

/// <summary>
/// Pure-C# bidirectional document converter supporting DOCX, EPUB 3, Clean Flow PDF, HTML5, Markdown, TXT, and PPTX loading,
/// with optional image/stream compression (PNG -> JPEG + PDF Flate BestCompression) when opted in.
/// </summary>
public static partial class FlowDocumentConverter
{
    [GeneratedRegex(@"<script[\s\S]*?</script>|<style[\s\S]*?</style>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlScriptStyleRegex();

    [GeneratedRegex(@"</?(p|div|h[1-6]|br|li|tr|section|article)[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlBlockBreakRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    /// <summary>
    /// Exports the project as an editable Word (.docx) document preserving paragraphs, indents, typography, and embedded illustrations.
    /// </summary>
    public static void ExportToDocx(BabilDocumentProject project, string targetDocxPath, ExportCompressionOptions? compression = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDocxPath);
        EnsureParentDir(targetDocxPath);

        using var wordDoc = WordprocessingDocument.Create(targetDocxPath, WordprocessingDocumentType.Document);
        var mainPart = wordDoc.AddMainDocumentPart();
        var body = new Body();

        var orderedBlocks = CollectOrderedBlocks(project);
        var imagesByPage = project.Pages
            .GroupBy(p => p.SourceOriginalPageIndex)
            .ToDictionary(g => g.Key, g => g.SelectMany(p => p.ImageElements).ToList());

        uint docImgId = 1;
        int lastOrigPage = -1;

        foreach (var block in orderedBlocks)
        {
            if (block.OriginalPageIndex != lastOrigPage)
            {
                lastOrigPage = block.OriginalPageIndex;
                AppendPageImagesToWordBody(mainPart, body, imagesByPage, lastOrigPage, compression, ref docImgId);
            }

            string text = block.ActiveDisplayText;
            if (string.IsNullOrWhiteSpace(text)) continue;

            var pPr = new ParagraphProperties
            {
                SpacingBetweenLines = new SpacingBetweenLines
                {
                    After = "160",
                    Line = ((int)Math.Round(Math.Clamp(block.LineHeightMultiplier, 1.1, 2.2) * 240)).ToString(),
                    LineRule = LineSpacingRuleValues.Auto
                }
            };

            if (block.FirstLineIndentPt > 2)
            {
                pPr.Indentation = new Indentation { FirstLine = ((int)Math.Round(block.FirstLineIndentPt * 20)).ToString() };
            }

            pPr.Justification = new Justification
            {
                Val = block.Alignment switch
                {
                    TextBlockAlignment.Center => JustificationValues.Center,
                    TextBlockAlignment.Right => JustificationValues.Right,
                    TextBlockAlignment.Justify => JustificationValues.Both,
                    _ => JustificationValues.Left
                }
            };

            var rPr = new RunProperties
            {
                RunFonts = new RunFonts { Ascii = block.FontFamily, HighAnsi = block.FontFamily, ComplexScript = block.FontFamily },
                FontSize = new FontSize { Val = Math.Max(14, (int)Math.Round(block.FontSizePt * 2)).ToString() },
                Color = new Color { Val = CleanHex(block.TextColorHex, "111111") }
            };
            if (block.IsBold) rPr.Bold = new Bold();
            if (block.IsItalic) rPr.Italic = new Italic();

            var run = new Run(rPr, new Text(text) { Space = SpaceProcessingModeValues.Preserve });
            body.Append(new Paragraph(pPr, run));
        }

        // Append any illustration-only pages that had no text blocks (e.g., Light Novel cover/full-page art).
        foreach (int pKey in imagesByPage.Keys.OrderBy(k => k))
        {
            if (!orderedBlocks.Any(b => b.OriginalPageIndex == pKey))
            {
                AppendPageImagesToWordBody(mainPart, body, imagesByPage, pKey, compression, ref docImgId);
            }
        }

        mainPart.Document = new Document(body);
        mainPart.Document.Save();
    }

    /// <summary>
    /// Exports the project as a standards-compliant EPUB 3 (.epub) e-book with embedded CSS typography and optional image compression.
    /// </summary>
    public static void ExportToEpub(BabilDocumentProject project, string targetEpubPath, ExportCompressionOptions? compression = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetEpubPath);
        EnsureParentDir(targetEpubPath);

        string bookTitle = Path.GetFileNameWithoutExtension(project.Title);
        string lang = string.IsNullOrWhiteSpace(project.TargetLanguage) ? "tr" : project.TargetLanguage;
        var orderedBlocks = CollectOrderedBlocks(project);
        var refBlock = orderedBlocks.FirstOrDefault();
        string baseFont = refBlock?.FontFamily ?? "Georgia";
        double baseSize = refBlock?.FontSizePt ?? 12.0;
        double baseLine = refBlock?.LineHeightMultiplier ?? 1.6;
        var zipLevel = compression?.EnableCompression == true ? CompressionLevel.SmallestSize : CompressionLevel.Optimal;

        string tempPath = targetEpubPath + ".tmp";
        using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            // 1. mimetype MUST be the first entry stored without compression per EPUB 3 specification.
            var mimeEntry = zip.CreateEntry("mimetype", CompressionLevel.NoCompression);
            using (var w = new StreamWriter(mimeEntry.Open(), new UTF8Encoding(false)))
            {
                w.Write("application/epub+zip");
            }

            // 2. META-INF/container.xml
            WriteZipUtf8(zip, "META-INF/container.xml", """
                <?xml version="1.0" encoding="UTF-8"?>
                <container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
                  <rootfiles>
                    <rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/>
                  </rootfiles>
                </container>
                """, zipLevel);

            // 3. OEBPS/styles.css
            WriteZipUtf8(zip, "OEBPS/styles.css",
                $"body {{ font-family: '{baseFont}', Georgia, serif; font-size: {baseSize:F1}pt; line-height: {baseLine:F2}; margin: 5% 6%; color: #111; }}\n" +
                "p { margin: 0 0 0.7em 0; }\n" +
                "p.indented { text-indent: 1.5em; }\n" +
                "p.center { text-align: center; text-indent: 0; }\n" +
                "p.right { text-align: right; text-indent: 0; }\n" +
                "img.embedded { max-width: 100%; height: auto; display: block; margin: 1em auto; }\n", zipLevel);

            // 4. Embed unique images into OEBPS/images/ (compressed to JPEG when compression enabled).
            var imageManifestItems = new StringBuilder();
            var pageImages = new Dictionary<int, List<string>>();
            int imgCounter = 0;

            foreach (var page in project.Pages)
            {
                foreach (var img in page.ImageElements)
                {
                    byte[]? rawBytes = img.GetActivePngBytes();
                    if (rawBytes == null || rawBytes.Length < 64) continue;

                    byte[] finalBytes = ExportCompressionOptions.OptimizeImageBytes(rawBytes, compression, out string mime, out string ext);
                    imgCounter++;
                    string imgRel = $"images/img_{imgCounter:D3}{ext}";
                    var entry = zip.CreateEntry("OEBPS/" + imgRel, zipLevel);
                    using (var s = entry.Open()) s.Write(finalBytes, 0, finalBytes.Length);
                    imageManifestItems.AppendLine($"    <item id=\"img{imgCounter}\" href=\"{imgRel}\" media-type=\"{mime}\"/>");

                    if (!pageImages.TryGetValue(page.SourceOriginalPageIndex, out var list))
                    {
                        list = new List<string>();
                        pageImages[page.SourceOriginalPageIndex] = list;
                    }
                    list.Add(imgRel);
                }
            }

            // 5. OEBPS/body.xhtml
            var xhtml = new StringBuilder();
            xhtml.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
            xhtml.AppendLine($"<html xmlns=\"http://www.w3.org/1999/xhtml\" xml:lang=\"{WebUtility.HtmlEncode(lang)}\">");
            xhtml.AppendLine($"<head><meta charset=\"UTF-8\"/><title>{WebUtility.HtmlEncode(bookTitle)}</title><link rel=\"stylesheet\" type=\"text/css\" href=\"styles.css\"/></head>");
            xhtml.AppendLine("<body>");

            var emittedImagePages = new HashSet<int>();
            int lastOrigPage = -1;
            foreach (var block in orderedBlocks)
            {
                if (block.OriginalPageIndex != lastOrigPage)
                {
                    lastOrigPage = block.OriginalPageIndex;
                    if (pageImages.TryGetValue(lastOrigPage, out var imgs) && emittedImagePages.Add(lastOrigPage))
                    {
                        foreach (string imgRel in imgs)
                        {
                            xhtml.AppendLine($"  <img class=\"embedded\" src=\"{imgRel}\" alt=\"figure\"/>");
                        }
                    }
                }

                string text = block.ActiveDisplayText;
                if (string.IsNullOrWhiteSpace(text)) continue;

                string cls = block.Alignment switch
                {
                    TextBlockAlignment.Center => " class=\"center\"",
                    TextBlockAlignment.Right => " class=\"right\"",
                    _ => block.FirstLineIndentPt > 4 ? " class=\"indented\"" : string.Empty
                };

                string inner = WebUtility.HtmlEncode(text);
                if (block.IsBold) inner = $"<strong>{inner}</strong>";
                if (block.IsItalic) inner = $"<em>{inner}</em>";
                xhtml.AppendLine($"  <p{cls}>{inner}</p>");
            }

            foreach (var kv in pageImages.OrderBy(k => k.Key))
            {
                if (emittedImagePages.Add(kv.Key))
                {
                    foreach (string imgRel in kv.Value)
                    {
                        xhtml.AppendLine($"  <img class=\"embedded\" src=\"{imgRel}\" alt=\"figure\"/>");
                    }
                }
            }

            xhtml.AppendLine("</body></html>");
            WriteZipUtf8(zip, "OEBPS/body.xhtml", xhtml.ToString(), zipLevel);

            // 6. OEBPS/nav.xhtml
            WriteZipUtf8(zip, "OEBPS/nav.xhtml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
                "<html xmlns=\"http://www.w3.org/1999/xhtml\" xmlns:epub=\"http://www.idpf.org/2007/ops\">\n" +
                "<head><meta charset=\"UTF-8\"/><title>Navigation</title></head>\n" +
                $"<body><nav epub:type=\"toc\"><h1>{WebUtility.HtmlEncode(bookTitle)}</h1><ol><li><a href=\"body.xhtml\">{WebUtility.HtmlEncode(bookTitle)}</a></li></ol></nav></body></html>", zipLevel);

            // 7. OEBPS/content.opf
            string opf = $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="uid">
                  <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                    <dc:identifier id="uid">urn:uuid:{project.ProjectId}</dc:identifier>
                    <dc:title>{WebUtility.HtmlEncode(bookTitle)}</dc:title>
                    <dc:language>{WebUtility.HtmlEncode(lang)}</dc:language>
                    <meta property="dcterms:modified">{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}</meta>
                  </metadata>
                  <manifest>
                    <item id="nav" href="nav.xhtml" media-type="application/xhtml+xml" properties="nav"/>
                    <item id="css" href="styles.css" media-type="text/css"/>
                    <item id="body" href="body.xhtml" media-type="application/xhtml+xml"/>
                {imageManifestItems}  </manifest>
                  <spine>
                    <itemref idref="body"/>
                  </spine>
                </package>
                """;
            WriteZipUtf8(zip, "OEBPS/content.opf", opf, zipLevel);
        }

        if (File.Exists(targetEpubPath)) File.Delete(targetEpubPath);
        File.Move(tempPath, targetEpubPath);
    }

    /// <summary>
    /// Typesets a clean Flow PDF with optional image downscaling, PNG->JPEG conversion, and PDF Flate BestCompression.
    /// </summary>
    public static void ExportToCleanFlowPdf(BabilDocumentProject project, string targetPdfPath, ExportCompressionOptions? compression = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPdfPath);
        SystemFontResolver.EnsureRegistered();
        EnsureParentDir(targetPdfPath);

        double pageW = project.Pages.FirstOrDefault()?.WidthPt ?? 595.0;
        double pageH = project.Pages.FirstOrDefault()?.HeightPt ?? 842.0;

        var orderedBlocks = CollectOrderedBlocks(project);
        double leftMargin = orderedBlocks.Count > 0
            ? Math.Clamp(orderedBlocks.Min(b => b.OriginalLeft), 42.0, pageW * 0.22)
            : 56.0;
        double rightMargin = leftMargin;
        double topMargin = 58.0;
        double bottomMargin = 54.0;
        double contentWidth = Math.Max(200.0, pageW - leftMargin - rightMargin);

        using var outDoc = new PdfDocument();
        ExportCompressionOptions.ApplyPdfCompression(outDoc, compression);

        PdfPage currentPage = AddSizedPage(outDoc, pageW, pageH);
        XGraphics gfx = XGraphics.FromPdfPage(currentPage);
        double cursorY = topMargin;

        try
        {
            var emittedImagePages = new HashSet<int>();
            int lastOrigPage = -1;
            var imagesByPage = project.Pages
                .GroupBy(p => p.SourceOriginalPageIndex)
                .ToDictionary(g => g.Key, g => g.SelectMany(p => p.ImageElements).ToList());

            foreach (var block in orderedBlocks)
            {
                if (!block.IsVisible) continue;

                if (block.OriginalPageIndex != lastOrigPage)
                {
                    lastOrigPage = block.OriginalPageIndex;
                    if (imagesByPage.TryGetValue(lastOrigPage, out var imgs) && emittedImagePages.Add(lastOrigPage))
                    {
                        DrawImagesOnFlowPdf(outDoc, ref currentPage, ref gfx, ref cursorY, imgs, pageW, pageH, leftMargin, topMargin, bottomMargin, contentWidth, compression);
                    }
                }

                string text = block.ActiveDisplayText;
                if (string.IsNullOrWhiteSpace(text)) continue;

                XFontStyle style = (block.IsBold, block.IsItalic) switch
                {
                    (true, true) => XFontStyle.BoldItalic,
                    (true, false) => XFontStyle.Bold,
                    (false, true) => XFontStyle.Italic,
                    _ => XFontStyle.Regular
                };

                string family = string.IsNullOrWhiteSpace(block.FontFamily) ? "Times New Roman" : block.FontFamily;
                double fontSize = Math.Max(6.5, block.FontSizePt);
                double lineMult = Math.Clamp(block.LineHeightMultiplier, 1.15, 2.35);
                var font = new XFont(family, fontSize, style);
                var brush = new XSolidBrush(ParseColor(block.TextColorHex, XColors.Black));
                double lineH = fontSize * lineMult;
                double paraGap = Math.Max(fontSize * 0.65, 8.0);

                var lines = PageFlowReflowEngine.WrapWithIndent(text, contentWidth, block.FirstLineIndentPt, s => gfx.MeasureString(s, font).Width);
                var xFormat = block.Alignment switch
                {
                    TextBlockAlignment.Center => XStringFormats.TopCenter,
                    TextBlockAlignment.Right => XStringFormats.TopRight,
                    _ => XStringFormats.TopLeft
                };

                for (int li = 0; li < lines.Count; li++)
                {
                    if (cursorY + lineH > pageH - bottomMargin)
                    {
                        gfx.Dispose();
                        currentPage = AddSizedPage(outDoc, pageW, pageH);
                        gfx = XGraphics.FromPdfPage(currentPage);
                        cursorY = topMargin;
                    }

                    double indent = (li == 0 && block.Alignment == TextBlockAlignment.Left)
                        ? Math.Min(block.FirstLineIndentPt, contentWidth * 0.20)
                        : 0;

                    gfx.DrawString(
                        lines[li],
                        font,
                        brush,
                        new XRect(leftMargin + indent, cursorY, Math.Max(20, contentWidth - indent), lineH + 2),
                        xFormat);

                    cursorY += lineH;
                }

                cursorY += paraGap;
            }

            foreach (var kv in imagesByPage.OrderBy(k => k.Key))
            {
                if (emittedImagePages.Add(kv.Key))
                {
                    DrawImagesOnFlowPdf(outDoc, ref currentPage, ref gfx, ref cursorY, kv.Value, pageW, pageH, leftMargin, topMargin, bottomMargin, contentWidth, compression);
                }
            }
        }
        finally
        {
            gfx.Dispose();
        }

        outDoc.Save(targetPdfPath);
    }

    /// <summary>
    /// Exports the project as a single self-contained responsive HTML5 book with embedded images (optionally compressed).
    /// </summary>
    public static void ExportToHtml(BabilDocumentProject project, string targetHtmlPath, ExportCompressionOptions? compression = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetHtmlPath);
        EnsureParentDir(targetHtmlPath);

        string title = Path.GetFileNameWithoutExtension(project.Title);
        var orderedBlocks = CollectOrderedBlocks(project);
        var imagesByPage = project.Pages
            .GroupBy(p => p.SourceOriginalPageIndex)
            .ToDictionary(g => g.Key, g => g.SelectMany(p => p.ImageElements).ToList());

        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"tr\"><head><meta charset=\"UTF-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">");
        sb.AppendLine($"<title>{WebUtility.HtmlEncode(title)}</title>");
        sb.AppendLine("<style>body{max-width:780px;margin:40px auto;padding:0 24px;font-family:Georgia,serif;font-size:18px;line-height:1.75;color:#1e293b;background:#fafaf9;}p{margin:0 0 1em;}p.indented{text-indent:1.6em;}p.center{text-align:center;}img{max-width:100%;height:auto;display:block;margin:1.5em auto;border-radius:6px;}</style>");
        sb.AppendLine("</head><body>");

        var emittedImagePages = new HashSet<int>();
        int lastPage = -1;
        foreach (var block in orderedBlocks)
        {
            if (block.OriginalPageIndex != lastPage)
            {
                lastPage = block.OriginalPageIndex;
                if (imagesByPage.TryGetValue(lastPage, out var imgs) && emittedImagePages.Add(lastPage))
                {
                    foreach (var img in imgs)
                    {
                        byte[]? raw = img.GetActivePngBytes();
                        if (raw == null || raw.Length < 64) continue;
                        byte[] opt = ExportCompressionOptions.OptimizeImageBytes(raw, compression, out string mime, out _);
                        sb.AppendLine($"<img src=\"data:{mime};base64,{Convert.ToBase64String(opt)}\" alt=\"illustration\"/>");
                    }
                }
            }

            string text = block.ActiveDisplayText;
            if (string.IsNullOrWhiteSpace(text)) continue;
            string cls = block.Alignment == TextBlockAlignment.Center ? " class=\"center\"" : (block.FirstLineIndentPt > 4 ? " class=\"indented\"" : string.Empty);
            string inner = WebUtility.HtmlEncode(text);
            if (block.IsBold) inner = $"<strong>{inner}</strong>";
            if (block.IsItalic) inner = $"<em>{inner}</em>";
            sb.AppendLine($"<p{cls}>{inner}</p>");
        }

        sb.AppendLine("</body></html>");
        File.WriteAllText(targetHtmlPath, sb.ToString(), new UTF8Encoding(false));
    }

    public static void ExportToMarkdown(BabilDocumentProject project, string targetMdPath)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetMdPath);
        EnsureParentDir(targetMdPath);

        var sb = new StringBuilder();
        sb.AppendLine($"# {Path.GetFileNameWithoutExtension(project.Title)}");
        sb.AppendLine();

        foreach (var block in CollectOrderedBlocks(project))
        {
            string text = block.ActiveDisplayText.Trim();
            if (string.IsNullOrWhiteSpace(text)) continue;

            if (block.IsBold && block.FontSizePt >= 14.5) sb.AppendLine($"## {text}");
            else if (block.IsBold) sb.AppendLine($"**{text}**");
            else if (block.IsItalic) sb.AppendLine($"*{text}*");
            else sb.AppendLine(text);

            sb.AppendLine();
        }

        File.WriteAllText(targetMdPath, sb.ToString().TrimEnd() + Environment.NewLine, new UTF8Encoding(false));
    }

    public static void ExportToPlainText(BabilDocumentProject project, string targetTxtPath)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetTxtPath);
        EnsureParentDir(targetTxtPath);

        var lines = CollectOrderedBlocks(project)
            .Select(b => b.ActiveDisplayText.Trim())
            .Where(t => !string.IsNullOrWhiteSpace(t));

        File.WriteAllText(targetTxtPath, string.Join(Environment.NewLine + Environment.NewLine, lines) + Environment.NewLine, new UTF8Encoding(false));
    }

    // ==================== PURE-C# DOCUMENT LOADERS (DOCX / EPUB / HTML / PPTX -> BabilDocumentProject) ====================

    public static BabilDocumentProject LoadDocxToProject(string docxPath, string sourceLang = "auto", string targetLang = "tr")
    {
        var project = BabilDocumentProject.CreateFromSourceFile(docxPath, sourceLang, targetLang);
        using var wordDoc = WordprocessingDocument.Open(docxPath, false);
        var mainPart = wordDoc.MainDocumentPart;
        var body = mainPart?.Document?.Body;

        var rawParagraphs = new List<(string Text, bool Bold, bool Italic, double FontPt, double IndentPt, TextBlockAlignment Align)>();
        var embeddedImages = new List<byte[]>();

        if (mainPart != null)
        {
            foreach (var imgPart in mainPart.ImageParts)
            {
                using var ms = new MemoryStream();
                using var s = imgPart.GetStream();
                s.CopyTo(ms);
                if (ms.Length > 64) embeddedImages.Add(ms.ToArray());
            }
        }

        if (body != null)
        {
            foreach (var para in body.Elements<Paragraph>())
            {
                string text = para.InnerText.Trim();
                if (string.IsNullOrWhiteSpace(text)) continue;

                var firstRunPr = para.Descendants<RunProperties>().FirstOrDefault();
                bool bold = firstRunPr?.Bold != null;
                bool italic = firstRunPr?.Italic != null;
                double fontPt = 12.0;
                if (firstRunPr?.FontSize?.Val?.Value is string sz && double.TryParse(sz, out double halfPts) && halfPts > 0)
                {
                    fontPt = Math.Clamp(halfPts / 2.0, 8.0, 32.0);
                }

                double indentPt = 0;
                if (para.ParagraphProperties?.Indentation?.FirstLine?.Value is string fl && double.TryParse(fl, out double twips) && twips > 0)
                {
                    indentPt = Math.Clamp(twips / 20.0, 0, 48.0);
                }

                var alignVal = para.ParagraphProperties?.Justification?.Val?.Value;
                var align = alignVal == JustificationValues.Center
                    ? TextBlockAlignment.Center
                    : (alignVal == JustificationValues.Right ? TextBlockAlignment.Right : TextBlockAlignment.Left);

                rawParagraphs.Add((text, bold, italic, fontPt, indentPt, align));
            }
        }

        PopulatePaginatedProject(project, rawParagraphs, embeddedImages);
        project.CaptureSnapshot("İlk An (Orijinal Belge)");
        return project;
    }

    public static BabilDocumentProject LoadEpubToProject(string epubPath, string sourceLang = "auto", string targetLang = "tr")
    {
        var project = BabilDocumentProject.CreateFromSourceFile(epubPath, sourceLang, targetLang);
        var rawParagraphs = new List<(string Text, bool Bold, bool Italic, double FontPt, double IndentPt, TextBlockAlignment Align)>();
        var embeddedImages = new List<byte[]>();

        using (var zip = ZipFile.OpenRead(epubPath))
        {
            var xhtmlEntries = ResolveEpubSpineEntries(zip);
            foreach (var entry in xhtmlEntries)
            {
                using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                string html = reader.ReadToEnd();
                ExtractParagraphsFromHtml(html, rawParagraphs);
            }

            foreach (var imgEntry in zip.Entries.Where(e =>
                e.FullName.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                e.FullName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                e.FullName.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                e.FullName.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)))
            {
                using var ms = new MemoryStream();
                using var s = imgEntry.Open();
                s.CopyTo(ms);
                if (ms.Length > 256) embeddedImages.Add(ms.ToArray());
            }
        }

        PopulatePaginatedProject(project, rawParagraphs, embeddedImages);
        project.CaptureSnapshot("İlk An (Orijinal Belge)");
        return project;
    }

    public static BabilDocumentProject LoadHtmlToProject(string htmlPath, string sourceLang = "auto", string targetLang = "tr")
    {
        var project = BabilDocumentProject.CreateFromSourceFile(htmlPath, sourceLang, targetLang);
        var rawParagraphs = new List<(string Text, bool Bold, bool Italic, double FontPt, double IndentPt, TextBlockAlignment Align)>();
        ExtractParagraphsFromHtml(File.ReadAllText(htmlPath, Encoding.UTF8), rawParagraphs);
        PopulatePaginatedProject(project, rawParagraphs, []);
        project.CaptureSnapshot("İlk An (Orijinal Belge)");
        return project;
    }

    public static BabilDocumentProject LoadPptxToProject(string pptxPath, string sourceLang = "auto", string targetLang = "tr")
    {
        var project = BabilDocumentProject.CreateFromSourceFile(pptxPath, sourceLang, targetLang);
        using var presDoc = PresentationDocument.Open(pptxPath, false);
        var slideParts = presDoc.PresentationPart?.SlideParts.ToList() ?? [];

        int pageIdx = 0;
        foreach (var slidePart in slideParts)
        {
            var page = new DocumentPageModel { PageIndex = pageIdx, SourceOriginalPageIndex = pageIdx, WidthPt = 720, HeightPt = 540 };
            double y = 52;
            foreach (var para in slidePart.Slide.Descendants<A.Paragraph>())
            {
                string text = string.Concat(para.Descendants<A.Text>().Select(t => t.Text)).Trim();
                if (string.IsNullOrWhiteSpace(text)) continue;

                page.TextBlocks.Add(new EditableTextBlock
                {
                    PageIndex = pageIdx,
                    OriginalPageIndex = pageIdx,
                    Left = 48,
                    OriginalLeft = 48,
                    Top = y,
                    OriginalTop = y,
                    Width = 624,
                    OriginalWidth = 624,
                    Height = 36,
                    OriginalHeight = 36,
                    OriginalText = text,
                    FontFamily = "Segoe UI",
                    OriginalFontFamily = "Segoe UI",
                    FontSizePt = y < 90 ? 18 : 13,
                    OriginalFontSizePt = y < 90 ? 18 : 13,
                    IsBold = y < 90,
                    OriginalIsBold = y < 90,
                    LineHeightMultiplier = 1.4,
                    OriginalLineHeightMultiplier = 1.4
                });
                y += 44;
            }
            project.Pages.Add(page);
            pageIdx++;
        }

        if (project.Pages.Count == 0)
        {
            project.Pages.Add(new DocumentPageModel { PageIndex = 0, SourceOriginalPageIndex = 0, WidthPt = 720, HeightPt = 540 });
        }
        project.CaptureSnapshot("İlk An (Orijinal Belge)");
        return project;
    }

    private static List<ZipArchiveEntry> ResolveEpubSpineEntries(ZipArchive zip)
    {
        var opfEntry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".opf", StringComparison.OrdinalIgnoreCase));
        if (opfEntry != null)
        {
            try
            {
                using var s = opfEntry.Open();
                var doc = XDocument.Load(s);
                string baseDir = Path.GetDirectoryName(opfEntry.FullName)?.Replace('\\', '/') ?? string.Empty;
                var manifest = doc.Descendants().Where(el => el.Name.LocalName == "item")
                    .Where(el => el.Attribute("id") != null && el.Attribute("href") != null)
                    .ToDictionary(el => el.Attribute("id")!.Value, el => el.Attribute("href")!.Value);

                var ordered = new List<ZipArchiveEntry>();
                foreach (var itemref in doc.Descendants().Where(el => el.Name.LocalName == "itemref"))
                {
                    string? idref = itemref.Attribute("idref")?.Value;
                    if (idref != null && manifest.TryGetValue(idref, out string? href))
                    {
                        string fullPath = string.IsNullOrEmpty(baseDir) ? href : $"{baseDir}/{href}";
                        var entry = zip.Entries.FirstOrDefault(e =>
                            e.FullName.Equals(fullPath, StringComparison.OrdinalIgnoreCase) ||
                            e.FullName.EndsWith("/" + href, StringComparison.OrdinalIgnoreCase));
                        if (entry != null) ordered.Add(entry);
                    }
                }
                if (ordered.Count > 0) return ordered;
            }
            catch { }
        }

        return zip.Entries
            .Where(e => e.FullName.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase) ||
                        e.FullName.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                        e.FullName.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void ExtractParagraphsFromHtml(
        string html,
        List<(string Text, bool Bold, bool Italic, double FontPt, double IndentPt, TextBlockAlignment Align)> target)
    {
        string cleaned = HtmlScriptStyleRegex().Replace(html, string.Empty);
        string broken = HtmlBlockBreakRegex().Replace(cleaned, "\n");
        string plain = WebUtility.HtmlDecode(HtmlTagRegex().Replace(broken, string.Empty));

        foreach (string line in plain.Replace("\r\n", "\n").Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            target.Add((trimmed, false, false, 12.0, 18.0, TextBlockAlignment.Left));
        }
    }

    private static void PopulatePaginatedProject(
        BabilDocumentProject project,
        List<(string Text, bool Bold, bool Italic, double FontPt, double IndentPt, TextBlockAlignment Align)> paragraphs,
        List<byte[]> embeddedImages)
    {
        const double pageW = 595.0, pageH = 842.0, marginX = 56.0, topMargin = 56.0, bottomMargin = 56.0;
        double contentW = pageW - marginX * 2;

        int pageIdx = 0;
        var currentPage = new DocumentPageModel { PageIndex = 0, SourceOriginalPageIndex = 0, WidthPt = pageW, HeightPt = pageH };
        project.Pages.Add(currentPage);
        double cursorY = topMargin;

        // Place embedded images cleanly at the start (e.g., cover / illustrations) if present.
        foreach (byte[] rawImg in embeddedImages.Take(20))
        {
            try
            {
                using var bmp = SKBitmap.Decode(rawImg);
                if (bmp == null || bmp.Width < 32 || bmp.Height < 32) continue;

                double drawW = Math.Min(contentW, bmp.Width * 0.65);
                double drawH = drawW * ((double)bmp.Height / bmp.Width);
                if (drawH > 340) { drawW *= 340 / drawH; drawH = 340; }

                if (cursorY + drawH > pageH - bottomMargin && (currentPage.TextBlocks.Count > 0 || currentPage.ImageElements.Count > 0))
                {
                    pageIdx++;
                    currentPage = new DocumentPageModel { PageIndex = pageIdx, SourceOriginalPageIndex = pageIdx, WidthPt = pageW, HeightPt = pageH };
                    project.Pages.Add(currentPage);
                    cursorY = topMargin;
                }

                currentPage.ImageElements.Add(new EditableImageElement
                {
                    PageIndex = pageIdx,
                    Left = marginX + (contentW - drawW) / 2.0,
                    Top = cursorY,
                    Width = drawW,
                    Height = drawH,
                    PixelWidth = bmp.Width,
                    PixelHeight = bmp.Height,
                    OriginalPngBase64 = Convert.ToBase64String(rawImg),
                    Sha256Hash = Convert.ToHexString(SHA256.HashData(rawImg)).ToLowerInvariant(),
                    Category = AssetCategory.LargeImage
                });
                cursorY += drawH + 18;
            }
            catch { }
        }

        foreach (var p in paragraphs)
        {
            int estLines = Math.Max(1, (int)Math.Ceiling(p.Text.Length / 68.0));
            double blockH = estLines * (p.FontPt * 1.55) + 6;
            if (cursorY + blockH > pageH - bottomMargin && currentPage.TextBlocks.Count > 0)
            {
                pageIdx++;
                currentPage = new DocumentPageModel { PageIndex = pageIdx, SourceOriginalPageIndex = pageIdx, WidthPt = pageW, HeightPt = pageH };
                project.Pages.Add(currentPage);
                cursorY = topMargin;
            }

            currentPage.TextBlocks.Add(new EditableTextBlock
            {
                PageIndex = pageIdx,
                OriginalPageIndex = pageIdx,
                Left = marginX,
                OriginalLeft = marginX,
                Top = cursorY,
                OriginalTop = cursorY,
                Width = contentW,
                OriginalWidth = contentW,
                Height = blockH,
                OriginalHeight = blockH,
                OriginalText = p.Text,
                FontFamily = "Times New Roman",
                OriginalFontFamily = "Times New Roman",
                FontSizePt = p.FontPt,
                OriginalFontSizePt = p.FontPt,
                IsBold = p.Bold,
                OriginalIsBold = p.Bold,
                IsItalic = p.Italic,
                OriginalIsItalic = p.Italic,
                Alignment = p.Align,
                FirstLineIndentPt = p.IndentPt,
                LineHeightMultiplier = 1.55,
                OriginalLineHeightMultiplier = 1.55
            });
            cursorY += blockH + 10;
        }
    }

    private static void DrawImagesOnFlowPdf(
        PdfDocument outDoc,
        ref PdfPage currentPage,
        ref XGraphics gfx,
        ref double cursorY,
        List<EditableImageElement> imgs,
        double pageW,
        double pageH,
        double leftMargin,
        double topMargin,
        double bottomMargin,
        double contentWidth,
        ExportCompressionOptions? compression)
    {
        foreach (var img in imgs)
        {
            byte[]? rawBytes = img.GetActivePngBytes();
            if (rawBytes == null || rawBytes.Length < 64) continue;

            byte[] finalBytes = ExportCompressionOptions.OptimizeImageBytes(rawBytes, compression, out _, out _);
            using var xImg = XImage.FromStream(() => new MemoryStream(finalBytes));
            double drawW = Math.Min(contentWidth, Math.Max(40, img.Width));
            double drawH = drawW * (xImg.PixelHeight / (double)Math.Max(1, xImg.PixelWidth));
            if (drawH > pageH - topMargin - bottomMargin - 20)
            {
                double ratio = (pageH - topMargin - bottomMargin - 20) / drawH;
                drawH *= ratio;
                drawW *= ratio;
            }

            if (cursorY + drawH > pageH - bottomMargin)
            {
                gfx.Dispose();
                currentPage = AddSizedPage(outDoc, pageW, pageH);
                gfx = XGraphics.FromPdfPage(currentPage);
                cursorY = topMargin;
            }

            double drawX = leftMargin + (contentWidth - drawW) / 2.0;
            gfx.DrawImage(xImg, drawX, cursorY, drawW, drawH);
            cursorY += drawH + 14.0;
        }
    }

    private static void AppendPageImagesToWordBody(
        MainDocumentPart mainPart,
        Body body,
        Dictionary<int, List<EditableImageElement>> imagesByPage,
        int pageKey,
        ExportCompressionOptions? compression,
        ref uint imgId)
    {
        if (!imagesByPage.TryGetValue(pageKey, out var imgs)) return;
        foreach (var img in imgs)
        {
            byte[]? raw = img.GetActivePngBytes();
            if (raw == null || raw.Length < 64) continue;

            byte[] opt = ExportCompressionOptions.OptimizeImageBytes(raw, compression, out string mime, out _);
            var partType = mime == "image/jpeg" ? ImagePartType.Jpeg : ImagePartType.Png;
            var imagePart = mainPart.AddImagePart(partType);
            using (var ms = new MemoryStream(opt)) imagePart.FeedData(ms);

            string relId = mainPart.GetIdOfPart(imagePart);
            long cx = (long)Math.Round(Math.Min(450, Math.Max(60, img.Width)) * 12700);
            long cy = (long)Math.Round(Math.Min(540, Math.Max(60, img.Height)) * 12700);

            var drawing = BuildWordDrawingElement(relId, imgId++, cx, cy);
            body.Append(new Paragraph(
                new ParagraphProperties(new Justification { Val = JustificationValues.Center }),
                new Run(drawing)));
        }
    }

    private static Drawing BuildWordDrawingElement(string relationshipId, uint id, long cx, long cy)
    {
        return new Drawing(
            new DW.Inline(
                new DW.Extent { Cx = cx, Cy = cy },
                new DW.EffectExtent { LeftEdge = 0L, TopEdge = 0L, RightEdge = 0L, BottomEdge = 0L },
                new DW.DocProperties { Id = id, Name = $"Picture {id}" },
                new DW.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoChangeAspect = true }),
                new A.Graphic(
                    new A.GraphicData(
                        new PIC.Picture(
                            new PIC.NonVisualPictureProperties(
                                new PIC.NonVisualDrawingProperties { Id = id, Name = $"img_{id}" },
                                new PIC.NonVisualPictureDrawingProperties()),
                            new PIC.BlipFill(
                                new A.Blip { Embed = relationshipId },
                                new A.Stretch(new A.FillRectangle())),
                            new PIC.ShapeProperties(
                                new A.Transform2D(new A.Offset { X = 0L, Y = 0L }, new A.Extents { Cx = cx, Cy = cy }),
                                new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })))
                    { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" }))
            { DistanceFromTop = 0U, DistanceFromBottom = 0U, DistanceFromLeft = 0U, DistanceFromRight = 0U });
    }

    private static List<EditableTextBlock> CollectOrderedBlocks(BabilDocumentProject project) =>
        project.Pages
            .SelectMany(p => p.TextBlocks)
            .OrderBy(b => b.OriginalPageIndex)
            .ThenBy(b => b.OriginalTop)
            .ThenBy(b => b.OriginalLeft)
            .ToList();

    private static PdfPage AddSizedPage(PdfDocument doc, double widthPt, double heightPt)
    {
        var page = doc.AddPage();
        page.Width = XUnit.FromPoint(widthPt);
        page.Height = XUnit.FromPoint(heightPt);
        return page;
    }

    private static void WriteZipUtf8(ZipArchive zip, string entryName, string content, CompressionLevel level)
    {
        var entry = zip.CreateEntry(entryName, level);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static string CleanHex(string? hex, string fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        string clean = hex.Trim().TrimStart('#');
        return clean.Length == 6 ? clean.ToUpperInvariant() : fallback;
    }

    private static XColor ParseColor(string? hex, XColor fallback)
    {
        string clean = CleanHex(hex, string.Empty);
        if (clean.Length == 6)
        {
            try
            {
                return XColor.FromArgb(
                    Convert.ToByte(clean[..2], 16),
                    Convert.ToByte(clean[2..4], 16),
                    Convert.ToByte(clean[4..6], 16));
            }
            catch { }
        }
        return fallback;
    }

    private static void EnsureParentDir(string filePath)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    }
}
