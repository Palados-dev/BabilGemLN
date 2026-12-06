namespace BabilDoc.E2ETests.Fixtures.Generators;

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// In-memory builder for synthetic OpenXML SpreadsheetML workbooks (.xlsx).
/// Generates test vectors for formula preservation (<x:f>), sheet name validation, and shared strings.
/// </summary>
public sealed class SyntheticXlsxBuilder
{
    private readonly List<XlsxSheetConfig> _sheets = new();

    public SyntheticXlsxBuilder AddSheet(string sheetName, Action<XlsxSheetConfig> configureSheet)
    {
        var sheet = new XlsxSheetConfig(sheetName);
        configureSheet(sheet);
        _sheets.Add(sheet);
        return this;
    }

    public byte[] Build()
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var sharedStrings = new List<string>();
            var stringIndexLookup = new Dictionary<string, int>();

            foreach (var sheet in _sheets)
            {
                foreach (var cell in sheet.Cells)
                {
                    if (cell.IsSharedString && cell.StringValue != null && !stringIndexLookup.ContainsKey(cell.StringValue))
                    {
                        stringIndexLookup[cell.StringValue] = sharedStrings.Count;
                        sharedStrings.Add(cell.StringValue);
                    }
                }
            }

            var contentTypesSb = new StringBuilder();
            contentTypesSb.Append("""
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Default Extension="xml" ContentType="application/xml"/>
                  <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                  <Override PartName="/xl/sharedStrings.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sharedStrings+xml"/>
                """);
            for (int i = 1; i <= _sheets.Count; i++)
            {
                contentTypesSb.Append($"<Override PartName=\"/xl/worksheets/sheet{i}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
            }
            contentTypesSb.Append("</Types>");
            AddZipEntry(archive, "[Content_Types].xml", contentTypesSb.ToString());

            AddZipEntry(archive, "_rels/.rels",
                """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
                </Relationships>
                """);

            var wbRelsSb = new StringBuilder();
            wbRelsSb.Append("""
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId_sharedStrings" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/sharedStrings" Target="sharedStrings.xml"/>
                """);
            for (int i = 1; i <= _sheets.Count; i++)
            {
                wbRelsSb.Append($"<Relationship Id=\"rId{i}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet{i}.xml\"/>");
            }
            wbRelsSb.Append("</Relationships>");
            AddZipEntry(archive, "xl/_rels/workbook.xml.rels", wbRelsSb.ToString());

            var wbSb = new StringBuilder();
            wbSb.Append("""
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <sheets>
                """);
            for (int i = 1; i <= _sheets.Count; i++)
            {
                string rawName = _sheets[i - 1].Name;
                // Excel 31-character limit and character sanitization: remove [:\/?*[]] and truncate
                string sanitized = Regex.Replace(rawName, @"[:\\\/\?\*\[\]]", "");
                if (sanitized.Length > 31) sanitized = sanitized[..31].Trim();
                if (string.IsNullOrWhiteSpace(sanitized)) sanitized = $"Sheet{i}";
                string safeName = System.Security.SecurityElement.Escape(sanitized) ?? $"Sheet{i}";
                wbSb.Append($"<sheet name=\"{safeName}\" sheetId=\"{i}\" r:id=\"rId{i}\"/>");
            }
            wbSb.Append("</sheets></workbook>");
            AddZipEntry(archive, "xl/workbook.xml", wbSb.ToString());

            var sstSb = new StringBuilder();
            sstSb.Append($"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<sst xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" count=\"{sharedStrings.Count}\" uniqueCount=\"{sharedStrings.Count}\">");
            foreach (var str in sharedStrings)
            {
                string escaped = System.Security.SecurityElement.Escape(str) ?? "";
                sstSb.Append($"<si><t>{escaped}</t></si>");
            }
            sstSb.Append("</sst>");
            AddZipEntry(archive, "xl/sharedStrings.xml", sstSb.ToString());

            for (int i = 1; i <= _sheets.Count; i++)
            {
                AddZipEntry(archive, $"xl/worksheets/sheet{i}.xml", BuildWorksheetXml(_sheets[i - 1], stringIndexLookup));
            }
        }

        return ms.ToArray();
    }

    private static string BuildWorksheetXml(XlsxSheetConfig sheet, Dictionary<string, int> stringIndexLookup)
    {
        var sb = new StringBuilder();
        sb.Append("""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
            """);

        if (sheet.AutoFitColumns)
        {
            sb.Append("<cols><col min=\"1\" max=\"10\" width=\"18.5\" bestFit=\"1\"/></cols>");
        }

        sb.Append("<sheetData>");

        var rowMap = new SortedDictionary<int, List<XlsxCellConfig>>();
        foreach (var cell in sheet.Cells)
        {
            if (!rowMap.TryGetValue(cell.Row, out var list))
            {
                list = new List<XlsxCellConfig>();
                rowMap[cell.Row] = list;
            }
            list.Add(cell);
        }

        foreach (var kvp in rowMap)
        {
            sb.Append($"<row r=\"{kvp.Key}\">");
            foreach (var cell in kvp.Value)
            {
                string cellRef = $"{cell.ColumnLetter}{cell.Row}";
                if (cell.Formula != null)
                {
                    string escapedFormula = System.Security.SecurityElement.Escape(cell.Formula) ?? "";
                    string valStr = cell.NumericValue.HasValue ? $"<v>{cell.NumericValue.Value}</v>" : "";
                    sb.Append($"<c r=\"{cellRef}\"><f>{escapedFormula}</f>{valStr}</c>");
                }
                else if (cell.IsSharedString && cell.StringValue != null)
                {
                    int idx = stringIndexLookup[cell.StringValue];
                    sb.Append($"<c r=\"{cellRef}\" t=\"s\"><v>{idx}</v></c>");
                }
                else if (cell.NumericValue.HasValue)
                {
                    sb.Append($"<c r=\"{cellRef}\"><v>{cell.NumericValue.Value}</v></c>");
                }
            }
            sb.Append("</row>");
        }

        sb.Append("</sheetData></worksheet>");
        return sb.ToString();
    }

    private static void AddZipEntry(ZipArchive archive, string path, string content)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
        using var stream = entry.Open();
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
    }
}

public sealed class XlsxSheetConfig
{
    public string Name { get; }
    public bool AutoFitColumns { get; set; } = true;
    public List<XlsxCellConfig> Cells { get; } = new();

    public XlsxSheetConfig(string name) => Name = name;

    public XlsxSheetConfig SetSharedStringCell(string columnLetter, int row, string value)
    {
        Cells.Add(new XlsxCellConfig(columnLetter, row) { IsSharedString = true, StringValue = value });
        return this;
    }

    public XlsxSheetConfig SetNumericCell(string columnLetter, int row, double value)
    {
        Cells.Add(new XlsxCellConfig(columnLetter, row) { NumericValue = value });
        return this;
    }

    public XlsxSheetConfig SetFormulaCell(string columnLetter, int row, string formula, double? cachedValue = null)
    {
        Cells.Add(new XlsxCellConfig(columnLetter, row) { Formula = formula, NumericValue = cachedValue });
        return this;
    }
}

public sealed class XlsxCellConfig
{
    public string ColumnLetter { get; }
    public int Row { get; }
    public bool IsSharedString { get; set; }
    public string? StringValue { get; set; }
    public double? NumericValue { get; set; }
    public string? Formula { get; set; }

    public XlsxCellConfig(string columnLetter, int row)
    {
        ColumnLetter = columnLetter;
        Row = row;
    }
}
