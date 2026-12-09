using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Drawing;
using System.Buffers.Binary;

namespace SuzuEmojy.Windows.WeChat;

internal static class ImageBytes
{
    internal static byte[]? LegacyXor(byte[] encrypted)
    {
        byte[][] headers = [new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 },
            "GIF89a"u8.ToArray(), "GIF87a"u8.ToArray(), new byte[] { 255, 216, 255 }];
        foreach (var header in headers)
        {
            if (encrypted.Length < header.Length) continue;
            byte key = (byte)(encrypted[0] ^ header[0]);
            if (!header.Select((value, i) => (encrypted[i] ^ key) == value).All(match => match)) continue;
            return encrypted.Select(value => (byte)(value ^ key)).ToArray();
        }
        return null;
    }
    internal static string? Extension(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return ".png";
        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8)) return ".gif";
        if (bytes.StartsWith(new byte[] { 255, 216, 255 })) return ".jpg";
        if (bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes.Slice(8).StartsWith("WEBP"u8)) return ".webp";
        if (bytes.StartsWith("BM"u8)) return ".bmp";
        if (bytes.Length >= 12 && bytes.Slice(4).StartsWith("ftyp"u8) &&
            (bytes.Slice(8).StartsWith("avif"u8) || bytes.Slice(8).StartsWith("avis"u8))) return ".avif";
        return null;
    }

internal static byte[] WrapDib(ReadOnlySpan<byte> dib)
    {
        const int fileHeader = 14;
        if (dib.Length < 12) throw new InvalidDataException("DIB 缺少头部");
        int header = BinaryPrimitives.ReadInt32LittleEndian(dib);
        if ((header != 12 && header < 40) || header > dib.Length) throw new InvalidDataException($"DIB 头部长度 {header}");
        int bitDepth = BinaryPrimitives.ReadUInt16LittleEndian(dib.Slice(header == 12 ? 10 : 14));
        int compression = header >= 40 ? BinaryPrimitives.ReadInt32LittleEndian(dib.Slice(16)) : 0;
        uint paletteEntries = header >= 40 ? BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(32)) : 0;
        if (paletteEntries == 0 && bitDepth is > 0 and <= 8) paletteEntries = 1u << bitDepth;
        int externalMasks = header == 40 ? (compression switch { 3 => 12, 6 => 16, _ => 0 }) : 0;
        long firstPixel = header + externalMasks + (long)paletteEntries * (header == 12 ? 3 : 4);
        if (header >= 124 && BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(56)) is 0x4C494E4B or 0x4D424544)
        {
            var profileOffset = BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(112));
            var profileSize = BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(116));
            if (profileOffset == firstPixel) firstPixel += profileSize;
        }
        if (firstPixel >= dib.Length) throw new InvalidDataException("DIB 缺少像素");
        var bmp = new byte[fileHeader + dib.Length];
        bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), fileHeader + (int)firstPixel);
        dib.CopyTo(bmp.AsSpan(fileHeader));
        return bmp;
    }
}
