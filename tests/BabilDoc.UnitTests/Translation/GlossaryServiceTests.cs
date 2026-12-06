namespace BabilDoc.UnitTests.Translation;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using BabilDoc.Core.Services;
using Xunit;

public class GlossaryServiceTests
{
    private readonly GlossaryService _glossaryService = new();

    [Fact]
    public void LockTerms_ReplacesTermsWithSequentialTokens()
    {
        var glossary = new Dictionary<string, string>
        {
            ["Neural Network"] = "Yapay Sinir Ağı",
            ["Deep Learning"] = "Derin Öğrenme"
        };

        var (locked, map) = _glossaryService.LockTerms("Neural Network and Deep Learning are related.", glossary);

        Assert.Contains("[[GLOSS_0]]", locked);
        Assert.Contains("[[GLOSS_1]]", locked);
        Assert.DoesNotContain("Neural Network", locked);
        Assert.DoesNotContain("Deep Learning", locked);

        string restored = _glossaryService.RestoreTerms(locked, map);
        Assert.Equal("Yapay Sinir Ağı and Derin Öğrenme are related.", restored);
    }

    [Fact]
    public void LockTerms_SortsByLengthDescending_MatchesLongestFirst()
    {
        var glossary = new Dictionary<string, string>
        {
            ["Studio"] = "Stüdyo",
            ["BabilDoc Studio"] = "BabilDoc Stüdyosu"
        };

        var (locked, map) = _glossaryService.LockTerms("Welcome to BabilDoc Studio today.", glossary);

        // Longest phrase "BabilDoc Studio" must be claimed by [[GLOSS_0]]
        Assert.Contains("[[GLOSS_0]]", locked);
        Assert.DoesNotContain("BabilDoc Stüdyo", locked);

        string restored = _glossaryService.RestoreTerms(locked, map);
        Assert.Equal("Welcome to BabilDoc Stüdyosu today.", restored);
    }

    [Fact]
    public void LockTerms_CaseInsensitiveMatching()
    {
        var glossary = new Dictionary<string, string>
        {
            ["directml"] = "DirectML Hızlandırması"
        };

        var (locked, map) = _glossaryService.LockTerms("Running on DIRECTML backend.", glossary);

        Assert.Contains("[[GLOSS_0]]", locked);
        string restored = _glossaryService.RestoreTerms(locked, map);
        Assert.Equal("Running on DirectML Hızlandırması backend.", restored);
    }

    [Fact]
    public void LockTerms_SpecialRegexCharacters_EscapedCleanly()
    {
        var glossary = new Dictionary<string, string>
        {
            ["C++ (v14.0) [Standard]"] = "C++ v14 Standart"
        };

        var (locked, map) = _glossaryService.LockTerms("Compiler: C++ (v14.0) [Standard] enabled.", glossary);

        Assert.Contains("[[GLOSS_0]]", locked);
        string restored = _glossaryService.RestoreTerms(locked, map);
        Assert.Equal("Compiler: C++ v14 Standart enabled.", restored);
    }

    [Fact]
    public void RestoreTerms_NonRecursive_DoesNotExpandReplacementContainingToken()
    {
        var tokenMap = new Dictionary<string, string>
        {
            ["[[GLOSS_0]]"] = "Contains [[GLOSS_1]] inside",
            ["[[GLOSS_1]]"] = "Should Not Replace"
        };

        string translated = "Result: [[GLOSS_0]]";
        string restored = _glossaryService.RestoreTerms(translated, tokenMap);

        // [[GLOSS_1]] inside replacement of [[GLOSS_0]] must NOT be recursively replaced
        Assert.Equal("Result: Contains [[GLOSS_1]] inside", restored);
    }

    [Fact]
    public void RestoreTerms_MissingTokenInTranslated_PreservesAvailable()
    {
        var tokenMap = new Dictionary<string, string>
        {
            ["[[GLOSS_0]]"] = "Terim 1",
            ["[[GLOSS_1]]"] = "Terim 2"
        };

        // LLM dropped [[GLOSS_1]] from its output
        string translated = "Translated: [[GLOSS_0]] and nothing else.";
        string restored = _glossaryService.RestoreTerms(translated, tokenMap);

        Assert.Equal("Translated: Terim 1 and nothing else.", restored);
    }

    [Fact]
    public void LockBatch_And_RestoreBatch_MaintainsIndices()
    {
        var glossary = new Dictionary<string, string>
        {
            ["Alpha"] = "Alfa",
            ["Beta"] = "Beta"
        };

        var texts = new[] { "Alpha test", "Beta test" };
        var lockedBatch = _glossaryService.LockBatch(texts, glossary);

        Assert.Equal(2, lockedBatch.Count);

        var translated = new[] { "Translated " + lockedBatch[0].LockedText, "Translated " + lockedBatch[1].LockedText };
        var maps = lockedBatch.Select(x => x.TokenMap).ToList();

        var restored = _glossaryService.RestoreBatch(translated, maps);

        Assert.Equal("Translated Alfa test", restored[0]);
        Assert.Equal("Translated Beta test", restored[1]);
    }

    [Fact]
    public void Performance_1000Terms_ExecutesFast()
    {
        var glossary = new Dictionary<string, string>();
        for (int i = 0; i < 1000; i++)
        {
            glossary[$"Term_{i}"] = $"Hedef_{i}";
        }
        glossary["Crucial Keyword"] = "Önemli Anahtar Kelime";

        var sw = Stopwatch.StartNew();
        var (locked, map) = _glossaryService.LockTerms("This text contains Crucial Keyword and Term_500.", glossary);
        string restored = _glossaryService.RestoreTerms(locked, map);
        sw.Stop();

        Assert.Contains("Önemli Anahtar Kelime", restored);
        Assert.Contains("Hedef_500", restored);
        Assert.True(sw.ElapsedMilliseconds < 500); // Sub-second performance
    }
}
