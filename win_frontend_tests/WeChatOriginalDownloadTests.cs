using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SuzuEmojy.Windows;
using SuzuEmojy.Windows.WeChat;

internal static class WeChatOriginalDownloadTests
{
    private const string Url = "https://vweixinf.tc.qq.com/exact-original";
    private const string Gif = "R0lGODlhAQABAIAAAAAAAP///yH5BAAAAAAALAAAAAABAAEAAAICRAEAOw==";

    internal static void Check(string output)
    {
        byte[] image = Convert.FromBase64String(Gif);
        string id = Md5(image);
        using (var handler = new Reply(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(image) }))
            Require(WeChatOriginalDownload.Read(Url, id, default, handler).AsSpan().SequenceEqual(image), "Original CDN bytes changed.");
        foreach (string invalid in new[] { "http://localhost/a", "https://127.0.0.1/a", "file:///C:/a", "https://qq.com.evil.test/a", "https://user@vweixinf.tc.qq.com/a", "https://vweixinf.tc.qq.com:8080/a" })
            Require(!WeChatOriginalDownload.IsCdnUrl(invalid), "Accepted a non-CDN address.");
        Reject(() => WeChatOriginalDownload.Verify(image, new string('0',32)));
        byte[] html = Encoding.UTF8.GetBytes("<html>not an original</html>");
        Reject(() => WeChatOriginalDownload.Verify(html, Md5(html)));
        using (var handler = new Reply(_ => new(HttpStatusCode.NotFound)))
            Reject(() => WeChatOriginalDownload.Read(Url,id,default,handler));
        using (var handler = new Reply(_ => new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://example.org/not-wechat") } }))
        {
            Reject(() => WeChatOriginalDownload.Read(Url,id,default,handler));
            Require(handler.Calls == 1, "Followed an external redirect.");
        }
        using (var handler = new Reply(call => call == 1
            ? new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("/original",UriKind.Relative) } }
            : new(HttpStatusCode.OK) { Content = new ByteArrayContent(image) }))
            Require(WeChatOriginalDownload.Read(Url,id,default,handler).AsSpan().SequenceEqual(image), "Rejected an exact same-CDN redirect.");
        using (var stop = new CancellationTokenSource())
        using (var handler = new Reply(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(image) }))
        {
            stop.Cancel();
            try { WeChatOriginalDownload.Read(Url,id,stop.Token,handler); throw new InvalidOperationException("Ignored cancellation."); }
            catch (OperationCanceledException) { }
            Require(handler.Calls == 0, "Sent a cancelled download.");
        }
        string root = Directory.CreateDirectory(Path.Combine(output,"original-cdn")).FullName;
        using (var service = new WeChatStickerOperations(downloadOriginal: (_,_,_) => image))
        {
            var command = new LibraryCommand("wx_drag", WeChatFiles: [new(id, Bytes: "wxgf"u8.ToArray(), ResourceId:id, OriginalUrl:Url)]);
            var first = service.Run(root,command,null,default,null);
            var again = service.Run(root,command,null,default,null);
            Require(first is { Count:1, Failed:0, Error:null } && again is { Count:0, Skipped:1, Failed:0, Error:null }, "WXGF import did not use exact original CDN bytes.");
        }
        using (var service = new WeChatStickerOperations(downloadOriginal: (_,_,_) => image))
        {
            string wrong = Directory.CreateDirectory(Path.Combine(output,"original-cdn-wrong")).FullName;
            var result = service.Run(wrong,new("wx_drag", WeChatFiles:[new("wrong",Bytes:"wxgf"u8.ToArray(),ResourceId:new string('0',32),OriginalUrl:Url)]),null,default,null);
            Require(result is { Count:0, Failed:1 } && !Directory.Exists(Path.Combine(wrong,"images")), "Wrong CDN original was ingested.");
        }
        Console.WriteLine("Exact original CDN passed: MD5 and format verification, original before WXGF conversion, repeated static dedup, host/redirect restriction, cancellation, wrong-source rejection.");
    }

    internal static async Task Replay(string repo,string original,string wxgf,string sent,string output)
    {
        string root=Directory.CreateDirectory(Path.Combine(output,"cdn-return-"+Guid.NewGuid().ToString("N"))).FullName;
        string images=Directory.CreateDirectory(Path.Combine(root,"library","images")).FullName;
        string path=Path.Combine(images,"original.png"); File.Copy(original,path);
        byte[] before=File.ReadAllBytes(path), bytes=File.ReadAllBytes(sent);
        int downloads=0;
        using var service=new WeChatStickerOperations(downloadOriginal: (_,id,_) => { downloads++; return WeChatOriginalDownload.Verify(bytes,id); });
        var commands=new LibraryCommands(repo,Path.GetDirectoryName(images)!,service);
        try
        {
            for(int repeat=0;repeat<2;repeat++)
            {
                var result=await commands.Run(new("wx_drag",WeChatFiles:[new("actual",Bytes:File.ReadAllBytes(wxgf),ResourceId:Md5(bytes),OriginalUrl:Url)]),true);
                Require(result.Result is { Count:0,Skipped:1,Failed:0,Error:null } && result.Snapshot!.Images.Length==1 && File.ReadAllBytes(path).AsSpan().SequenceEqual(before), "Actual CDN/WXGF return was not an exact duplicate.");
            }
            Require(downloads==2 && service.KeyReads==0,"Replay used cache keys or skipped original download.");
        }
        finally { await commands.ReleaseWeChat(); }
        Console.WriteLine("Actual CDN/WXGF replay passed: added=0, skipped=1 twice; original PNG unchanged. "+root);
    }

    private sealed class Reply(Func<int,HttpResponseMessage> response) : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token) => Task.FromResult(response(++Calls));
    }
    private static string Md5(byte[] bytes) { using var md5=MD5.Create(); return BitConverter.ToString(md5.ComputeHash(bytes)).Replace("-","").ToLowerInvariant(); }
    private static void Reject(Action action) { try { action(); } catch(Exception error) when(error is IOException or InvalidDataException) { return; } throw new InvalidOperationException("Accepted an invalid CDN result."); }
    private static void Require(bool condition,string message) { if(!condition) throw new InvalidOperationException(message); }
}
