using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace SuzuEmojy.Windows.WeChat;

internal static class AppEmojiXml
{
    // Only the direct body of a type-49 message is passed here. Nested quoted
    // messages, thumbnails, AES keys and generic appmsg/md5 are not accepted.
    internal static string? ResourceId(string text)
    {
        XElement? root;
        try { root = XDocument.Parse(text).Root; }
        catch (XmlException) { return null; }
        if (root?.Name != "msg") return null;
        var app = root.Element("appmsg");
        if (app?.Element("type")?.Value.Trim() != "8") return null;
        string? id = app.Element("appattach")?.Element("emoticonmd5")?.Value.Trim();
        return id is not null && Regex.IsMatch(id, "\\A[0-9a-fA-F]{32}\\z") ? id.ToLowerInvariant() : null;
    }
}
