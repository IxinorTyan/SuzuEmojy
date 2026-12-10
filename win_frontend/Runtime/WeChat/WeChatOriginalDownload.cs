using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;

namespace SuzuEmojy.Windows.WeChat;

// Only the original cdnurl from the verified current message is used. The
// externurl names a transcoded WXGF resource, not the original sent image.
internal static class WeChatOriginalDownload
{
    internal const int MaximumBytes = 32 * 1024 * 1024;

    internal static bool IsCdnUrl(string value) => value.Length <= 4096 &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        (uri.Host.EndsWith(".qq.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".qpic.cn", StringComparison.OrdinalIgnoreCase));

    internal static byte[] Read(string url, string resourceId, CancellationToken token)
    {
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        return Read(url, resourceId, token, handler);
    }

    internal static byte[] Read(string url, string resourceId, CancellationToken token, HttpMessageHandler handler)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        using var client = new HttpClient(handler, disposeHandler: false);
        try
        {
            for (int redirects = 0; redirects <= 5; redirects++)
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (!IsCdnUrl(url)) throw new InvalidDataException("微信原图地址不是受支持的腾讯表情 CDN。");
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                using var response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).GetAwaiter().GetResult();
                int status = (int)response.StatusCode;
                if (status is 301 or 302 or 303 or 307 or 308)
                {
                    var location = response.Headers.Location;
                    if (location is null) throw new InvalidDataException("微信原图 CDN 重定向缺少地址。");
                    url = new Uri(new Uri(url), location).AbsoluteUri;
                    continue;
                }
                if (!response.IsSuccessStatusCode) throw new IOException("微信原图 CDN 返回 HTTP " + status + "。");
                if (response.Content.Headers.ContentLength > MaximumBytes) throw new InvalidDataException("微信原图超过 32 MiB。");
                using var source = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
                using var output = new MemoryStream();
                var buffer = new byte[65536];
                int count;
                while ((count = source.ReadAsync(buffer, 0, buffer.Length, deadline.Token).GetAwaiter().GetResult()) > 0)
                {
                    if (output.Length + count > MaximumBytes) throw new InvalidDataException("微信原图超过 32 MiB。");
                    output.Write(buffer, 0, count);
                }
                return Verify(output.ToArray(), resourceId);
            }
            throw new IOException("微信原图 CDN 重定向次数过多。");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new IOException("微信原图下载超时；未把有损缓存作为原图导入。"); }
        catch (HttpRequestException)
        { throw new IOException("微信原图下载失败；未把有损缓存作为原图导入。"); }
    }

    internal static byte[] Verify(byte[] bytes, string resourceId)
    {
        using var md5 = MD5.Create();
        string actual = BitConverter.ToString(md5.ComputeHash(bytes)).Replace("-", "");
        if (!actual.Equals(resourceId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("微信 CDN 原图与本次拖拽的 MD5 不一致，未导入。");
        if (EmoticonCache.Format(bytes) is not (".gif" or ".png" or ".jpg" or ".jpeg" or ".webp"))
            throw new InvalidDataException("微信 CDN 未返回支持的原图格式。");
        return bytes;
    }
}
