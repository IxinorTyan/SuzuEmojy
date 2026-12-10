using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace SuzuEmojy.Windows.WeChat;

internal static class InternalMessageRecord
{
    internal sealed record Field(string Location, int Length, string Kind, string Preview);
    internal sealed record IdReference(string Id, string Location);
    internal sealed record Node(string Location, byte[] Bytes);
    internal sealed record ResourceEvidence(string Id, string Location, string Basis, int MethodRva);
    internal sealed record OriginalResource(string Id, string Url);
    internal sealed record Analysis(uint MessageType, int Nodes, Field[] Fields, string[] Ids, string[] Paths, IdReference[] References, Node[] Graph, ResourceEvidence[] Evidence, OriginalResource[] Originals);

    internal static Analysis Analyze(byte[] record, Func<byte[], byte[]?> cppBytes,
        Func<ulong, int, byte[]> read, Func<ulong, bool> readable,
        QtSourceProbe.EmojiObjectLayout? emoji = null, ulong moduleBase = 0,
        QtSourceProbe.AppEmojiObjectLayout? appEmoji = null)
    {
        uint type = record.Length >= 12 ? BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(8)) : 0;
        var fields = new List<Field>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var references = new List<IdReference>();
        var graph = new List<Node>();
        var evidence = new List<ResourceEvidence>();
        var originals = new List<OriginalResource>();
        var pending = new Queue<(string Name, byte[] Bytes, int Depth)>();
        var visited = new HashSet<ulong>();
        var inspectedStrings = new HashSet<ulong>();
        pending.Enqueue(("record", record, 0));
        int nodes = 0;
        void Inspect(byte[] bytes, string location)
        {
            if (bytes.AsSpan().StartsWith(new byte[] { 0x28, 0xb5, 0x2f, 0xfd }))
            { fields.Add(new(location, bytes.Length, "zstd", "")); return; }
            string text;
            try { text = new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException)
            { fields.Add(new(location, bytes.Length, "binary", "")); return; }
            if (text.Any(c => char.IsControl(c) && c is not '\r' and not '\n' and not '\t')) return;
            if (type == 49 && AppEmojiXml.ResourceId(text) is { } xmlId)
            {
                references.Add(new(xmlId, location + "/msg/appmsg/appattach/emoticonmd5"));
            }
            string kind = "text";
            if (text.IndexOf("<emoji", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                kind = "emoji XML";
                foreach (Match match in Regex.Matches(text, "<emoji\\b[^>]*?\\bmd5\\s*=\\s*[\"']([0-9a-fA-F]{32})[\"']", RegexOptions.IgnoreCase))
                {
                    string id = match.Groups[1].Value.ToLowerInvariant();
                    references.Add(new(id, location));
                }
            }
            else if (Regex.IsMatch(text, "\\A[0-9a-fA-F]{32}\\z"))
            { kind = "hex32"; references.Add(new(text.ToLowerInvariant(), location)); }
            else if (text.Length < 1024 && NativeDragPlatform.IsPathFullyQualified(text) && File.Exists(text))
            { kind = "file path"; }
            string preview = Regex.Replace(text, "[0-9a-fA-F]{32,}", "<hex>");
            preview = Regex.Replace(preview, "wxid_[a-zA-Z0-9]+", "<account>");
            preview = Regex.Replace(preview, "(?i)(?:https?|weixin)://[^\\s\"'<>]+", "<url>");
            preview = Regex.Replace(preview, "(?i)(aeskey|aes_key|key)=[\"'][^\"']*[\"']", "$1=\"<redacted>\"");
            if (kind == "text" && !preview.StartsWith("<", StringComparison.Ordinal)) preview = "<text>";
            fields.Add(new(location, bytes.Length, kind, preview.Substring(0, Math.Min(preview.Length, 100))));
        }
        while (pending.Count != 0 && nodes < 16)
        {
            var node = pending.Dequeue(); nodes++;
            graph.Add(new(node.Name, node.Bytes));
            for (int at = 0; at + 32 <= node.Bytes.Length; at += 8)
            {
                byte[]? bytes = cppBytes(node.Bytes.AsSpan(at, 32).ToArray());
                if (bytes is null || bytes.Length == 0) continue;
                // XML encountered while inspecting strings is diagnostic only.
                // No fixed content offset establishes resource ownership.
                Inspect(bytes, node.Name + $"/string@{at:X}");
            }
            // Protobuf ArenaStringPtr stores a tagged pointer to a std::string,
            // rather than an inline string header. Follow that one indirection.
            for (int at = 0; at + 8 <= node.Bytes.Length; at += 8)
            {
                ulong address = BinaryPrimitives.ReadUInt64LittleEndian(node.Bytes.AsSpan(at)) & ~3UL;
                if (address < 0x10000 || !inspectedStrings.Add(address) || !readable(address)) continue;
                var header = read(address, 32);
                if (header.Length != 32) continue;
                var bytes = cppBytes(header);
                if (bytes is not null && bytes.Length != 0) Inspect(bytes, node.Name + $"/stringptr@{at:X}");
            }
            if (node.Depth >= 2) continue;
            for (int at = 0; at + 16 <= node.Bytes.Length; at += 8)
            {
                if (nodes + pending.Count >= 16) break;
                ulong data = BinaryPrimitives.ReadUInt64LittleEndian(node.Bytes.AsSpan(at));
                ulong control = BinaryPrimitives.ReadUInt64LittleEndian(node.Bytes.AsSpan(at + 8));
                if (control < 0x10000 || data != control + 16 || !readable(control) || visited.Contains(data)) continue;
                var header = read(control, 16);
                if (header.Length != 16) continue;
                int strong = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
                int weak = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12));
                if (strong is < 1 or > 1048576 || weak is < 1 or > 1048576) continue;
                visited.Add(data);
                // The copied record can grow or shrink between releases. Its
                // direct shared payload is identified by the semantic model's
                // process-local vtable, not by a fixed record size or offset.
                // Identity reads only the model fields: the diagnostic graph's
                // 256-byte window is larger than some older emoji objects.
                var vtable = read(data, 8);
                if (vtable.Length != 8) continue;
                bool emojiNode = type == 47 && node.Name == "record" && emoji is not null &&
                    BinaryPrimitives.ReadUInt64LittleEndian(vtable) == moduleBase + (uint)emoji.VtableRva;
                bool appEmojiNode = type == 49 && node.Name == "record" && appEmoji is not null &&
                    BinaryPrimitives.ReadUInt64LittleEndian(vtable) == moduleBase + (uint)appEmoji.VtableRva;
                if (appEmojiNode)
                {
                    var appType = read(data + (uint)appEmoji!.AppTypeOffset, 4);
                    appEmojiNode = appType.Length == 4 && BinaryPrimitives.ReadUInt32LittleEndian(appType) == 8;
                }
                if (emojiNode || appEmojiNode)
                {
                    int offset = emojiNode ? emoji!.Md5Offset : appEmoji!.Md5Offset;
                    var md5Header = read(data + (uint)offset, 32);
                    byte[]? md5 = cppBytes(md5Header);
                    string id = md5 is null ? "" : Encoding.ASCII.GetString(md5);
                    if (Regex.IsMatch(id, "\\A[0-9a-fA-F]{32}\\z"))
                    {
                        id = id.ToLowerInvariant();
                        string location = $"record/shared@{at:X}/string@{offset:X}";
                        ids.Add(id);
                        references.Add(new(id, location));
                        evidence.Add(new(id, location, emojiNode
                            ? "native emoji MD5 field; XML parser/serializer correlation and process-local object vtable verified"
                            : "native appattach/emoticonmd5; outer type=49, app type=8; XML parser/serializer correlation and process-local vtable verified",
                            emojiNode ? emoji!.SerializerRva : appEmoji!.ParserRva));
                        graph.Add(new(location + "/value", md5!));
                        if (emojiNode && emoji!.CdnUrlOffset is { } cdnOffset)
                        {
                            var urlBytes = cppBytes(read(data + (uint)cdnOffset, 32));
                            string? url = urlBytes is null ? null : Encoding.UTF8.GetString(urlBytes);
                            if (url is not null && WeChatOriginalDownload.IsCdnUrl(url)) originals.Add(new(id, url));
                        }
                    }
                }
                var child = read(data, 256);
                if (child.Length == 256) pending.Enqueue((node.Name + $"/shared@{at:X}", child, node.Depth + 1));
            }
        }
        if (ids.Count > 1)
        {
            fields.Add(new("record/resource-identity", ids.Count, "conflicting resource IDs", ""));
            ids.Clear();
            originals.Clear();
        }
        return new(type, nodes, fields.ToArray(), ids.ToArray(), paths.ToArray(), references.ToArray(), graph.ToArray(), evidence.ToArray(), originals.Distinct().ToArray());
    }

}
