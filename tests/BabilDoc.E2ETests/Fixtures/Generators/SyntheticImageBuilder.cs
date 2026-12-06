namespace BabilDoc.E2ETests.Fixtures.Generators;

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

/// <summary>
/// In-memory generator for synthetic BMP and PNG test assets.
/// Creates transparent RGBA icons, OCR text-bearing images, diagrams, and inpaint masks.
/// </summary>
public static class SyntheticImageBuilder
{
    /// <summary>
    /// Creates a 32-bit RGBA PNG icon with transparency for logo deduplication testing.
    /// </summary>
    public static byte[] CreateIconWithAlpha(int size, byte r, byte g, byte b, byte shapeType = 0)
    {
        size = Math.Min(size, 128);
        byte[] rgba = new byte[size * size * 4];

        int radius = size / 2;
        int cx = radius;
        int cy = radius;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int idx = (y * size + x) * 4;
                bool isInside = shapeType switch
                {
                    0 => (x - cx) * (x - cx) + (y - cy) * (y - cy) <= (radius - 2) * (radius - 2),
                    1 => Math.Abs(x - cx) + Math.Abs(y - cy) <= (radius - 2),
                    _ => x >= 4 && x < size - 4 && y >= 4 && y < size - 4
                };

                if (isInside)
                {
                    rgba[idx + 0] = r;
                    rgba[idx + 1] = g;
                    rgba[idx + 2] = b;
                    rgba[idx + 3] = 255;
                }
                else
                {
                    rgba[idx + 0] = 0;
                    rgba[idx + 1] = 0;
                    rgba[idx + 2] = 0;
                    rgba[idx + 3] = 0;
                }
            }
        }

        return EncodeRawRgbaToPng(rgba, size, size);
    }

    /// <summary>
    /// Generates a test suite of icons with guaranteed duplicate SHA-256 hashes across pages.
    /// </summary>
    public static List<SyntheticIconAsset> CreateDeduplicationTestSuite()
    {
        var iconA = CreateIconWithAlpha(64, 255, 0, 0, 0);
        var iconB = CreateIconWithAlpha(96, 0, 255, 0, 1);
        var iconC = CreateIconWithAlpha(128, 0, 0, 255, 2);

        return new List<SyntheticIconAsset>
        {
            new(iconA, ComputeSha256(iconA), 64, 64, PageNumber: 1),
            new(iconB, ComputeSha256(iconB), 96, 96, PageNumber: 1),
            new(iconA, ComputeSha256(iconA), 64, 64, PageNumber: 2),
            new(iconC, ComputeSha256(iconC), 128, 128, PageNumber: 3),
            new(iconA, ComputeSha256(iconA), 64, 64, PageNumber: 4),
            new(iconB, ComputeSha256(iconB), 96, 96, PageNumber: 4)
        };
    }

    /// <summary>
    /// Creates a 24-bit RGB bitmap containing crisp text-like line patterns for OCR and clustering.
    /// </summary>
    public static byte[] CreateTextBearingBitmap(int width, int height, IReadOnlyList<SyntheticTextBlock> textBlocks)
    {
        byte[] bgr = new byte[width * height * 3];
        Array.Fill(bgr, (byte)255);

        foreach (var block in textBlocks)
        {
            int bx = Math.Clamp((int)block.X, 0, width - 1);
            int by = Math.Clamp((int)block.Y, 0, height - 1);
            int bw = Math.Clamp((int)block.Width, 1, width - bx);
            int bh = Math.Clamp((int)block.Height, 1, height - by);

            for (int y = by; y < by + bh; y++)
            {
                if ((y - by) % 4 < 2)
                {
                    for (int x = bx; x < bx + bw; x++)
                    {
                        int idx = (y * width + x) * 3;
                        bgr[idx + 0] = 0;
                        bgr[idx + 1] = 0;
                        bgr[idx + 2] = 0;
                    }
                }
            }
        }

        return EncodeBgrToBmp(bgr, width, height);
    }

    /// <summary>
    /// Creates a binary inpaint mask (0 for background, 255 for inpaint target) matching text bounding boxes.
    /// </summary>
    public static byte[] CreateInpaintMask(int width, int height, IReadOnlyList<SyntheticTextBlock> textBlocks, int dilationPx = 6)
    {
        byte[] mask = new byte[width * height];
        Array.Fill(mask, (byte)0);

        foreach (var block in textBlocks)
        {
            int x1 = Math.Max(0, (int)block.X - dilationPx);
            int y1 = Math.Max(0, (int)block.Y - dilationPx);
            int x2 = Math.Min(width - 1, (int)(block.X + block.Width) + dilationPx);
            int y2 = Math.Min(height - 1, (int)(block.Y + block.Height) + dilationPx);

            for (int y = y1; y <= y2; y++)
            {
                for (int x = x1; x <= x2; x++)
                {
                    mask[y * width + x] = 255;
                }
            }
        }

        return mask;
    }

    /// <summary>
    /// Encodes raw 24-bit BGR pixel array into standard Windows BMP bytes.
    /// </summary>
    public static byte[] EncodeBgrToBmp(byte[] bgr, int width, int height)
    {
        int rowStride = (width * 3 + 3) & ~3;
        int imageSize = rowStride * height;
        int fileSize = 54 + imageSize;

        using var ms = new MemoryStream(fileSize);
        using var bw = new BinaryWriter(ms);

        // BITMAPFILEHEADER
        bw.Write((byte)'B');
        bw.Write((byte)'M');
        bw.Write(fileSize);
        bw.Write(0);
        bw.Write(54);

        // BITMAPINFOHEADER
        bw.Write(40);
        bw.Write(width);
        bw.Write(-height);
        bw.Write((short)1);
        bw.Write((short)24);
        bw.Write(0);
        bw.Write(imageSize);
        bw.Write(2835);
        bw.Write(2835);
        bw.Write(0);
        bw.Write(0);

        byte[] padding = new byte[rowStride - width * 3];
        for (int y = 0; y < height; y++)
        {
            bw.Write(bgr, y * width * 3, width * 3);
            if (padding.Length > 0) bw.Write(padding);
        }

        return ms.ToArray();
    }

    /// <summary>
    /// Encodes raw 32-bit RGBA pixel array into standard PNG bytes in memory.
    /// </summary>
    public static byte[] EncodeRawRgbaToPng(byte[] rgba, int width, int height)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

        using (var ihdrMs = new MemoryStream())
        using (var ihdrBw = new BinaryWriter(ihdrMs))
        {
            ihdrBw.Write(SwapEndian(width));
            ihdrBw.Write(SwapEndian(height));
            ihdrBw.Write((byte)8);
            ihdrBw.Write((byte)6);
            ihdrBw.Write((byte)0);
            ihdrBw.Write((byte)0);
            ihdrBw.Write((byte)0);
            WritePngChunk(ms, "IHDR", ihdrMs.ToArray());
        }

        byte[] filteredData = new byte[height * (1 + width * 4)];
        int srcIdx = 0;
        int dstIdx = 0;
        for (int y = 0; y < height; y++)
        {
            filteredData[dstIdx++] = 0;
            Array.Copy(rgba, srcIdx, filteredData, dstIdx, width * 4);
            srcIdx += width * 4;
            dstIdx += width * 4;
        }

        using (var compressedMs = new MemoryStream())
        {
            compressedMs.WriteByte(0x78);
            compressedMs.WriteByte(0x9C);
            using (var deflate = new DeflateStream(compressedMs, CompressionLevel.Optimal, leaveOpen: true))
            {
                deflate.Write(filteredData, 0, filteredData.Length);
            }
            uint adler = ComputeAdler32(filteredData);
            compressedMs.WriteByte((byte)(adler >> 24));
            compressedMs.WriteByte((byte)(adler >> 16));
            compressedMs.WriteByte((byte)(adler >> 8));
            compressedMs.WriteByte((byte)adler);

            WritePngChunk(ms, "IDAT", compressedMs.ToArray());
        }

        WritePngChunk(ms, "IEND", Array.Empty<byte>());
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream target, string chunkType, byte[] chunkData)
    {
        byte[] typeBytes = Encoding.ASCII.GetBytes(chunkType);
        byte[] lenBytes = BitConverter.GetBytes(SwapEndian(chunkData.Length));
        target.Write(lenBytes, 0, 4);
        target.Write(typeBytes, 0, 4);
        if (chunkData.Length > 0) target.Write(chunkData, 0, chunkData.Length);

        byte[] crcPayload = new byte[4 + chunkData.Length];
        Array.Copy(typeBytes, 0, crcPayload, 0, 4);
        Array.Copy(chunkData, 0, crcPayload, 4, chunkData.Length);
        uint crc = ComputeCrc32(crcPayload);
        target.Write(BitConverter.GetBytes(SwapEndian((int)crc)), 0, 4);
    }

    private static int SwapEndian(int val) => unchecked((int)(((uint)val & 0xFF000000) >> 24 | ((uint)val & 0x00FF0000) >> 8 | ((uint)val & 0x0000FF00) << 8 | ((uint)val & 0x000000FF) << 24));

    private static uint ComputeCrc32(byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320 : 0);
        }
        return ~crc;
    }

    private static uint ComputeAdler32(byte[] data)
    {
        uint a = 1, b = 0;
        foreach (byte byteVal in data)
        {
            a = (a + byteVal) % 65521;
            b = (b + a) % 65521;
        }
        return (b << 16) | a;
    }

    public static string ComputeSha256(byte[] data)
    {
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(data)).ToLowerInvariant();
    }
}

public sealed record SyntheticIconAsset(byte[] PngBytes, string Sha256Hash, int Width, int Height, int PageNumber);
public sealed record SyntheticTextBlock(string Text, float X, float Y, float Width, float Height);
