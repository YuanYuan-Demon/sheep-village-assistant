using System.Net;
using System.Net.Http;
using System.Text;
using SheepAssistant.Core;

static class ForumRegression
{
    const string Form = """
<form name="login" action="member.php?mod=logging&amp;action=login&amp;loginsubmit=yes&amp;loginhash=Mock">
<input name="formhash" value="hash1234"><input name="username"><input name="password"><input name="cookietime" value="2592000"><script>updateseccode('TEST')</script></form>
""";
    const string Game = """
flashvars = { base_url: "https://tdsheep.tdsheepvillage.com/", session_name: "sid", session_value: "fake", pf: "web", xc_publish: "cn_cn" };
""";
    static void Check(bool ok,string message) { if (!ok) throw new Exception(message); }
    static async Task Reject(Func<Task> run, string? expected = null)
    {
        try { await run(); } catch (Exception e) when (e is InvalidDataException or InvalidOperationException or ReadFailure)
        {
            Check(expected == null || e.Message.Contains(expected), "unexpected login failure: " + e.Message);
            return;
        }
        throw new Exception("expected failure");
    }
    public static async Task RunAsync()
    {
        foreach (var bad in new[] { Form.Replace("member.php","https://example.org/member.php"), Form.Replace("hash1234",""), Form.Replace("loginhash","unknown") })
        {
            using var mock = new Mock(bad); using var login = new ForumLogin(testTransport:mock);
            await Reject(() => login.PrepareAsync(default)); Check(mock.Posts == 0,"unsafe form must not submit");
        }
        using (var mock = new Mock())
        using (var login = new ForumLogin(testTransport:mock))
        {
            Check((await login.PrepareAsync(default)).SequenceEqual(new byte[] {1,2,3}),"captcha bytes");
            using var session = await login.LoginAsync("用户名","mock&=+","ABcd",default);
            Check(mock.Posts == 1 && mock.Paths.SequenceEqual(new[] {"/member.php","/misc.php","/misc.php","/member.php","/forum.php","/"}),"forum login sequence");
            await Reject(() => login.LoginAsync("用户名","mock&=+","ABcd",default));
            Check(mock.Posts == 1,"one password submission");
        }
        foreach (var method in new[] { LoginMethod.Username, LoginMethod.Email })
        {
            const string user = "test@example.invalid";
            using var mock = new Mock(user:user, field:method == LoginMethod.Email ? "email" : "username", remember:true);
            using var login = new ForumLogin(testTransport:mock);
            await login.PrepareAsync(default);
            using var session = await login.LoginAsync(user,"mock&=+","ABcd",default,method,remember:true);
            Check(mock.Posts == 1, "explicit login method");
        }
        foreach (var disconnected in new[] {true,false})
        {
            using var mock = new Mock(loggedIn:false, disconnect:disconnected);
            using var login = new ForumLogin(testTransport:mock);
            await login.PrepareAsync(default);
            await Reject(() => login.LoginAsync("用户名","mock&=+","ABcd",default));
            Check(mock.Posts == 1 && !mock.Paths.Contains("/"),"failed login cannot reach game");
        }
        var ajax = Form.Replace("<form ", """<form onsubmit="ajaxpost('loginform');return false;" """);
        foreach (var form in new[] { ajax, ajax.Replace("loginhash=Mock", "loginhash=Mock&amp;inajax=1") })
        {
            using var mock = new Mock(form);
            using var login = new ForumLogin(testTransport:mock);
            await login.PrepareAsync(default);
            using var session = await login.LoginAsync("用户名","mock&=+","ABcd",default);
            Check(mock.Posts == 1 && mock.PostQuery.EndsWith("&loginhash=Mock&inajax=1"),"Discuz AJAX submission");
        }
        const string guest = "<center>您尚未登陆，请前往论坛登陆</center><!-- flashvars -->";
        foreach (var (game, shared, message) in new[] {
            (guest, false, "没有适用于游戏站点的 Cookie"),
            (guest, true, "游戏站点未识别登录状态"),
            ("<html>维护中</html>", true, "游戏页面未包含启动参数")
        })
        {
            var cookies = new CookieContainer();
            cookies.Add(new Cookie("mock","private","/",shared ? ".tdsheepvillage.com" : BrowserCookies.Forum.Host));
            using var mock = new Mock(game:game);
            using var login = new ForumLogin(cookies,mock);
            await login.PrepareAsync(default);
            await Reject(() => login.LoginAsync("用户名","mock&=+","ABcd",default), message);
            Check(mock.Posts == 1 && mock.Paths.Last() == "/", "failed game launch must not retry login");
        }
        using (var mock = new Mock())
        using (var login = new ForumLogin(testTransport:mock))
        using (var session = await login.ResumeAsync(default))
        {
            Check(mock.Posts == 0 && mock.Paths.SequenceEqual(new[] {"/forum.php","/"}),"browser resume no credential post");
        }
        using (var mock = new Mock(loggedIn:false))
        using (var login = new ForumLogin(testTransport:mock))
        {
            await Reject(() => login.ResumeAsync(default));
            Check(mock.Paths.SequenceEqual(new[] {"/forum.php"}),"unverified browser session blocked");
        }
        int submits = 0, reads = 0, entries = 0;
        var page = new ForumBrowser((script, _) =>
        {
            if (script.Contains("toDataURL")) return Task.FromResult("\"AQID\"");
            if (!script.Contains("requestSubmit")) return Task.FromResult("\"ok\"");
            submits++;
            Check(script.Contains(ForumBrowser.LoginPage) && script.Contains("url.origin !== location.origin") &&
                script.Contains("\"field\":\"email\"") && !script.Contains("</script>"), "browser destination and quoted fields");
            return Task.FromResult("true");
        });
        Check((await page.ReadChallengeAsync(default)).SequenceEqual(new byte[] { 1, 2, 3 }), "browser challenge from current page");
        await page.SubmitAsync("mock@example.invalid", "mock\"</script>", "ABcd", LoginMethod.Email, true, default);
        var sync = await ForumBrowser.WaitForGameAsync(async ct =>
        {
            var jar = new CookieContainer();
            jar.Add(BrowserCookies.Forum, new Cookie("mock", "forum", "/"));
            if (++reads == 3) jar.Add(GatewayConfig.Game, new Cookie("mock", "game", "/"));
            using var mock = new Mock(game: jar.GetCookies(GatewayConfig.Game).Count == 0 ? guest : Game);
            using var login = new ForumLogin(jar, mock);
            try { return (await login.ResumeAsync(ct), jar); }
            finally { Check(mock.Posts == 0, "browser reconnect never repeats form submission"); }
        }, default, openGame: () => entries++);
        using (sync.Session)
            Check(submits == 1 && entries == 1 && reads == 3 && sync.Cookies.GetCookies(GatewayConfig.Game)["mock"]?.Value == "game",
                "one browser entry and fresh snapshot after delayed game sync");
        await Reject(() => ForumBrowser.WaitForGameAsync(_ => throw new ForumSessionExpired("expired"), default,
            openGame: () => entries++), "expired");
        Check(entries == 1, "expired forum never opens game");

        using var stop = new CancellationTokenSource();
        reads = 0;
        try
        {
            await ForumBrowser.WaitForGameAsync(_ => { reads++; throw new GameLoginPending("mock"); },
                stop.Token, _ => stop.Cancel());
            throw new Exception("browser cancellation ignored");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { Check(reads == 1, "cancel browser retry"); }

        reads = 0;
        await Reject(() => ForumBrowser.WaitForGameAsync(_ =>
        {
            if (++reads == 1) throw new ReadFailure("temporary read failure");
            throw new InvalidDataException("unverified session");
        }, default), "unverified session");
        Check(reads == 2, "retry only transient browser failures");
    }
    sealed class Mock(string form = Form,bool loggedIn = true,bool disconnect = false,string game = Game,
        string user = "用户名", string field = "username", bool remember = false) : HttpMessageHandler
    {
        public int Posts { get; private set; }
        public string PostQuery { get; private set; } = "";
        public List<string> Paths { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
        {
            var url = request.RequestUri!; Paths.Add(url.AbsolutePath);
            Check(BrowserCookies.IsAllowedPage(url),"request origin");
            if (request.Method == HttpMethod.Post)
            {
                Posts++;
                PostQuery = url.Query;
                Check(url.Host == BrowserCookies.Forum.Host && url.AbsolutePath == "/member.php","credential destination");
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                var values = body.Split('&').Select(x => x.Split('=',2)).ToDictionary(x => WebUtility.UrlDecode(x[0]), x => WebUtility.UrlDecode(x[1]));
                Check(values["username"] == user && values["loginfield"] == field && values["password"] == "mock&=+" && values["seccodeverify"] == "ABcd" && values["formhash"] == "hash1234","form encoding");
                Check(remember ? values["cookietime"] == "2592000" : !values.ContainsKey("cookietime"),"remember login opt-in");
                if (disconnect) throw new HttpRequestException("fake network failure");
                return Text("");
            }
            if (url.AbsolutePath == "/member.php") return Text(form);
            if (url.AbsolutePath == "/forum.php") return Text(loggedIn ? """<a href="member.php?mod=logging&amp;action=logout">退出</a>""" : "未登录");
            if (url.AbsolutePath == "/misc.php")
            {
                if (url.Query.Contains("action=update")) return Text("""<input name="seccodehash" value="TEST"><input name="seccodemodid" value="member::logging"><img src="misc.php?mod=seccode&amp;idhash=TEST">""");
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1,2,3]) };
                response.Content.Headers.ContentType = new("image/png"); return response;
            }
            if (url.Host == GatewayConfig.Game.Host && url.AbsolutePath == "/")
            {
                Check(request.Headers.Referrer == new Uri("https://www.tdsheepvillage.com/"), "game entry referrer");
                return Text(game);
            }
            throw new Exception("unexpected fake request");
        }
        static HttpResponseMessage Text(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text,Encoding.UTF8,"text/html") };
    }
}
