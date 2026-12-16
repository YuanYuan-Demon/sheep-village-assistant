using System.Net;
using System.Net.Http;
using System.Text;
using SheepAssistant.Core;

static class ForumRegression
{
    const string Form = """
<form name="login" action="member.php?mod=logging&amp;action=login&amp;loginsubmit=yes&amp;loginhash=Mock">
<input name="formhash" value="hash1234"><input name="username"><input name="password"><script>updateseccode('TEST')</script></form>
""";
    const string Game = """
flashvars = { base_url: "https://tdsheep.tdsheepvillage.com/", session_name: "sid", session_value: "fake", pf: "web", xc_publish: "cn_cn" };
""";
    static void Check(bool ok,string message) { if (!ok) throw new Exception(message); }
    static async Task Reject(Func<Task> run)
    {
        try { await run(); } catch (Exception e) when (e is InvalidDataException or InvalidOperationException or ReadFailure) { return; }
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
        foreach (var disconnected in new[] {true,false})
        {
            using var mock = new Mock(loggedIn:false, disconnect:disconnected);
            using var login = new ForumLogin(testTransport:mock);
            await login.PrepareAsync(default);
            await Reject(() => login.LoginAsync("用户名","mock&=+","ABcd",default));
            Check(mock.Posts == 1 && !mock.Paths.Contains("/"),"failed login cannot reach game");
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
    }
    sealed class Mock(string form = Form,bool loggedIn = true,bool disconnect = false) : HttpMessageHandler
    {
        public int Posts { get; private set; }
        public List<string> Paths { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
        {
            var url = request.RequestUri!; Paths.Add(url.AbsolutePath);
            Check(BrowserCookies.IsAllowedPage(url),"request origin");
            if (request.Method == HttpMethod.Post)
            {
                Posts++;
                Check(url.Host == BrowserCookies.Forum.Host && url.AbsolutePath == "/member.php","credential destination");
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                var values = body.Split('&').Select(x => x.Split('=',2)).ToDictionary(x => WebUtility.UrlDecode(x[0]), x => WebUtility.UrlDecode(x[1]));
                Check(values["username"] == "用户名" && values["password"] == "mock&=+" && values["seccodeverify"] == "ABcd" && values["formhash"] == "hash1234","form encoding");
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
            if (url.Host == GatewayConfig.Game.Host && url.AbsolutePath == "/") return Text(Game);
            throw new Exception("unexpected fake request");
        }
        static HttpResponseMessage Text(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text,Encoding.UTF8,"text/html") };
    }
}
