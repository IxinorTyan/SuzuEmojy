using System;
using System.Reflection;

namespace SuzuEmojy.Windows;

internal static class TelegramConnectionDefaults
{
    internal const string TokenVariable = "SUZU_TG_BOT_TOKEN";
    internal const string ProxyVariable = "SUZU_TG_API_PROXY";
    private static readonly (string Token, string Proxy) Bundled = ReadBundle();

    internal static (string Token, string Proxy) Resolve(TelegramCommand request, Func<string, string?> read)
    {
        var token = request.BotToken?.Trim() ?? "";
        var proxy = request.ApiProxy?.Trim() ?? "";
        // The configured defaults are a pair. Do not send a hidden token to
        // an override proxy, or send a newly entered token to the hidden proxy.
        if (token.Length != 0 || proxy.Length != 0) return (token, proxy);
        token = read(TokenVariable)?.Trim() ?? "";
        proxy = read(ProxyVariable)?.Trim() ?? "";
        return token.Length != 0 || proxy.Length != 0 ? (token, proxy) : Bundled;
    }

    private static (string Token, string Proxy) ReadBundle()
    {
        string token = "", proxy = "";
        foreach (var entry in typeof(TelegramConnectionDefaults).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (entry.Key == "SuzuTelegramBotToken") token = entry.Value ?? "";
            if (entry.Key == "SuzuTelegramApiProxy") proxy = entry.Value ?? "";
        }
        return (token, proxy);
    }
}
