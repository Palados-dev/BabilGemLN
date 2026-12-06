namespace BabilDoc.Infrastructure.Translation;

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

/// <summary>
/// Scans and repairs corrupted EOS token ID in Hy-MT2 GGUF model headers.
/// </summary>
public static class GgufHeaderRepair
{
    private static readonly byte[] GgufMagic = [0x47, 0x47, 0x55, 0x46]; // "GGUF"
    private static readonly byte[] KeyBytes = Encoding.ASCII.GetBytes("tokenizer.ggml.eos_token_id");
    private static readonly byte[] CorruptPattern = [.. KeyBytes, 0x04, 0x00, 0x00, 0x00, 0x03, 0x00, 0x00, 0x00];
    private static readonly byte[] PatchedBytes = [0xD4, 0xD4, 0x01, 0x00]; // 120020 in uint32 little-endian

    /// <summary>
    /// Scans the initial scanLimitBytes of a GGUF file for the corrupted EOS token ID (3) and patches it to 120020.
    /// Handles read-only files by temporarily unsetting the flag.
    /// </summary>
    public static bool ScanAndRepairGgufEos(string filePath, int scanLimitBytes = 15 * 1024 * 1024)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return false;
        }

        var fileInfo = new FileInfo(filePath);
        if (fileInfo.Length < 4)
        {
            return false;
        }

        bool wasReadOnly = fileInfo.IsReadOnly;
        if (wasReadOnly)
        {
            try
            {
                fileInfo.IsReadOnly = false;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to unset ReadOnly attribute on {filePath}: {ex.Message}");
                return false;
            }
        }

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            byte[] magic = new byte[4];
            int readMagic = fs.Read(magic, 0, 4);
            if (readMagic < 4 || !magic.SequenceEqual(GgufMagic))
            {
                return false;
            }

            fs.Position = 0;
            int bytesToRead = (int)Math.Min(fs.Length, scanLimitBytes);
            byte[] buffer = new byte[bytesToRead];
            int totalRead = fs.Read(buffer, 0, bytesToRead);

            int foundIdx = IndexOfSequence(buffer, CorruptPattern, totalRead);
            if (foundIdx >= 0)
            {
                int tokenOffset = foundIdx + KeyBytes.Length + 4;
                fs.Position = tokenOffset;
                fs.Write(PatchedBytes, 0, PatchedBytes.Length);
                fs.Flush();
                return true;
            }

            return false;
        }
        catch (IOException ioEx)
        {
            Debug.WriteLine($"IO exception scanning GGUF header for {filePath}: {ioEx.Message}");
            return false;
        }
        catch (UnauthorizedAccessException authEx)
        {
            Debug.WriteLine($"Access denied reading/writing GGUF header for {filePath}: {authEx.Message}");
            return false;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Unexpected error repairing GGUF EOS header for {filePath}: {ex.Message}");
            return false;
        }
        finally
        {
            if (wasReadOnly && File.Exists(filePath))
            {
                try
                {
                    new FileInfo(filePath).IsReadOnly = true;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Failed to restore ReadOnly attribute on {filePath}: {ex.Message}");
                }
            }
        }
    }

    private static int IndexOfSequence(byte[] source, byte[] pattern, int sourceLength)
    {
        int max = sourceLength - pattern.Length;
        for (int i = 0; i <= max; i++)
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
            if (match)
            {
                return i;
            }
        }
        return -1;
    }
}
