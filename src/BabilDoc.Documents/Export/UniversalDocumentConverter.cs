namespace BabilDoc.Documents.Export;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using BabilDoc.Core.Project;
using BabilDoc.Documents.Pdf;
using BabilDoc.Documents.Subtitles;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

public sealed record ConversionTargetOption(string Extension, string DisplayName, string Family)
{
    public override string ToString() => DisplayName;
}

public sealed record ConversionResultSummary(
    string SourcePath,
    string OutputPath,
    long InputSizeBytes,
    long OutputSizeBytes)
{
    public double ReductionPercent => InputSizeBytes > 0
        ? Math.Round((1.0 - (double)OutputSizeBytes / InputSizeBytes) * 100.0, 1)
        : 0;
}

/// <summary>
/// Context-aware universal X-to-X document converter.
/// Strictly restricts target formats to semantically compatible families (e.g., never allows PDF -> SRT or EPUB -> XLSX),
/// and supports optional file-size compression (PNG -> JPEG + PDF Flate BestCompression) when opted in.
/// </summary>
public static partial class UniversalDocumentConverter
{
    private static readonly HashSet<string> RichDocExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".docx", ".epub", ".html", ".htm", ".md", ".txt", ".bdoc"
    };

    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ass", ".ssa", ".srt", ".vtt"
    };

    private static readonly HashSet<string> SheetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".xlsx", ".csv", ".tsv"
    };

    private static readonly HashSet<string> SlideExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pptx"
    };

    private sealed record SubtitleCue(TimeSpan Start, TimeSpan End, string Text);

    [GeneratedRegex(@"^(\d{1,2}:\d{2}:\d{2}[,\.]\d{2,3})\s*-->\s*(\d{1,2}:\d{2}:\d{2}[,\.]\d{2,3})")]
    private static partial Regex SrtVttTimeRegex();

    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex AssOverrideTagRegex();

    public static string GetSourceFamilyName(string filePath)
    {
        string ext = Path.GetExtension(filePath ?? string.Empty).ToLowerInvariant();
        if (RichDocExtensions.Contains(ext)) return "Belge / Kitap";
        if (SubtitleExtensions.Contains(ext)) return "Altyazı";
        if (SheetExtensions.Contains(ext)) return "Tablo / Veri";
        if (SlideExtensions.Contains(ext)) return "Sunum";
        return "Desteklenmeyen";
    }

    /// <summary>
    /// Returns ONLY semantically valid target formats for the given source file.
    /// </summary>
    public static IReadOnlyList<ConversionTargetOption> GetCompatibleTargets(string sourceFilePath)
    {
        string ext = Path.GetExtension(sourceFilePath ?? string.Empty).ToLowerInvariant();

        if (RichDocExtensions.Contains(ext))
        {
            return
            [
                new(".docx", "Word Belgesi (.docx)", "Belge / Kitap"),
                new(".epub", "EPUB 3 E-Kitap (.epub)", "Belge / Kitap"),
                new(".pdf", ext == ".pdf" ? "Optimize / Akışlı PDF (.pdf)" : "PDF Belgesi (.pdf)", "Belge / Kitap"),
                new(".html", "HTML5 Web Kitap (.html)", "Belge / Kitap"),
                new(".md", "Markdown (.md)", "Belge / Kitap"),
                new(".txt", "Düz Metin (.txt)", "Belge / Kitap")
            ];
        }

        if (SubtitleExtensions.Contains(ext))
        {
            return
            [
                new(".srt", "SubRip Altyazı (.srt)", "Altyazı"),
                new(".vtt", "WebVTT Altyazı (.vtt)", "Altyazı"),
                new(".ass", "Advanced SubStation Alpha (.ass)", "Altyazı"),
                new(".txt", "Zaman Kodu Olmadan Metin (.txt)", "Altyazı")
            ];
        }

        if (SheetExtensions.Contains(ext))
        {
            return
            [
                new(".xlsx", "Excel Çalışma Kitabı (.xlsx)", "Tablo / Veri"),
                new(".csv", "CSV Tablo (.csv)", "Tablo / Veri"),
                new(".tsv", "TSV Sekmeli Tablo (.tsv)", "Tablo / Veri"),
                new(".html", "HTML Veri Tablosu (.html)", "Tablo / Veri")
            ];
        }

        if (SlideExtensions.Contains(ext))
        {
            return
            [
                new(".pdf", "PDF Slayt Belgesi (.pdf)", "Sunum"),
                new(".docx", "Word Belgesi (.docx)", "Sunum"),
                new(".html", "HTML5 Sunum Özeti (.html)", "Sunum"),
                new(".md", "Markdown (.md)", "Sunum"),
                new(".txt", "Düz Metin (.txt)", "Sunum")
            ];
        }

        return Array.Empty<ConversionTargetOption>();
    }

    public static bool IsConversionAllowed(string sourceFilePath, string targetExtension)
    {
        string normTarget = NormalizeExt(targetExtension);
        return GetCompatibleTargets(sourceFilePath).Any(o => o.Extension.Equals(normTarget, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Converts a loaded BabilDocumentProject directly to any valid rich-document target format with optional compression.
    /// </summary>
    public static ConversionResultSummary ConvertProject(
        BabilDocumentProject project,
        string targetPath,
        ExportCompressionOptions? compression = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        string targetExt = NormalizeExt(Path.GetExtension(targetPath));
        long inputBytes = project.OriginalFileBytes.Length > 0
            ? project.OriginalFileBytes.Length
            : (File.Exists(project.SourcePath) ? new FileInfo(project.SourcePath).Length : 0);

        if (project.IsSubtitleProject)
        {
            SubtitleProjectService.ExportSubtitleProject(project, targetPath);
        }
        else
        {
            ExportRichProject(project, targetPath, targetExt, compression);
        }
        long outputBytes = File.Exists(targetPath) ? new FileInfo(targetPath).Length : 0;
        return new ConversionResultSummary(project.SourcePath, targetPath, inputBytes, outputBytes);
    }

    /// <summary>
    /// Converts any supported file on disk to a semantically compatible target format with optional compression.
    /// </summary>
    public static ConversionResultSummary ConvertFile(
        string sourcePath,
        string targetPath,
        ExportCompressionOptions? compression = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        if (!File.Exists(sourcePath)) throw new FileNotFoundException("Source file not found.", sourcePath);

        string srcExt = NormalizeExt(Path.GetExtension(sourcePath));
        string tgtExt = NormalizeExt(Path.GetExtension(targetPath));

        if (!IsConversionAllowed(sourcePath, tgtExt))
        {
            throw new NotSupportedException($"Conversion from '{srcExt}' to '{tgtExt}' is not semantically compatible.");
        }

        string? outDir = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

        long inputBytes = new FileInfo(sourcePath).Length;

        if (RichDocExtensions.Contains(srcExt) || SlideExtensions.Contains(srcExt))
        {
            var project = LoadRichProject(sourcePath, srcExt);
            ExportRichProject(project, targetPath, tgtExt, compression);
        }
        else if (SubtitleExtensions.Contains(srcExt))
        {
            ConvertSubtitleFile(sourcePath, srcExt, targetPath, tgtExt);
        }
        else if (SheetExtensions.Contains(srcExt))
        {
            ConvertSheetFile(sourcePath, srcExt, targetPath, tgtExt);
        }
        else
        {
            throw new NotSupportedException($"Unsupported source extension: '{srcExt}'.");
        }

        long outputBytes = File.Exists(targetPath) ? new FileInfo(targetPath).Length : 0;
        return new ConversionResultSummary(sourcePath, targetPath, inputBytes, outputBytes);
    }

    private static BabilDocumentProject LoadRichProject(string sourcePath, string srcExt) =>
        srcExt switch
        {
            ".bdoc" => BabilDocumentProject.LoadFromBdoc(sourcePath),
            ".pdf" => PdfLayoutAnalyzer.AnalyzePdfToProject(sourcePath, "auto", "tr"),
            ".docx" => FlowDocumentConverter.LoadDocxToProject(sourcePath, "auto", "tr"),
            ".epub" => FlowDocumentConverter.LoadEpubToProject(sourcePath, "auto", "tr"),
            ".html" or ".htm" => FlowDocumentConverter.LoadHtmlToProject(sourcePath, "auto", "tr"),
            ".pptx" => FlowDocumentConverter.LoadPptxToProject(sourcePath, "auto", "tr"),
            _ => LoadPlainTextOrMarkdown(sourcePath)
        };

    private static BabilDocumentProject LoadPlainTextOrMarkdown(string path)
    {
        var project = BabilDocumentProject.CreateFromSourceFile(path, "auto", "tr");
        var page = new DocumentPageModel { PageIndex = 0, SourceOriginalPageIndex = 0, WidthPt = 595, HeightPt = 842 };
        string raw = File.ReadAllText(path, Encoding.UTF8);
        double y = 54;
        foreach (string para in raw.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = para.Trim();
            if (string.IsNullOrWhiteSpace(trimmed)) continue;
            bool isHeading = trimmed.StartsWith('#');
            string cleanText = isHeading ? trimmed.TrimStart('#', ' ') : trimmed;

            page.TextBlocks.Add(new EditableTextBlock
            {
                PageIndex = 0,
                OriginalPageIndex = 0,
                Left = 56,
                OriginalLeft = 56,
                Top = y,
                OriginalTop = y,
                Width = 483,
                OriginalWidth = 483,
                Height = 36,
                OriginalHeight = 36,
                OriginalText = cleanText,
                FontFamily = "Times New Roman",
                OriginalFontFamily = "Times New Roman",
                FontSizePt = isHeading ? 15 : 12,
                OriginalFontSizePt = isHeading ? 15 : 12,
                IsBold = isHeading,
                OriginalIsBold = isHeading,
                LineHeightMultiplier = 1.5,
                OriginalLineHeightMultiplier = 1.5
            });
            y += 44;
        }
        project.Pages.Add(page);
        return project;
    }

    private static void ExportRichProject(
        BabilDocumentProject project,
        string targetPath,
        string targetExt,
        ExportCompressionOptions? compression)
    {
        switch (targetExt)
        {
            case ".docx":
                FlowDocumentConverter.ExportToDocx(project, targetPath, compression);
                break;
            case ".epub":
                FlowDocumentConverter.ExportToEpub(project, targetPath, compression);
                break;
            case ".pdf":
                FlowDocumentConverter.ExportToCleanFlowPdf(project, targetPath, compression);
                break;
            case ".html":
            case ".htm":
                FlowDocumentConverter.ExportToHtml(project, targetPath, compression);
                break;
            case ".md":
                FlowDocumentConverter.ExportToMarkdown(project, targetPath);
                break;
            case ".txt":
                FlowDocumentConverter.ExportToPlainText(project, targetPath);
                break;
            default:
                throw new NotSupportedException($"Unsupported rich document target format: '{targetExt}'.");
        }
    }

    // ==================== SUBTITLE CONVERTER (ASS / SSA <-> SRT <-> VTT -> TXT) ====================

    private static void ConvertSubtitleFile(string srcPath, string srcExt, string tgtPath, string tgtExt)
    {
        string raw = File.ReadAllText(srcPath, Encoding.UTF8);
        List<SubtitleCue> cues = srcExt is ".ass" or ".ssa"
            ? ParseAssCues(raw)
            : ParseSrtOrVttCues(raw);

        string output = tgtExt switch
        {
            ".srt" => BuildSrt(cues),
            ".vtt" => BuildVtt(cues),
            ".ass" => BuildAss(cues, Path.GetFileNameWithoutExtension(srcPath)),
            ".txt" => string.Join(Environment.NewLine, cues.Select(c => c.Text.Replace("\n", " "))),
            _ => throw new NotSupportedException($"Unsupported subtitle target: '{tgtExt}'")
        };

        File.WriteAllText(tgtPath, output, new UTF8Encoding(false));
    }

    private static List<SubtitleCue> ParseAssCues(string raw)
    {
        var cues = new List<SubtitleCue>();
        foreach (string line in raw.Replace("\r\n", "\n").Split('\n'))
        {
            if (!line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase)) continue;
            string payload = line["Dialogue:".Length..];
            string[] parts = payload.Split(',', 10);
            if (parts.Length < 10) continue;

            if (!TryParseSubtitleTime(parts[1].Trim(), out var start) ||
                !TryParseSubtitleTime(parts[2].Trim(), out var end))
            {
                continue;
            }

            string clean = AssOverrideTagRegex().Replace(parts[9], string.Empty)
                .Replace(@"\N", "\n")
                .Replace(@"\n", "\n")
                .Replace(@"\h", " ")
                .Trim();

            if (!string.IsNullOrWhiteSpace(clean))
            {
                cues.Add(new SubtitleCue(start, end, clean));
            }
        }
        return cues;
    }

    private static List<SubtitleCue> ParseSrtOrVttCues(string raw)
    {
        var cues = new List<SubtitleCue>();
        string[] lines = raw.Replace("\r\n", "\n").Split('\n');
        int i = 0;
        while (i < lines.Length)
        {
            var m = SrtVttTimeRegex().Match(lines[i].Trim());
            if (!m.Success)
            {
                i++;
                continue;
            }

            TryParseSubtitleTime(m.Groups[1].Value, out var start);
            TryParseSubtitleTime(m.Groups[2].Value, out var end);
            i++;

            var textLines = new List<string>();
            while (i < lines.Length && !string.IsNullOrWhiteSpace(lines[i]))
            {
                textLines.Add(lines[i].Trim());
                i++;
            }

            string text = string.Join("\n", textLines).Trim();
            if (!string.IsNullOrWhiteSpace(text))
            {
                cues.Add(new SubtitleCue(start, end, text));
            }
        }
        return cues;
    }

    private static bool TryParseSubtitleTime(string raw, out TimeSpan ts)
    {
        string norm = raw.Trim().Replace(',', '.');
        string[] parts = norm.Split(':');
        if (parts.Length == 3 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m) &&
            double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double s))
        {
            ts = TimeSpan.FromSeconds(h * 3600 + m * 60 + s);
            return true;
        }
        ts = TimeSpan.Zero;
        return false;
    }

    private static string BuildSrt(List<SubtitleCue> cues)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < cues.Count; i++)
        {
            var c = cues[i];
            sb.AppendLine((i + 1).ToString(CultureInfo.InvariantCulture));
            sb.AppendLine($"{FormatSrtTime(c.Start)} --> {FormatSrtTime(c.End)}");
            sb.AppendLine(c.Text.Replace("\n", Environment.NewLine));
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string BuildVtt(List<SubtitleCue> cues)
    {
        var sb = new StringBuilder();
        sb.AppendLine("WEBVTT");
        sb.AppendLine();
        foreach (var c in cues)
        {
            sb.AppendLine($"{FormatVttTime(c.Start)} --> {FormatVttTime(c.End)}");
            sb.AppendLine(c.Text.Replace("\n", Environment.NewLine));
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string BuildAss(List<SubtitleCue> cues, string title)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[Script Info]");
        sb.AppendLine($"Title: {title}");
        sb.AppendLine("ScriptType: v4.00+");
        sb.AppendLine("PlayResX: 1920");
        sb.AppendLine("PlayResY: 1080");
        sb.AppendLine();
        sb.AppendLine("[V4+ Styles]");
        sb.AppendLine("Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding");
        sb.AppendLine("Style: Default,Segoe UI,54,&H00FFFFFF,&H000000FF,&H00000000,&H64000000,0,0,0,0,100,100,0,0,1,2,1,2,30,30,30,1");
        sb.AppendLine();
        sb.AppendLine("[Events]");
        sb.AppendLine("Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text");
        foreach (var c in cues)
        {
            string text = c.Text.Replace("\r\n", "\n").Replace("\n", @"\N");
            sb.AppendLine($"Dialogue: 0,{FormatAssTime(c.Start)},{FormatAssTime(c.End)},Default,,0,0,0,,{text}");
        }
        return sb.ToString();
    }

    private static string FormatSrtTime(TimeSpan t) => $"{(int)t.TotalHours:D2}:{t.Minutes:D2}:{t.Seconds:D2},{t.Milliseconds:D3}";
    private static string FormatVttTime(TimeSpan t) => $"{(int)t.TotalHours:D2}:{t.Minutes:D2}:{t.Seconds:D2}.{t.Milliseconds:D3}";
    private static string FormatAssTime(TimeSpan t) => $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}.{t.Milliseconds / 10:D2}";

    // ==================== SPREADSHEET CONVERTER (XLSX <-> CSV / TSV / HTML) ====================

    private static void ConvertSheetFile(string srcPath, string srcExt, string tgtPath, string tgtExt)
    {
        List<List<string>> rows = srcExt == ".xlsx"
            ? ReadXlsxRows(srcPath)
            : ReadDelimitedRows(srcPath, srcExt == ".tsv" ? '\t' : ',');

        switch (tgtExt)
        {
            case ".csv":
                WriteDelimitedRows(tgtPath, rows, ',');
                break;
            case ".tsv":
                WriteDelimitedRows(tgtPath, rows, '\t');
                break;
            case ".xlsx":
                WriteXlsxRows(tgtPath, rows);
                break;
            case ".html":
                WriteHtmlTable(tgtPath, Path.GetFileNameWithoutExtension(srcPath), rows);
                break;
            default:
                throw new NotSupportedException($"Unsupported sheet target: '{tgtExt}'");
        }
    }

    private static List<List<string>> ReadXlsxRows(string xlsxPath)
    {
        var result = new List<List<string>>();
        using var doc = SpreadsheetDocument.Open(xlsxPath, false);
        var wbPart = doc.WorkbookPart;
        var sharedStrings = wbPart?.SharedStringTablePart?.SharedStringTable?.Elements<SharedStringItem>()
            .Select(s => s.InnerText).ToList() ?? [];
        var wsPart = wbPart?.WorksheetParts.FirstOrDefault();
        var sheetData = wsPart?.Worksheet.GetFirstChild<SheetData>();
        if (sheetData == null) return result;

        foreach (var row in sheetData.Elements<Row>())
        {
            var values = new List<string>();
            foreach (var cell in row.Elements<Cell>())
            {
                string val = cell.CellValue?.InnerText ?? cell.InnerText ?? string.Empty;
                if (cell.DataType?.Value == CellValues.SharedString && int.TryParse(val, out int idx) && idx >= 0 && idx < sharedStrings.Count)
                {
                    val = sharedStrings[idx];
                }
                values.Add(val);
            }
            result.Add(values);
        }
        return result;
    }

    private static List<List<string>> ReadDelimitedRows(string path, char delimiter)
    {
        var rows = new List<List<string>>();
        foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
        {
            if (string.IsNullOrEmpty(line)) continue;
            var fields = new List<string>();
            var cur = new StringBuilder();
            bool inQuotes = false;
            for (int i = 0; i < line.Length; i++)
            {
                char ch = line[i];
                if (ch == '"')
                {
                    if (inQuotes && i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; }
                    else inQuotes = !inQuotes;
                }
                else if (ch == delimiter && !inQuotes)
                {
                    fields.Add(cur.ToString());
                    cur.Clear();
                }
                else
                {
                    cur.Append(ch);
                }
            }
            fields.Add(cur.ToString());
            rows.Add(fields);
        }
        return rows;
    }

    private static void WriteDelimitedRows(string path, List<List<string>> rows, char delimiter)
    {
        var sb = new StringBuilder();
        foreach (var row in rows)
        {
            sb.AppendLine(string.Join(delimiter, row.Select(v =>
                v.Contains(delimiter) || v.Contains('"') || v.Contains('\n')
                    ? "\"" + v.Replace("\"", "\"\"") + "\""
                    : v)));
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void WriteXlsxRows(string path, List<List<string>> rows)
    {
        using var doc = SpreadsheetDocument.Create(path, SpreadsheetDocumentType.Workbook);
        var wbPart = doc.AddWorkbookPart();
        wbPart.Workbook = new Workbook();
        var wsPart = wbPart.AddNewPart<WorksheetPart>();
        var sheetData = new SheetData();
        wsPart.Worksheet = new Worksheet(sheetData);

        var sheets = wbPart.Workbook.AppendChild(new Sheets());
        sheets.Append(new Sheet { Id = wbPart.GetIdOfPart(wsPart), SheetId = 1, Name = "Sheet1" });

        foreach (var r in rows)
        {
            var xlRow = new Row();
            foreach (string val in r)
            {
                xlRow.Append(new Cell
                {
                    DataType = CellValues.InlineString,
                    InlineString = new InlineString(new Text(val))
                });
            }
            sheetData.Append(xlRow);
        }

        wbPart.Workbook.Save();
    }

    private static void WriteHtmlTable(string path, string title, List<List<string>> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html><html><head><meta charset=\"UTF-8\">");
        sb.AppendLine($"<title>{WebUtility.HtmlEncode(title)}</title>");
        sb.AppendLine("<style>body{font-family:Segoe UI,sans-serif;padding:24px;}table{border-collapse:collapse;width:100%;}th,td{border:1px solid #cbd5e1;padding:8px 10px;text-align:left;}tr:first-child{background:#f1f5f9;font-weight:bold;}</style>");
        sb.AppendLine("</head><body><table>");
        foreach (var r in rows)
        {
            sb.Append("<tr>");
            foreach (string c in r) sb.Append($"<td>{WebUtility.HtmlEncode(c)}</td>");
            sb.AppendLine("</tr>");
        }
        sb.AppendLine("</table></body></html>");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static string NormalizeExt(string? ext)
    {
        if (string.IsNullOrWhiteSpace(ext)) return string.Empty;
        string clean = ext.Trim().ToLowerInvariant();
        return clean.StartsWith('.') ? clean : "." + clean;
    }
}
