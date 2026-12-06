namespace BabilDoc.Documents.Processors;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

/// <summary>
/// Translates .xlsx workbooks natively via DocumentFormat.OpenXml (SharedStringTable and inline text cells) while preserving formulas and numeric cells.
/// </summary>
public sealed class OpenXmlXlsxProcessor : IDocumentProcessor
{
    public IReadOnlyList<string> SupportedExtensions { get; } = [".xlsx"];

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

        using var sheetDoc = SpreadsheetDocument.Open(targetPath, isEditable: true);
        var wbPart = sheetDoc.WorkbookPart;
        if (wbPart == null)
        {
            return false;
        }

        // Collect unique text entries from SharedStringTable.
        var sharedTargets = new List<(SharedStringItem Item, string Text)>();
        var sst = wbPart.SharedStringTablePart?.SharedStringTable;
        if (sst != null)
        {
            foreach (var item in sst.Elements<SharedStringItem>())
            {
                string val = item.InnerText.Trim();
                if (!string.IsNullOrWhiteSpace(val) && !double.TryParse(val, out _))
                {
                    sharedTargets.Add((item, val));
                }
            }
        }

        // Collect inline string cells across worksheets (skip formula cells).
        var inlineTargets = new List<(Cell Cell, string Text)>();
        foreach (var wsPart in wbPart.WorksheetParts)
        {
            if (wsPart.Worksheet == null) continue;
            foreach (var cell in wsPart.Worksheet.Descendants<Cell>())
            {
                if (cell.CellFormula != null) continue;
                if (cell.DataType?.Value == CellValues.InlineString && cell.InlineString != null)
                {
                    string val = cell.InlineString.InnerText.Trim();
                    if (!string.IsNullOrWhiteSpace(val) && !double.TryParse(val, out _))
                    {
                        inlineTargets.Add((cell, val));
                    }
                }
            }
        }

        var allTexts = new List<string>(sharedTargets.Count + inlineTargets.Count);
        allTexts.AddRange(sharedTargets.Select(x => x.Text));
        allTexts.AddRange(inlineTargets.Select(x => x.Text));

        if (allTexts.Count > 0)
        {
            var translated = await SubtitleAndTextProcessor.TranslateChunkedAsync(
                allTexts,
                translationOptions,
                engine,
                progress,
                ct).ConfigureAwait(false);

            for (int i = 0; i < sharedTargets.Count; i++)
            {
                var item = sharedTargets[i].Item;
                var firstText = item.Descendants<Text>().FirstOrDefault();
                if (firstText != null)
                {
                    firstText.Text = translated[i];
                    foreach (var extra in item.Descendants<Text>().Skip(1).ToList())
                    {
                        extra.Text = string.Empty;
                    }
                }
            }

            int offset = sharedTargets.Count;
            for (int i = 0; i < inlineTargets.Count; i++)
            {
                var cell = inlineTargets[i].Cell;
                cell.InlineString = new InlineString(new Text(translated[offset + i]));
            }
        }

        sst?.Save();
        foreach (var wsPart in wbPart.WorksheetParts)
        {
            wsPart.Worksheet?.Save();
        }

        progress?.Report(1.0f);
        return true;
    }
}
