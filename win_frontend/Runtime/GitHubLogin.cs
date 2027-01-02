using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace SuzuEmojy.Windows;

internal sealed record GitHubLogin(string Login, long UserId, long RepoId, string AccessToken,
    string RefreshToken, long Expires, long RefreshExpires)
{
    public override string ToString() => Login;
}

internal sealed class GitHubSignIn(HttpClient http)
{
    internal const string Name = "SuzuEmojy-Library";
    internal const string Device = "https://github.com/login/device";
    internal const string Create = "https://github.com/new?owner=@me&name=" + Name + "&visibility=private";
    private const string Install = "https://github.com/apps/suzuemojy-sync/installations/new";
    private const string ClientId = "Iv23lit7FQN1OzetxHHW";
    private const long AppId = 6496441;
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    internal sealed class LoginRequired() : Exception("登录已过期，请重新登录。") { }
    internal sealed class PermissionRequired(long id) : IOException("请在 GitHub 安装设置中授权读写 SuzuEmojy-Library。")
    {
        internal string Settings => $"https://github.com/settings/installations/{id}";
    }

    private async Task<JsonNode?> Request(HttpRequestMessage request, CancellationToken token, HttpStatusCode? missing = null)
    {
        using (request)
        {
            request.Headers.UserAgent.ParseAdd("SuzuEmojy-Windows");
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await http.SendAsync(request, token);
            if (response.StatusCode == missing) return null;
            if (response.StatusCode == HttpStatusCode.Unauthorized) throw new LoginRequired();
            if (!response.IsSuccessStatusCode)
                throw new IOException($"GitHub 请求失败（HTTP {(int)response.StatusCode}）。");
            return JsonNode.Parse(await response.Content.ReadAsStringAsync());
        }
    }

    private Task<JsonNode?> Api(string path, string access, CancellationToken token, HttpStatusCode? missing = null, string? body = null)
    {
        var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, "https://api.github.com/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return Request(request, token, missing);
    }

    private async Task<JsonNode> OAuth(string path, string fields, CancellationToken token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "https://github.com/login/" + path)
        {
            Content = new StringContent("client_id=" + ClientId + fields, Encoding.UTF8, "application/x-www-form-urlencoded")
        };
        return (await Request(request, token))!;
    }

    private static GitHubLogin Credentials(JsonNode result, GitHubLogin? saved) =>
        new(saved?.Login ?? "", saved?.UserId ?? 0, saved?.RepoId ?? 0,
            result["access_token"]!.GetValue<string>(), result["refresh_token"]!.GetValue<string>(),
            Now + (long)result["expires_in"]!, Now + (long)result["refresh_token_expires_in"]!);

    private async Task<GitHubLogin> Login(GitHubLogin? saved, Action<string> prompt, CancellationToken token)
    {
        var auth = await OAuth("device/code", "", token);
        prompt(auth["user_code"]!.GetValue<string>());
        var expires = Now + (long)auth["expires_in"]!;
        var delay = (int)auth["interval"]!;
        while (Now + delay < expires)
        {
            await Task.Delay(TimeSpan.FromSeconds(delay), token);
            JsonNode reply;
            try
            {
                reply = await OAuth("oauth/access_token", "&grant_type=urn:ietf:params:oauth:grant-type:device_code&device_code=" +
                    Uri.EscapeDataString(auth["device_code"]!.GetValue<string>()), token);
            }
            catch (HttpRequestException) { continue; }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { continue; }
            switch ((string?)reply["error"])
            {
                case null: return Credentials(reply, saved);
                case "slow_down": delay += 5; break;
                case "authorization_pending": break;
                case "access_denied": throw new IOException("已取消登录。");
                default: throw new IOException("登录码已失效，请重试。");
            }
        }
        throw new IOException("登录码已失效，请重试。");
    }

    internal async Task<GitHubLogin> Connect(GitHubLogin? saved, Action<string> prompt, Action<string, string> install,
        Action<GitHubLogin> persist, CancellationToken token, bool interactive = true)
    {
        if (!interactive)
        {
            if (saved == null || saved.RepoId == 0) throw new LoginRequired();
            install = (_, _) => throw new LoginRequired();
        }
        if (saved is not null)
        {
            if (saved.Expires > Now + 60)
            {
                try { return await Bind(saved, install, token); }
                catch (LoginRequired) { }
            }
            if (saved.RefreshExpires > Now)
            {
                var result = await OAuth("oauth/access_token", "&grant_type=refresh_token&refresh_token=" +
                    Uri.EscapeDataString(saved.RefreshToken), token);
                if (result["access_token"] is not null)
                {
                    var renewed = Credentials(result, saved);
                    // The old refresh token is invalid even if the next request fails.
                    persist(renewed);
                    return await Bind(renewed, install, token);
                }
                if ((string?)result["error"] is not ("bad_refresh_token" or "invalid_grant" or "expired_token"))
                    throw new IOException("暂时无法续期，请稍后重试。");
            }
        }
        if (!interactive) throw new LoginRequired();
        var login = await Bind(await Login(saved, prompt, token), install, token);
        persist(login);
        return login;
    }

    private async Task<JsonNode?> Installation(GitHubLogin login, CancellationToken token)
    {
        for (int page = 1; ; page++)
        {
            var data = (await Api($"user/installations?per_page=100&page={page}", login.AccessToken, token))!;
            foreach (var app in data["installations"]!.AsArray())
                if ((long)app!["app_id"]! == AppId && (long)app["account"]!["id"]! == login.UserId) return app;
            if (page * 100 >= (int)data["total_count"]!) return null;
        }
    }

    private async Task<GitHubLogin> Bind(GitHubLogin login, Action<string, string> install, CancellationToken token)
    {
        var access = login.AccessToken;
        var user = (await Api("user", access, token))!;
        long userId = (long)user["id"]!;
        if (login.UserId != 0 && login.UserId != userId) throw new IOException("登录账号与原图库不符。");
        login = login with { Login = user["login"]!.GetValue<string>(), UserId = userId };
        var app = await Installation(login, token);
        if (app is null)
        {
            install($"{Install}/permissions?target_id={userId}&target_type=User", login.Login);
            var until = Now + 300;
            while (app is null && Now < until)
            {
                await Task.Delay(3000, token);
                app = await Installation(login, token);
            }
            if (app is null) throw new IOException("未检测到安装，请确认 GitHub 账号后重试。");
        }

        long installationId = (long)app["id"]!;
        if ((string?)app["permissions"]?["contents"] != "write") throw new PermissionRequired(installationId);
        string fullName = login.Login + "/" + Name;
        string path = "repos/" + fullName;
        var repo = await Api(path, access, token, HttpStatusCode.NotFound);
        if (repo is null && login.RepoId == 0 && (string?)app["permissions"]?["repository_creation"] == "write")
        {
            await Api("user/repos", access, token, (HttpStatusCode)422,
                JsonSerializer.Serialize(new { name = Name, @private = true, auto_init = false }));
            repo = await Api(path, access, token, HttpStatusCode.NotFound);
        }
        if (repo is null) throw new PermissionRequired(installationId);
        long repoId = (long)repo["id"]!;
        if (login.RepoId != 0 && repoId != login.RepoId) throw new IOException("原图库仓库已被替换。");
        if ((string?)repo["full_name"] != fullName || (long)repo["owner"]!["id"]! != userId ||
            !(bool)repo["private"]! || (bool)repo["archived"]! || (bool?)repo["permissions"]?["push"] != true)
            throw new IOException("同名仓库不是当前账号可写的私有图库。");
        return login with { RepoId = repoId };
    }
}
