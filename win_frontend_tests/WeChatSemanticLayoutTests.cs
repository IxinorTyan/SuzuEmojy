using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SuzuEmojy.Windows.WeChat;

internal static class WeChatSemanticLayoutTests
{
    internal static void Check()
    {
        foreach (bool shifted in new[] { false, true })
        foreach (bool initialized in new[] { false, true })
        {
            int emojiOffset = initialized ? 0x80 : shifted ? 0x328 : 0x228, appOffset = shifted ? 0x610 : 0x510;
            int typeOffset = shifted ? 0x14 : 0xc;
            var bytes = Fixture(shifted, emojiOffset, appOffset, typeOffset, initialized);
            NativeMessageLayout.Result Read() => NativeMessageLayout.Discover(bytes, new PeImageHeaders(bytes));
            var layout = Read();
            Require(layout.Emoji == new NativeMessageLayout.Emoji(0x3400, emojiOffset, emojiOffset + 32, 0x1000, emojiOffset + 0x40), "Semantic emoji/CDN inference failed after relocation/field shift.");
            Require(layout.AppEmoji == new NativeMessageLayout.AppEmoji(0x3480, typeOffset, appOffset, 0x1900), "Semantic appmsg inference failed after relocation/field shift.");
            // The parser alone is not sufficient: the serializer must read the
            // same field. A nearby AES/thumbnail-shaped string is not an ID.
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x1033), emojiOffset + 0x20);
            Require(Read().Emoji is null && Read().AppEmoji is not null, "Accepted a parser/serializer field disagreement.");
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x1d43), appOffset + 0x20);
            Require(Read().AppEmoji is null, "Accepted appmsg's unrelated string field.");
        }
        Console.WriteLine("Semantic native layout passed: relocated image bases, shifted MD5/type fields, constant-initialized XML symbols, parser+serializer correlation, no hash table, no unrelated string fallback.");
    }

    private static byte[] Fixture(bool shifted, int emojiOffset, int appOffset, int typeOffset, bool initialized)
    {
        var bytes = new byte[0x8000];
        ulong imageBase = shifted ? 0x7ff100000000UL : 0x180000000UL;
        void U16(int at, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(at), value);
        void I32(int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(at), value);
        void U64(int at, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(at), value);
        U16(0, 0x5a4d); I32(0x3c, 0x80); I32(0x80, 0x4550); U16(0x86, 4); U16(0x94, 0xf0); U16(0x98, 0x20b); U64(0xb0, imageBase);
        string[] sections = [".text", ".rdata", ".pdata", ".data"];
        for (int index = 0; index < sections.Length; index++)
        {
            int at = 0x188 + index * 40, rva = 0x1000 + index * 0x2000, size = index == 2 ? 0x100 : index == 0 ? 0x2000 : 0x1000;
            Encoding.ASCII.GetBytes(sections[index]).CopyTo(bytes, at);
            I32(at + 8, size); I32(at + 12, rva); I32(at + 16, size); I32(at + 20, rva);
        }
        (int Start, int End)[] functions = [(0x1000, 0x1300), (0x1400, 0x1800), (0x1900, 0x1c00), (0x1d00, 0x2000), (0x2100, 0x2200)];
        for (int index = 0; index < functions.Length; index++)
        { I32(0x5000 + index * 12, functions[index].Start); I32(0x5004 + index * 12, functions[index].End); }
        var strings = new Dictionary<string, int>();
        int text = initialized ? 0x7000 : 0x3000, initializer = 0x2400;
        foreach (string symbol in new[] { "msg", "emoji", "md5", "androidmd5", "idbuffer", "productid", "appmsg", "appattach", "emoticonmd5", "type", "cdnurl", "encrypturl", "aeskey", "externurl", "externmd5" })
        {
            strings.Add(symbol, text);
            var encoded = Encoding.ASCII.GetBytes(symbol + '\0');
            if (!initialized) encoded.CopyTo(bytes, text);
            else
                for (int index = 0; index < encoded.Length;)
                {
                    int count = Math.Min(8, encoded.Length - index), at = initializer;
                    if (count == 8)
                    {
                        bytes[at] = 0x48; bytes[at + 1] = 0xb8;
                        Array.Copy(encoded, index, bytes, at + 2, 8);
                        bytes[at + 10] = 0x48; bytes[at + 11] = 0x89; bytes[at + 12] = 5;
                        I32(at + 13, text + index - at - 17); initializer += 17;
                    }
                    else
                    {
                        count = count >= 4 ? 4 : count >= 2 ? 2 : 1;
                        int prefix = count == 2 ? 1 : 0, length = count == 1 ? 7 : count == 2 ? 9 : 10;
                        if (prefix == 1) bytes[at] = 0x66;
                        bytes[at + prefix] = count == 1 ? (byte)0xc6 : (byte)0xc7; bytes[at + prefix + 1] = 5;
                        I32(at + prefix + 2, text + index - at - length);
                        Array.Copy(encoded, index, bytes, at + prefix + 6, count); initializer += length;
                    }
                    index += count;
                }
            text += encoded.Length;
        }
        void Symbol(int at, string name)
        { bytes[at] = 0x4c; bytes[at + 1] = 0x8d; bytes[at + 2] = 5; I32(at + 3, strings[name] - at - 7); }
        void Field(int at, int basis, int offset, byte opcode = 0x8d, bool wide = true)
        { bytes[at] = wide ? (byte)0x48 : (byte)0x40; bytes[at + 1] = opcode; bytes[at + 2] = (byte)(0x80 | basis); I32(at + 3, offset); }
        Symbol(0x1010, "msg"); Symbol(0x1020, "emoji"); Field(0x1030, 7, emojiOffset); Field(0x1040, 7, emojiOffset + 24, 0x8b); Symbol(0x1050, "md5");
        Symbol(0x1400, "msg"); Symbol(0x1410, "emoji"); Symbol(0x1420, "md5"); Symbol(0x1430, "androidmd5");
        Field(0x1440, 7, emojiOffset); Field(0x1450, 7, emojiOffset + 24, 0x8b);
        Field(0x1460, 7, emojiOffset); Field(0x1470, 7, emojiOffset + 24, 0x8b);
        Symbol(0x14a0, "idbuffer"); Symbol(0x14b0, "productid");
        Symbol(0x14c0, "cdnurl"); Field(0x14d0, 7, emojiOffset + 0x40); Field(0x14e0, 7, emojiOffset + 0x58, 0x8b);
        Symbol(0x1500, "encrypturl"); Field(0x1510, 7, emojiOffset + 0x60); Field(0x1520, 7, emojiOffset + 0x78, 0x8b);
        Symbol(0x1540, "aeskey"); Field(0x1550, 7, emojiOffset + 0x80); Field(0x1560, 7, emojiOffset + 0x98, 0x8b);
        Symbol(0x1580, "externurl"); Field(0x1590, 7, emojiOffset + 0xa0); Field(0x15a0, 7, emojiOffset + 0xb8, 0x8b);
        Symbol(0x15c0, "externmd5");
        Symbol(0x1900, "msg"); Symbol(0x1910, "appmsg"); Symbol(0x1920, "type"); Field(0x1930, 6, typeOffset, 0x89, false);
        Symbol(0x1940, "appattach"); Symbol(0x1950, "emoticonmd5"); Field(0x1960, 6, appOffset); Field(0x1970, 6, appOffset + 24, 0x8b);
        Symbol(0x1d00, "msg"); Symbol(0x1d10, "appmsg"); Symbol(0x1d20, "appattach"); Symbol(0x1d30, "emoticonmd5");
        Field(0x1d40, 6, appOffset); Field(0x1d50, 6, appOffset + 24, 0x8b);
        foreach (var item in new[] { (Table: 0x3400, Serializer: 0x1000, Parser: 0x1400), (Table: 0x3480, Serializer: 0x1d00, Parser: 0x1900) })
        {
            U64(item.Table, imageBase + 0x2100); U64(item.Table + 8, imageBase + (uint)item.Serializer);
            U64(item.Table + 16, imageBase + (uint)item.Parser); U64(item.Table + 24, imageBase + 0x2100); U64(item.Table + 32, imageBase + 0x2100);
        }
        return bytes;
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
