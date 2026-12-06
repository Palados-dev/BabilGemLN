using BabilDoc.Infrastructure.Downloader;

namespace BabilDoc.UnitTests;

public class LibreOfficeTrimmerTests : IDisposable
{
    private readonly string _testDir;

    public LibreOfficeTrimmerTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "BabilDoc_TrimmerTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testDir))
            {
                Directory.Delete(_testDir, recursive: true);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Cleanup warning for '{0}': {1}", _testDir, ex.Message);
        }
    }

    [Fact]
    public void Trim_RemovesHelpTemplatesAndExcessDictionaries_WhilePreservingCoreAndTargetLanguages()
    {
        // Setup mock LibreOffice folder structure
        var programDir = Path.Combine(_testDir, "program");
        Directory.CreateDirectory(programDir);
        File.WriteAllText(Path.Combine(programDir, "soffice.exe"), "dummy soffice binary");

        var helpDir = Path.Combine(_testDir, "help");
        Directory.CreateDirectory(helpDir);
        File.WriteAllText(Path.Combine(helpDir, "index.html"), "help content");

        var shareHelpDir = Path.Combine(_testDir, @"share\help");
        Directory.CreateDirectory(shareHelpDir);
        File.WriteAllText(Path.Combine(shareHelpDir, "manual.pdf"), "manual content");

        var shareTemplateDir = Path.Combine(_testDir, @"share\template");
        Directory.CreateDirectory(shareTemplateDir);
        File.WriteAllText(Path.Combine(shareTemplateDir, "doc.ott"), "template content");

        var extDir = Path.Combine(_testDir, @"share\extensions");
        var dictEn = Path.Combine(extDir, "dict-en");
        var dictTr = Path.Combine(extDir, "dict-tr");
        var dictDe = Path.Combine(extDir, "dict-de");
        var dictFr = Path.Combine(extDir, "dict-fr");

        Directory.CreateDirectory(dictEn);
        File.WriteAllText(Path.Combine(dictEn, "en.dic"), "english words");

        Directory.CreateDirectory(dictTr);
        File.WriteAllText(Path.Combine(dictTr, "tr.dic"), "turkce kelimeler");

        Directory.CreateDirectory(dictDe);
        File.WriteAllText(Path.Combine(dictDe, "de.dic"), "deutsche woerter");

        Directory.CreateDirectory(dictFr);
        File.WriteAllText(Path.Combine(dictFr, "fr.dic"), "mots francais");

        File.WriteAllText(Path.Combine(_testDir, "README.txt"), "readme text");
        File.WriteAllText(Path.Combine(_testDir, "LICENSE.txt"), "license text");

        // Execute trimming
        var result = LibreOfficeTrimmer.Trim(_testDir);

        Assert.True(result.IsSuccess);
        Assert.True(result.FilesDeleted > 0);
        Assert.True(result.DirectoriesDeleted > 0);
        Assert.True(result.BytesFreed > 0);

        // Core program files must remain intact
        Assert.True(File.Exists(Path.Combine(programDir, "soffice.exe")));

        // En and Tr dictionaries must be preserved
        Assert.True(Directory.Exists(dictEn));
        Assert.True(Directory.Exists(dictTr));

        // Excess dictionaries and help folders must be purged
        Assert.False(Directory.Exists(dictDe));
        Assert.False(Directory.Exists(dictFr));
        Assert.False(Directory.Exists(helpDir));
        Assert.False(Directory.Exists(shareHelpDir));
        Assert.False(Directory.Exists(shareTemplateDir));
        Assert.False(File.Exists(Path.Combine(_testDir, "README.txt")));
        Assert.False(File.Exists(Path.Combine(_testDir, "LICENSE.txt")));
    }

    [Fact]
    public void Trim_NonExistentDirectory_ReturnsFailureGracefully()
    {
        var nonExistent = Path.Combine(_testDir, "does_not_exist_" + Guid.NewGuid().ToString("N"));
        var result = LibreOfficeTrimmer.Trim(nonExistent);

        Assert.False(result.IsSuccess);
        Assert.NotNull(result.ErrorMessage);
    }
}
