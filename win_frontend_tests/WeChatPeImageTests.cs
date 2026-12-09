using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SuzuEmojy.Windows.WeChat;

internal static class WeChatPeImageTests
{
    internal static void Check()
    {
        Require(!typeof(QtSourceProbe).Assembly.GetReferencedAssemblies().Any(a =>
            a.Name is "System.Reflection.Metadata" or "System.Collections.Immutable"),
            "The application still references the removed metadata-reader dependencies.");
        foreach (bool x64 in new[] { false, true })
        {
            byte[] image = Fixture(x64);
            var headers = new PeImageHeaders(image);
            Require(headers.ImageBase == (x64 ? 0x180000000UL : 0x400000UL), "PE image base changed.");
            Require(headers.Sections.Select(s => s.Name).SequenceEqual(new[] { ".text", ".rdata", ".pdata" }), "PE section names changed.");
            for (int i = 0; i < headers.Sections.Length; i++)
            {
                var section = headers.Sections[i];
                Require(section.VirtualAddress == 0x1000 * (i + 1) && section.VirtualSize == 0x180 + i &&
                    section.PointerToRawData == 0x400 + 0x200 * i && section.SizeOfRawData == 0x200,
                    "PE raw/virtual section boundaries changed.");
            }
#if !NETFRAMEWORK
            CompareReader(image);
#endif
            Reject(image.Take(63).ToArray());
            Reject(image.Take(0xa0).ToArray());
            var broken = (byte[])image.Clone(); broken[0x80] = 0; Reject(broken);
            broken = (byte[])image.Clone(); broken[0x98] = 0; Reject(broken);
            broken = (byte[])image.Clone(); BinaryPrimitives.WriteUInt16LittleEndian(broken.AsSpan(0x86), 0xffff); Reject(broken);
        }
        Console.WriteLine("PE header tests passed: PE32/PE32+, image bases, section tables and truncated/invalid headers.");
    }

    internal static void VerifyLayout(string module, string reference, string output)
    {
        Check();
        byte[] image = File.ReadAllBytes(module);
#if !NETFRAMEWORK
        CompareReader(image);
#endif
        var actual = QtSourceProbe.InspectLayout(module);
        using var previous = JsonDocument.Parse(File.ReadAllText(reference));
        var expected = JsonSerializer.Deserialize<QtSourceProbe.LayoutReport>(previous.RootElement.GetProperty("Layout").GetRawText())!;
        Require(actual.Sha256 == expected.Sha256 && actual.Version == expected.Version && actual.Emoji == expected.Emoji &&
            actual.AppEmoji == expected.AppEmoji, "The optimized reader changed the verified WeChat module identity/layout.");
        Require(JsonSerializer.Serialize(actual.Types) == JsonSerializer.Serialize(expected.Types),
            "The optimized reader changed a Qt metaobject, virtual table, getter or reference RVA.");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        File.WriteAllText(output, JsonSerializer.Serialize(new
        {
            Passed = true, ModuleSha256 = actual.Sha256, actual.Version, Types = actual.Types.Length,
            IdenticalNativeLayouts = true, IdenticalQtAddresses = true,
            Scope = "Actual Weixin.dll layout comparison against the original PEReader implementation; not a live drag"
        }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Actual WeChat {actual.Version}: {actual.Types.Length} Qt types and all native layouts/RVAs match the original metadata-reader result.");
    }

#if !NETFRAMEWORK
    private static void CompareReader(byte[] image)
    {
        var actual = new PeImageHeaders(image);
        using var reader = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(image, false));
        var original = reader.PEHeaders;
        Require(actual.ImageBase == original.PEHeader!.ImageBase && actual.Sections.Length == original.SectionHeaders.Length,
            "Image base/section count differs from the framework PEReader.");
        for (int i = 0; i < actual.Sections.Length; i++)
        {
            var a = actual.Sections[i]; var b = original.SectionHeaders[i];
            Require(a.Name == b.Name && a.VirtualSize == b.VirtualSize && a.VirtualAddress == b.VirtualAddress &&
                a.SizeOfRawData == b.SizeOfRawData && a.PointerToRawData == b.PointerToRawData,
                "Section data differs from the framework PEReader.");
        }
    }
#endif

    private static byte[] Fixture(bool x64)
    {
        var image = new byte[0xa00];
        BinaryPrimitives.WriteUInt16LittleEndian(image, 0x5a4d);
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(0x3c), 0x80);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(0x80), 0x4550);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x84), x64 ? (ushort)0x8664 : (ushort)0x14c);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x86), 3);
        int optionalSize = x64 ? 0xf0 : 0xe0;
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x94), (ushort)optionalSize);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x98), x64 ? (ushort)0x20b : (ushort)0x10b);
        if (x64) BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(0x98 + 24), 0x180000000);
        else BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(0x98 + 28), 0x400000);
        string[] names = [".text", ".rdata", ".pdata"];
        for (int i = 0; i < names.Length; i++)
        {
            int at = 0x98 + optionalSize + i * 40;
            Encoding.ASCII.GetBytes(names[i]).CopyTo(image, at);
            BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(at + 8), 0x180 + i);
            BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(at + 12), 0x1000 * (i + 1));
            BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(at + 16), 0x200);
            BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(at + 20), 0x400 + 0x200 * i);
        }
        return image;
    }

    private static void Reject(byte[] image)
    {
        try { _ = new PeImageHeaders(image); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Accepted an incomplete or unsupported PE header.");
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
