using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace SuzuEmojy.Windows.WeChat;

// Read-only inspection: no code is loaded into WeChat and no target function is invoked.
internal sealed class QtSourceProbe : IWeChatSourceProbe
{
    internal sealed record TypeLayout(string Name, int MetaObjectRva, int[] VtableRvas, int[] GetterRvas, int[] References);
    internal sealed record ObjectReference(string Type, ulong Address, ulong Private, ulong Vtable);
    internal sealed record EmojiObjectLayout(int VtableRva, int Md5Offset, int Size, int SerializerRva);
    internal sealed record AppEmojiObjectLayout(int VtableRva, int AppTypeOffset, int Md5Offset, int ParserRva);
    internal sealed record LayoutReport(string Module, string Version, string Sha256, TypeLayout[] Types,
        EmojiObjectLayout? Emoji = null, AppEmojiObjectLayout? AppEmoji = null);
    internal sealed record ObjectReport(LayoutReport Layout, int ProcessId, ulong ModuleBase,
        long BytesRead, double ElapsedSeconds, ObjectReference[] Objects);

    private readonly nint handle;
    private readonly LayoutReport layout;
    private static readonly WeChatModuleCache<LayoutReport> layouts = new(path => new BinaryLayout(path).Report);
    internal int ProcessId { get; }
    internal bool IsRunning => GetExitCodeProcess(handle, out uint code) && code == 259;
    internal ulong ModuleBase { get; }
    internal LayoutReport Layout => layout;
    internal ObjectReference[] Objects { get; private set; } = [];
    bool IWeChatSourceProbe.IsRunning => IsRunning;
    int IWeChatSourceProbe.ManagerCount => Objects.Count(item => item.Type == "QDragManager");
    long IWeChatSourceProbe.BytesRead => BytesRead;
    void IWeChatSourceProbe.Locate(CancellationToken token) => LocateObjects(_ => { }, token);
    QtSourceProbe.DragSnapshot? IWeChatSourceProbe.Capture() => Capture();
    internal long BytesRead { get; private set; }
    private long readLimit = long.MaxValue;
    internal ulong CurrentDrag => Pointer(Objects.Single(o => o.Type == "QDragManager").Address + 40);
    internal sealed record MimeEntry(string Format, uint VariantType, byte[]? Bytes, string? Text);
    internal sealed record DragSnapshot(DateTimeOffset Time, int ProcessId, ulong Manager, ulong Drag,
        ulong DragPrivate, ulong Mime, ulong MimePrivate, string MimeType, MimeEntry[] Entries,
        string ObjectWords, string PrivateWords, long ReadBytes, string? SourceAccount = null);

    internal DragSnapshot? Capture()
    {
        long previous = readLimit;
        readLimit = BytesRead + 128 * 1024;
        try { return CaptureCore(); }
        finally { readLimit = previous; }
    }

    private DragSnapshot? CaptureCore()
    {
        var manager = Objects.Single(o => o.Type == "QDragManager");
        long before = BytesRead;
        // Qt 5 x64: QObject + target + platform drag + QPointer< QDrag >.
        ulong drag = Pointer(manager.Address + 40);
        if (drag == 0) return null;
        var dragObject = Describe(drag);
        if (dragObject?.Type != "QDrag") return null;
        // QObjectPrivate is 88 bytes in this Qt 5 layout; source, target, data follow it.
        ulong mime = Pointer(dragObject.Private + 104);
        var mimeObject = Describe(mime);
        if (mimeObject is null) return null;
        var entries = ReadEntries(mimeObject.Private).Concat(ReadNativePayload(mime)).ToArray();
        var snapshot = new DragSnapshot(DateTimeOffset.Now, ProcessId, manager.Address, drag, dragObject.Private,
            mime, mimeObject.Private, mimeObject.Type, entries, NativeDragPlatform.Hex(Read(mime, 72)),
            NativeDragPlatform.Hex(Read(mimeObject.Private + 88, 24)), BytesRead - before, ReadCppString(Read(mime + 16, 32)));
        // A source can destroy the object concurrently; never attribute a torn snapshot to a new drag.
        return Pointer(manager.Address + 40) == drag && Pointer(drag + 8) == dragObject.Private ? snapshot : null;
    }

    private ObjectReference? Describe(ulong address)
    {
        if (address == 0) return null;
        ulong vtable = Pointer(address), data = Pointer(address + 8);
        if (data == 0 || Pointer(data + 8) != address) return null;
        var functions = Read(vtable, 48);
        foreach (var type in Layout.Types)
            for (int i = 0; i + 8 <= functions.Length; i += 8)
            {
                ulong method = BinaryPrimitives.ReadUInt64LittleEndian(functions.AsSpan(i, 8));
                if (method >= ModuleBase && method - ModuleBase <= int.MaxValue && type.GetterRvas.Contains((int)(method - ModuleBase)))
                    return new(type.Name, address, data, vtable);
            }
        // Still a validated QObject, but with a WeChat-specific metaObject override.
        return new("custom QObject", address, data, vtable);
    }

    private MimeEntry[] ReadEntries(ulong data)
    {
        ulong begin = Pointer(data + 88), end = Pointer(data + 96), capacity = Pointer(data + 104);
        if (begin == 0 && end == 0) return [];
        if (end < begin || capacity < end || end - begin > 24 * 64 || (end - begin) % 24 != 0) return [];
        var entries = new List<MimeEntry>();
        for (ulong item = begin; item < end; item += 24)
        {
            string? format = ReadString(Pointer(item));
            if (format is null || format.Length == 0 || format.Length > 256 || format.Any(c => char.IsControl(c))) return [];
            var variant = Read(item + 8, 16);
            if (variant.Length != 16) return [];
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(variant.AsSpan(8)) & 0x3fffffff;
            ulong value = BinaryPrimitives.ReadUInt64LittleEndian(variant);
            byte[]? bytes = type == 12 ? ReadArray(value, 1) : null;
            string? text = type == 10 ? ReadString(value) : null;
            entries.Add(new(format, type, bytes, text));
        }
        return entries.ToArray();
    }

    private MimeEntry[] ReadNativePayload(ulong mime)
    {
        // The wrapper string identifies message context: it may be the account,
        // a peer, filehelper, or a group. It does not establish account ownership.
        // Its vector contains copied message records, not image bytes.
        string name = ReadCppString(Read(mime + 16, 32)) ?? "WeChat message";
        ulong begin = Pointer(mime + 48), end = Pointer(mime + 56), capacity = Pointer(mime + 64);
        if (begin == 0 || end <= begin || capacity < end || end - begin > 65536) return [];
        var payload = Read(begin, (int)(end - begin));
        if ((ulong)payload.Length != end - begin) return [];
        var entries = new List<MimeEntry> { new("WeChat message records/private-vector", 0, payload, null) };
        if (payload.Length != 1088) return entries.ToArray();
        var analysis = InternalMessageRecord.Analyze(payload, ReadCppBytes, Read, PrivateReadable, Layout.Emoji, ModuleBase, Layout.AppEmoji);
        foreach (var node in analysis.Graph.Skip(1))
            entries.Add(new("WeChat message graph/" + node.Location, 0, node.Bytes, null));
        foreach (string id in analysis.Ids)
            entries.Add(new("WeChat message record/resource-id", 10, null, id));
        foreach (string path in analysis.Paths) entries.Add(new("WeChat message record/file", 10, null, path));
        var hints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int at = 0; at + 32 <= payload.Length; at += 8)
        {
            string? text = ReadCppString(payload.AsSpan(at, 32).ToArray());
            if (ResourceHint(text) && hints.Add(text!)) entries.Add(new(name + $"/string@{at:X}", 10, null, text));
        }
        for (int at = 0; at + 8 <= payload.Length; at += 8)
        {
            ulong pointer = BinaryPrimitives.ReadUInt64LittleEndian(payload.AsSpan(at, 8));
            if (!PrivateReadable(pointer)) continue;
            var header = Read(pointer, 24);
            if (header.Length != 24) continue;
            int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
            long offset = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(16));
            if (length is < 1 or > 4096 || offset is < 24 or > 4096) continue;
            string? text = ReadString(pointer);
            if (ResourceHint(text) && hints.Add(text!)) entries.Add(new(name + $"/qstring@{at:X}", 10, null, text));
        }
        return entries.ToArray();
    }

    private static bool ResourceHint(string? value) => value is not null &&
        (System.Text.RegularExpressions.Regex.IsMatch(value, "\\A[0-9a-fA-F]{32}\\z") ||
         value.Length < 1024 && NativeDragPlatform.IsPathFullyQualified(value) && File.Exists(value));

    private string? ReadCppString(byte[] value)
    {
        var bytes = ReadCppBytes(value);
        if (bytes is null) return null;
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
    }

    private byte[]? ReadCppBytes(byte[] value)
    {
        if (value.Length != 32) return null;
        ulong length = BinaryPrimitives.ReadUInt64LittleEndian(value.AsSpan(16));
        ulong capacity = BinaryPrimitives.ReadUInt64LittleEndian(value.AsSpan(24));
        if (length is < 1 or > 4096 || capacity < length || capacity > 65536) return null;
        byte[] text;
        if (capacity <= 15) text = value.AsSpan(0, (int)length).ToArray();
        else
        {
            ulong pointer = BinaryPrimitives.ReadUInt64LittleEndian(value);
            if (!PrivateReadable(pointer)) return null;
            text = Read(pointer, (int)length);
            if ((ulong)text.Length != length) return null;
        }
        return text;
    }

    private bool PrivateReadable(ulong pointer) => pointer >= 0x10000 &&
        VirtualQueryEx(handle, (nint)pointer, out var region, (nuint)Marshal.SizeOf<MemoryRegion>()) != 0 &&
        region.State == 0x1000 && region.Type == 0x20000 && region.Protect is 0x04 or 0x08 or 0x40;

    private string? ReadString(ulong array)
    {
        var bytes = ReadArray(array, 2);
        return bytes is null ? null : Encoding.Unicode.GetString(bytes);
    }

    private byte[]? ReadArray(ulong array, int width)
    {
        if (array == 0) return null;
        var header = Read(array, 24);
        if (header.Length != 24) return null;
        int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        long offset = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(16));
        if (length is < 0 or > 1048576 || offset is < 24 or > 4096) return null;
        var bytes = Read(array + (ulong)offset, checked(length * width));
        return bytes.Length == length * width ? bytes : null;
    }

    internal QtSourceProbe(int processId, CancellationToken token = default)
    {
        using var process = Process.GetProcessById(processId);
        ProcessId = process.Id;
        var module = process.Modules.Cast<ProcessModule>().Single(m => m.ModuleName.Equals("Weixin.dll", StringComparison.OrdinalIgnoreCase));
        ModuleBase = (ulong)module.BaseAddress;
        layout = CachedLayout(module.FileName);
        token.ThrowIfCancellationRequested();
        handle = OpenProcess(0x410, false, ProcessId);
        if (handle == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    internal byte[] Read(ulong address, int length)
    {
        if (length > readLimit - BytesRead) return [];
        var bytes = new byte[length];
        ReadProcessMemory(handle, (nint)address, bytes, (nuint)length, out var read);
        BytesRead += (long)read;
        return read == (nuint)length ? bytes : bytes.AsSpan(0, checked((int)read)).ToArray();
    }

    internal ulong Pointer(ulong address)
    {
        var bytes = Read(address, 8);
        return bytes.Length == 8 ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : 0;
    }

    internal ObjectReference[] LocateObjects(Action<string> progress, CancellationToken token = default)
    {
        var table = Layout.Types.SelectMany(t => t.VtableRvas.Select(rva => (Address: ModuleBase + (uint)rva, t.Name)))
            .GroupBy(v => v.Address).ToDictionary(g => g.Key, g => g.First().Name);
        if (table.Count == 0) throw new InvalidDataException("没有定位到 Qt 对象虚表；布局记录已保留，不能继续猜测对象地址。");
        var found = new Dictionary<ulong, ObjectReference>();
        ulong address = 0;
        var buffer = new byte[1024 * 1024];
        while (VirtualQueryEx(handle, (nint)address, out var region, (nuint)Marshal.SizeOf<MemoryRegion>()) != 0)
        {
            if (region.State == 0x1000 && region.Type == 0x20000 && region.Protect is 0x04 or 0x08 or 0x40)
            {
                for (ulong offset = 0; offset < region.Size;)
                {
                    token.ThrowIfCancellationRequested();
                    int count = (int)Math.Min((ulong)buffer.Length, region.Size - offset);
                    ReadProcessMemory(handle, (nint)(region.Base + offset), buffer, (nuint)count, out var read);
                    BytesRead += (long)read;
                    for (int i = 0; i + 8 <= (int)read; i += 8)
                    {
                        ulong vtable = BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(i, 8));
                        if (!table.TryGetValue(vtable, out string? name)) continue;
                        ulong instance = region.Base + offset + (uint)i;
                        ulong data = Pointer(instance + 8);
                        if (data == 0 || Pointer(data + 8) != instance) continue;
                        found[instance] = new(name, instance, data, vtable);
                    }
                    offset += (uint)count;
                }
            }
            if (region.Base + region.Size <= address) break;
            address = region.Base + region.Size;
        }
        Objects = found.Values.OrderBy(o => o.Type).ThenBy(o => o.Address).ToArray();
        progress($"只读对象定位完成：{Objects.Length} 个对象，读取 {BytesRead / 1048576.0:F1} MiB 进程内存；没有读取图片缓存。");
        return Objects;
    }

    internal static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    internal static LayoutReport InspectLayout(string path) => new BinaryLayout(path).Report;
    internal static LayoutReport CachedLayout(string path) => layouts.Get(path);
    public void Dispose() => CloseHandle(handle);

    private sealed class BinaryLayout
    {
        private readonly byte[] bytes;
        private readonly PeImageHeaders.Section[] sections;
        private readonly ulong preferredBase;
        private readonly (int Start, int End)[] functions;
        internal LayoutReport Report { get; }

        internal BinaryLayout(string path)
        {
            bytes = File.ReadAllBytes(path);
            var pe = new PeImageHeaders(bytes);
            sections = pe.Sections;
            preferredBase = pe.ImageBase;
            var pdata = sections.Single(s => s.Name == ".pdata");
            functions = Enumerable.Range(0, pdata.SizeOfRawData / 12)
                .Select(i => (Start: I32(pdata.PointerToRawData + i * 12), End: I32(pdata.PointerToRawData + i * 12 + 4)))
                .Where(f => f.Start != 0 && f.End > f.Start).OrderBy(f => f.Start).ToArray();
            string[] names = ["QDragManager", "QDrag", "QMimeData", "WechatCustomMimeData", "MessageMimeData",
                "RecordMimeData", "DragFileMessageMimeData", "DragFileRecordMimeData"];
            var types = names.SelectMany(FindTypes).ToArray();
            string hash = NativeDragPlatform.Hex(NativeDragPlatform.Sha256(bytes));
            // Verified from this module's own virtual serializer, not a guessed
            // hex string: it reads this std::string and writes <emoji md5=...>.
            // Other module builds require their own verified native layout.
            EmojiObjectLayout? emoji = hash == "AC6B174D98EE1B69E95C99A7A39C3197C8C167B7C6D32F5B72C7A7659C104825"
                ? new(0x91a6858, 0x228, 0x248, 0x233aed0) : null;
            // The appmsg parser at AE6DB0 reads type into +C, then reads
            // appattach/emoticonmd5 into +510. It separately reads thumbnail
            // hashes and AES keys; those are not sticker resource identities.
            AppEmojiObjectLayout? appEmoji = emoji is not null ? new(0x91a61c8, 0xc, 0x510, 0xae6db0) : null;
            Report = new(path, FileVersionInfo.GetVersionInfo(path).FileVersion ?? "", hash, types, emoji, appEmoji);
        }

        private IEnumerable<TypeLayout> FindTypes(string name)
        {
            var metaObjects = new HashSet<int>();
            foreach (int text in Find(Encoding.ASCII.GetBytes(name + '\0')))
            {
                for (int header = Math.Max(0, text - 4096); header + 24 <= text; header += 4)
                {
                    if (I32(header) != -1 || I32(header + 4) != name.Length || I32(header + 8) != 0) continue;
                    if (header + I64(header + 16) != text) continue;
                    int stringRva = Rva(header);
                    foreach (int reference in Find(BitConverter.GetBytes(preferredBase + (uint)stringRva)))
                    {
                        if (reference < 8) continue;
                        int meta = reference - 8;
                        int dataRva = checked((int)(U64(meta + 16) - preferredBase));
                        int data = FileOffset(dataRva);
                        if (data < 0 || I32(data) is < 7 or > 12) continue;
                        metaObjects.Add(Rva(meta));
                    }
                }
            }
            foreach (int meta in metaObjects)
            {
                var vtables = new HashSet<int>();
                var getters = new HashSet<int>();
                var references = new HashSet<int>();
                foreach (var section in sections.Where(s => s.Name == ".text"))
                {
                    int end = section.PointerToRawData + section.SizeOfRawData;
                    int position = section.PointerToRawData;
                    byte[] lea = [0x8d];
                    while (position + 7 <= end)
                    {
                        int relative = bytes.AsSpan(position, end - position).IndexOf(lea);
                        if (relative < 0) break;
                        position += relative;
                        if (position > 0 && (bytes[position - 1] & 0xf8) == 0x48 &&
                            (bytes[position + 1] & 0xc7) == 5 && Rva(position) + 6 + I32(position + 2) == meta)
                        {
                            references.Add(Rva(position - 1));
                            int start = FunctionStart(Rva(position));
                            if (start == 0)
                                for (int p = position - 1; p >= Math.Max(section.PointerToRawData, position - 128); p--)
                                    if (bytes[p] == 0xcc) { start = Rva(p + 1); break; }
                            if (start != 0)
                            {
                                getters.Add(start);
                                foreach (int slot in Find(BitConverter.GetBytes(preferredBase + (uint)start)))
                                {
                                    if (!sections.Any(s => s.Name == ".rdata" && slot >= s.PointerToRawData && slot + 24 <= s.PointerToRawData + s.SizeOfRawData)) continue;
                                    if (ExecutablePointer(U64(slot + 8)) && ExecutablePointer(U64(slot + 16))) vtables.Add(Rva(slot));
                                }
                            }
                        }
                        position++;
                    }
                }
                // Leaf metaObject getters need not have an unwind entry or CC padding.
                // Find their actual starts through the image's virtual function pointers.
                foreach (var section in sections.Where(s => s.Name == ".rdata"))
                    for (int slot = section.PointerToRawData; slot + 24 <= section.PointerToRawData + section.SizeOfRawData; slot += 8)
                    {
                        ulong function = U64(slot);
                        if (!ExecutablePointer(function)) continue;
                        long start = (long)(function - preferredBase);
                        if (!references.Any(r => r >= start && r - start <= 96)) continue;
                        if (!ExecutablePointer(U64(slot + 8)) || !ExecutablePointer(U64(slot + 16))) continue;
                        getters.Add((int)start);
                        for (int back = 0; back <= 32; back += 8)
                            if (slot >= section.PointerToRawData + back) vtables.Add(Rva(slot - back));
                    }
                yield return new(name, meta, vtables.OrderBy(value => value).ToArray(), getters.OrderBy(value => value).ToArray(), references.OrderBy(value => value).ToArray());
            }
        }

        private bool ExecutablePointer(ulong value) => value >= preferredBase &&
            sections.Any(s => s.Name == ".text" && value - preferredBase >= (uint)s.VirtualAddress && value - preferredBase < (ulong)s.VirtualAddress + (uint)s.VirtualSize);

        private int FunctionStart(int rva)
        {
            int lo = 0, hi = functions.Length - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (rva < functions[mid].Start) hi = mid - 1;
                else if (rva >= functions[mid].End) lo = mid + 1;
                else return functions[mid].Start;
            }
            return 0;
        }

        private IEnumerable<int> Find(byte[] value)
        {
            int offset = 0;
            while (offset <= bytes.Length - value.Length)
            {
                int next = bytes.AsSpan(offset).IndexOf(value);
                if (next < 0) yield break;
                offset += next;
                yield return offset;
                offset++;
            }
        }

        private int Rva(int file) => sections.Where(s => file >= s.PointerToRawData && file < s.PointerToRawData + s.SizeOfRawData)
            .Select(s => file - s.PointerToRawData + s.VirtualAddress).Single();
        private int FileOffset(int rva) => sections.Where(s => rva >= s.VirtualAddress && rva < s.VirtualAddress + s.SizeOfRawData)
            .Select(s => rva - s.VirtualAddress + s.PointerToRawData).DefaultIfEmpty(-1).Single();
        private int I32(int at) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at, 4));
        private long I64(int at) => BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(at, 8));
        private ulong U64(int at) => BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(at, 8));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryRegion
    {
        internal ulong Base, AllocationBase;
        internal uint AllocationProtect, Alignment;
        internal ulong Size;
        internal uint State, Protect, Type, Padding;
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint OpenProcess(uint access, bool inherit, int process);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll")] private static extern bool GetExitCodeProcess(nint process, out uint code);
    [DllImport("kernel32.dll")] private static extern nuint VirtualQueryEx(nint process, nint address, out MemoryRegion info, nuint length);
    [DllImport("kernel32.dll")] private static extern bool ReadProcessMemory(nint process, nint address, [Out] byte[] buffer, nuint length, out nuint read);
}
