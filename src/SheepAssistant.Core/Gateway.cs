using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using static SheepAssistant.Core.Amf;

namespace SheepAssistant.Core;

public sealed class ReadFailure(string message) : Exception(message);
public sealed class GameLoginPending(string message) : InvalidOperationException(message);
public sealed class ForumSessionExpired(string message) : InvalidOperationException(message);
public record Reply(object? Data, DateTimeOffset Now);
public interface IGameSession : IDisposable
{
    Task<Reply> CallAsync(string method, Dictionary<string, object?>? args, CancellationToken stop);
}
public static class Data
{
    public static Dictionary<string, object?> Row(object? v) => v as Dictionary<string, object?> ?? throw new InvalidDataException("业务数据结构无效");
    public static object? Get(this Dictionary<string, object?> row, string key) => row.GetValueOrDefault(key);
    public static long Number(object? v)
    {
        if (v is string s && Regex.IsMatch(s, @"^\d+$") && long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var l) && l <= 9007199254740991) return l;
        if (v is double or int or long)
        {
            var n = Convert.ToDouble(v, CultureInfo.InvariantCulture);
            if (double.IsFinite(n) && n >= 0 && n <= 9007199254740991 && n == Math.Truncate(n)) return (long)n;
        }
        return -1;
    }
    public static string Id(object? v) => v is string s && s.Length is > 0 and <= 256 && s.Trim() == s ? s : v is not string && Number(v) >= 0 ? Number(v).ToString(CultureInfo.InvariantCulture) : "";
    public static string SafeName(object? v) => v is string s ? new string(s.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format).Take(32).ToArray()) : "";
    public static List<object?> Array(object? v) => v as List<object?> ?? throw new InvalidDataException("业务列表无效");
}
public sealed record GatewayConfig(Uri Base, string SessionName, string SessionValue, string Pf, string Publish, string Key)
{
    public static readonly Uri Game = new("https://tdsheep.tdsheepvillage.com/");
    public static GatewayConfig Parse(string html, bool? hasGameCookies = null)
    {
        if (html.Length > 2000000) throw new InvalidDataException("游戏启动页过大");
        var source = Regex.Replace(html, @"<!--[\s\S]*?-->", "").Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase).Replace(@"\/", "/");
        if (Regex.IsMatch(source, "尚未登[录陆]"))
            throw new GameLoginPending(hasGameCookies == false
                ? "论坛已登录，但没有适用于游戏站点的 Cookie。请稍后重连游戏。"
                : "游戏站点未识别登录状态，请稍后重连游戏。");
        if (!Regex.IsMatch(source, @"flashvars|TDSheepMain\.swf|\.addVariable\s*\(", RegexOptions.IgnoreCase))
            throw new InvalidDataException("游戏页面未包含启动参数，请通过浏览器登录查看游戏入口提示。");
        string Find(string name)
        {
            var found = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in Regex.Matches(source, """(?:^|[{\s,.(])["']?""" + name + """["']?\s*[:=,]\s*(["'])([^"'\r\n]{1,4096})\1""")) found.Add(m.Groups[2].Value);
            foreach (Match m in Regex.Matches(source, """[?&"']""" + name + """=([^&\s"'<>]{1,4096})""")) found.Add(Uri.UnescapeDataString(m.Groups[1].Value));
            if (found.Count == 0 && name == "gateway_key" && !source.Contains(name)) return "undefined";
            if (found.Count != 1) throw new InvalidDataException("启动页参数缺失或冲突：" + name);
            return found.Single();
        }
        var b = new Uri(Game, Find("base_url")); var sn = Find("session_name");
        if (b.Scheme != "https" || b.Host != Game.Host || !b.IsDefaultPort || b.UserInfo.Length != 0 || b.Query.Length != 0 || b.Fragment.Length != 0 ||
            !Regex.IsMatch(sn, @"^[A-Za-z0-9_-]+$") || sn == "pf") throw new InvalidDataException("游戏地址或会话参数无效");
        return new(b, sn, Find("session_value"), Find("pf"), Find("xc_publish"), Find("gateway_key"));
    }
    public Uri Address => new UriBuilder(Base) { Path = Base.AbsolutePath.TrimEnd('/') + "/gateway/", Query = Uri.EscapeDataString(SessionName) + "=" + Uri.EscapeDataString(SessionValue) + "&pf=" + Uri.EscapeDataString(Pf) }.Uri;
}
public sealed class RpcSession(GatewayConfig config, Func<byte[], string, int, CancellationToken, Task<byte[]>> send, int delayMs = 1000, IDisposable? owned = null) : IGameSession
{
    static readonly HashSet<string> Reads = ["sys.get_config", "user.get", "user.get_friends", "user.get_slaves", "user.get_camp"];
    // Loading a friend's map may credit the daily visit bonus. Never replay an ambiguous visit.
    static readonly HashSet<string> Writes = ["user.everyday_gift", "user.catch_slave", "user.visit_friend", "user.get_umap", "camp.help_create_mine",
        "camp.create_mine", "camp.drop_mine", "camp.harvest_mine", "umap.upgrade_building"];
    readonly SemaphoreSlim gate = new(1, 1);
    long seq;
    long? lastLookupStart;
    public async Task<Reply> CallAsync(string method, Dictionary<string, object?>? args, CancellationToken stop)
    {
        bool read = Reads.Contains(method) || (method == "user.get_umap" && args == null);
        if (!read && !Writes.Contains(method)) throw new InvalidOperationException("未知 RPC");
        if (method == "user.everyday_gift" && args is { Count: > 0 })
            throw new InvalidDataException("每日登录奖励仅限当前角色，无需参数");
        if (method == "camp.harvest_mine" && (args == null || args.Count != 2 || args.Get("isSteal") is not bool taken ||
            args.Get("stealNum") is not int count || count < 0 || (!taken && count != 0)))
            throw new InvalidDataException("矿山领取参数无效");
        if (method == "camp.drop_mine" && args is { Count: > 0 })
            throw new InvalidDataException("取消挖掘只适用于自己的矿山");
        if (method == "camp.create_mine" && (args == null || args.Count != 2 || args.Get("rate") is not ("1" or "2" or "3") ||
            args.Get("slave_ids") is not string[] miners || miners.Length is < 1 or > 3 ||
            miners.Any(id => Data.Id(id).Length == 0) || miners.Distinct(StringComparer.Ordinal).Count() != miners.Length))
            throw new InvalidDataException("挖掘时间或苦工名单无效");
        if (method == "umap.upgrade_building" && (args == null || args.Count != 3 || Data.Id(args.Get("place")).Length == 0 ||
            args.Get("rise_lev") is not int or < 1 or > 10000 || args.Get("slave_ids") is not string[] team || team.Length is < 1 or > 3 ||
            team.Any(string.IsNullOrWhiteSpace) || team.Distinct(StringComparer.Ordinal).Count() != team.Length))
            throw new InvalidDataException("升级目标或苦工组合无效，未派工");
        await gate.WaitAsync(stop);
        try
        {
            // Count network time toward the interval only between successful, serial friend lookups.
            bool lookup = method is "user.get" or "user.get_camp" && args?.ContainsKey("uid") == true;
            if (seq > 0)
            {
                var wait = lookup && lastLookupStart is long start
                    ? Math.Max(0, delayMs - (Environment.TickCount64 - start)) : delayMs;
                if (wait > 0) await Task.Delay((int)wait, stop);
            }
            stop.ThrowIfCancellationRequested();
            var id = "/" + (++seq).ToString(CultureInfo.InvariantCulture);
            var action = "a" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + RandomNumberGenerator.GetInt32(1000000000);
            var p = new Dictionary<string, object?>(args ?? Obj()) { ["pf"] = config.Pf, ["actionID"] = action, ["xc_publish"] = config.Publish };
            var packet = Packet("http_api", id, new object?[] { Obj(("params", p), ("method", method), ("gateway_key", config.Key), ("json", "false")) });
            for (int attempt = 1; ; attempt++)
            {
                stop.ThrowIfCancellationRequested();
                try
                {
                    // Once a mutation is dispatched, let its receipt finish even when stop is requested.
                    lastLookupStart = null;
                    long sentAt = Environment.TickCount64;
                    var bytes = await send(packet, method, attempt, read ? stop : CancellationToken.None);
                    var r = Unpack(bytes); var row = Data.Row(r.Value); var rp = Data.Row(row.Get("params"));
                    if (r.Target != id + "/onResult" || !Equals(row.Get("method"), method) || !Equals(rp.Get("actionID"), action))
                        throw new InvalidDataException("回执与请求不匹配");
                    foreach (var k in new[] { "uid", "fid", "slave_id" })
                        if (p.ContainsKey(k) && (rp.ContainsKey(k) || k == "fid" || method is "user.get_umap" or "user.get_camp") &&
                            Data.Id(rp.Get(k)) != Data.Id(p[k])) throw new InvalidDataException("回执目标不匹配");
                    if (method == "camp.harvest_mine" && (!Equals(p["isSteal"], rp.Get("isSteal")) ||
                        Data.Number(p["stealNum"]) != Data.Number(rp.Get("stealNum"))))
                        throw new InvalidDataException("矿山领取回执与请求不符");
                    if (method == "umap.upgrade_building" &&
                        (!Equals(p.Get("place"), rp.Get("place")) || Data.Number(rp.Get("rise_lev")) != Data.Number(p.Get("rise_lev")) ||
                         p.Get("slave_ids") is not string[] workers || !Data.Array(rp.Get("slave_ids")).Select(Data.Id).SequenceEqual(workers)))
                        throw new InvalidDataException("升级回执与派工目标不匹配");
                    var code = Data.Number(row.Get("return_code"));
                    if (method == "user.get_umap" && code == 504) throw new ReadFailure("地图返回 504");
                    if (code != 0 || row.Get("server_now") is not DateTimeOffset now || row.Get("data") is null or false)
                        throw new InvalidDataException("服务返回无效回执");
                    if (lookup) lastLookupStart = sentAt;
                    return new(row.Get("data"), now);
                }
                catch (ReadFailure) when (read && attempt == 1) { await Task.Delay(delayMs, stop); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested && read) { throw; }
                catch (Exception) when (!read) { throw new InvalidOperationException(method + " 写入回执异常，请核对游戏状态，未自动重试"); }
            }
        }
        finally { gate.Release(); }
    }
    public void Dispose() { owned?.Dispose(); gate.Dispose(); }
}
public enum LoginMethod { Username, Email }

public static class LoginFields
{
    // Older profiles did not store a login method.
    public static LoginMethod Infer(string value) => value.Contains('@') ? LoginMethod.Email : LoginMethod.Username;
    public static string Field(this LoginMethod method) => method switch
    {
        LoginMethod.Username => "username",
        LoginMethod.Email => "email",
        _ => throw new InvalidDataException("未知登录方式")
    };
}

public sealed class ForumLogin : IDisposable
{
    static readonly Uri Origin = new("https://www.tdsheepvillage.com/");
    static readonly Uri Home = new(Origin, "forum.php");
    static readonly Uri Login = new(Origin, "member.php?mod=logging&action=login");
    readonly HttpClient client;
    readonly CookieContainer jar;
    public ForumLogin(CookieContainer? cookies = null, HttpMessageHandler? testTransport = null)
    {
        jar = cookies ?? new CookieContainer(300, 100, 8192);
        client = new HttpClient(testTransport ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true, CookieContainer = jar, AutomaticDecompression = DecompressionMethods.All }) { Timeout = Timeout.InfiniteTimeSpan };
    }
    string hash = "", challenge = "", cookieTime = "";
    Uri? action;
    bool submitted, handedOff;
    static string Match(string s, string pattern) => Regex.Match(s, pattern, RegexOptions.IgnoreCase).Groups[1].Value;
    static string Field(string s, string name) => Regex.Matches(s, @"<input\b[^>]*>", RegexOptions.IgnoreCase).Select(m => m.Value).Where(v => v.Contains("name=\"" + name + "\"")).Select(v => Match(v, "value=\"([^\"]*)\"")).FirstOrDefault() ?? "";
    static string Query(Uri u, string key) => u.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).Where(p => p.Length == 2 && Uri.UnescapeDataString(p[0]) == key).Select(p => Uri.UnescapeDataString(p[1])).FirstOrDefault() ?? "";
    static Uri Site(string path, string expected)
    {
        var u = new Uri(Origin, WebUtility.HtmlDecode(path));
        if (u.Scheme != "https" || u.Host != Origin.Host || !u.IsDefaultPort || u.UserInfo.Length != 0 || u.AbsolutePath != expected)
            throw new InvalidDataException("论坛登录表单不受支持");
        return u;
    }
    async Task<(int Status, byte[] Bytes, string Media)> Request(HttpRequestMessage req, int timeout, int limit, CancellationToken stop)
    {
        using (req)
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            cts.CancelAfter(TimeSpan.FromMilliseconds(timeout));
            try
            {
                using var r = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                if (r.Content.Headers.ContentLength > limit) throw new InvalidDataException("响应过大");
                await using var stream = await r.Content.ReadAsStreamAsync(cts.Token);
                using var buffer = new MemoryStream(); byte[] chunk = new byte[8192]; int n;
                while ((n = await stream.ReadAsync(chunk, cts.Token)) != 0)
                {
                    if (buffer.Length + n > limit) throw new InvalidDataException("响应过大");
                    buffer.Write(chunk, 0, n);
                }
                return ((int)r.StatusCode, buffer.ToArray(), r.Content.Headers.ContentType?.MediaType ?? "");
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new ReadFailure("读取超时"); }
            catch (HttpRequestException ex)
            {
                throw new ReadFailure(ex.HttpRequestError switch
                {
                    HttpRequestError.NameResolutionError => "域名解析失败",
                    HttpRequestError.SecureConnectionError => "无法建立安全连接",
                    HttpRequestError.ConnectionError => "连接中断或无法连接",
                    _ => "网络连接失败"
                });
            }
            catch (IOException) { throw new ReadFailure("网络读取失败"); }
        }
    }
    async Task<string> Page(Uri u, CancellationToken stop)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, u);
        req.Headers.Referrer = u == GatewayConfig.Game ? Origin : Login;
        var stage = u == GatewayConfig.Game ? "游戏启动页" : u == Home ? "论坛登录状态" : "论坛登录页";
        try
        {
            var r = await Request(req, 20000, 2000000, stop);
            if (r.Status is 408 or 502 or 503 or 504) throw new ReadFailure("HTTP " + r.Status);
            if (r.Status != 200) throw new InvalidDataException("无法读取" + stage + " HTTP " + r.Status);
            return System.Text.Encoding.UTF8.GetString(r.Bytes);
        }
        catch (ReadFailure e) { throw new ReadFailure($"读取{stage}失败（{e.Message}）"); }
    }
    public async Task<byte[]> PrepareAsync(CancellationToken stop)
    {
        action = null; submitted = false;
        var page = await Page(Login, stop);
        var form = Match(page, "(<form\\b[^>]*\\bname=\"login\"[^>]*>[\\s\\S]*?</form>)");
        var path = Match(form, "action=\"([^\"]+)\"");
        hash = Field(form, "formhash"); challenge = Match(form, @"updateseccode\('(\w+)'");
        cookieTime = Field(form, "cookietime");
        if (path.Length == 0 || !Regex.IsMatch(hash, @"^\w{4,64}$") || !form.Contains("name=\"password\"") || !form.Contains("name=\"username\"") ||
            (Regex.IsMatch(form, "secqaa_|seccode_", RegexOptions.IgnoreCase) && challenge.Length == 0)) throw new InvalidDataException("论坛表单改变或需要额外验证");
        var url = Site(path, "/member.php");
        if (Query(url, "mod") != "logging" || Query(url, "action") != "login" || Query(url, "loginsubmit") != "yes" || !Regex.IsMatch(Query(url, "loginhash"), @"^\w{1,64}$"))
            throw new InvalidDataException("论坛表单地址无效");
        // Discuz ajaxpost appends this flag before submitting the login form.
        if (form.Contains("ajaxpost(", StringComparison.OrdinalIgnoreCase) && Query(url, "inajax").Length == 0)
            url = new UriBuilder(url) { Query = url.Query.TrimStart('?') + "&inajax=1" }.Uri;
        if (challenge.Length == 0) { action = url; return []; }
        var js = await Page(new Uri(Origin, "misc.php?mod=seccode&action=update&idhash=" + challenge + "&" + RandomNumberGenerator.GetInt32(int.MaxValue) + "&modid=member::logging"), stop);
        var src = Match(js, "<img\\b[^>]*\\bsrc=\"([^\"]+)\"");
        if (src.Length == 0 || Field(js, "seccodehash") != challenge || Field(js, "seccodemodid") != "member::logging") throw new InvalidDataException("验证码表单无效");
        var image = Site(src, "/misc.php");
        if (Query(image, "mod") != "seccode" || Query(image, "idhash") != challenge) throw new InvalidDataException("验证码地址无效");
        using var req = new HttpRequestMessage(HttpMethod.Get, image); req.Headers.Referrer = Login;
        var r = await Request(req, 20000, 256 * 1024, stop);
        if (r.Status != 200 || r.Bytes.Length == 0 || !Regex.IsMatch(r.Media, @"^image/(gif|png|jpeg|bmp)$", RegexOptions.IgnoreCase)) throw new InvalidDataException("验证码图片无效");
        action = url; return r.Bytes;
    }
    public async Task<IGameSession> LoginAsync(string user, string password, string code, CancellationToken stop, LoginMethod? method = null, bool remember = false)
    {
        if (action is null || submitted || string.IsNullOrWhiteSpace(user) || password.Length == 0 || (challenge.Length != 0 && string.IsNullOrWhiteSpace(code)))
            throw new InvalidOperationException("请先刷新登录表单并填写登录信息");
        submitted = true;
        var form = new Dictionary<string, string> { ["formhash"] = hash, ["referer"] = Home.AbsoluteUri, ["loginfield"] = (method ?? LoginFields.Infer(user)).Field(), ["username"] = user.Trim(), ["password"] = password, ["questionid"] = "0", ["answer"] = "", ["loginsubmit"] = "true" };
        if (remember && int.TryParse(cookieTime, out var seconds) && seconds is > 0 and <= 2592000)
            form["cookietime"] = cookieTime;
        if (challenge.Length != 0) { form["seccodehash"] = challenge; form["seccodemodid"] = "member::logging"; form["seccodeverify"] = code.Trim(); }
        using var req = new HttpRequestMessage(HttpMethod.Post, action) { Content = new FormUrlEncodedContent(form) };
        req.Headers.Referrer = Login; req.Headers.TryAddWithoutValidation("Origin", Origin.GetLeftPart(UriPartial.Authority));
        var post = await Request(req, 20000, 2000000, stop);
        if (post.Status is not (200 or 302 or 303)) throw new InvalidDataException("论坛未接受登录请求");
        return await ResumeAsync(stop);
    }
    public async Task<IGameSession> ResumeAsync(CancellationToken stop)
    {
        if (handedOff) throw new InvalidOperationException("当前登录会话已使用");
        var html = await Page(Home, stop);
        if (!Regex.IsMatch(html, "<a\\b[^>]*href=[\"'][^\"']*action=logout", RegexOptions.IgnoreCase)) throw new ForumSessionExpired("论坛未确认登录，请检查登录状态；安全提问可使用浏览器登录");
        bool hasGameCookies = jar.GetCookies(GatewayConfig.Game).Count != 0;
        var gateway = GatewayConfig.Parse(await Page(GatewayConfig.Game, stop), hasGameCookies);
        var session = new RpcSession(gateway, async (bytes, method, attempt, ct) =>
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, gateway.Address) { Content = new ByteArrayContent(bytes) };
            message.Content.Headers.ContentType = new("application/x-amf"); message.Headers.Referrer = GatewayConfig.Game;
            var response = await Request(message, method == "user.get_friends" && attempt == 2 ? 45000 : 30000, Limit, ct);
            if (response.Status is 408 or 502 or 503 or 504) throw new ReadFailure("网关 HTTP " + response.Status);
            if (response.Status != 200) throw new InvalidDataException("网关 HTTP " + response.Status);
            return response.Bytes;
        }, owned: client);
        handedOff = true; return session;
    }
    public void Dispose() { if (!handedOff) client.Dispose(); }
}
