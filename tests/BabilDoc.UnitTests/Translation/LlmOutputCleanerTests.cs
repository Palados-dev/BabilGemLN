namespace BabilDoc.UnitTests.Translation;

using BabilDoc.Infrastructure.Translation;
using Xunit;

public class LlmOutputCleanerTests
{
    [Fact]
    public void Clean_StripsThinkingTagsRecursively()
    {
        string raw = "<think>First thought <think>nested reasoning</think> conclusion</think>Gerçek çeviri metni.";
        string clean = LlmOutputCleaner.Clean(raw);

        Assert.Equal("Gerçek çeviri metni.", clean);
    }

    [Fact]
    public void Clean_StripsThoughtTagsRecursively()
    {
        string raw = "<thought>Internal reasoning process</thought>Belge çevirisi tamamlandı.";
        string clean = LlmOutputCleaner.Clean(raw);

        Assert.Equal("Belge çevirisi tamamlandı.", clean);
    }

    [Fact]
    public void Clean_UnclosedThinkTag_TruncatesAtOpeningTag()
    {
        string raw = "Başarılı çeviri<think>Model began thinking and was cut off...";
        string clean = LlmOutputCleaner.Clean(raw);

        Assert.Equal("Başarılı çeviri", clean);
    }

    [Fact]
    public void Clean_SpecialTokens_StripsHyAndImEnd()
    {
        string raw = "<｜hy_Assistant｜>Çeviri: Bu bir test cümlesidir.<|im_end|><extra_0>";
        string clean = LlmOutputCleaner.Clean(raw);

        Assert.Equal("Bu bir test cümlesidir.", clean);
    }

    [Fact]
    public void Clean_RoleHeaders_StripsAssistantPreamble()
    {
        string raw = "system\nYou are a translator.\nassistant\nDoğrudan çevrilen metin.";
        string clean = LlmOutputCleaner.Clean(raw);

        Assert.Equal("Doğrudan çevrilen metin.", clean);
    }

    [Fact]
    public void Clean_Prefixes_StripsTranslationLabels()
    {
        Assert.Equal("Metin", LlmOutputCleaner.Clean("Translation: Metin"));
        Assert.Equal("Metin", LlmOutputCleaner.Clean("Translated: Metin"));
        Assert.Equal("Metin", LlmOutputCleaner.Clean("Çeviri: Metin"));
        Assert.Equal("Metin", LlmOutputCleaner.Clean("الترجمة: Metin"));
    }

    [Fact]
    public void Clean_EnclosingQuotes_StripsMatchingQuotes()
    {
        Assert.Equal("Tırnak içi metin", LlmOutputCleaner.Clean("\"Tırnak içi metin\""));
        Assert.Equal("Tırnak içi metin", LlmOutputCleaner.Clean("“Tırnak içi metin”"));
        Assert.Equal("\"Tek taraflı tırnak", LlmOutputCleaner.Clean("\"Tek taraflı tırnak"));
    }

    [Fact]
    public void Clean_EmptyOrWhitespace_ReturnsEmptyString()
    {
        Assert.Equal(string.Empty, LlmOutputCleaner.Clean(string.Empty));
        Assert.Equal(string.Empty, LlmOutputCleaner.Clean("   \n\t  "));
        Assert.Equal(string.Empty, LlmOutputCleaner.Clean(null!));
    }
}
