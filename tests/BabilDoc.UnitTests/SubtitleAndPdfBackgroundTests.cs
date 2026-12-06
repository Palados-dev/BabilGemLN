namespace BabilDoc.UnitTests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Project;
using BabilDoc.Documents;
using BabilDoc.Documents.Pdf;
using BabilDoc.Documents.Subtitles;
using BabilDoc.Vision.Pdf;
using PdfSharpCore.Drawing;
using SkiaSharp;
using PigDoc = UglyToad.PdfPig.PdfDocument;

public sealed class SubtitleAndPdfBackgroundTests
{
    private sealed class PrefixMockEngine : ITranslationEngine
    {
        public string Name => "mock_sub";
        public bool IsAvailable => true;
        public Task<bool> InitializeAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task UnloadAsync() => Task.CompletedTask;

        public Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken ct = default)
        {
            var translated = request.Texts.Select(t => $"[TR] {t}").ToList();
            return Task.FromResult(new TranslationResult { IsSuccess = true, TranslatedTexts = translated, EngineUsed = Name });
        }

        public Task<IReadOnlyList<string>> TranslateBatchAsync(IReadOnlyList<string> texts, string sourceLang, string targetLang, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>(texts.Select(t => $"[TR] {t}").ToList());
    }

    [Fact]
    public void PdfTextStripper_RemovesVectorText_WhilePreservingEmbeddedImages()
    {
        SystemFontResolver.EnsureRegistered();
        byte[] samplePdfBytes;

        // Build a synthetic PDF page with BOTH a full-page blueprint image and vector text on top.
        using (var pdf = new PdfSharpCore.Pdf.PdfDocument())
        {
            var page = pdf.AddPage();
            page.Width = XUnit.FromPoint(595);
            page.Height = XUnit.FromPoint(842);
            using var gfx = XGraphics.FromPdfPage(page);

            byte[] pngBytes = CreateSolidPngBytes(120, 120, new SKColor(244, 246, 250));
            using var xImg = XImage.FromStream(() => new MemoryStream(pngBytes));
            gfx.DrawImage(xImg, 0, 0, 595, 842);

            var font = new XFont("Arial", 14, XFontStyle.Regular);
            gfx.DrawString("Steins Gate El Psy Kongroo", font, XBrushes.Black, new XPoint(60, 120));

            using var ms = new MemoryStream();
            pdf.Save(ms, closeStream: false);
            samplePdfBytes = ms.ToArray();
        }

        // Verify original PDF has words and image.
        using (var origPig = PigDoc.Open(samplePdfBytes))
        {
            Assert.NotEmpty(origPig.GetPage(1).GetWords());
            Assert.NotEmpty(origPig.GetPage(1).GetImages());
        }

        // Strip vector text operators.
        byte[]? textless = PdfTextStripper.CreateTextlessPdfBytes(samplePdfBytes, out var strippedPages);
        Assert.NotNull(textless);
        Assert.Contains(0, strippedPages);

        // Verify text is completely removed while embedded background image remains intact.
        using (var cleanPig = PigDoc.Open(textless!))
        {
            Assert.Empty(cleanPig.GetPage(1).GetWords());
            Assert.NotEmpty(cleanPig.GetPage(1).GetImages());
        }
    }

    [Fact]
    public void BackgroundWatermarkDetection_ProtectsReflowAndDistinguishesForegroundArt()
    {
        var page = new DocumentPageModel { PageIndex = 0, SourceOriginalPageIndex = 0, WidthPt = 595, HeightPt = 842 };

        var blueprintBg = new EditableImageElement
        {
            Left = 0,
            Top = 0,
            Width = 595,
            Height = 842,
            PixelWidth = 1200,
            PixelHeight = 1700
        };
        var foregroundArt = new EditableImageElement
        {
            Left = 60,
            Top = 40,
            Width = 460,
            Height = 220,
            PixelWidth = 900,
            PixelHeight = 450
        };
        page.ImageElements.Add(blueprintBg);
        page.ImageElements.Add(foregroundArt);

        page.TextBlocks.Add(new EditableTextBlock
        {
            PageIndex = 0,
            OriginalPageIndex = 0,
            Left = 60,
            Top = 300,
            Width = 460,
            Height = 40,
            OriginalLeft = 60,
            OriginalTop = 300,
            OriginalWidth = 460,
            OriginalHeight = 40,
            OriginalText = "Rintaro: Irrelevant. The situation we are facing is urgent.",
            TranslatedText = "Rintaro: Alakasız. Karşı karşıya olduğumuz durum son derece acil.",
            IsTranslated = true,
            FontSizePt = 12,
            OriginalFontSizePt = 12
        });
        page.TextBlocks.Add(new EditableTextBlock
        {
            PageIndex = 0,
            OriginalPageIndex = 0,
            Left = 60,
            Top = 360,
            Width = 460,
            Height = 40,
            OriginalLeft = 60,
            OriginalTop = 360,
            OriginalWidth = 460,
            OriginalHeight = 40,
            OriginalText = "Kurisu: Okay, then what is the matter?",
            TranslatedText = "Kurisu: Tamam, o zaman sorun ne?",
            IsTranslated = true,
            FontSizePt = 12,
            OriginalFontSizePt = 12
        });

        Assert.True(page.IsBackgroundWatermarkImage(blueprintBg));
        Assert.False(page.IsBackgroundWatermarkImage(foregroundArt));

        var project = new BabilDocumentProject { Title = "sg.pdf", SourceExtension = ".pdf" };
        project.Pages.Add(page);

        PageFlowReflowEngine.ReflowProject(project);

        // Blueprint full-page background must NOT push paragraphs off onto continuation pages.
        Assert.Single(project.Pages);
        Assert.Equal(2, project.Pages[0].TextBlocks.Count);
        Assert.True(project.Pages[0].TextBlocks[0].Top >= foregroundArt.Top + foregroundArt.Height);
    }

    [Fact]
    public void DarkModeBackgroundClassifier_AcceptsLightBlueprintAndRejectsRichColor()
    {
        var page = new DocumentPageModel { WidthPt = 595, HeightPt = 842 };
        page.TextBlocks.Add(new EditableTextBlock
        {
            OriginalLeft = 50,
            OriginalTop = 100,
            OriginalWidth = 400,
            OriginalHeight = 120,
            OriginalText = "Sample line"
        });

        using var lightBlueprint = new SKBitmap(200, 280);
        using (var c = new SKCanvas(lightBlueprint))
        {
            c.Clear(new SKColor(247, 249, 252));
            using var grid = new SKPaint { Color = new SKColor(220, 226, 234), StrokeWidth = 1 };
            for (int y = 0; y < 280; y += 16) c.DrawLine(0, y, 200, y, grid);
        }

        using var vividPoster = new SKBitmap(200, 280);
        using (var c = new SKCanvas(vividPoster))
        {
            c.Clear(new SKColor(215, 70, 45));
        }

        Assert.True(PdfPageRenderer.CanSafelyDarkInvertBackground(lightBlueprint, page));
        Assert.False(PdfPageRenderer.CanSafelyDarkInvertBackground(vividPoster, page));
    }

    [Fact]
    public async Task SubtitleProjectService_AssLosslessRoundtrip_PreservesHeadersTagsAndSkipsDrawings()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"babil_sub_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string assPath = Path.Combine(tempDir, "001.ass");
            string sampleAss = string.Join("\r\n", new[]
            {
                "[Script Info]",
                "Title: Dragon Ball Super Episode 1",
                "ScriptType: v4.00+",
                "",
                "[V4+ Styles]",
                "Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding",
                "Style: Default,Arial,48,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,2,2,10,10,10,1",
                "",
                "[Events]",
                "Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text",
                @"Dialogue: 0,0:00:10.00,0:00:14.00,Lyrics,Singer,0,0,0,,{\i1}Wishing on the starlight{\i0}",
                @"Dialogue: 0,0:00:15.00,0:00:19.00,Default,Narrator,0,0,0,,Due to Majin Boo,\Nthe earth faced peril.",
                @"Dialogue: 0,0:00:20.00,0:00:22.00,Signs,FX,0,0,0,,{\p1}m 0 0 l 100 0 100 100 0 100{\p0}",
                ""
            });
            File.WriteAllText(assPath, sampleAss, new UTF8Encoding(false));

            var router = new DocumentProcessorRouter();
            var project = router.LoadEditableProject(assPath, "en", "tr");

            Assert.True(project.IsSubtitleProject);
            Assert.Single(project.Pages);
            // Drawing line (\p1) MUST be excluded; only 2 translatable dialogue cues should be parsed.
            var cues = project.Pages[0].TextBlocks;
            Assert.Equal(2, cues.Count);
            Assert.Equal(1, cues[0].SubtitleCueIndex);
            Assert.Equal("Lyrics", cues[0].SubtitleStyle);
            Assert.Equal("Wishing on the starlight", cues[0].OriginalText);
            Assert.Equal("Due to Majin Boo,\nthe earth faced peril.", cues[1].OriginalText);

            int batchCallbacks = 0;
            await SubtitleProjectService.TranslateSubtitleBlocksAsync(
                project,
                cues,
                new TranslationRequest { SourceLanguage = "en", TargetLanguage = "tr" },
                new PrefixMockEngine(),
                onBatchCompleted: _ => batchCallbacks++);

            Assert.True(batchCallbacks >= 1);
            Assert.All(cues, c => Assert.True(c.IsTranslated));
            Assert.Contains(@"{\i1}", cues[0].SubtitleTranslatedRawText);
            Assert.Contains(@"{\i0}", cues[0].SubtitleTranslatedRawText);
            Assert.Contains(@"\N", cues[1].SubtitleTranslatedRawText);

            // Lossless same-format ASS export
            string outAss = Path.Combine(tempDir, "001_tr.ass");
            SubtitleProjectService.ExportSubtitleProject(project, outAss);
            string exported = File.ReadAllText(outAss, Encoding.UTF8);

            Assert.Contains("[Script Info]", exported);
            Assert.Contains("[V4+ Styles]", exported);
            Assert.Contains(@"{\p1}m 0 0 l 100 0 100 100 0 100{\p0}", exported);
            Assert.Contains(@"Dialogue: 0,0:00:10.00,0:00:14.00,Lyrics,Singer,0,0,0,,{\i1}[TR] Wishing on the starlight{\i0}", exported);
            Assert.Contains(@"Dialogue: 0,0:00:15.00,0:00:19.00,Default,Narrator,0,0,0,,[TR] Due to Majin Boo,\N[TR] the earth faced peril.", exported);

            // Cross-format export ASS -> SRT
            string outSrt = Path.Combine(tempDir, "001_tr.srt");
            SubtitleProjectService.ExportSubtitleProject(project, outSrt);
            string exportedSrt = File.ReadAllText(outSrt, Encoding.UTF8);
            Assert.Contains("00:00:10,000 --> 00:00:14,000", exportedSrt);
            Assert.Contains("[TR] Wishing on the starlight", exportedSrt);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void LegacyBrokenAssBdoc_AutoMigratesCleanlyOnLoad()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"babil_sub_mig_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string assPath = Path.Combine(tempDir, "legacy.ass");
            File.WriteAllText(assPath, "[Script Info]\nTitle: Legacy\n\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\nDialogue: 0,0:00:01.00,0:00:03.00,Default,,0,0,0,,Hello world!\n");

            // Simulate the old broken 3-block .bdoc saved by earlier version (SubtitleCueIndex == 0).
            var brokenProject = BabilDocumentProject.CreateFromSourceFile(assPath, "en", "tr");
            var fakePage = new DocumentPageModel { PageIndex = 0 };
            fakePage.TextBlocks.Add(new EditableTextBlock { OriginalText = "[Script Info]\nTitle: Legacy", SubtitleCueIndex = 0 });
            fakePage.TextBlocks.Add(new EditableTextBlock { OriginalText = "[Events]\nDialogue: 0,...", SubtitleCueIndex = 0 });
            brokenProject.Pages.Add(fakePage);

            string bdocPath = Path.Combine(tempDir, "legacy.bdoc");
            brokenProject.SaveAsBdoc(bdocPath);

            var router = new DocumentProcessorRouter();
            var healed = router.LoadEditableProject(bdocPath, "en", "tr");

            Assert.True(healed.IsSubtitleProject);
            Assert.False(SubtitleProjectService.NeedsLegacySubtitleMigration(healed));
            Assert.Single(healed.Pages[0].TextBlocks);
            Assert.Equal(1, healed.Pages[0].TextBlocks[0].SubtitleCueIndex);
            Assert.Equal("Hello world!", healed.Pages[0].TextBlocks[0].OriginalText);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(".pdf")]
    [InlineData(".docx")]
    public void PdfPageRenderer_RenderTextlessBackgroundPage_OmitsOriginalTextAndKeepsBlueprintImage(string sourceExt)
    {
        byte[] lightBlueprintBytes = CreateSolidPngBytes(120, 160, new SKColor(242, 246, 250));
        var page = new DocumentPageModel
        {
            PageIndex = 0,
            SourceOriginalPageIndex = 0,
            WidthPt = 595,
            HeightPt = 842
        };
        page.ImageElements.Add(new EditableImageElement
        {
            PageIndex = 0,
            Left = 0,
            Top = 0,
            Width = 595,
            Height = 842,
            PixelWidth = 120,
            PixelHeight = 160,
            OriginalPngBase64 = Convert.ToBase64String(lightBlueprintBytes)
        });
        page.TextBlocks.Add(new EditableTextBlock
        {
            PageIndex = 0,
            OriginalPageIndex = 0,
            Left = 60,
            Top = 100,
            Width = 420,
            Height = 80,
            OriginalLeft = 60,
            OriginalTop = 100,
            OriginalWidth = 420,
            OriginalHeight = 80,
            OriginalText = "MMMMMMMMMM Hello World Blueprint Test MMMMMMMMMM",
            FontSizePt = 28,
            OriginalFontSizePt = 28,
            TextColorHex = "#000000"
        });

        var project = new BabilDocumentProject
        {
            Title = $"blueprint{sourceExt}",
            SourceExtension = sourceExt
        };
        project.Pages.Add(page);

        using var renderer = new PdfPageRenderer();
        using SKBitmap? textless = renderer.RenderTextlessBackgroundPage(project, 0, fallbackTextlessPdfBytes: null, dpi: 144f);
        Assert.NotNull(textless);

        // Verify no dark/black original text pixels were drawn inside the text block footprint.
        double sx = textless!.Width / page.WidthPt;
        double sy = textless.Height / page.HeightPt;
        int minX = (int)Math.Round(60 * sx);
        int maxX = (int)Math.Round(480 * sx);
        int minY = (int)Math.Round(100 * sy);
        int maxY = (int)Math.Round(180 * sy);

        for (int y = minY; y <= maxY; y += 6)
        {
            for (int x = minX; x <= maxX; x += 6)
            {
                SKColor px = textless.GetPixel(x, y);
                Assert.True(px.Red > 220 && px.Green > 220 && px.Blue > 220,
                    $"Expected clean light blueprint pixel without dark baked text at ({x},{y}), got {px}");
            }
        }

        Assert.True(PdfPageRenderer.CanSafelyDarkInvertBackground(textless, page));
    }

    private static byte[] CreateSolidPngBytes(int w, int h, SKColor color)
    {
        using var bmp = new SKBitmap(w, h);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(color);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
