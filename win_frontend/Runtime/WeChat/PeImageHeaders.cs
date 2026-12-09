using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace SuzuEmojy.Windows.WeChat;

// Only the image base and section table are needed by the native Qt locator.
// Read the PE file header directly; no managed-metadata reader is required.
internal sealed class PeImageHeaders
{
    internal sealed record Section(string Name, int VirtualSize, int VirtualAddress, int SizeOfRawData, int PointerToRawData);
    internal ulong ImageBase { get; }
    internal Section[] Sections { get; }

    internal PeImageHeaders(ReadOnlySpan<byte> image)
    {
        if (image.Length < 64 || BinaryPrimitives.ReadUInt16LittleEndian(image) != 0x5a4d)
            throw new InvalidDataException("微信模块不是有效的 PE 文件。");
        int pe = BinaryPrimitives.ReadInt32LittleEndian(image.Slice(0x3c, 4));
        if (pe < 64 || pe > image.Length - 24 || BinaryPrimitives.ReadUInt32LittleEndian(image.Slice(pe, 4)) != 0x4550)
            throw new InvalidDataException("微信模块的 PE 签名无效。");
        int count = BinaryPrimitives.ReadUInt16LittleEndian(image.Slice(pe + 6, 2));
        int optionalSize = BinaryPrimitives.ReadUInt16LittleEndian(image.Slice(pe + 20, 2));
        int optional = pe + 24;
        if (optionalSize < 32 || optionalSize > image.Length - optional || count > (image.Length - optional - optionalSize) / 40)
            throw new InvalidDataException("微信模块的 PE 节表不完整。");
        var header = image.Slice(optional, optionalSize);
        ImageBase = BinaryPrimitives.ReadUInt16LittleEndian(header) switch
        {
            0x10b => BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(28, 4)),
            0x20b => BinaryPrimitives.ReadUInt64LittleEndian(header.Slice(24, 8)),
            _ => throw new InvalidDataException("微信模块的 PE 可选头格式不受支持。")
        };
        Sections = new Section[count];
        for (int i = 0; i < count; i++)
        {
            var section = image.Slice(optional + optionalSize + i * 40, 40);
            string name = Encoding.ASCII.GetString(section.Slice(0, 8).ToArray()).TrimEnd('\0');
            Sections[i] = new(name,
                BinaryPrimitives.ReadInt32LittleEndian(section.Slice(8, 4)),
                BinaryPrimitives.ReadInt32LittleEndian(section.Slice(12, 4)),
                BinaryPrimitives.ReadInt32LittleEndian(section.Slice(16, 4)),
                BinaryPrimitives.ReadInt32LittleEndian(section.Slice(20, 4)));
        }
    }
}
