using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using SuzuEmojy.Windows.WeChat;

internal static class WeChatVersionMatrixTests
{
    // Expectations are test evidence, not runtime version dispatch. Installers
    // are independently SHA256 and Tencent Authenticode verified before use.
    internal static void Run(string samples, string output)
    {
        (string Version, int Emoji, int App, int Cdn)[] cases =
        [ ("4.0.5.13", 0x80, 0x328, 0xc0), ("4.1.11.55", 0x1a8, 0x470, 0x1e8),
          ("4.1.15.56", 0x228, 0x510, 0x268), ("4.2.0.53", 0x228, 0x510, 0x268),
          ("4.2.1.11", 0x228, 0x510, 0x268) ];
        var reports = new List<object>();
        foreach (var item in cases)
        {
            string module = Path.Combine(samples, item.Version, "Weixin.dll");
            var timer = Stopwatch.StartNew();
            var layout = QtSourceProbe.InspectLayout(module);
            if (layout.Version != item.Version || layout.Emoji?.Md5Offset != item.Emoji ||
                layout.AppEmoji?.Md5Offset != item.App || layout.AppEmoji.AppTypeOffset != 0xc || layout.Emoji.CdnUrlOffset != item.Cdn)
                throw new InvalidDataException($"Semantic 4.x regression: {item.Version}.");
            reports.Add(new { layout.Version, layout.Sha256, layout.Emoji, layout.AppEmoji,
                Milliseconds = timer.ElapsedMilliseconds, Verification = "static-module-only" });
            Console.WriteLine($"{item.Version}: semantic emoji +{item.Emoji:X}, original cdnurl +{item.Cdn:X}, appattach/emoticonmd5 +{item.App:X}; no version/hash branch. Static inference only.");
        }
        File.WriteAllText(output, JsonSerializer.Serialize(reports, new JsonSerializerOptions { WriteIndented = true }));
    }
}
