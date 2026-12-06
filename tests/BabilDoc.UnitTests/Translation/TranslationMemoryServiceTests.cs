namespace BabilDoc.UnitTests.Translation;

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using BabilDoc.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

public class TranslationMemoryServiceTests : IDisposable
{
    private readonly string _testDbPath;

    public TranslationMemoryServiceTests()
    {
        _testDbPath = Path.Combine(Path.GetTempPath(), "babil_unit_tm_" + Guid.NewGuid().ToString("N") + ".db");
    }

    public void Dispose()
    {
        try
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(_testDbPath))
            {
                File.Delete(_testDbPath);
            }
        }
        catch { }
    }

    [Fact]
    public async Task StoreAsync_And_LookupAsync_ReturnsStoredTranslation()
    {
        var tm = new TranslationMemoryService(_testDbPath);
        await tm.StoreAsync("Artificial Intelligence", "tr", "Yapay Zeka");

        string? result = await tm.LookupAsync("Artificial Intelligence", "tr");

        Assert.Equal("Yapay Zeka", result);
    }

    [Fact]
    public void ComputeSourceHash_CollapsesWhitespace()
    {
        string hash1 = TranslationMemoryService.ComputeSourceHash("Hello   World  \n\t from   Babil", "tr");
        string hash2 = TranslationMemoryService.ComputeSourceHash("Hello World from Babil", "tr");

        Assert.Equal(hash1, hash2);
    }

    [Fact]
    public async Task StoreAsync_Upsert_OverwritesPreviousTranslation()
    {
        var tm = new TranslationMemoryService(_testDbPath);
        await tm.StoreAsync("Key", "tr", "Old Translation");
        await tm.StoreAsync("Key", "tr", "New Translation");

        string? result = await tm.LookupAsync("Key", "tr");

        Assert.Equal("New Translation", result);
    }

    [Fact]
    public async Task StoreBatchAsync_And_LookupBatchAsync_ReturnsExactMatches()
    {
        var tm = new TranslationMemoryService(_testDbPath);
        var sources = new[] { "Apple", "Banana", "Orange" };
        var targets = new[] { "Elma", "Muz", "Portakal" };

        await tm.StoreBatchAsync(sources, "tr", targets);

        var query = new[] { "Apple", "Grape", "Orange" };
        var hits = await tm.LookupBatchAsync(query, "tr");

        Assert.Equal(2, hits.Count);
        Assert.Equal("Elma", hits[0]);
        Assert.False(hits.ContainsKey(1)); // "Grape" is a miss
        Assert.Equal("Portakal", hits[2]);
    }

    [Fact]
    public async Task LookupAsync_NonExistent_ReturnsNull()
    {
        var tm = new TranslationMemoryService(_testDbPath);
        string? result = await tm.LookupAsync("NonExistentTerm", "tr");

        Assert.Null(result);
    }

    [Fact]
    public async Task CorruptedDatabase_SafelyRecreatesAndRecovers()
    {
        // 1. Initialize and write junk to simulate SQLite corruption
        var tm = new TranslationMemoryService(_testDbPath);
        await tm.StoreAsync("Pre-corrupt text", "tr", "Çeviri");
        SqliteConnection.ClearAllPools();

        // Overwrite file with garbage bytes
        File.WriteAllBytes(_testDbPath, new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x11, 0x22, 0x33 });

        // 2. Instantiating service must detect corruption, wipe corrupted DB, and recreate clean schema
        var recoveredTm = new TranslationMemoryService(_testDbPath);
        await recoveredTm.StoreAsync("Post-corrupt text", "tr", "Yeni Çeviri");

        string? result = await recoveredTm.LookupAsync("Post-corrupt text", "tr");
        Assert.Equal("Yeni Çeviri", result);
    }

    [Fact]
    public async Task LargeBlobText_StoresAndRetrievesSuccessfully()
    {
        var tm = new TranslationMemoryService(_testDbPath);
        string largeSource = new('A', 100_000);
        string largeTarget = new('B', 100_000);

        await tm.StoreAsync(largeSource, "tr", largeTarget);
        string? result = await tm.LookupAsync(largeSource, "tr");

        Assert.Equal(largeTarget, result);
    }
}
