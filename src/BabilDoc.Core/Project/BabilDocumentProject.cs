namespace BabilDoc.Core.Project;

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BabilDoc.Core.Contracts;

public enum TextBlockAlignment
{
    Left = 0,
    Center = 1,
    Right = 2,
    Justify = 3
}

/// <summary>
/// Non-destructive editable text block representing a paragraph, heading, cell, or subtitle cue.
/// Coordinates use top-left origin in PDF points (72 pt = 1 inch) for PDFs, or logical order for Office/subtitle docs.
/// </summary>
public sealed class EditableTextBlock
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public int PageIndex { get; set; }

    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }

    public double OriginalLeft { get; set; }
    public double OriginalTop { get; set; }
    public double OriginalWidth { get; set; }
    public double OriginalHeight { get; set; }

    public string OriginalText { get; set; } = string.Empty;
    public string TranslatedText { get; set; } = string.Empty;

    public string FontFamily { get; set; } = "Segoe UI";
    public double FontSizePt { get; set; } = 11.0;
    public double OriginalFontSizePt { get; set; } = 11.0;
    public bool IsBold { get; set; }
    public bool OriginalIsBold { get; set; }
    public bool IsItalic { get; set; }
    public bool OriginalIsItalic { get; set; }

    public string TextColorHex { get; set; } = "#111111";
    public string BackgroundColorHex { get; set; } = "#FFFFFF";
    public bool UseTransparentBackground { get; set; }
    public TextBlockAlignment Alignment { get; set; } = TextBlockAlignment.Left;
    public double LineHeightMultiplier { get; set; } = 1.18;
    public double FirstLineIndentPt { get; set; }
    public double OriginalLineHeightMultiplier { get; set; } = 1.25;
    public string OriginalFontFamily { get; set; } = "Segoe UI";
    public int OriginalPageIndex { get; set; }

    public bool IsTranslated { get; set; }
    public bool IsVisible { get; set; } = true;
    public bool ShowOriginalInstead { get; set; }

    // Optional lossless subtitle metadata (.ass / .ssa / .srt / .vtt)
    public int SubtitleCueIndex { get; set; }
    public string SubtitleStartTime { get; set; } = string.Empty;
    public string SubtitleEndTime { get; set; } = string.Empty;
    public string SubtitleStyle { get; set; } = string.Empty;
    public string SubtitleActor { get; set; } = string.Empty;
    public int SubtitleSourceLineIndex { get; set; } = -1;
    public int SubtitleSourceEndLineIndex { get; set; } = -1;
    public string SubtitleImmutablePrefix { get; set; } = string.Empty;
    public string SubtitleRawText { get; set; } = string.Empty;
    public string SubtitleTranslatedRawText { get; set; } = string.Empty;

    public string ActiveDisplayText =>
        ShowOriginalInstead || !IsTranslated || string.IsNullOrWhiteSpace(TranslatedText)
            ? OriginalText
            : TranslatedText;

    public EditableTextBlock Clone()
    {
        return new EditableTextBlock
        {
            Id = Id,
            PageIndex = PageIndex,
            Left = Left,
            Top = Top,
            Width = Width,
            Height = Height,
            OriginalLeft = OriginalLeft,
            OriginalTop = OriginalTop,
            OriginalWidth = OriginalWidth,
            OriginalHeight = OriginalHeight,
            OriginalText = OriginalText,
            TranslatedText = TranslatedText,
            FontFamily = FontFamily,
            FontSizePt = FontSizePt,
            OriginalFontSizePt = OriginalFontSizePt,
            IsBold = IsBold,
            OriginalIsBold = OriginalIsBold,
            IsItalic = IsItalic,
            OriginalIsItalic = OriginalIsItalic,
            TextColorHex = TextColorHex,
            BackgroundColorHex = BackgroundColorHex,
            UseTransparentBackground = UseTransparentBackground,
            Alignment = Alignment,
            LineHeightMultiplier = LineHeightMultiplier,
            FirstLineIndentPt = FirstLineIndentPt,
            OriginalLineHeightMultiplier = OriginalLineHeightMultiplier,
            OriginalFontFamily = OriginalFontFamily,
            OriginalPageIndex = OriginalPageIndex,
            IsTranslated = IsTranslated,
            IsVisible = IsVisible,
            ShowOriginalInstead = ShowOriginalInstead,
            SubtitleCueIndex = SubtitleCueIndex,
            SubtitleStartTime = SubtitleStartTime,
            SubtitleEndTime = SubtitleEndTime,
            SubtitleStyle = SubtitleStyle,
            SubtitleActor = SubtitleActor,
            SubtitleSourceLineIndex = SubtitleSourceLineIndex,
            SubtitleSourceEndLineIndex = SubtitleSourceEndLineIndex,
            SubtitleImmutablePrefix = SubtitleImmutablePrefix,
            SubtitleRawText = SubtitleRawText,
            SubtitleTranslatedRawText = SubtitleTranslatedRawText
        };
    }

    public void RevertToOriginal()
    {
        Left = OriginalLeft;
        Top = OriginalTop;
        Width = OriginalWidth;
        Height = OriginalHeight;
        FontSizePt = OriginalFontSizePt;
        IsBold = OriginalIsBold;
        IsItalic = OriginalIsItalic;
        FontFamily = string.IsNullOrWhiteSpace(OriginalFontFamily) ? "Segoe UI" : OriginalFontFamily;
        LineHeightMultiplier = OriginalLineHeightMultiplier > 0.9 ? OriginalLineHeightMultiplier : 1.25;
        TextColorHex = "#111111";
        ShowOriginalInstead = true;
        IsVisible = true;
    }
}

/// <summary>
/// Editable embedded image or extracted graphic asset inside a document page.
/// </summary>
public sealed class EditableImageElement
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public int PageIndex { get; set; }
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public int PixelWidth { get; set; }
    public int PixelHeight { get; set; }
    public AssetCategory Category { get; set; } = AssetCategory.LargeImage;
    public string Sha256Hash { get; set; } = string.Empty;
    public List<int> PageOccurrences { get; set; } = new();
    public string? OriginalPngBase64 { get; set; }
    public string? EditedPngBase64 { get; set; }
    public string? MaskPngBase64 { get; set; }
    public string? OcrText { get; set; }
    public string? TranslatedText { get; set; }
    public bool IsReplacedOrEdited { get; set; }

    public byte[]? GetActivePngBytes()
    {
        string? b64 = IsReplacedOrEdited && !string.IsNullOrEmpty(EditedPngBase64)
            ? EditedPngBase64
            : OriginalPngBase64;
        return string.IsNullOrEmpty(b64) ? null : Convert.FromBase64String(b64);
    }

    public void RevertToOriginal()
    {
        EditedPngBase64 = null;
        MaskPngBase64 = null;
        IsReplacedOrEdited = false;
    }
}

/// <summary>
/// Non-destructive model for a single page of a PDF, Office, or Image project.
/// </summary>
public sealed class DocumentPageModel
{
    public int PageIndex { get; set; }
    public double WidthPt { get; set; } = 595.0;
    public double HeightPt { get; set; } = 842.0;
    public bool IsScannedPage { get; set; }
    public bool IsContinuationPage { get; set; }
    public int SourceOriginalPageIndex { get; set; }
    public string? InpaintedPagePngBase64 { get; set; }
    public List<EditableTextBlock> TextBlocks { get; set; } = new();
    public List<EditableImageElement> ImageElements { get; set; } = new();

    /// <summary>
    /// Returns true when an embedded image acts as a page-wide background/watermark behind readable text
    /// rather than a standalone foreground illustration.
    /// </summary>
    public bool IsBackgroundWatermarkImage(EditableImageElement img)
    {
        if (img == null || TextBlocks.Count == 0 || WidthPt <= 0 || HeightPt <= 0)
        {
            return false;
        }

        double pageArea = WidthPt * HeightPt;
        double imgArea = Math.Max(0, img.Width) * Math.Max(0, img.Height);
        double coverage = imgArea / pageArea;

        if (coverage >= 0.72)
        {
            return true;
        }

        if (coverage < 0.42)
        {
            return false;
        }

        int overlappingBlocks = 0;
        double imgRight = img.Left + img.Width;
        double imgBottom = img.Top + img.Height;
        foreach (var block in TextBlocks)
        {
            double cx = block.OriginalLeft + block.OriginalWidth * 0.5;
            double cy = block.OriginalTop + block.OriginalHeight * 0.5;
            if (cx >= img.Left && cx <= imgRight && cy >= img.Top && cy <= imgBottom)
            {
                overlappingBlocks++;
            }
        }

        return overlappingBlocks >= Math.Min(2, TextBlocks.Count);
    }
}

/// <summary>
/// Named point-in-time snapshot enabling instant one-click rollback ("Revert to Initial State").
/// </summary>
public sealed class DocumentSnapshot
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "Snapshot";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public string PagesStateJson { get; set; } = string.Empty;
}

/// <summary>
/// Self-contained portable document project (.bdoc) storing immutable original bytes, editable layers, and snapshots.
/// </summary>
public sealed class BabilDocumentProject
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string ProjectId { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "Untitled Document";
    public string SourcePath { get; set; } = string.Empty;
    public string SourceExtension { get; set; } = ".pdf";
    public string SourceSha256 { get; set; } = string.Empty;
    public string SourceLanguage { get; set; } = "auto";
    public string TargetLanguage { get; set; } = "tr";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public List<DocumentPageModel> Pages { get; set; } = new();
    public List<DocumentSnapshot> Snapshots { get; set; } = new();

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsSubtitleProject =>
        SourceExtension.Equals(".ass", StringComparison.OrdinalIgnoreCase) ||
        SourceExtension.Equals(".ssa", StringComparison.OrdinalIgnoreCase) ||
        SourceExtension.Equals(".srt", StringComparison.OrdinalIgnoreCase) ||
        SourceExtension.Equals(".vtt", StringComparison.OrdinalIgnoreCase);

    [System.Text.Json.Serialization.JsonIgnore]
    public byte[] OriginalFileBytes { get; set; } = Array.Empty<byte>();

    public static BabilDocumentProject CreateFromSourceFile(string sourcePath, string sourceLang, string targetLang)
    {
        byte[] bytes = File.ReadAllBytes(sourcePath);
        string sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return new BabilDocumentProject
        {
            Title = Path.GetFileName(sourcePath),
            SourcePath = sourcePath,
            SourceExtension = Path.GetExtension(sourcePath).ToLowerInvariant(),
            SourceSha256 = sha,
            SourceLanguage = sourceLang,
            TargetLanguage = targetLang,
            OriginalFileBytes = bytes
        };
    }

    public DocumentSnapshot CaptureSnapshot(string name)
    {
        var snap = new DocumentSnapshot
        {
            Name = name,
            CreatedAtUtc = DateTime.UtcNow,
            PagesStateJson = JsonSerializer.Serialize(Pages, JsonOptions)
        };
        Snapshots.Add(snap);
        UpdatedAtUtc = DateTime.UtcNow;
        return snap;
    }

    public bool RestoreSnapshot(string snapshotId)
    {
        var snap = Snapshots.FirstOrDefault(s => s.Id == snapshotId);
        if (snap == null || string.IsNullOrWhiteSpace(snap.PagesStateJson))
        {
            return false;
        }

        var restoredPages = JsonSerializer.Deserialize<List<DocumentPageModel>>(snap.PagesStateJson, JsonOptions);
        if (restoredPages == null)
        {
            return false;
        }

        Pages = restoredPages;
        UpdatedAtUtc = DateTime.UtcNow;
        return true;
    }

    /// <summary>
    /// Restores the entire project back to Snapshot 0 ("Initial Original State"), or resets every block/image if no snapshot exists.
    /// </summary>
    public void RevertAllToOriginal()
    {
        if (Snapshots.Count > 0 && RestoreSnapshot(Snapshots[0].Id))
        {
            return;
        }

        foreach (var page in Pages)
        {
            page.InpaintedPagePngBase64 = null;
            foreach (var block in page.TextBlocks)
            {
                block.RevertToOriginal();
            }
            foreach (var img in page.ImageElements)
            {
                img.RevertToOriginal();
            }
        }
        UpdatedAtUtc = DateTime.UtcNow;
    }

    public void SaveAsBdoc(string bdocPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bdocPath);
        string? dir = Path.GetDirectoryName(Path.GetFullPath(bdocPath));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        UpdatedAtUtc = DateTime.UtcNow;
        string tempPath = bdocPath + ".tmp";

        using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var manifestEntry = zip.CreateEntry("project.json", CompressionLevel.Optimal);
            using (var writer = new StreamWriter(manifestEntry.Open(), Encoding.UTF8))
            {
                writer.Write(JsonSerializer.Serialize(this, JsonOptions));
            }

            if (OriginalFileBytes.Length > 0)
            {
                string origEntryName = "original" + (string.IsNullOrWhiteSpace(SourceExtension) ? ".bin" : SourceExtension);
                var origEntry = zip.CreateEntry(origEntryName, CompressionLevel.Optimal);
                using var origStream = origEntry.Open();
                origStream.Write(OriginalFileBytes, 0, OriginalFileBytes.Length);
            }
        }

        if (File.Exists(bdocPath))
        {
            File.Delete(bdocPath);
        }
        File.Move(tempPath, bdocPath);
    }

    public static BabilDocumentProject LoadFromBdoc(string bdocPath)
    {
        using var zip = ZipFile.OpenRead(bdocPath);
        var manifestEntry = zip.GetEntry("project.json")
            ?? throw new InvalidDataException("Invalid .bdoc archive: missing project.json.");

        BabilDocumentProject project;
        using (var reader = new StreamReader(manifestEntry.Open(), Encoding.UTF8))
        {
            project = JsonSerializer.Deserialize<BabilDocumentProject>(reader.ReadToEnd(), JsonOptions)
                ?? throw new InvalidDataException("Could not deserialize project.json.");
        }

        string origEntryName = "original" + (string.IsNullOrWhiteSpace(project.SourceExtension) ? ".bin" : project.SourceExtension);
        var origEntry = zip.GetEntry(origEntryName);
        if (origEntry != null)
        {
            using var ms = new MemoryStream();
            using var s = origEntry.Open();
            s.CopyTo(ms);
            project.OriginalFileBytes = ms.ToArray();
        }

        return project;
    }
}
