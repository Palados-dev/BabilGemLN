namespace BabilDoc.UnitTests.Translation;

using System;
using System.Collections.Generic;
using System.Linq;
using BabilDoc.Infrastructure.Translation;
using Xunit;

public class BracketBatchHelperTests
{
    [Fact]
    public void FormatBracketBatch_ProducesExpectedIndexedFormat()
    {
        var texts = new[] { "First line", "Second line", "Third line" };
        var formatted = BracketBatchHelper.FormatBracketBatch(texts);

        Assert.Contains("[1]\nFirst line", formatted);
        Assert.Contains("[2]\nSecond line", formatted);
        Assert.Contains("[3]\nThird line", formatted);
    }

    [Fact]
    public void FormatBracketBatch_EmptyOrNull_ReturnsEmptyString()
    {
        Assert.Equal(string.Empty, BracketBatchHelper.FormatBracketBatch(Array.Empty<string>()));
        Assert.Equal(string.Empty, BracketBatchHelper.FormatBracketBatch(null!));
    }

    [Fact]
    public void FormatBracketBatch_NormalizesNewlines()
    {
        var texts = new[] { "Line with\r\ncarriage return\nand newline" };
        var formatted = BracketBatchHelper.FormatBracketBatch(texts);

        Assert.DoesNotContain("\r\n", formatted);
        Assert.Contains("[1]\nLine with carriage return and newline", formatted);
    }

    [Fact]
    public void ParseBracketBatch_ParsesStandardAndFullWidthBrackets()
    {
        string raw = "[1] Translated One\n\n【2】 Translated Two\n\n〔3〕 Translated Three";
        var parsed = BracketBatchHelper.ParseBracketBatch(raw, 3);

        Assert.Equal(3, parsed.Count);
        Assert.Equal("Translated One", parsed[0]);
        Assert.Equal("Translated Two", parsed[1]);
        Assert.Equal("Translated Three", parsed[2]);
    }

    [Fact]
    public void ParseBracketBatch_HandlesOptionalColons()
    {
        string raw = "[1]: Translated with colon\n\n[2] : Translated with space and colon";
        var parsed = BracketBatchHelper.ParseBracketBatch(raw, 2);

        Assert.Equal(2, parsed.Count);
        Assert.Equal("Translated with colon", parsed[0]);
        Assert.Equal("Translated with space and colon", parsed[1]);
    }

    [Fact]
    public void ParseBracketBatch_MissingTags_FallsBackToHybrid()
    {
        string raw = "[1] Only first tag exists";
        var fallback = new[] { "Fallback 1", "Fallback 2" };
        var parsed = BracketBatchHelper.ParseBracketBatch(raw, 2, fallback);

        Assert.Equal(2, parsed.Count);
        Assert.Equal("Only first tag exists", parsed[0]);
        Assert.Equal("Fallback 2", parsed[1]);
    }

    [Fact]
    public void ParseBracketBatch_SystemMessage_ReturnsFallbackOrEmpty()
    {
        string raw = "[System] Rate limit exceeded or service unavailable";
        var fallback = new[] { "Original 1", "Original 2" };
        var parsed = BracketBatchHelper.ParseBracketBatch(raw, 2, fallback);

        Assert.Equal(2, parsed.Count);
        Assert.Equal("Original 1", parsed[0]);
        Assert.Equal("Original 2", parsed[1]);
    }

    [Fact]
    public void ParseBracketBatch_NullOrEmpty_ReturnsFallback()
    {
        var fallback = new[] { "Orig 1", "Orig 2" };
        var parsed = BracketBatchHelper.ParseBracketBatch(null, 2, fallback);

        Assert.Equal(2, parsed.Count);
        Assert.Equal("Orig 1", parsed[0]);
        Assert.Equal("Orig 2", parsed[1]);
    }

    [Fact]
    public void ChunkTexts_SplitsCorrectly()
    {
        var items = Enumerable.Range(1, 35).Select(i => $"Item {i}").ToList();
        var chunks = BracketBatchHelper.ChunkTexts(items, 15);

        Assert.Equal(3, chunks.Count);
        Assert.Equal(15, chunks[0].Count);
        Assert.Equal(15, chunks[1].Count);
        Assert.Equal(5, chunks[2].Count);
        Assert.Equal("Item 1", chunks[0][0]);
        Assert.Equal("Item 35", chunks[2][4]);
    }

    [Fact]
    public void ChunkTexts_EmptyOrNull_ReturnsEmpty()
    {
        Assert.Empty(BracketBatchHelper.ChunkTexts(Array.Empty<string>()));
        Assert.Empty(BracketBatchHelper.ChunkTexts(null!));
    }
}
