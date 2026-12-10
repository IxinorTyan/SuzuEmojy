using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace SuzuEmojy.Windows.WeChat;

// Static evidence from the inspected module, never a table indexed by version.
// Correlate XML names, the parser's std::string assignment, its virtual table,
// and the serializer's read of that same field. Runtime objects must still
// match the discovered vtable in their own process before using the field.
internal sealed class NativeMessageLayout
{
    internal sealed record Emoji(int VtableRva, int Md5Offset, int Size, int SerializerRva, int? CdnUrlOffset = null);
    internal sealed record AppEmoji(int VtableRva, int AppTypeOffset, int Md5Offset, int ParserRva);
    internal sealed record Result(Emoji? Emoji, AppEmoji? AppEmoji);
    private sealed record Reference(int Address, int Function, string Name);
    private sealed record Field(int Address, int Base, int Offset, byte Opcode, bool Wide, int Register);
    private readonly byte[] image;
    private readonly PeImageHeaders pe;
    private readonly (int Start, int End)[] functions;
    private readonly List<Reference> references = new();
    private readonly Action<string>? diagnostics;

    internal static Result Discover(byte[] image, PeImageHeaders pe, Action<string>? diagnostics = null) => new NativeMessageLayout(image, pe, diagnostics).Read();

    private NativeMessageLayout(byte[] image, PeImageHeaders pe, Action<string>? diagnostics)
    {
        this.image = image;
        this.pe = pe;
        this.diagnostics = diagnostics;
        var pdata = pe.Sections.Single(section => section.Name == ".pdata");
        functions = Enumerable.Range(0, pdata.SizeOfRawData / 12)
            .Select(i => (Start: I32(pdata.PointerToRawData + i * 12), End: I32(pdata.PointerToRawData + i * 12 + 4)))
            .Where(f => f.Start > 0 && f.End > f.Start).OrderBy(f => f.Start).ToArray();
        string[] symbols = ["msg", "emoji", "md5", "androidmd5", "idbuffer", "productid", "appmsg", "appattach", "emoticonmd5", "type",
            "cdnurl", "encrypturl", "aeskey", "externurl", "externmd5"];
        var strings = new Dictionary<int, string>();
        foreach (var section in pe.Sections.Where(section => section.Name == ".rdata"))
            foreach (string symbol in symbols)
                foreach (int at in Find(Encoding.ASCII.GetBytes(symbol + '\0'), section.PointerToRawData, section.SizeOfRawData))
                    strings[Rva(at)] = symbol; // MSVC also folds suffix strings.
        foreach (var symbol in InitializedSymbols(symbols)) strings[symbol.Key] = symbol.Value;
        foreach (var section in pe.Sections.Where(section => section.Name == ".text"))
            for (int at = section.PointerToRawData; at + 7 <= section.PointerToRawData + section.SizeOfRawData; at++)
                if ((image[at] & 0xf8) == 0x48 && image[at + 1] == 0x8d && (image[at + 2] & 0xc7) == 5 &&
                    strings.TryGetValue(Rva(at) + 7 + I32(at + 3), out string? symbol))
                {
                    int function = Function(Rva(at)).Start;
                    if (function != 0) references.Add(new(Rva(at), function, symbol));
                }
    }

    private Dictionary<int, string> InitializedSymbols(string[] symbols)
    {
        // Older builds materialize XML names with mov-immediate stores to
        // writable globals. Reconstruct only constant RIP-relative writes in a
        // separate byte map; the PE image and the running process are untouched.
        var data = pe.Sections.Where(section => section.Name == ".data")
            .Select(section => (Section: section, Bytes: new byte[section.VirtualSize], Known: new bool[section.VirtualSize])).ToArray();
        void Store(int rva, int source, int count)
        {
            foreach (var map in data)
            {
                int offset = rva - map.Section.VirtualAddress;
                if (offset < 0 || offset > map.Bytes.Length - count) continue;
                for (int index = 0; index < count; index++)
                { map.Bytes[offset + index] = image[source + index]; map.Known[offset + index] = true; }
            }
        }
        foreach (var section in pe.Sections.Where(section => section.Name == ".text"))
            for (int at = section.PointerToRawData; at + 24 < section.PointerToRawData + section.SizeOfRawData; at++)
            {
                if ((image[at] & 0xf8) == 0x48 && image[at + 1] is >= 0xb8 and <= 0xbf &&
                    (image[at + 10] & 0xf8) == 0x48 && image[at + 11] == 0x89 && (image[at + 12] & 0xc7) == 5 &&
                    (image[at + 1] - 0xb8 + ((image[at] & 1) << 3)) ==
                    (((image[at + 12] >> 3) & 7) + ((image[at + 10] & 4) << 1)))
                    Store(Rva(at) + 17 + I32(at + 13), at + 2, 8);
                if (image[at] == 0x66 && image[at + 1] == 0xc7 && image[at + 2] == 5)
                    Store(Rva(at) + 9 + I32(at + 3), at + 7, 2);
                else if (image[at] == 0xc7 && image[at + 1] == 5 && (at == 0 || image[at - 1] != 0x66))
                    Store(Rva(at) + 10 + I32(at + 2), at + 6, 4);
                else if (image[at] == 0xc6 && image[at + 1] == 5)
                    Store(Rva(at) + 7 + I32(at + 2), at + 6, 1);
            }
        var found = new Dictionary<int, string>();
        foreach (var map in data)
            foreach (string symbol in symbols)
            {
                var pattern = Encoding.ASCII.GetBytes(symbol + '\0');
                int position = 0;
                while (position <= map.Bytes.Length - pattern.Length)
                {
                    int next = map.Bytes.AsSpan(position).IndexOf(pattern);
                    if (next < 0) break;
                    position += next;
                    if (Enumerable.Range(position, pattern.Length).All(index => map.Known[index]))
                        found[map.Section.VirtualAddress + position] = symbol;
                    position++;
                }
            }
        return found;
    }

    private Result Read()
    {
        var emojis = new List<Emoji>();
        var apps = new List<AppEmoji>();
        foreach (var group in references.GroupBy(reference => reference.Function))
        {
            var names = group.Select(reference => reference.Name).ToArray();
            if (names.Contains("androidmd5")) diagnostics?.Invoke($"androidmd5 function {group.Key:X}: {string.Join(",", group.Select(reference => reference.Name + "@" + reference.Address.ToString("X")))}");
            if (new[] { "msg", "emoji", "md5", "androidmd5", "productid" }.All(names.Contains))
            {
                diagnostics?.Invoke($"emoji parser candidate {group.Key:X}");
                int android = group.Single(reference => reference.Name == "androidmd5").Address;
                int stop = group.Where(reference => reference.Address > android).Select(reference => reference.Address).DefaultIfEmpty(Function(android).End).Min();
                var fields = StringAssignments(android + 7, stop).GroupBy(field => (field.Base, field.Offset))
                    .Where(fields => fields.Count() >= 2).Select(fields => fields.First()).ToArray();
                foreach (var field in fields)
                {
                    diagnostics?.Invoke($"emoji field {field.Base}:{field.Offset:X}");
                    foreach (int table in VirtualTables(group.Key))
                    {
                        int serializer = Function(PointerRva(table + 8)).Start;
                        var writes = references.Where(reference => reference.Function == serializer).ToArray();
                        if (!new[] { "msg", "emoji", "md5" }.All(name => writes.Any(reference => reference.Name == name))) continue;
                        if (!writes.Where(reference => reference.Name == "md5").Any(reference =>
                            Fields(Math.Max(serializer, reference.Address - 0x180), reference.Address)
                                .Any(read => read.Opcode == 0x8d && read.Wide && read.Offset == field.Offset &&
                                    HasCapacity(read, Math.Max(serializer, reference.Address - 0x180), reference.Address)))) continue;
                        // The original CDN resource is different from the
                        // optional WXGF externurl. Correlate its XML parser
                        // assignment to this same, vtable-verified model.
                        var cdnFields = group.Where(reference => reference.Name == "cdnurl")
                            .SelectMany(reference => StringAssignments(reference.Address + 7,
                                group.Where(next => next.Address > reference.Address).Select(next => next.Address)
                                    .DefaultIfEmpty(Function(reference.Address).End).Min()))
                            .Where(candidate => candidate.Base == field.Base).Select(candidate => candidate.Offset).Distinct().ToArray();
                        int? cdnOffset = cdnFields.Length == 1 ? cdnFields[0] : null;
                        emojis.Add(new(table, field.Offset, field.Offset + 32, serializer, cdnOffset));
                    }
                }
            }
            if (new[] { "msg", "appmsg", "appattach", "emoticonmd5" }.All(names.Contains))
            {
                diagnostics?.Invoke($"appmsg parser candidate {group.Key:X}");
                foreach (var anchor in group.Where(reference => reference.Name == "emoticonmd5"))
                {
                    int stop = Math.Min(anchor.Address + 0x180, group.Where(reference => reference.Address > anchor.Address).Select(reference => reference.Address).DefaultIfEmpty(Function(anchor.Address).End).Min());
                    foreach (var field in StringAssignments(anchor.Address + 7, stop))
                    {
                        diagnostics?.Invoke($"field {field.Base}:{field.Offset:X}");
                        var types = group.Where(reference => reference.Name == "type" && reference.Address < anchor.Address)
                            .SelectMany(reference => Fields(reference.Address + 7, Math.Min(reference.Address + 0x80, Function(reference.Address).End)))
                            .Where(value => value.Opcode == 0x89 && !value.Wide && value.Register == 0 && value.Base == field.Base && value.Offset > 0 && value.Offset < 0x100)
                            .Select(value => value.Offset).Distinct().ToArray();
                        if (types.Length != 1) continue;
                        diagnostics?.Invoke($"type {types[0]:X}");
                        foreach (int table in VirtualTables(group.Key))
                        {
                            int serializer = Function(PointerRva(table + 8)).Start;
                            diagnostics?.Invoke($"table {table:X}, serializer {serializer:X}, writes {WritesAppMd5(serializer, field.Offset)}");
                            if (!WritesAppMd5(serializer, field.Offset)) continue;
                            apps.Add(new(table, types[0], field.Offset, group.Key));
                        }
                    }
                }
            }
        }
        var uniqueEmoji = emojis.Distinct().ToArray();
        var uniqueApp = apps.Distinct().ToArray();
        return new(uniqueEmoji.Length == 1 ? uniqueEmoji[0] : null, uniqueApp.Length == 1 ? uniqueApp[0] : null);
    }

    private bool WritesAppMd5(int serializer, int offset)
    {
        var candidates = new HashSet<int> { serializer };
        var function = Function(serializer);
        // appmsg's virtual serializer delegates the appattach body to one helper.
        int start = FileOffset(function.Start), end = FileOffset(function.End - 1);
        if (start < 0 || end < start) return false;
        for (int at = start; at + 5 <= end; at++)
            if (image[at] == 0xe8)
            {
                int target = Rva(at) + 5 + I32(at + 1);
                if (Function(target).Start == target) candidates.Add(target);
            }
        foreach (int candidate in candidates)
        {
            var symbols = references.Where(reference => reference.Function == candidate).ToArray();
            if (!symbols.Any(reference => reference.Name == "appattach")) continue;
            foreach (var anchor in symbols.Where(reference => reference.Name == "emoticonmd5"))
                if (Fields(anchor.Address + 7, Math.Min(anchor.Address + 0x60, Function(anchor.Address).End))
                    .Any(field => field.Opcode == 0x8d && field.Wide && field.Offset == offset &&
                        HasCapacity(field, field.Address, Math.Min(anchor.Address + 0x60, Function(anchor.Address).End)))) return true;
        }
        return false;
    }

    private IEnumerable<Field> StringAssignments(int start, int end) => Fields(start, end)
        .Where(field => field.Opcode == 0x8d && field.Wide && field.Offset >= 0x20 && field.Offset <= 0x4000 &&
            HasCapacity(field, field.Address, Math.Min(field.Address + 0x80, end)));

    private bool HasCapacity(Field field, int start, int end) => Fields(start, end)
        .Any(other => other.Base == field.Base && other.Wide && other.Offset == field.Offset + 24 && other.Opcode is 0x8b or 0x83);

    // Recognize only the bounded x64 operand shapes needed for the witnesses;
    // this is not a general disassembler and never executes target code.
    private IEnumerable<Field> Fields(int start, int end)
    {
        int first = FileOffset(start), last = FileOffset(end - 1);
        if (first < 0 || last < first) yield break;
        for (int at = first; at + 3 <= last; at++)
        {
            int instruction = at, rex = 0;
            if ((image[at] & 0xf0) == 0x40) rex = image[at++];
            byte opcode = image[at];
            if (opcode is not (0x8d or 0x8b or 0x89 or 0x83)) { at = instruction; continue; }
            int operand = image[at + 1], mode = operand >> 6, basis = (operand & 7) + ((rex & 1) << 3);
            int length = mode == 2 ? 4 : mode == 1 ? 1 : 0;
            if (length == 0 || (basis & 7) is 4 or 5 || at + 2 + length > last) { at = instruction; continue; }
            int displacement = length == 4 ? I32(at + 2) : (sbyte)image[at + 2];
            yield return new(Rva(instruction), basis, displacement, opcode, (rex & 8) != 0, ((operand >> 3) & 7) + ((rex & 4) << 1));
            at = instruction;
        }
    }

    private IEnumerable<int> VirtualTables(int parser)
    {
        foreach (var section in pe.Sections.Where(section => section.Name == ".rdata"))
            foreach (int slot in Find(BitConverter.GetBytes(pe.ImageBase + (uint)parser), section.PointerToRawData + 16, section.SizeOfRawData - 40))
                if (slot % 8 == 0 && Executable(U64(slot - 16)) && Executable(U64(slot - 8)) && Executable(U64(slot + 8)) && Executable(U64(slot + 16)))
                    yield return Rva(slot - 16);
    }

    private IEnumerable<int> Find(byte[] value, int start, int count)
    {
        int end = start + count;
        while (start <= end - value.Length)
        {
            int index = image.AsSpan(start, end - start).IndexOf(value);
            if (index < 0) yield break;
            start += index;
            yield return start++;
        }
    }

    private (int Start, int End) Function(int rva)
    {
        int lo = 0, hi = functions.Length - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (rva < functions[mid].Start) hi = mid - 1;
            else if (rva >= functions[mid].End) lo = mid + 1;
            else return functions[mid];
        }
        return (0, 0);
    }

    private bool Executable(ulong value) => value >= pe.ImageBase && pe.Sections.Any(section => section.Name == ".text" &&
        value - pe.ImageBase >= (uint)section.VirtualAddress && value - pe.ImageBase < (ulong)section.VirtualAddress + (uint)section.VirtualSize);
    private int Rva(int file) => pe.Sections.Where(section => file >= section.PointerToRawData && file < section.PointerToRawData + section.SizeOfRawData)
        .Select(section => file - section.PointerToRawData + section.VirtualAddress).Single();
    private int FileOffset(int rva) => pe.Sections.Where(section => rva >= section.VirtualAddress && rva < section.VirtualAddress + section.SizeOfRawData)
        .Select(section => rva - section.VirtualAddress + section.PointerToRawData).DefaultIfEmpty(-1).Single();
    private int PointerRva(int rva) => checked((int)(U64(FileOffset(rva)) - pe.ImageBase));
    private int I32(int at) => BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(at, 4));
    private ulong U64(int at) => BinaryPrimitives.ReadUInt64LittleEndian(image.AsSpan(at, 8));
}
