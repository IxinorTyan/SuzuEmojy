using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Collections.Generic;
using System.Buffers.Binary;
using SuzuEmojy.Windows.WeChat;
using static SuzuEmojy.Windows.WeChat.InternalMessageRecord;

internal static class WeChatNativeMessageTests
{
    internal static void Check()
    {
        WeChatSemanticLayoutTests.Check();
        const string original = "1234567890abcdef1234567890abcdef", unrelated = "fedcba0987654321fedcba0987654321";
        var record = new byte[1088]; BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(8), 47);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(0x100), 0x7000);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(0x2a0), 0x20010);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(0x2a8), 0x20000);
        var control = new byte[16]; BinaryPrimitives.WriteInt32LittleEndian(control.AsSpan(8), 1); BinaryPrimitives.WriteInt32LittleEndian(control.AsSpan(12), 1);
        var child = new byte[256]; BinaryPrimitives.WriteUInt64LittleEndian(child.AsSpan(0x10), 0x7100);
        var memory = new Dictionary<ulong, byte[]> { [0x20000] = control, [0x20010] = child };
        byte[]? Cpp(byte[] header) => BinaryPrimitives.ReadUInt64LittleEndian(header) switch
        {
            0x7000 => Encoding.UTF8.GetBytes($"<msg><emoji md5=\"{original}\" aeskey=\"{unrelated}\"/></msg>"),
            0x7100 => Encoding.UTF8.GetBytes($"<msg><emoji md5=\"{unrelated}\"/></msg>"),
            _ => null
        };
        byte[] ReadMemory(ulong address, int length)
        {
            foreach (var block in memory)
                if (address >= block.Key && address - block.Key <= (ulong)block.Value.Length &&
                    (ulong)length <= (ulong)block.Value.Length - (address - block.Key))
                    return block.Value.AsSpan((int)(address - block.Key), length).ToArray();
            return [];
        }
        var live = Analyze(record, Cpp, ReadMemory, memory.ContainsKey);
        if (live.MessageType != 47 || live.Ids.Length != 0 || live.Nodes != 2 || live.References.Length != 2)
            throw new InvalidDataException("表情 XML、AES 字段或子对象来源区分错误。");
        BinaryPrimitives.WriteInt32LittleEndian(control.AsSpan(8), 0);
        var expired = Analyze(record, Cpp, ReadMemory, memory.ContainsKey);
        if (expired.Nodes != 1 || expired.References.Length != 1) throw new InvalidDataException("跟随了已失效的共享对象。");
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(8), 1);
        if (Analyze(record, Cpp, ReadMemory, memory.ContainsKey).Ids.Length != 0) throw new InvalidDataException("把非表情消息当作表情资源。");
        // The real client's +0x100 field was msgsource, not content. Only the
        // semantically located native emoji serializer field establishes identity.
        var emoji = new QtSourceProbe.EmojiObjectLayout(0x1000, 0x228, 0x248, 0x2000);
        var native = new byte[0x2a0];
        BinaryPrimitives.WriteUInt64LittleEndian(native, 0x100000 + 0x1000);
        BinaryPrimitives.WriteUInt64LittleEndian(native.AsSpan(0x228), 0x7000);
        memory[0x20010] = native;
        BinaryPrimitives.WriteInt32LittleEndian(control.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(8), 47);
        const string originalUrl = "https://vweixinf.tc.qq.com/exact-original";
        byte[]? NativeCpp(byte[] header) => header.Length == 32 && BinaryPrimitives.ReadUInt64LittleEndian(header) == 0x7000
            ? Encoding.ASCII.GetBytes(original) : header.Length == 32 && BinaryPrimitives.ReadUInt64LittleEndian(header) == 0x7200
                ? Encoding.UTF8.GetBytes(originalUrl) : Cpp(header);
        var precise = Analyze(record, NativeCpp, ReadMemory, memory.ContainsKey, emoji, 0x100000);
        if (precise.Ids.Length != 1 || precise.Ids[0] != original || precise.Evidence.Length != 1)
            throw new InvalidDataException("未从已验证表情对象的 md5 字段定位资源。");
        BinaryPrimitives.WriteUInt64LittleEndian(native.AsSpan(0x268), 0x7200);
        var withCdn = emoji with { CdnUrlOffset = 0x268 };
        var preciseCdn = Analyze(record, NativeCpp, ReadMemory, memory.ContainsKey, withCdn, 0x100000);
        if (preciseCdn.Originals.Length != 1 || preciseCdn.Originals[0] != new OriginalResource(original, originalUrl))
            throw new InvalidDataException("未关联本次已验证资源及其原始 cdnurl。");
        if (Analyze(record, NativeCpp, ReadMemory, memory.ContainsKey, withCdn, 0x200000).Originals.Length != 0)
            throw new InvalidDataException("未验证本进程虚表即使用 CDN 地址。");
        if (Analyze(record, NativeCpp, ReadMemory, memory.ContainsKey, emoji, 0x200000).Ids.Length != 0)
            throw new InvalidDataException("接受了不匹配的原生对象虚表。");
        foreach (int size in new[] { 976, 1088, 1200 })
        foreach (int sharedAt in new[] { 0x180, 0x2a0, 0x350 })
        {
            var moved = new byte[size]; BinaryPrimitives.WriteUInt32LittleEndian(moved.AsSpan(8), 47);
            BinaryPrimitives.WriteUInt64LittleEndian(moved.AsSpan(sharedAt), 0x20010);
            BinaryPrimitives.WriteUInt64LittleEndian(moved.AsSpan(sharedAt + 8), 0x20000);
            var result = Analyze(moved, NativeCpp, ReadMemory, memory.ContainsKey, emoji, 0x100000);
            if (result.Ids.Length != 1 || result.Ids[0] != original ||
                result.Evidence.Single().Location != $"record/shared@{sharedAt:X}/string@228")
                throw new InvalidDataException("消息长度或共享对象位置变化后未定位精确表情。");
        }
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(8), 1);
        if (Analyze(record, NativeCpp, ReadMemory, memory.ContainsKey, emoji, 0x100000).Ids.Length != 0)
            throw new InvalidDataException("非表情消息使用了表情资源字段。");
        CheckAppEmoji(record, control, memory, ReadMemory, original, unrelated);
        CheckSmallModel(original);
    }

    private static void CheckSmallModel(string original)
    {
        var record = new byte[976];
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(8), 47);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(0x180), 0x20010);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(0x188), 0x20000);
        var control = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(control.AsSpan(8), 1);
        BinaryPrimitives.WriteInt32LittleEndian(control.AsSpan(12), 1);
        var model = new byte[0xa0];
        BinaryPrimitives.WriteUInt64LittleEndian(model, 0x101000);
        BinaryPrimitives.WriteUInt64LittleEndian(model.AsSpan(0x80), 0x7000);
        int graphReads = 0;
        byte[] Read(ulong address, int length)
        {
            if (address == 0x20000 && length == 16) return control;
            if (address == 0x20010 && length == 256) { graphReads++; return []; }
            if (address >= 0x20010 && address + (uint)length <= 0x20010 + (uint)model.Length)
                return model.AsSpan((int)(address - 0x20010), length).ToArray();
            return [];
        }
        byte[]? Cpp(byte[] header) => header.Length == 32 && BinaryPrimitives.ReadUInt64LittleEndian(header) == 0x7000
            ? Encoding.ASCII.GetBytes(original) : null;
        var result = Analyze(record, Cpp, Read, address => address == 0x20000,
            new(0x1000, 0x80, 0xa0, 0x2000), 0x100000);
        if (!result.Ids.SequenceEqual(new[] { original }) || graphReads != 1)
            throw new InvalidDataException("旧版小表情对象的身份读取依赖了额外诊断窗口。");
    }

    private static void CheckAppEmoji(byte[] record, byte[] control, Dictionary<ulong, byte[]> memory,
        Func<ulong, int, byte[]> read, string original, string unrelated)
    {
        var layout = new QtSourceProbe.AppEmojiObjectLayout(0x3000, 0xc, 0x510, 0x4000);
        var model = new byte[256];
        BinaryPrimitives.WriteUInt64LittleEndian(model, 0x103000);
        BinaryPrimitives.WriteUInt32LittleEndian(model.AsSpan(0xc), 8);
        var md5Header = new byte[32]; BinaryPrimitives.WriteUInt64LittleEndian(md5Header, 0x7400);
        memory[0x20010] = model; memory[0x20520] = md5Header;
        BinaryPrimitives.WriteInt32LittleEndian(control.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(8), 49);
        record.AsSpan(0x100, 32).Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(0xe0), 0x7300);
        string xml = $"<msg><appmsg><type>8</type><md5>{unrelated}</md5><appattach><emoticonmd5><![CDATA[{original.ToUpperInvariant()}]]></emoticonmd5><aeskey>{unrelated}</aeskey><cdnthumbmd5>{unrelated}</cdnthumbmd5></appattach><refermsg><appattach><emoticonmd5>{unrelated}</emoticonmd5></appattach></refermsg></appmsg></msg>";
        string nativeId = original;
        byte[]? Cpp(byte[] header) => header.Length == 32 ? BinaryPrimitives.ReadUInt64LittleEndian(header) switch
        { 0x7300 => Encoding.UTF8.GetBytes(xml), 0x7400 => Encoding.ASCII.GetBytes(nativeId), _ => null } : null;
        Analysis Run() => Analyze(record, Cpp, read, memory.ContainsKey, null, 0x100000, layout);
        var both = Run();
        if (both.Ids.Length != 1 || both.Ids[0] != original || both.Evidence.Length != 1)
            throw new InvalidDataException("49/8 表情的原生 MD5 与 XML 字段解析错误。");
        // XML at a historical content offset is not authoritative. A quoted
        // message or a changed record layout must not override the native ID.
        nativeId = unrelated;
        if (!Run().Ids.SequenceEqual(new[] { unrelated })) throw new InvalidDataException("非权威 XML 覆盖了原生资源标识。");
        nativeId = "invalid";
        if (Run().Ids.Length != 0) throw new InvalidDataException("使用固定位置的 XML 替代了原生资源标识。");
        nativeId = original;
        xml = xml.Replace("<type>8</type>", "<type>6</type>");
        BinaryPrimitives.WriteUInt32LittleEndian(model.AsSpan(0xc), 6);
        if (Run().Ids.Length != 0) throw new InvalidDataException("把 49/6 文件消息当作 49/8 表情。");
        xml = "<msg><appmsg><type>8</type><appattach><emoticonmd5>bad</emoticonmd5></appattach></appmsg></msg>";
        if (Run().Ids.Length != 0) throw new InvalidDataException("接受了无效的表情 MD5。");
        if (AppEmojiXml.ResourceId("<msg><appmsg><type>8</type><appattach>") is not null ||
            AppEmojiXml.ResourceId($"<msg><appmsg><type>8</type><appattach><cdnthumbmd5>{original}</cdnthumbmd5></appattach></appmsg></msg>") is not null)
            throw new InvalidDataException("把截断 XML 或缩略图哈希当作表情原图。");
    }
}
