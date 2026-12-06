namespace BabilDoc.UnitTests.Translation;

using BabilDoc.Core.Native;
using BabilDoc.Infrastructure.Translation;
using Xunit;

public class VramDetectorTests
{
    [Fact]
    public void GetDedicatedVramBytes_ReturnsNonNegative()
    {
        long bytes = VramDetector.GetDedicatedVramBytes();
        Assert.True(bytes >= 0);
    }

    [Fact]
    public void GetDedicatedVramMb_ConsistentWithBytes()
    {
        long bytes = VramDetector.GetDedicatedVramBytes();
        long mb = VramDetector.GetDedicatedVramMb();
        Assert.Equal(bytes / (1024 * 1024), mb);
    }

    [Theory]
    [InlineData(8192, 1.8, -1)]
    [InlineData(4096, 2.0, -1)]
    [InlineData(2048, 7.0, 12)]
    [InlineData(0, 1.8, 0)]
    public void CalculateGpuLayers_OffloadStrategy_MatchesExpected(long vramMb, double modelSizeB, int expectedLayers)
    {
        int layers = LlamaVulkanEngine.CalculateGpuLayers(vramMb, modelSizeB);
        Assert.Equal(expectedLayers, layers);
    }

    [Theory]
    [InlineData("hy_mt2_1_8b_q4_k_m.gguf", "hy_mt_1_8b")]
    [InlineData("hy-mt-7b-q8_0.gguf", "hy_mt_7b")]
    [InlineData("gemma-4-e2b-it.gguf", "gemma")]
    [InlineData("qwen2.5-7b-instruct.gguf", "qwen")]
    [InlineData("unknown_model.gguf", "hy_mt_1_8b")]
    public void DetectModelFamily_ClassifiesKnownModelsCorrectly(string filename, string expectedFamily)
    {
        string family = LlamaVulkanEngine.DetectModelFamily(filename);
        Assert.Equal(expectedFamily, family);
    }

    [Fact]
    public void GetModelParameterSize_ReturnsExpectedParameters()
    {
        Assert.Equal(1.8, LlamaVulkanEngine.GetModelParameterSize("hy_mt_1_8b"));
        Assert.Equal(7.0, LlamaVulkanEngine.GetModelParameterSize("hy_mt_7b"));
        Assert.Equal(2.0, LlamaVulkanEngine.GetModelParameterSize("gemma-2b"));
        Assert.Equal(4.0, LlamaVulkanEngine.GetModelParameterSize("gemma-e4b"));
    }
}
