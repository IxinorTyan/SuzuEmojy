using System.Text.RegularExpressions;

namespace SuzuEmojy.Windows.WeChat;

internal static class WeChatAccountIdentity
{
    // WeChat's directory discriminator is four letters/digits, not a hex hash.
    // Apply only to directory names, not to arbitrary message context strings.
    internal static string FromDirectory(string name) => Regex.Replace(name, "_[a-zA-Z0-9]{4}$", "");
}
