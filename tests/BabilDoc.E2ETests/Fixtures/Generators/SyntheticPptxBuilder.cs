namespace BabilDoc.E2ETests.Fixtures.Generators;

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

/// <summary>
/// In-memory builder for synthetic OpenXML PresentationML slide decks (.pptx).
/// Generates test vectors for nested grouped shapes, speaker notes slides, and textframe autofit.
/// </summary>
public sealed class SyntheticPptxBuilder
{
    private readonly List<PptxSlideConfig> _slides = new();

    public SyntheticPptxBuilder AddSlide(Action<PptxSlideConfig> configureSlide)
    {
        var slide = new PptxSlideConfig(_slides.Count + 1);
        configureSlide(slide);
        _slides.Add(slide);
        return this;
    }

    public byte[] Build()
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var ctSb = new StringBuilder();
            ctSb.Append("""
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Default Extension="xml" ContentType="application/xml"/>
                  <Override PartName="/ppt/presentation.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml"/>
                """);
            for (int i = 1; i <= _slides.Count; i++)
            {
                ctSb.Append($"<Override PartName=\"/ppt/slides/slide{i}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.slide+xml\"/>");
                if (_slides[i - 1].SpeakerNotes != null)
                {
                    ctSb.Append($"<Override PartName=\"/ppt/notesSlides/notesSlide{i}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.notesSlide+xml\"/>");
                }
            }
            ctSb.Append("</Types>");
            AddZipEntry(archive, "[Content_Types].xml", ctSb.ToString());

            AddZipEntry(archive, "_rels/.rels",
                """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="ppt/presentation.xml"/>
                </Relationships>
                """);

            var presRelsSb = new StringBuilder();
            presRelsSb.Append("""
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                """);
            for (int i = 1; i <= _slides.Count; i++)
            {
                presRelsSb.Append($"<Relationship Id=\"rId{i}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide\" Target=\"slides/slide{i}.xml\"/>");
            }
            presRelsSb.Append("</Relationships>");
            AddZipEntry(archive, "ppt/_rels/presentation.xml.rels", presRelsSb.ToString());

            var presSb = new StringBuilder();
            presSb.Append("""
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <p:presentation xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <p:sldIdLst>
                """);
            for (int i = 1; i <= _slides.Count; i++)
            {
                presSb.Append($"<p:sldId id=\"{255 + i}\" r:id=\"rId{i}\"/>");
            }
            presSb.Append("</p:sldIdLst></p:presentation>");
            AddZipEntry(archive, "ppt/presentation.xml", presSb.ToString());

            for (int i = 1; i <= _slides.Count; i++)
            {
                var slide = _slides[i - 1];
                AddZipEntry(archive, $"ppt/slides/slide{i}.xml", BuildSlideXml(slide));

                if (slide.SpeakerNotes != null)
                {
                    AddZipEntry(archive, $"ppt/slides/_rels/slide{i}.xml.rels",
                        $"""
                        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                        <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                          <Relationship Id="rId_notes" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/notesSlide" Target="../notesSlides/notesSlide{i}.xml"/>
                        </Relationships>
                        """);

                    string escapedNotes = System.Security.SecurityElement.Escape(slide.SpeakerNotes) ?? "";
                    AddZipEntry(archive, $"ppt/notesSlides/notesSlide{i}.xml",
                        $"""
                        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                        <p:notes xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main">
                          <p:cSld>
                            <p:spTree>
                              <p:sp>
                                <p:nvSpPr><p:cNvPr id="2" name="Notes Text"/></p:nvSpPr>
                                <p:txBody>
                                  <a:bodyPr/>
                                  <a:p><a:r><a:t>{escapedNotes}</a:t></a:r></a:p>
                                </p:txBody>
                              </p:sp>
                            </p:spTree>
                          </p:cSld>
                        </p:notes>
                        """);
                }
            }
        }

        return ms.ToArray();
    }

    private static string BuildSlideXml(PptxSlideConfig slide)
    {
        var sb = new StringBuilder();
        sb.Append("""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <p:sld xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main">
              <p:cSld>
                <p:spTree>
                  <p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:grpSpPr/></p:nvGrpSpPr>
            """);

        int shapeId = 2;
        foreach (var shape in slide.Shapes)
        {
            string escapedText = System.Security.SecurityElement.Escape(shape.Text) ?? "";
            sb.Append($"""
                <p:sp>
                  <p:nvSpPr><p:cNvPr id="{shapeId++}" name="{shape.ShapeName}"/></p:nvSpPr>
                  <p:spPr><a:xfrm><a:off x="100000" y="100000"/><a:ext cx="3000000" cy="1000000"/></a:xfrm></p:spPr>
                  <p:txBody>
                    <a:bodyPr><a:normAutofit fontScale="80000" lnSpcReduction="20000"/></a:bodyPr>
                    <a:p><a:r><a:t>{escapedText}</a:t></a:r></a:p>
                  </p:txBody>
                </p:sp>
                """);
        }

        if (slide.GroupedShapes.Count > 0)
        {
            sb.Append("<p:grpSp><p:nvGrpSpPr><p:cNvPr id=\"99\" name=\"Group 1\"/><p:cNvGrpSpPr/><p:grpSpPr/></p:nvGrpSpPr>");
            foreach (var grouped in slide.GroupedShapes)
            {
                string escapedGroupText = System.Security.SecurityElement.Escape(grouped) ?? "";
                sb.Append($"""
                    <p:sp>
                      <p:nvSpPr><p:cNvPr id="{shapeId++}" name="Nested Shape"/></p:nvSpPr>
                      <p:txBody><a:bodyPr/><a:p><a:r><a:t>{escapedGroupText}</a:t></a:r></a:p></p:txBody>
                    </p:sp>
                    """);
            }
            sb.Append("</p:grpSp>");
        }

        sb.Append("</p:spTree></p:cSld></p:sld>");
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

public sealed class PptxSlideConfig
{
    public int SlideNumber { get; }
    public string? SpeakerNotes { get; set; }
    public List<PptxShapeConfig> Shapes { get; } = new();
    public List<string> GroupedShapes { get; } = new();

    public PptxSlideConfig(int slideNumber) => SlideNumber = slideNumber;

    public PptxSlideConfig AddShape(string name, string text)
    {
        Shapes.Add(new PptxShapeConfig(name, text));
        return this;
    }

    public PptxSlideConfig AddNestedGroup(params string[] texts)
    {
        GroupedShapes.AddRange(texts);
        return this;
    }

    public PptxSlideConfig WithSpeakerNotes(string notes)
    {
        SpeakerNotes = notes;
        return this;
    }
}

public sealed record PptxShapeConfig(string ShapeName, string Text);
