namespace BabilDoc.UnitTests.Translation;

using System;
using System.IO;
using System.Linq;
using System.Text;
using BabilDoc.Infrastructure.Translation;
using Xunit;

public class GgufHeaderRepairTests : IDisposable
{
    private readonly string _testDir;

    public GgufHeaderRepairTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "babil_test_gguf_" + Guid.NewGuid().ToString("N"));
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
        catch { }
    }

    private static byte[] CreateGgufBytes(bool corruptEos)
    {
        var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes("GGUF")); // Magic
        ms.Write(new byte[] { 0x03, 0x00, 0x00, 0x00 }); // Version 3
        ms.Write(new byte[] { 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 }); // Tensor count
        ms.Write(new byte[] { 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 }); // Metadata count

        // Metadata key: tokenizer.ggml.eos_token_id
        byte[] keyBytes = Encoding.ASCII.GetBytes("tokenizer.ggml.eos_token_id");
        ms.Write(keyBytes);
        ms.Write(new byte[] { 0x04, 0x00, 0x00, 0x00 }); // Type UINT32

        // Value: 3 (corrupt) or 120020 (clean)
        if (corruptEos)
        {
            ms.Write(new byte[] { 0x03, 0x00, 0x00, 0x00 });
        }
        else
        {
            ms.Write(new byte[] { 0xD4, 0xD4, 0x01, 0x00 });
        }

        return ms.ToArray();
    }

    [Fact]
    public void ScanAndRepairGgufEos_CorruptedHeader_PatchesTo120020()
    {
        string filePath = Path.Combine(_testDir, "corrupted.gguf");
        File.WriteAllBytes(filePath, CreateGgufBytes(corruptEos: true));

        bool repaired = GgufHeaderRepair.ScanAndRepairGgufEos(filePath);

        Assert.True(repaired);
        var bytes = File.ReadAllBytes(filePath);
        Assert.True(ContainsSequence(bytes, new byte[] { 0xD4, 0xD4, 0x01, 0x00 }));
    }

    private static bool ContainsSequence(byte[] source, byte[] pattern)
    {
        for (int i = 0; i <= source.Length - pattern.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < pattern.Length; j++)
            {
                if (source[i + j] != pattern[j])
                {
                    match = false;
                    break;
                }
            }
            if (match) return true;
        }
        return false;
    }

    [Fact]
    public void ScanAndRepairGgufEos_AlreadyPatched_SkipsModification()
    {
        string filePath = Path.Combine(_testDir, "clean.gguf");
        File.WriteAllBytes(filePath, CreateGgufBytes(corruptEos: false));

        bool repaired = GgufHeaderRepair.ScanAndRepairGgufEos(filePath);

        Assert.False(repaired);
    }

    [Fact]
    public void ScanAndRepairGgufEos_NonGgufFile_ReturnsFalse()
    {
        string filePath = Path.Combine(_testDir, "invalid.bin");
        File.WriteAllBytes(filePath, new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05 });

        bool repaired = GgufHeaderRepair.ScanAndRepairGgufEos(filePath);

        Assert.False(repaired);
    }

    [Fact]
    public void ScanAndRepairGgufEos_ZeroByteOrSmallFile_ReturnsFalse()
    {
        string emptyPath = Path.Combine(_testDir, "empty.gguf");
        File.WriteAllBytes(emptyPath, Array.Empty<byte>());

        bool repaired = GgufHeaderRepair.ScanAndRepairGgufEos(emptyPath);

        Assert.False(repaired);
    }

    [Fact]
    public void ScanAndRepairGgufEos_ReadOnlyFile_PatchesAndRestoresReadOnly()
    {
        string filePath = Path.Combine(_testDir, "readonly.gguf");
        File.WriteAllBytes(filePath, CreateGgufBytes(corruptEos: true));
        new FileInfo(filePath).IsReadOnly = true;

        bool repaired = GgufHeaderRepair.ScanAndRepairGgufEos(filePath);

        Assert.True(repaired);
        Assert.True(new FileInfo(filePath).IsReadOnly);
    }
}
