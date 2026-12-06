namespace BabilDoc.E2ETests.Fixtures.Generators;

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

/// <summary>
/// In-memory builder for synthetic OpenXML WordprocessingML documents (.docx).
/// Provides schema-valid typography fitting test vectors (character spacing, scale, line spacing, and table row heights).
/// </summary>
public sealed class SyntheticDocxBuilder
{
    private readonly List<DocxParagraphConfig> _paragraphs = new();
    private readonly List<DocxTableConfig> _tables = new();

    public SyntheticDocxBuilder AddParagraph(string text, Action<DocxFormatting>? format = null)
    {
        var fmt = new DocxFormatting();
        format?.Invoke(fmt);
        _paragraphs.Add(new DocxParagraphConfig(text, fmt));
        return this;
    }

    public SyntheticDocxBuilder AddTable(Action<DocxTableConfig> configureTable)
    {
        var table = new DocxTableConfig();
        configureTable(table);
        _tables.Add(table);
        return this;
    }

    public byte[] Build()
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddZipEntry(archive, "[Content_Types].xml",
                """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Default Extension="xml" ContentType="application/xml"/>
                  <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
                  <Override PartName="/word/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml"/>
                </Types>
                """);

            AddZipEntry(archive, "_rels/.rels",
                """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
                </Relationships>
                """);

            AddZipEntry(archive, "word/_rels/document.xml.rels",
                """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>
                </Relationships>
                """);

            AddZipEntry(archive, "word/styles.xml",
                """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <w:styles xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                  <w:docDefaults>
                    <w:rPrDefault><w:rPr><w:rFonts w:ascii="Calibri" w:hAnsi="Calibri"/><w:sz w:val="22"/></w:rPr></w:rPrDefault>
                  </w:docDefaults>
                </w:styles>
                """);

            AddZipEntry(archive, "word/document.xml", BuildDocumentXml());
        }

        return ms.ToArray();
    }

    private string BuildDocumentXml()
    {
        var sb = new StringBuilder();
        sb.Append("""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
              <w:body>
            """);

        foreach (var p in _paragraphs)
        {
            sb.Append("<w:p>");
            if (p.Formatting.LineSpacingMultiplier.HasValue)
            {
                int lineVal = (int)(p.Formatting.LineSpacingMultiplier.Value * 240);
                sb.Append($"<w:pPr><w:spacing w:line=\"{lineVal}\" w:lineRule=\"auto\"/></w:pPr>");
            }

            sb.Append("<w:r>");
            sb.Append("<w:rPr>");
            // OpenXML schema ordering: w:spacing and w:w must precede w:sz
            if (p.Formatting.CharacterSpacingTwips.HasValue)
            {
                sb.Append($"<w:spacing w:val=\"{p.Formatting.CharacterSpacingTwips.Value}\"/>");
            }
            if (p.Formatting.HorizontalScalePercent.HasValue)
            {
                sb.Append($"<w:w w:val=\"{p.Formatting.HorizontalScalePercent.Value}\"/>");
            }
            if (p.Formatting.FontSizeHalfPoints.HasValue)
            {
                sb.Append($"<w:sz w:val=\"{p.Formatting.FontSizeHalfPoints.Value}\"/>");
            }
            sb.Append("</w:rPr>");

            string escapedText = System.Security.SecurityElement.Escape(p.Text) ?? "";
            sb.Append($"<w:t xml:space=\"preserve\">{escapedText}</w:t>");
            sb.Append("</w:r>");
            sb.Append("</w:p>");
        }

        foreach (var tbl in _tables)
        {
            // OpenXML schema requirement: w:tblPr must be followed by w:tblGrid before any w:tr
            sb.Append("<w:tbl><w:tblPr><w:tblW w:w=\"5000\" w:type=\"pct\"/></w:tblPr>");
            sb.Append("<w:tblGrid><w:gridCol w:w=\"5000\"/></w:tblGrid>");
            foreach (var row in tbl.Rows)
            {
                sb.Append("<w:tr>");
                if (row.HeightTwips.HasValue)
                {
                    string hRule = row.IsExactHeight ? "exact" : "atLeast";
                    sb.Append($"<w:trPr><w:trHeight w:val=\"{row.HeightTwips.Value}\" w:hRule=\"{hRule}\"/></w:trPr>");
                }

                foreach (var cellText in row.Cells)
                {
                    string escapedCell = System.Security.SecurityElement.Escape(cellText) ?? "";
                    sb.Append($"<w:tc><w:p><w:r><w:t>{escapedCell}</w:t></w:r></w:p></w:tc>");
                }
                sb.Append("</w:tr>");
            }
            sb.Append("</w:tbl>");
        }

        sb.Append("<w:sectPr><w:pgSz w:w=\"11906\" w:h=\"16838\"/></w:sectPr></w:body></w:document>");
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

public sealed class DocxFormatting
{
    public int? CharacterSpacingTwips { get; private set; }
    public int? HorizontalScalePercent { get; private set; }
    public double? LineSpacingMultiplier { get; private set; }
    public int? FontSizeHalfPoints { get; private set; }

    public DocxFormatting WithCharacterSpacing(int twips)
    {
        CharacterSpacingTwips = twips;
        return this;
    }

    public DocxFormatting WithHorizontalScale(int percent)
    {
        HorizontalScalePercent = percent;
        return this;
    }

    public DocxFormatting WithLineSpacing(double multiplier)
    {
        LineSpacingMultiplier = multiplier;
        return this;
    }

    public DocxFormatting WithFontSize(int halfPoints)
    {
        FontSizeHalfPoints = halfPoints;
        return this;
    }
}

public sealed record DocxParagraphConfig(string Text, DocxFormatting Formatting);

public sealed class DocxTableConfig
{
    public List<DocxTableRowConfig> Rows { get; } = new();

    public DocxTableConfig AddRow(Action<DocxTableRowConfig> configureRow)
    {
        var row = new DocxTableRowConfig();
        configureRow(row);
        Rows.Add(row);
        return this;
    }
}

public sealed class DocxTableRowConfig
{
    public int? HeightTwips { get; private set; }
    public bool IsExactHeight { get; private set; }
    public List<string> Cells { get; } = new();

    public DocxTableRowConfig WithExactHeight(int twips)
    {
        HeightTwips = twips;
        IsExactHeight = true;
        return this;
    }

    public DocxTableRowConfig WithAtLeastHeight(int twips)
    {
        HeightTwips = twips;
        IsExactHeight = false;
        return this;
    }

    public DocxTableRowConfig AddCell(string text)
    {
        Cells.Add(text);
        return this;
    }
}
