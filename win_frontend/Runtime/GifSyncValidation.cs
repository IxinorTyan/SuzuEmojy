using System;
using System.IO;
using System.Threading;

namespace SuzuEmojy.Windows;

// Walk the GIF block structure without decoding every frame or allocating the file.
internal static class GifSyncValidation
{
    internal static bool Check(Stream input, CancellationToken token, int maximumFrames = int.MaxValue)
        => ContentLength(input, token, maximumFrames) is not null;

    // The structural trailer, not the last byte equal to 0x3b. A WeChat
    // resource may carry additional non-GIF data after this boundary.
    internal static long? ContentLength(Stream input, CancellationToken token, int maximumFrames = int.MaxValue)
    {
        try
        {
            input.Position = 0;
            var header = LanSyncHost.ReadExactly(input, 13);
            if ((!header.AsSpan(0, 6).SequenceEqual("GIF87a"u8) && !header.AsSpan(0, 6).SequenceEqual("GIF89a"u8)) ||
                (header[6] | header[7]) == 0 || (header[8] | header[9]) == 0) return null;
            // Track our own position in a sequential buffer. Querying Length,
            // Position and Seek for each 255-byte block is especially expensive
            // for FileStreams whose native handle has been inspected.
            long length = input.Length, position = 13;
            var buffer = new byte[65536];
            int offset = 0, available = 0;
            if (!Table(header[10])) return null;
            int frames = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                switch (Next())
                {
                    case 0x3b: return frames > 0 ? position : null;
                    case 0x21:
                        if (Next() < 0 || !Blocks()) return null;
                        break;
                    case 0x2c:
                        if (++frames > maximumFrames) return null;
                        var image = Read(9);
                        if ((image[4] | image[5]) == 0 || (image[6] | image[7]) == 0 || !Table(image[8]) ||
                            Next() is < 2 or > 8 || !Blocks(requireData: true)) return null;
                        break;
                    default: return null;
                }
            }

            int Next()
            {
                if (offset == available)
                {
                    available = input.Read(buffer, 0, buffer.Length);
                    offset = 0;
                    if (available == 0) return -1;
                }
                position++;
                return buffer[offset++];
            }
            byte[] Read(int count)
            {
                var bytes = new byte[count];
                for (int i = 0; i < count; i++)
                {
                    int value = Next();
                    if (value < 0) throw new EndOfStreamException();
                    bytes[i] = (byte)value;
                }
                return bytes;
            }
            bool Table(byte flags) => (flags & 128) == 0 || Skip(3L << ((flags & 7) + 1));
            bool Skip(long count)
            {
                if (length - position < count) return false;
                while (count > 0)
                {
                    if (Next() < 0) return false;
                    count--;
                    int buffered = (int)Math.Min(count, available - offset);
                    offset += buffered;
                    position += buffered;
                    count -= buffered;
                }
                return true;
            }
            bool Blocks(bool requireData = false)
            {
                for (int i = 0; ; i++)
                {
                    if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                    int size = Next();
                    if (size == 0) return !requireData || i > 0;
                    if (size < 0 || !Skip(size)) return false;
                }
            }
        }
        catch (EndOfStreamException) { return null; }
        finally { input.Position = 0; }
    }
}
