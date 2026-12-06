namespace BabilDoc.UnitTests.Documents;

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Models;
using BabilDoc.Core.Services;
using BabilDoc.Documents;
using BabilDoc.Documents.Pdf;
using BabilDoc.Documents.Processors;
using BabilDoc.Documents.Typography;
using BabilDoc.Infrastructure.Downloader;
using BabilDoc.Infrastructure.Translation;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;
using Xunit;
using PigDocument = UglyToad.PdfPig.PdfDocument;

public sealed class DocumentProcessorsTests : IDisposable
{
    private readonly string _tempRoot;

    public DocumentProcessorsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "babildoc_proc_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        PortableSandboxManager.Initialize(_tempRoot);
    }

    public void Dispose()
    {
        PortableSandboxManager.Reset();
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore locked temp files on cleanup.
        }
    }

    private sealed class DeterministicMockEngine : ITranslationEngine
    {
        public string Name => "mock_deterministic";
        public bool IsAvailable => true;
        public int BatchCallCount { get; private set; }

        public Task<bool> InitializeAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task UnloadAsync() => Task.CompletedTask;

        public Task<IReadOnlyList<string>> TranslateBatchAsync(IReadOnlyList<string> texts, string sourceLang, string targetLang, CancellationToken ct = default)
        {
            BatchCallCount++;
            IReadOnlyList<string> results = texts.Select(t => $"TR[{t}]").ToList();
            return Task.FromResult(results);
        }

        public async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken ct = default)
        {
            var translated = await TranslateBatchAsync(request.Texts, request.SourceLanguage, request.TargetLanguage, ct);
            return new TranslationResult
            {
                RequestId = request.RequestId,
                IsSuccess = true,
                TranslatedTexts = translated,
                EngineUsed = Name
            };
        }
    }

    [Fact]
    public async Task SubtitleAndMarkdown_PreservesTimestampsAndCodeFences()
    {
        var engine = new DeterministicMockEngine();
        var processor = new SubtitleAndTextProcessor();

        string srtIn = Path.Combine(_tempRoot, "sample.srt");
        string srtOut = Path.Combine(_tempRoot, "sample_tr.srt");
        await File.WriteAllTextAsync(srtIn, "1\n00:00:01,000 --> 00:00:03,500\nHello world\n\n2\n00:00:04,000 --> 00:00:06,000\nSecond line");

        bool srtOk = await processor.ProcessDocumentAsync(srtIn, srtOut, new TranslationRequest { TargetLanguage = "tr" }, engine);
        Assert.True(srtOk);
        string srtResult = await File.ReadAllTextAsync(srtOut);
        Assert.Contains("00:00:01,000 --> 00:00:03,500", srtResult);
        Assert.Contains("TR[Hello world]", srtResult);
        Assert.Contains("TR[Second line]", srtResult);

        string mdIn = Path.Combine(_tempRoot, "sample.md");
        string mdOut = Path.Combine(_tempRoot, "sample_tr.md");
        await File.WriteAllTextAsync(mdIn, "# Main Title\n\n```csharp\nvar x = 42;\n```\n\nBody text");

        bool mdOk = await processor.ProcessDocumentAsync(mdIn, mdOut, new TranslationRequest { TargetLanguage = "tr" }, engine);
        Assert.True(mdOk);
        string mdResult = await File.ReadAllTextAsync(mdOut);
        Assert.Contains("# TR[Main Title]", mdResult);
        Assert.Contains("var x = 42;", mdResult);
        Assert.DoesNotContain("TR[var x = 42;]", mdResult);
        Assert.Contains("TR[Body text]", mdResult);
    }

    [Fact]
    public async Task OpenXmlDocxProcessor_TranslatesAndAppliesTypographyAndTableFitting()
    {
        string srcDocx = Path.Combine(_tempRoot, "sample.docx");
        string dstDocx = Path.Combine(_tempRoot, "sample_tr.docx");

        using (var doc = WordprocessingDocument.Create(srcDocx, WordprocessingDocumentType.Document))
        {
            var mainPart = doc.AddMainDocumentPart();
            mainPart.Document = new Document(
                new Body(
                    new Paragraph(new Run(new Text("Original heading"))),
                    new Table(
                        new TableRow(
                            new TableRowProperties(new TableRowHeight { Val = 300, HeightType = HeightRuleValues.Exact }),
                            new TableCell(new Paragraph(new Run(new Text("Cell value"))))
                        )
                    )
                ));
            mainPart.Document.Save();
        }

        var processor = new OpenXmlDocxProcessor();
        bool ok = await processor.ProcessDocumentAsync(srcDocx, dstDocx, new TranslationRequest { TargetLanguage = "tr" }, new DeterministicMockEngine());
        Assert.True(ok);
        Assert.True(File.Exists(dstDocx));

        using var outDoc = WordprocessingDocument.Open(dstDocx, isEditable: false);
        string bodyText = outDoc.MainDocumentPart!.Document.Body!.InnerText;
        Assert.Contains("TR[Original heading]", bodyText);
        Assert.Contains("TR[Cell value]", bodyText);

        var rowHeight = outDoc.MainDocumentPart.Document.Body.Descendants<TableRowHeight>().First();
        Assert.Equal(HeightRuleValues.AtLeast, rowHeight.HeightType!.Value);
    }

    [Fact]
    public async Task PdfDocumentProcessor_TranslatesDirectLayoutAndBilingualMode()
    {
        SystemFontResolver.EnsureRegistered();

        string srcPdf = Path.Combine(_tempRoot, "sample.pdf");
        string dstPdf = Path.Combine(_tempRoot, "sample_tr.pdf");
        string bilingualPdf = Path.Combine(_tempRoot, "sample_bilingual.pdf");

        using (var pdf = new PdfDocument())
        {
            var page = pdf.AddPage();
            using var gfx = XGraphics.FromPdfPage(page);
            var font = new XFont("Segoe UI", 14, XFontStyle.Regular);
            gfx.DrawString("Welcome to BabilDoc PDF translation engine", font, XBrushes.Black, new XPoint(50, 80));
            gfx.DrawString("Turkish characters test paragraph", font, XBrushes.Black, new XPoint(50, 120));
            pdf.Save(srcPdf);
        }

        var processor = new PdfDocumentProcessor { GenerateBilingualPdf = false };
        bool ok = await processor.ProcessDocumentAsync(srcPdf, dstPdf, new TranslationRequest { TargetLanguage = "tr" }, new DeterministicMockEngine());
        Assert.True(ok);
        Assert.True(File.Exists(dstPdf));

        using (var pig = PigDocument.Open(dstPdf))
        {
            Assert.Equal(1, pig.NumberOfPages);
            string extracted = pig.GetPage(1).Text;
            Assert.Contains("TR[", extracted);
        }

        processor.GenerateBilingualPdf = true;
        bool biOk = await processor.ProcessDocumentAsync(srcPdf, bilingualPdf, new TranslationRequest { TargetLanguage = "tr" }, new DeterministicMockEngine());
        Assert.True(biOk);
        using (var biDoc = PdfReader.Open(bilingualPdf, PdfDocumentOpenMode.InformationOnly))
        {
            Assert.Equal(2, biDoc.PageCount);
        }
    }

    [Fact]
    public async Task DualStagePipeline_AppliesGlossaryAndPartialTranslationMemory()
    {
        string dbPath = Path.Combine(_tempRoot, "data", "tm_partial.db");
        var tm = new TranslationMemoryService(dbPath);
        await tm.StoreAsync("Cached sentence", "tr", "Onbellekteki cumle");

        var mock = new DeterministicMockEngine();
        var glossary = new Dictionary<string, string> { ["BabilDoc"] = "BabilBelge" };
        var pipeline = new DualStageTranslationPipeline(mock, mock, new GlossaryService(), tm, glossary);

        var req = new TranslationRequest
        {
            SourceLanguage = "en",
            TargetLanguage = "tr",
            Texts = ["Cached sentence", "Welcome to BabilDoc studio"],
            UseDualStage = false,
            UseGlossary = true,
            UseTranslationMemory = true
        };

        var res = await pipeline.TranslateAsync(req);
        Assert.True(res.IsSuccess);
        Assert.Equal("Onbellekteki cumle", res.TranslatedTexts[0]);
        Assert.Contains("BabilBelge", res.TranslatedTexts[1]);
        Assert.Equal(1, mock.BatchCallCount);
    }

    [Fact]
    public async Task ArchiveExtractor_SafelyExtractsZipAndStripsRootFolder()
    {
        string zipPath = Path.Combine(_tempRoot, "sample.zip");
        string extractDir = Path.Combine(_tempRoot, "extracted");

        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("root-v1/hello.txt");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write("portable");
        }

        await ArchiveExtractor.ExtractAsync(zipPath, extractDir, stripSingleRootFolder: true);
        Assert.True(File.Exists(Path.Combine(extractDir, "hello.txt")));
        Assert.Equal("portable", await File.ReadAllTextAsync(Path.Combine(extractDir, "hello.txt")));
    }

    [Fact]
    public void SettingsService_PersistsPortableConfigAndUpdatesExternalModelsDir()
    {
        var svc = new SettingsService();
        var settings = new AppSettings
        {
            PrimaryEngine = "browser_google",
            BrowserPreference = "auto",
            ExternalModelsDirectory = _tempRoot,
            GenerateBilingualPdf = true
        };
        svc.Save(settings);

        var reloaded = svc.Load();
        Assert.Equal("browser_google", reloaded.PrimaryEngine);
        Assert.Equal(_tempRoot, reloaded.ExternalModelsDirectory);
        Assert.Equal(_tempRoot, PortableSandboxManager.ExternalModelsDir);
        Assert.True(reloaded.GenerateBilingualPdf);
    }

    [Fact]
    public void GTranslateEngine_SupportsAllConfiguredProviders()
    {
        using var google = new GTranslateEngine(GTranslateEngine.Provider.Google);
        using var bing = new GTranslateEngine(GTranslateEngine.Provider.Bing);
        using var yandex = new GTranslateEngine(GTranslateEngine.Provider.Yandex);

        Assert.Equal("gtranslate_google", google.Name);
        Assert.Equal("gtranslate_bing", bing.Name);
        Assert.Equal("gtranslate_yandex", yandex.Name);
        Assert.True(google.IsAvailable);
    }
}
