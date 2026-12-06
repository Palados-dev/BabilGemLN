namespace BabilDoc.UnitTests.StudioV2;

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Project;
using BabilDoc.Core.Services;
using BabilDoc.Documents.Export;
using BabilDoc.Documents.Pdf;
using BabilDoc.Documents.Processors;
using BabilDoc.Vision.Inpaint;
using DocumentFormat.OpenXml.Packaging;
using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using SkiaSharp;
using Xunit;

public sealed class StudioV2Tests : IDisposable
{
    private readonly string _tempRoot;

    public StudioV2Tests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "babildoc_v2_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        PortableSandboxManager.Initialize(_tempRoot);
    }

    public void Dispose()
    {
        PortableSandboxManager.Reset();
        try
        {
            if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void PdfLayoutAnalyzer_MergesIndentedBookParagraphsWithoutMidSentenceSplit()
    {
        SystemFontResolver.EnsureRegistered();
        string pdfPath = Path.Combine(_tempRoot, "novel_indented.pdf");

        using (var pdf = new PdfDocument())
        {
            var page = pdf.AddPage();
            using var gfx = XGraphics.FromPdfPage(page);
            var font = new XFont("Segoe UI", 12, XFontStyle.Regular);

            // Paragraph 1: indented first line (x=95) followed by continuation lines (x=60).
            gfx.DrawString("To those who do not use it often, the underground portion of Shibuya Station", font, XBrushes.Black, new XPoint(95, 100));
            gfx.DrawString("is like a labyrinth. It houses multiple public and private railways, making", font, XBrushes.Black, new XPoint(60, 118));
            gfx.DrawString("navigation exceedingly difficult for newcomers.", font, XBrushes.Black, new XPoint(60, 136));

            // Paragraph 2: new indented first line (x=95).
            gfx.DrawString("Where on earth did that guy disappear to?", font, XBrushes.Black, new XPoint(95, 162));
            pdf.Save(pdfPath);
        }

        var project = PdfLayoutAnalyzer.AnalyzePdfToProject(pdfPath, "en", "tr");
        Assert.Single(project.Pages);
        Assert.Equal(2, project.Pages[0].TextBlocks.Count);

        var p1 = project.Pages[0].TextBlocks[0];
        Assert.Contains("Shibuya Station", p1.OriginalText);
        Assert.Contains("labyrinth", p1.OriginalText);
        Assert.Contains("newcomers.", p1.OriginalText);
        Assert.True(p1.FirstLineIndentPt >= 20.0);

        var p2 = project.Pages[0].TextBlocks[1];
        Assert.Contains("disappear to?", p2.OriginalText);
    }

    private sealed class FlakyBatchEngine : ITranslationEngine
    {
        public string Name => "flaky_batch";
        public bool IsAvailable => true;
        public Task<bool> InitializeAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task UnloadAsync() => Task.CompletedTask;

        public Task<IReadOnlyList<string>> TranslateBatchAsync(IReadOnlyList<string> texts, string sourceLang, string targetLang, CancellationToken ct = default)
        {
            var results = new List<string>(texts.Count);
            for (int i = 0; i < texts.Count; i++)
            {
                // Drop index 0 on multi-item batches (simulates Google Web bracket batch drop).
                if (texts.Count > 1 && i == 0)
                {
                    results.Add(texts[i]);
                }
                else
                {
                    results.Add($"TR({texts[i]})");
                }
            }
            return Task.FromResult<IReadOnlyList<string>>(results);
        }

        public async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken ct = default)
        {
            var tr = await TranslateBatchAsync(request.Texts, request.SourceLanguage, request.TargetLanguage, ct);
            return new TranslationResult { RequestId = request.RequestId, IsSuccess = true, TranslatedTexts = tr, EngineUsed = Name };
        }
    }

    [Fact]
    public async Task TranslationIntegrityGuard_RecoversDroppedVerbatimBatchSentences()
    {
        var guard = new TranslationIntegrityGuard(new FlakyBatchEngine());
        var req = new TranslationRequest
        {
            SourceLanguage = "en",
            TargetLanguage = "tr",
            Texts =
            [
                "The escalator I am dashing down is quite lengthy and stretches underground.",
                "Upon reaching its end, I scan my surroundings carefully."
            ]
        };

        var res = await guard.TranslateAsync(req);
        Assert.True(res.IsSuccess);
        Assert.StartsWith("TR(", res.TranslatedTexts[0]);
        Assert.StartsWith("TR(", res.TranslatedTexts[1]);
    }

    [Fact]
    public async Task AssSubtitleProcessor_PreservesHeadersOverrideTagsAndSkipsDrawings()
    {
        string assIn = Path.Combine(_tempRoot, "episode.ass");
        string assOut = Path.Combine(_tempRoot, "episode_tr.ass");

        string sampleAss =
            "[Script Info]\r\nTitle: Test\r\n\r\n[Events]\r\n" +
            "Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\r\n" +
            "Dialogue: 0,0:00:01.00,0:00:04.00,Default,,0,0,0,,{\\an8}Hello {\\i1}world{\\i0}\\NSecond line\r\n" +
            "Dialogue: 0,0:00:05.00,0:00:06.00,Sign,,0,0,0,,{\\p1}m 0 0 l 100 0 100 100{\\p0}\r\n";

        await File.WriteAllTextAsync(assIn, sampleAss);

        var processor = new AssSubtitleProcessor();
        bool ok = await processor.ProcessDocumentAsync(assIn, assOut, new TranslationRequest { TargetLanguage = "tr" }, new FlakyBatchEngine());
        Assert.True(ok);

        string output = await File.ReadAllTextAsync(assOut);
        Assert.Contains("[Script Info]", output);
        Assert.Contains(@"Dialogue: 0,0:00:01.00,0:00:04.00,Default,,0,0,0,,{\an8}", output);
        Assert.Contains(@"{\i1}", output);
        Assert.Contains(@"\N", output);
        Assert.Contains(@"{\p1}m 0 0 l 100 0 100 100{\p0}", output);
        Assert.DoesNotContain("TR(m 0 0", output);
    }

    [Fact]
    public void BabilDocumentProject_SupportsUndoRedoBdocRoundtripAndRevertToInitialState()
    {
        var project = new BabilDocumentProject
        {
            Title = "Demo.pdf",
            SourceExtension = ".pdf",
            OriginalFileBytes = [1, 2, 3, 4]
        };
        var block = new EditableTextBlock
        {
            PageIndex = 0,
            OriginalText = "Original",
            FontFamily = "Segoe UI",
            FontSizePt = 11,
            OriginalFontSizePt = 11
        };
        project.Pages.Add(new DocumentPageModel { PageIndex = 0, TextBlocks = [block] });
        project.CaptureSnapshot("Ilk An (Orijinal Belge)");

        var undo = new UndoRedoManager();
        undo.Execute(new DelegateUndoableAction(
            "Font degisti",
            () => { block.FontFamily = "Georgia"; block.TranslatedText = "Ceviri"; block.IsTranslated = true; },
            () => { block.FontFamily = "Segoe UI"; block.TranslatedText = string.Empty; block.IsTranslated = false; }));

        Assert.Equal("Georgia", block.FontFamily);
        Assert.True(undo.Undo());
        Assert.Equal("Segoe UI", block.FontFamily);
        Assert.True(undo.Redo());
        Assert.Equal("Georgia", block.FontFamily);

        string bdocPath = Path.Combine(_tempRoot, "projects", "demo.bdoc");
        project.SaveAsBdoc(bdocPath);
        var loaded = BabilDocumentProject.LoadFromBdoc(bdocPath);
        Assert.Equal("Georgia", loaded.Pages[0].TextBlocks[0].FontFamily);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, loaded.OriginalFileBytes);

        loaded.RevertAllToOriginal();
        Assert.Equal("Segoe UI", loaded.Pages[0].TextBlocks[0].FontFamily);
        Assert.False(loaded.Pages[0].TextBlocks[0].IsTranslated);
    }

    [Fact]
    public void StudioSessionStore_PersistsSessionQueueAndCreatesBackup()
    {
        string dbPath = Path.Combine(_tempRoot, "data", "babil_studio.db");
        var store = new StudioSessionStore(dbPath);
        store.SaveSession(new StudioSessionState("p.bdoc", "a.pdf", 3, 1.25, "split", "midnight_oled", "editor"));
        store.SaveQueue([new PersistedQueueJob("a.pdf", "a_tr.pdf", "Tamamlandi", 100, DateTime.UtcNow.ToString("O"))]);

        var loaded = store.LoadSession();
        Assert.Equal("p.bdoc", loaded.LastProjectBdocPath);
        Assert.Equal(3, loaded.ActivePageIndex);
        Assert.Equal("midnight_oled", loaded.ThemePreset);

        var queue = store.LoadQueue();
        Assert.Single(queue);
        Assert.Equal("Tamamlandi", queue[0].Status);

        string backupPath = store.CreateBackup();
        Assert.True(File.Exists(backupPath));
    }

    [Fact]
    public void RegionInpaintService_ReconstructsSelectedRectangleToValidPng()
    {
        using var bmp = new SKBitmap(64, 64);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(new SKColor(240, 235, 220));
            canvas.DrawRect(20, 20, 24, 24, new SKPaint { Color = SKColors.Black });
        }

        byte[] png = RegionInpaintService.InpaintRegion(bmp, new SKRectI(18, 18, 46, 46));
        Assert.NotEmpty(png);

        using var decoded = SKBitmap.Decode(png);
        Assert.NotNull(decoded);
        var center = decoded!.GetPixel(32, 32);
        Assert.True(center.Red > 200 && center.Green > 200);
    }

    [Fact]
    public void PdfLayoutAnalyzer_MergesLowercaseOrphanLineLikeAgreement()
    {
        SystemFontResolver.EnsureRegistered();
        string pdfPath = Path.Combine(_tempRoot, "orphan_word.pdf");

        using (var pdf = new PdfDocument())
        {
            var page = pdf.AddPage();
            using var gfx = XGraphics.FromPdfPage(page);
            var font = new XFont("Times New Roman", 12, XFontStyle.Regular);

            gfx.DrawString("Even before I finish speaking, the man is already nodding his head in", font, XBrushes.Black, new XPoint(90, 120));
            gfx.DrawString("agreement.", font, XBrushes.Black, new XPoint(60, 142));
            pdf.Save(pdfPath);
        }

        var project = PdfLayoutAnalyzer.AnalyzePdfToProject(pdfPath, "en", "tr");
        Assert.Single(project.Pages[0].TextBlocks);
        Assert.Contains("nodding his head in agreement.", project.Pages[0].TextBlocks[0].OriginalText);
        Assert.True(project.Pages[0].TextBlocks[0].LineHeightMultiplier >= 1.5);
    }

    [Fact]
    public void PageFlowReflowEngine_CreatesContinuationPageInsteadOfShrinkingFont()
    {
        SystemFontResolver.EnsureRegistered();
        var project = new BabilDocumentProject { Title = "Flow.pdf", SourceExtension = ".pdf" };
        var page = new DocumentPageModel { PageIndex = 0, SourceOriginalPageIndex = 0, WidthPt = 595, HeightPt = 210 };

        for (int i = 0; i < 4; i++)
        {
            page.TextBlocks.Add(new EditableTextBlock
            {
                PageIndex = 0,
                OriginalPageIndex = 0,
                Left = 50,
                OriginalLeft = 50,
                Width = 480,
                OriginalWidth = 480,
                Top = 50 + i * 55,
                OriginalTop = 50 + i * 55,
                Height = 40,
                OriginalHeight = 40,
                FontFamily = "Times New Roman",
                OriginalFontFamily = "Times New Roman",
                FontSizePt = 12,
                OriginalFontSizePt = 12,
                LineHeightMultiplier = 1.5,
                OriginalLineHeightMultiplier = 1.5,
                OriginalText = "Short English line.",
                TranslatedText = "Bu çok daha uzun bir Türkçe paragraftır ve font boyutu kesinlikle küçültülmeden, orijinal okuma ferahlığı ve satır aralığı korunarak birden fazla satıra yayılmalıdır.",
                IsTranslated = true
            });
        }

        project.Pages.Add(page);
        PageFlowReflowEngine.ReflowProject(project);

        Assert.True(project.Pages.Count >= 2);
        Assert.True(project.Pages[1].IsContinuationPage);
        Assert.All(project.Pages.SelectMany(p => p.TextBlocks), b => Assert.Equal(12, b.FontSizePt));

        // Switching back to CoordinateFit mode must collapse continuation pages and restore exact original coordinates.
        PageFlowReflowEngine.RestoreCoordinateMode(project);
        Assert.Single(project.Pages);
        Assert.Equal(4, project.Pages[0].TextBlocks.Count);
        Assert.Equal(50, project.Pages[0].TextBlocks[0].Top);
    }

    [Fact]
    public void FlowDocumentConverter_ExportsValidDocxEpubAndCleanFlowPdf()
    {
        SystemFontResolver.EnsureRegistered();
        var project = new BabilDocumentProject
        {
            Title = "Shibuya_Novel.pdf",
            SourceExtension = ".pdf",
            SourceLanguage = "en",
            TargetLanguage = "tr"
        };

        var page = new DocumentPageModel { PageIndex = 0, SourceOriginalPageIndex = 0, WidthPt = 595, HeightPt = 842 };
        page.TextBlocks.Add(new EditableTextBlock
        {
            PageIndex = 0,
            OriginalPageIndex = 0,
            Left = 72,
            OriginalLeft = 72,
            Top = 80,
            OriginalTop = 80,
            Width = 450,
            OriginalWidth = 450,
            Height = 40,
            OriginalHeight = 40,
            FirstLineIndentPt = 24,
            FontFamily = "Times New Roman",
            OriginalFontFamily = "Times New Roman",
            FontSizePt = 12,
            OriginalFontSizePt = 12,
            LineHeightMultiplier = 1.5,
            OriginalLineHeightMultiplier = 1.5,
            OriginalText = "The underground portion of Shibuya Station is like a labyrinth.",
            TranslatedText = "Shibuya İstasyonu'nun yeraltı kısmı adeta bir labirent gibidir.",
            IsTranslated = true
        });
        page.TextBlocks.Add(new EditableTextBlock
        {
            PageIndex = 0,
            OriginalPageIndex = 0,
            Left = 72,
            OriginalLeft = 72,
            Top = 140,
            OriginalTop = 140,
            Width = 450,
            OriginalWidth = 450,
            Height = 40,
            OriginalHeight = 40,
            FirstLineIndentPt = 24,
            FontFamily = "Times New Roman",
            OriginalFontFamily = "Times New Roman",
            FontSizePt = 12,
            OriginalFontSizePt = 12,
            LineHeightMultiplier = 1.5,
            OriginalLineHeightMultiplier = 1.5,
            OriginalText = "Where did that guy disappear to?",
            TranslatedText = "O herif nereye kayboldu yahu?",
            IsTranslated = true
        });
        project.Pages.Add(page);

        string docxPath = Path.Combine(_tempRoot, "out.docx");
        string epubPath = Path.Combine(_tempRoot, "out.epub");
        string flowPdfPath = Path.Combine(_tempRoot, "out_flow.pdf");

        FlowDocumentConverter.ExportToDocx(project, docxPath);
        FlowDocumentConverter.ExportToEpub(project, epubPath);
        FlowDocumentConverter.ExportToCleanFlowPdf(project, flowPdfPath);

        // Verify DOCX structure and content.
        Assert.True(File.Exists(docxPath));
        using (var doc = WordprocessingDocument.Open(docxPath, false))
        {
            string bodyText = doc.MainDocumentPart?.Document.Body?.InnerText ?? string.Empty;
            Assert.Contains("Shibuya", bodyText);
            Assert.Contains("labirent gibidir", bodyText);
            Assert.Contains("nereye kayboldu", bodyText);
        }

        // Verify EPUB 3 archive structure and uncompressed mimetype entry.
        Assert.True(File.Exists(epubPath));
        using (var zip = ZipFile.OpenRead(epubPath))
        {
            var mimeEntry = zip.GetEntry("mimetype");
            Assert.NotNull(mimeEntry);
            Assert.NotNull(zip.GetEntry("META-INF/container.xml"));
            Assert.NotNull(zip.GetEntry("OEBPS/content.opf"));
            var xhtmlEntry = zip.GetEntry("OEBPS/body.xhtml");
            Assert.NotNull(xhtmlEntry);
            using var reader = new StreamReader(xhtmlEntry!.Open());
            string xhtml = reader.ReadToEnd();
            Assert.Contains("labirent gibidir", xhtml);
            Assert.Contains("nereye kayboldu", xhtml);
        }

        // Verify Clean Flow PDF is readable and contains translated paragraphs.
        Assert.True(File.Exists(flowPdfPath));
        using (var pdf = UglyToad.PdfPig.PdfDocument.Open(flowPdfPath))
        {
            Assert.True(pdf.NumberOfPages >= 1);
            string extracted = string.Join(" ", pdf.GetPages().Select(p => p.Text));
            Assert.Contains("Shibuya", extracted);
            Assert.Contains("labirent", extracted);
        }
    }

    [Fact]
    public async Task DualStageTranslationPipeline_IgnoresPoisonedUntranslatedTmEntryAndRecovers()
    {
        string tmDbPath = Path.Combine(_tempRoot, "data", "tm_poison_test.db");
        var tm = new TranslationMemoryService(tmDbPath);
        var glossary = new GlossaryService();

        string englishSentence = "Listen, stop deluding yourself before you get consumed by your delusions.";
        // Poison the SQLite TM with an untranslated verbatim English entry from an earlier dropped batch.
        await tm.StoreBatchAsync([englishSentence], "tr", [englishSentence]);

        var engine = new FlakyBatchEngine();
        var pipeline = new DualStageTranslationPipeline(engine, engine, glossary, tm);
        var req = new TranslationRequest
        {
            SourceLanguage = "en",
            TargetLanguage = "tr",
            EngineName = "browser_google",
            UseTranslationMemory = true,
            UseGlossary = false,
            Texts = [englishSentence]
        };

        var result = await pipeline.TranslateAsync(req);
        Assert.True(result.IsSuccess);
        Assert.Single(result.TranslatedTexts);
        Assert.StartsWith("TR(", result.TranslatedTexts[0]);
    }

    [Fact]
    public void PageFlowReflowEngine_AvoidsEmbeddedIllustrationsAtLargeFontSizes()
    {
        SystemFontResolver.EnsureRegistered();
        var project = new BabilDocumentProject { Title = "LN_Illustrated.pdf", SourceExtension = ".pdf" };
        var page = new DocumentPageModel { PageIndex = 0, SourceOriginalPageIndex = 0, WidthPt = 595, HeightPt = 780 };

        // Top anime illustration occupying Y = 30..290.
        page.ImageElements.Add(new EditableImageElement
        {
            PageIndex = 0,
            Left = 60,
            Top = 30,
            Width = 475,
            Height = 260,
            PixelWidth = 950,
            PixelHeight = 520
        });

        // Two paragraphs enlarged to 27pt; first block starts close to image bottom, must stay strictly below image (Top >= 304).
        for (int i = 0; i < 3; i++)
        {
            page.TextBlocks.Add(new EditableTextBlock
            {
                PageIndex = 0,
                OriginalPageIndex = 0,
                Left = 60,
                OriginalLeft = 60,
                Width = 475,
                OriginalWidth = 475,
                Top = 280 + i * 60,
                OriginalTop = 280 + i * 60,
                Height = 45,
                OriginalHeight = 45,
                FontFamily = "Times New Roman",
                OriginalFontFamily = "Times New Roman",
                FontSizePt = 27,
                OriginalFontSizePt = 12,
                LineHeightMultiplier = 1.4,
                OriginalLineHeightMultiplier = 1.4,
                OriginalText = "Surprised by the man's question, I turn around.",
                TranslatedText = "Adamın sorusu karşısında şaşırarak ona dönüyorum. Nishijou Takumi'nin Shibuya yaya geçidinde bir kargaşaya yol açmasının üzerinden henüz birkaç gün geçti.",
                IsTranslated = true
            });
        }

        project.Pages.Add(page);
        PageFlowReflowEngine.ReflowProject(project);

        // First block on page 0 must start strictly below the illustration (290 + 14 = 304pt) with zero overlap!
        Assert.True(project.Pages[0].TextBlocks[0].Top >= 304.0);
        // Enlarged 27pt paragraphs must cleanly spill into continuation page(s) with no vertical collision.
        Assert.True(project.Pages.Count >= 2);
        foreach (var p in project.Pages)
        {
            for (int j = 1; j < p.TextBlocks.Count; j++)
            {
                Assert.True(p.TextBlocks[j].Top >= p.TextBlocks[j - 1].Top + p.TextBlocks[j - 1].Height - 0.1);
            }
        }
    }

    private sealed class CountingEngine : ITranslationEngine
    {
        public int CallCount { get; private set; }
        public string Name { get; }
        public bool IsAvailable => true;

        public CountingEngine(string name) => Name = name;
        public Task<bool> InitializeAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task UnloadAsync() => Task.CompletedTask;

        public Task<IReadOnlyList<string>> TranslateBatchAsync(IReadOnlyList<string> texts, string sourceLang, string targetLang, CancellationToken ct = default)
        {
            CallCount++;
            IReadOnlyList<string> output = texts.Select(t => $"{Name}::{t}").ToList();
            return Task.FromResult(output);
        }

        public async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken ct = default)
        {
            var tr = await TranslateBatchAsync(request.Texts, request.SourceLanguage, request.TargetLanguage, ct);
            return new TranslationResult { RequestId = request.RequestId, IsSuccess = true, TranslatedTexts = tr, EngineUsed = Name };
        }
    }

    [Fact]
    public async Task EngineScopedTranslationDatabase_ReusesCacheForSameEngineAndSeparatesDifferentEngines()
    {
        string dbPath = Path.Combine(_tempRoot, "data", "engine_scoped_tm.db");
        var tm = new TranslationMemoryService(dbPath);
        var glossary = new GlossaryService();

        var chromeEngine = new CountingEngine("browser_google");
        var llmEngine = new CountingEngine("llama_vulkan");

        var chromePipe = new DualStageTranslationPipeline(chromeEngine, chromeEngine, glossary, tm);
        var llmPipe = new DualStageTranslationPipeline(llmEngine, llmEngine, glossary, tm);

        string sample = "Shibuya Station stretches deep underground like a maze.";

        // First Chrome call translates and persists under browser_google.
        var r1 = await chromePipe.TranslateAsync(new TranslationRequest { SourceLanguage = "en", TargetLanguage = "tr", EngineName = "browser_google", UseTranslationMemory = true, Texts = [sample] });
        Assert.True(r1.IsSuccess);
        Assert.False(r1.FromTranslationMemory);
        Assert.Equal(1, chromeEngine.CallCount);
        Assert.StartsWith("browser_google::", r1.TranslatedTexts[0]);

        // Second Chrome call must hit SQLite DB with ZERO engine calls!
        var r2 = await chromePipe.TranslateAsync(new TranslationRequest { SourceLanguage = "en", TargetLanguage = "tr", EngineName = "browser_google", UseTranslationMemory = true, Texts = [sample] });
        Assert.True(r2.IsSuccess);
        Assert.True(r2.FromTranslationMemory);
        Assert.Equal(1, chromeEngine.CallCount);
        Assert.Equal(r1.TranslatedTexts[0], r2.TranslatedTexts[0]);

        // Switching to a different active engine must NOT serve the old engine's cached text.
        var r3 = await llmPipe.TranslateAsync(new TranslationRequest { SourceLanguage = "en", TargetLanguage = "tr", EngineName = "llama_vulkan", UseTranslationMemory = true, Texts = [sample] });
        Assert.True(r3.IsSuccess);
        Assert.False(r3.FromTranslationMemory);
        Assert.Equal(1, llmEngine.CallCount);
        Assert.StartsWith("llama_vulkan::", r3.TranslatedTexts[0]);
        Assert.Equal(2, tm.GetEntryCount());
    }

    [Fact]
    public void StudioSessionStore_TracksRecentProjectsWithReadingProgress()
    {
        string dbPath = Path.Combine(_tempRoot, "data", "library_test.db");
        var store = new StudioSessionStore(dbPath);

        store.RecordRecentProject("p1.bdoc", "ChaosGate.pdf", "ChaosGate.pdf", lastPageIndex: 3, totalPages: 85, translatedBlocks: 40, totalBlocks: 200);
        store.RecordRecentProject("p2.bdoc", "SteinsGate.pdf", "SteinsGate.pdf", lastPageIndex: 11, totalPages: 24, translatedBlocks: 90, totalBlocks: 90);

        var list = store.LoadRecentProjects();
        Assert.Equal(2, list.Count);
        // Most recently opened appears first.
        Assert.Equal("SteinsGate.pdf", list[0].Title);
        Assert.Equal(11, list[0].LastPageIndex);
        Assert.Equal(24, list[0].TotalPages);

        Assert.Equal("ChaosGate.pdf", list[1].Title);
        Assert.Equal(3, list[1].LastPageIndex);
        Assert.Equal(85, list[1].TotalPages);

        store.RemoveRecentProject("p2.bdoc");
        Assert.Single(store.LoadRecentProjects());
    }

    [Fact]
    public void UniversalDocumentConverter_EnforcesSemanticFamiliesAndConvertsAcrossFormats()
    {
        SystemFontResolver.EnsureRegistered();

        // Semantic compatibility checks (never allow PDF -> SRT or ASS -> PDF!).
        Assert.True(UniversalDocumentConverter.IsConversionAllowed("novel.pdf", ".docx"));
        Assert.True(UniversalDocumentConverter.IsConversionAllowed("novel.pdf", ".epub"));
        Assert.False(UniversalDocumentConverter.IsConversionAllowed("novel.pdf", ".srt"));
        Assert.False(UniversalDocumentConverter.IsConversionAllowed("novel.pdf", ".xlsx"));
        Assert.True(UniversalDocumentConverter.IsConversionAllowed("episode.ass", ".srt"));
        Assert.True(UniversalDocumentConverter.IsConversionAllowed("episode.srt", ".vtt"));
        Assert.False(UniversalDocumentConverter.IsConversionAllowed("episode.ass", ".pdf"));
        Assert.True(UniversalDocumentConverter.IsConversionAllowed("table.csv", ".xlsx"));
        Assert.False(UniversalDocumentConverter.IsConversionAllowed("table.xlsx", ".epub"));

        // 1. Rich doc roundtrip: MD -> DOCX -> EPUB -> PDF -> TXT.
        string mdIn = Path.Combine(_tempRoot, "story.md");
        File.WriteAllText(mdIn, "# Chapter One\n\nShibuya Station stretched deep underground like a labyrinth.\n\nWhere did that guy go?");

        string docxOut = Path.Combine(_tempRoot, "story.docx");
        string epubOut = Path.Combine(_tempRoot, "story.epub");
        string pdfOut = Path.Combine(_tempRoot, "story.pdf");
        string txtOut = Path.Combine(_tempRoot, "story.txt");

        UniversalDocumentConverter.ConvertFile(mdIn, docxOut);
        UniversalDocumentConverter.ConvertFile(docxOut, epubOut);
        UniversalDocumentConverter.ConvertFile(epubOut, pdfOut);
        UniversalDocumentConverter.ConvertFile(pdfOut, txtOut);

        string roundtripText = File.ReadAllText(txtOut);
        Assert.Contains("Shibuya Station", roundtripText);
        Assert.Contains("Where did that guy go?", roundtripText);

        // Attempting invalid PDF -> SRT conversion must throw NotSupportedException.
        Assert.Throws<NotSupportedException>(() =>
            UniversalDocumentConverter.ConvertFile(pdfOut, Path.Combine(_tempRoot, "invalid.srt")));

        // 2. Subtitle conversion: ASS -> SRT -> VTT.
        string assIn = Path.Combine(_tempRoot, "sub.ass");
        File.WriteAllText(assIn,
            "[Script Info]\nTitle: Sub\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n" +
            "Dialogue: 0,0:00:01.50,0:00:04.25,Default,,0,0,0,,{\\an8}Hello\\NWorld\n");
        string srtOut = Path.Combine(_tempRoot, "sub.srt");
        string vttOut = Path.Combine(_tempRoot, "sub.vtt");
        UniversalDocumentConverter.ConvertFile(assIn, srtOut);
        UniversalDocumentConverter.ConvertFile(srtOut, vttOut);
        Assert.Contains("00:00:01,500 --> 00:00:04,250", File.ReadAllText(srtOut));
        Assert.Contains("WEBVTT", File.ReadAllText(vttOut));
        Assert.Contains("Hello", File.ReadAllText(vttOut));

        // 3. Spreadsheet conversion: CSV -> XLSX -> CSV.
        string csvIn = Path.Combine(_tempRoot, "data.csv");
        File.WriteAllText(csvIn, "Name,Score\nOkabe,99\nKurisu,100\n");
        string xlsxOut = Path.Combine(_tempRoot, "data.xlsx");
        string csvOut = Path.Combine(_tempRoot, "data_back.csv");
        UniversalDocumentConverter.ConvertFile(csvIn, xlsxOut);
        UniversalDocumentConverter.ConvertFile(xlsxOut, csvOut);
        Assert.Contains("Kurisu,100", File.ReadAllText(csvOut));
    }

    [Fact]
    public void ExportCompressionOptions_ReducesPdfAndImageSizeOnlyWhenEnabled()
    {
        SystemFontResolver.EnsureRegistered();

        // Create a rich noisy 600x400 PNG illustration (uncompressible as lossless PNG, shrinks dramatically as JPEG).
        byte[] rawPng;
        var rng = new Random(42);
        using (var bmp = new SKBitmap(600, 400))
        {
            for (int y = 0; y < 400; y++)
            {
                for (int x = 0; x < 600; x++)
                {
                    byte r = (byte)((x * 255 / 600 + rng.Next(0, 35)) % 256);
                    byte g = (byte)((y * 255 / 400 + rng.Next(0, 35)) % 256);
                    byte b = (byte)(((x + y) / 4 + rng.Next(0, 35)) % 256);
                    bmp.SetPixel(x, y, new SKColor(r, g, b));
                }
            }
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            rawPng = data.ToArray();
        }

        // Disabled mode MUST keep exact original lossless PNG bytes untouched.
        byte[] untouched = ExportCompressionOptions.OptimizeImageBytes(rawPng, ExportCompressionOptions.Disabled, out string m1, out string e1);
        Assert.Equal(rawPng.Length, untouched.Length);
        Assert.Equal("image/png", m1);
        Assert.Equal(".png", e1);

        // Enabled mode converts PNG -> JPEG and dramatically reduces size.
        byte[] compressed = ExportCompressionOptions.OptimizeImageBytes(rawPng, ExportCompressionOptions.High, out string m2, out string e2);
        Assert.Equal("image/jpeg", m2);
        Assert.Equal(".jpg", e2);
        Assert.True(compressed.Length < rawPng.Length * 0.4, $"Expected significant PNG->JPG reduction: {rawPng.Length} -> {compressed.Length}");

        // End-to-end Flow PDF export: compressed PDF must be significantly smaller than uncompressed PDF.
        var project = new BabilDocumentProject { Title = "ArtBook.pdf", SourceExtension = ".pdf" };
        var page = new DocumentPageModel { PageIndex = 0, SourceOriginalPageIndex = 0, WidthPt = 595, HeightPt = 842 };
        page.ImageElements.Add(new EditableImageElement
        {
            PageIndex = 0,
            Left = 60,
            Top = 60,
            Width = 450,
            Height = 300,
            PixelWidth = 600,
            PixelHeight = 400,
            OriginalPngBase64 = Convert.ToBase64String(rawPng)
        });
        page.TextBlocks.Add(new EditableTextBlock
        {
            PageIndex = 0,
            OriginalPageIndex = 0,
            Left = 60,
            OriginalLeft = 60,
            Top = 400,
            OriginalTop = 400,
            Width = 450,
            OriginalWidth = 450,
            Height = 40,
            OriginalHeight = 40,
            OriginalText = "Illustration caption.",
            TranslatedText = "İllüstrasyon açıklaması.",
            IsTranslated = true
        });
        project.Pages.Add(page);

        string pdfLossless = Path.Combine(_tempRoot, "art_lossless.pdf");
        string pdfCompressed = Path.Combine(_tempRoot, "art_compressed.pdf");
        FlowDocumentConverter.ExportToCleanFlowPdf(project, pdfLossless, ExportCompressionOptions.Disabled);
        FlowDocumentConverter.ExportToCleanFlowPdf(project, pdfCompressed, ExportCompressionOptions.High);

        long losslessLen = new FileInfo(pdfLossless).Length;
        long compressedLen = new FileInfo(pdfCompressed).Length;
        Assert.True(compressedLen < losslessLen * 0.5, $"Expected compressed PDF ({compressedLen}) < 50% of lossless PDF ({losslessLen})");
    }
}
