using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;

namespace SuzuEmojy.Windows;

internal sealed class CloudS3Store : ICloudStore
{
    private readonly HttpClient http;
    private readonly string origin, bucket, region, access, secret;
    private string? etag;
    private string assets = "";
    private readonly IProgress<CloudProgress>? progress;
    private const string Prefix = "suzuemojy/v1/";
    public string Peer => CloudSync.Peer(origin + "/" + bucket + "/" + Prefix);

    internal CloudS3Store(string endpoint, string region, string bucket, string accessKey, string secretKey,
        HttpMessageHandler? handler = null, IProgress<CloudProgress>? progress = null)
    {
        this.progress = progress;
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.UserInfo.Length != 0 || uri.PathAndQuery != "/" || uri.Fragment.Length != 0 ||
            !Regex.IsMatch(bucket, @"\A[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]\z") ||
            !Regex.IsMatch(region, @"\A[a-zA-Z0-9-]+\z"))
            throw new ArgumentException("请检查 HTTPS 端点、区域和桶名。");
        origin = uri.GetLeftPart(UriPartial.Authority);
        this.region = region;
        this.bucket = bucket;
        access = accessKey;
        secret = secretKey;
        http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            { Timeout = TimeSpan.FromMinutes(3) };
    }

    private static byte[] Mac(byte[] key, string text)
    {
        using var hmac = new HMACSHA256(key);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(text));
    }

    private static string Hash(string value) => LanSyncHost.Hex(LanSyncHost.Hash(Encoding.UTF8.GetBytes(value)));

    // Object names consist only of fixed paths and validated hexadecimal digests.
    private HttpResponseMessage Send(HttpMethod method, string path, CancellationToken token,
        HttpContent? body = null, string? digest = null, string? condition = null)
    {
        var uri = new Uri(origin + "/" + bucket + "/" + (path.StartsWith("?", StringComparison.Ordinal) ? path : Prefix + path));
        using var request = new HttpRequestMessage(method, uri) { Content = body };
        string time = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        string day = time.Substring(0, 8);
        string scope = $"{day}/{region}/s3/aws4_request";
        digest ??= Hash("");
        string headers = $"host:{uri.Authority}\nx-amz-content-sha256:{digest}\nx-amz-date:{time}\n";
        const string names = "host;x-amz-content-sha256;x-amz-date";
        string canonical = $"{method.Method}\n{uri.AbsolutePath}\n{uri.Query.TrimStart('?')}\n{headers}\n{names}\n{digest}";
        var key = Mac(Mac(Mac(Mac(Encoding.UTF8.GetBytes("AWS4" + secret), day), region), "s3"), "aws4_request");
        var signature = LanSyncHost.Hex(Mac(key, $"AWS4-HMAC-SHA256\n{time}\n{scope}\n{Hash(canonical)}"));
        request.Headers.Add("x-amz-date", time);
        request.Headers.Add("x-amz-content-sha256", digest);
        request.Headers.TryAddWithoutValidation("Authorization",
            $"AWS4-HMAC-SHA256 Credential={access}/{scope}, SignedHeaders={names}, Signature={signature}");
        if (condition != null) request.Headers.Add(condition == "*" ? "If-None-Match" : "If-Match", condition);
        return http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).GetAwaiter().GetResult();
    }

    private static void Check(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.PreconditionFailed)
            throw new IOException("其他设备已更新云图库，请重新同步。");
        if (!response.IsSuccessStatusCode) throw new IOException($"对象存储请求失败（HTTP {(int)response.StatusCode}）。");
    }

    private static string Tag(HttpResponseMessage r) => r.Headers.ETag?.ToString()
        ?? throw new IOException("对象存储未返回版本标记。");

    private HttpResponseMessage Put(string path, byte[] bytes, string condition, CancellationToken token) =>
        Send(HttpMethod.Put, path, token, new ByteArrayContent(bytes), LanSyncHost.Hex(LanSyncHost.Hash(bytes)), condition);

    private void CheckConditions(CancellationToken token)
    {
        string key = "check/" + Guid.NewGuid().ToString("N");
        using var first = Put(key, [1], "*", token);
        Check(first);
        try
        {
            using var duplicate = Put(key, [2], "*", token);
            if (duplicate.StatusCode != HttpStatusCode.PreconditionFailed) throw new IOException("此存储不支持防止重复创建。");
            using var update = Put(key, [3], Tag(first), token);
            Check(update);
            if (Tag(update) == Tag(first)) throw new IOException("此存储未更新版本标记。");
            using var stale = Put(key, [4], Tag(first), token);
            if (stale.StatusCode != HttpStatusCode.PreconditionFailed) throw new IOException("此存储不支持版本保护。");
        }
        finally
        {
            using var cleanup = Send(HttpMethod.Delete, key, CancellationToken.None);
            Check(cleanup);
        }
    }

    public CloudManifest? Read(string scratch, CancellationToken token)
    {
        using var response = Send(HttpMethod.Get, CloudManifest.Path, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        Check(response);
        etag = Tag(response);
        response.Content.LoadIntoBufferAsync(24 * 1024 * 1024).GetAwaiter().GetResult();
        var doc = CloudManifest.Parse(response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult());
        if (doc.Generation != null) assets = doc.Generation + "/";
        return doc;
    }

    private List<string> ListImages(CancellationToken token)
    {
        var keys = new List<string>();
        string? cursor = null;
        do
        {
            var query = "?" + (cursor == null ? "" : "continuation-token=" + Uri.EscapeDataString(cursor) + "&") +
                "list-type=2&prefix=suzuemojy%2Fv1%2F";
            using var response = Send(HttpMethod.Get, query, token);
            Check(response);
            using var stream = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
            var page = new XmlDocument { XmlResolver = null };
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            page.Load(reader);
            if (page.DocumentElement?.LocalName != "ListBucketResult") throw new IOException("无法列出云图库文件。");
            foreach (XmlNode node in page.GetElementsByTagName("Key"))
            {
                var key = node.InnerText;
                if (Regex.IsMatch(key, @"\Asuzuemojy/v1/([a-f0-9]{32}/)?data/(images|category_icons)/[a-f0-9]{2}/[a-f0-9]{64}\.(png|gif|jpg|jpeg|webp|bmp)\z"))
                    keys.Add(key.Substring(Prefix.Length));
            }
            if (page.GetElementsByTagName("IsTruncated")[0]?.InnerText != "true") break;
            cursor = page.GetElementsByTagName("NextContinuationToken")[0]?.InnerText;
            if (string.IsNullOrEmpty(cursor)) throw new IOException("云图库文件列表不完整。");
        } while (true);
        return keys;
    }

    public void ClearCloud(string scratch, CloudManifest marker, IProgress<CloudProgress>? progress, CancellationToken token)
    {
        string expected;
        using (var current = Send(HttpMethod.Head, CloudManifest.Path, token))
        {
            if (current.StatusCode == HttpStatusCode.NotFound) expected = "*";
            else { Check(current); expected = Tag(current); }
        }
        var keys = ListImages(token);
        if (expected == "*") CheckConditions(token);
        // Capture the list before replacing the manifest. Reconnected clients use a new object namespace.
        string lease;
        using (var locked = Put(CloudManifest.Path, JsonSerializer.SerializeToUtf8Bytes(marker with { Clearing = true },
            CloudManifest.Json), expected, token))
        {
            Check(locked);
            lease = Tag(locked);
        }
        int done = 0;
        foreach (var key in keys)
        {
            using var removed = Send(HttpMethod.Delete, key, token);
            Check(removed);
            progress?.Report(new("正在清空云端图库", ++done, keys.Count));
        }
        using var result = Put(CloudManifest.Path, JsonSerializer.SerializeToUtf8Bytes(marker, CloudManifest.Json), lease, token);
        Check(result);
    }

    public void Download(IEnumerable<string> paths, Action<string, Stream> receive, CancellationToken token)
    {
        foreach (var path in paths)
        {
            using var response = Send(HttpMethod.Get, assets + path, token);
            Check(response);
            using var stop = token.Register(response.Dispose);
            using var stream = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
            receive(path, stream);
        }
    }

    public void Publish(CloudManifest doc, Dictionary<string, string> additions, CancellationToken token)
    {
        if (etag == null) CheckConditions(token);
        int done = 0;
        foreach (var item in additions)
        {
            string hash = Path.GetFileNameWithoutExtension(item.Key);
            using var source = File.OpenRead(item.Value);
            using var response = Send(HttpMethod.Put, assets + item.Key, token, new StreamContent(source), hash, "*");
            if (response.StatusCode == HttpStatusCode.PreconditionFailed)
            {
                Download([item.Key], (_, stream) =>
                {
                    if (LanSyncHost.Hex(LanSyncHost.HashFile(stream, token)) != hash)
                        throw new IOException("云端已有图片校验失败。");
                }, token);
            }
            else Check(response);
            progress?.Report(new("正在上传图片", ++done, additions.Count));
        }
        progress?.Report(new("正在更新云图库…"));
        using var result = Put(CloudManifest.Path, JsonSerializer.SerializeToUtf8Bytes(doc, CloudManifest.Json),
            etag ?? "*", token);
        Check(result);
    }

    public void Dispose() => http.Dispose();
}
