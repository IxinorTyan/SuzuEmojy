using System;
using System.IO;
using System.Collections.Generic;

namespace SuzuEmojy.Windows.WeChat;

internal sealed class WxgfContainer
{
    private static readonly byte[] Vps = [0, 0, 0, 1, 0x40, 1, 0x0c, 1, 0xff];
    internal sealed record Frame(int Delay, byte[] Alpha);
    internal int Width { get; }
    internal int Height { get; }
    internal Frame[] Frames { get; }
    internal byte[] Video { get; }

    internal WxgfContainer(byte[] bytes)
    {
        if (bytes.Length < 22 || !bytes.AsSpan().StartsWith("wxgf"u8))
            throw new InvalidDataException("微信 WXGF 容器头部不完整");
        Width = U16(bytes, 7); Height = U16(bytes, 9);
        int count = U16(bytes, 11) + 1;
        if (Width == 0 || Height == 0 || (long)Width * Height > 16_000_000 || count > 1200)
            throw new InvalidDataException("微信表情尺寸或帧数无效");
        int version = bytes[4] & 15;
        if (version is < 1 or > 5) throw new InvalidDataException("不支持的微信 WXGF 容器版本");
        int modeOffset = bytes[15] == 0 ? 17 : version >= 4 ? 19 : 16;
        if (version == 5) modeOffset = 20;
        int mode = bytes[modeOffset];
        bool framePalette = (mode & 7) == 1;
        int defaultDelay = version == 3 ? bytes[17] : 0;
        var frames = new List<Frame>();
        using var video = new MemoryStream();
        int firstAlpha = FindAlpha(bytes, Width, Height);
        bool alpha = firstAlpha >= 0;
        int position = alpha ? firstAlpha - 4 : VideoOffset(bytes) - 4;
        if (!alpha && position != 18)
            throw new InvalidDataException("微信 WXGF 透明记录无法识别，未丢弃透明层转换");
        int firstDelay = (version is 1 or 2) && count > 1
            ? U16(bytes, position - (framePalette ? 3 : 2)) : defaultDelay;
        for (int index = 0; index < count; index++)
        {
            int delay = firstDelay;
            if (index > 0 && version is 1 or 2)
            {
                // Extended containers prefix every record with its 40-bit
                // total length, including that five-byte prefix itself.
                if ((bytes[6] & 2) != 0) { Need(bytes, position, 5); position += 5; }
                Need(bytes, position, framePalette ? 3 : 2);
                delay = U16(bytes, position); position += framePalette ? 3 : 2;
            }
            if (version == 2 && (bytes[6] & 2) != 0) delay *= 10;
            byte[] opacity = alpha ? ReadBlock(bytes, ref position) : [];
            byte[] color = ReadBlock(bytes, ref position);
            video.Write(color, 0, color.Length);
            frames.Add(new(delay, opacity));
        }
        Frames = frames.ToArray(); Video = video.ToArray();
        // The optional checksum footer is neither video nor another frame.
        if (position != bytes.Length && !(bytes.Length - position == 24 &&
            bytes[position] == 0x92 && bytes[position + 1] == 0xe5 && bytes[position + 2] == 0xbd && bytes[position + 3] == 0xbd))
            throw new InvalidDataException("微信 WXGF 帧记录长度不一致");
        if (Video.Length == 0) throw new InvalidDataException("微信 WXGF 缺少颜色视频");
    }
    // WXGF's container/alpha header can itself contain 00 00 00 01 40 00.
    // That is not an HEVC VPS: nuh_temporal_id_plus1 is zero. Start the decoder
    // at the actual base-layer VPS/SPS rather than letting header bytes poison
    // its parameter-set state. Header length varies; it is not a fixed offset.
    internal static int VideoOffset(ReadOnlySpan<byte> bytes)
    {
        if (!bytes.StartsWith("wxgf"u8)) throw new InvalidDataException("不是微信 WXGF 容器");
        for (int i = 4; i + Vps.Length <= bytes.Length; i++)
            if (bytes.Slice(i, Vps.Length).SequenceEqual(Vps)) return i;
        throw new InvalidDataException("WXGF 容器缺少可解码的 HEVC 视频参数集");
    }

    private static int FindAlpha(byte[] bytes, int width, int height)
    {
        for (int p = 22; p + 20 < bytes.Length; p++)
        {
            if (bytes[p] != 0 || bytes[p + 1] != 0 || bytes[p + 2] != 1 || bytes[p + 3] != 0) continue;
            int w = U32(bytes, p + 4), h = U32(bytes, p + 8), length = U32(bytes, p - 4);
            if ((w == width || w == width + (width & 1)) && (h == height || h == height + (height & 1)) &&
                length >= 20 && length <= bytes.Length - p && bytes[p + 18] == 3 && bytes[p + 19] == 0x1c) return p;
        }
        return -1;
    }
    private static byte[] ReadBlock(byte[] bytes, ref int position)
    {
        Need(bytes, position, 4);
        int length = U32(bytes, position); position += 4;
        Need(bytes, position, length);
        byte[] block = bytes.AsSpan(position, length).ToArray(); position += length;
        return block;
    }
    private static void Need(byte[] bytes, int position, int length)
    {
        if (position < 0 || length < 0 || position > bytes.Length - length)
            throw new InvalidDataException("微信 WXGF 帧数据不完整");
    }
    private static int U16(byte[] bytes, int p) => bytes[p] * 256 + bytes[p + 1];
    private static int U32(byte[] bytes, int p) => unchecked((bytes[p] << 24) | (bytes[p + 1] << 16) | (bytes[p + 2] << 8) | bytes[p + 3]);
}
