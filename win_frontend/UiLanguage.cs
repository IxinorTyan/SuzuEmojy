using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace SuzuEmojy.Windows;

// Reuse the 1.x language codes and dictionaries. Only explicit presentation
// strings are translated; file names, category names and protocol keys are not.
internal sealed class UiLanguage
{
    internal static readonly (string Key, string Label)[] Options =
        [("zh", "简体中文"), ("zh_TW", "繁體中文"), ("en", "English"), ("ja", "日本語")];
    private static UiLanguage current = new("zh", new());
    private readonly Dictionary<string, string> strings;
    internal string Code { get; }

    private UiLanguage(string code, Dictionary<string, string> strings)
    {
        Code = code;
        this.strings = strings;
    }

    internal static bool IsSupported(string code) => Options.Any(option => option.Key == code);
    internal static string Normalize(string code) => IsSupported(code) ? code : "zh";
    internal static void Initialize(string code) => current = Load(code);
    internal static string T(string source, string? context = null) => current.Translate(source, context);
    internal static string F(string source, params object[] values) => string.Format(T(source), values);

    internal static UiLanguage Load(string code)
    {
        code = Normalize(code);
        if (code == "zh") return new(code, new());
        using var stream = typeof(UiLanguage).Assembly.GetManifestResourceStream($"SuzuEmojy.Windows.Localization.{code}.json")
            ?? throw new InvalidOperationException($"Missing bundled language resource: {code}");
        return new(code, JsonSerializer.Deserialize<Dictionary<string, string>>(stream) ?? new());
    }

    internal string Translate(string source, string? context = null)
    {
        if (Code == "zh" || source.Length == 0) return source;
        if (context is not null && strings.TryGetValue(source + "::" + context, out var contextual) &&
            !string.IsNullOrEmpty(contextual)) return contextual;
        return strings.TryGetValue(source, out var text) && !string.IsNullOrEmpty(text) ? text : source;
    }
}

// Explicitly marked static XAML presentation text. Never apply to values
// that double as persistent keys or user-supplied data.
[System.Windows.Markup.MarkupExtensionReturnType(typeof(string))]
public sealed class LocalizedTextExtension : System.Windows.Markup.MarkupExtension
{
    public LocalizedTextExtension(string source) => Source = source;
    public string Source { get; }
    public override object ProvideValue(IServiceProvider serviceProvider) => UiLanguage.T(Source);
}
