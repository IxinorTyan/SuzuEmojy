using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Drawing;
namespace SuzuEmojy.Windows.WeChat;

internal static class GifContainer
{
    // GIF stores image data in sub-blocks. A byte equal to ';' inside LZW data
    // is not a trailer, so walk the structure instead of searching for 0x3B.
    internal static List<byte[]> Split(ReadOnlySpan<byte> bytes)
    {
        var result = new List<byte[]>();
        int start = 0;
        while (start < bytes.Length)
        {
            var data = bytes.Slice(start);
            // A GIF ends at its structural trailer. Some WeChat resources keep
            // opaque data after it; ordinary GIF import already preserves that
            // data. Only an immediately concatenated GIF starts another image.
            // Keep the suffix so the single resource retains its original MD5.
            if (start > 0 && !data.StartsWith("GIF"u8))
            {
                int previousStart = start - result[result.Count - 1].Length;
                result[result.Count - 1] = bytes.Slice(previousStart).ToArray();
                break;
            }
            if (!(data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8)) || data.Length < 13)
                throw new InvalidDataException("GIF 容器头部不完整");
            int position = 13;
            if ((data[10] & 128) != 0) position += 3 * (1 << ((data[10] & 7) + 1));
            bool complete = false;
            while (position < data.Length)
            {
                byte block = data[position++];
                if (block == 0x3b) { complete = true; break; }
                if (block == 0x21) position++; // extension label
                else if (block == 0x2c)
                {
                    if (position + 9 > data.Length) throw new InvalidDataException("GIF 图像描述符不完整");
                    byte flags = data[position + 8];
                    position += 9;
                    if ((flags & 128) != 0) position += 3 * (1 << ((flags & 7) + 1));
                    position++; // LZW minimum code size
                }
                else throw new InvalidDataException("GIF 数据块类型无效");
                while (true)
                {
                    if (position >= data.Length) throw new InvalidDataException("GIF 子块不完整");
                    int length = data[position++];
                    if (length == 0) break;
                    position += length;
                    if (position > data.Length) throw new InvalidDataException("GIF 图像数据尚未下载完整");
                }
            }
            if (!complete) throw new InvalidDataException("GIF 缺少结束标记，不能作为完整原图保存");
            result.Add(data.Slice(0, position).ToArray());
            start += position;
        }
        return result;
    }
}
