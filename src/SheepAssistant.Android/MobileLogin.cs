using System.Net;
using Android.App;
using Android.Views;
using Android.Webkit;
using Android.Widget;
using SheepAssistant.Client;
using SheepAssistant.Core;
using CookieManager = Android.Webkit.CookieManager;
using WebView = Android.Webkit.WebView;

namespace SheepAssistant.Mobile;

// Only the two explicit sign-in actions use WebView. Queue workers never share its cookie store.
internal sealed class MobileLogin : LoginBackend
{
    sealed class Cleared(TaskCompletionSource source) : Java.Lang.Object, IValueCallback
    {
        public void OnReceiveValue(Java.Lang.Object? value) => source.TrySetResult();
    }
    sealed class ScriptResult(TaskCompletionSource<string> source) : Java.Lang.Object, IValueCallback
    {
        public void OnReceiveValue(Java.Lang.Object? value) => source.TrySetResult(value?.ToString() ?? "null");
    }
    static async Task<string> EvaluateAsync(WebView web, string script, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        web.EvaluateJavascript(script, new ScriptResult(done));
        return await done.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }
    sealed class SiteOnly : WebViewClient
    {
        static bool Allowed(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && BrowserCookies.IsAllowedPage(uri);
        public override bool ShouldOverrideUrlLoading(WebView? view, IWebResourceRequest? request) => !Allowed(request?.Url?.ToString());
        public override WebResourceResponse? ShouldInterceptRequest(WebView? view, IWebResourceRequest? request) =>
            Allowed(request?.Url?.ToString()) ? null : new WebResourceResponse("text/plain", "UTF-8", new MemoryStream());
    }
    static async Task ClearAsync(CookieManager manager)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var callback = new Cleared(done);
        manager.RemoveAllCookies(callback);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        manager.Flush();
        WebStorage.Instance?.DeleteAllData();
    }
    static CookieContainer Snapshot(CookieManager manager)
    {
        var jar = new CookieContainer(300, 100, 8192);
        // Ask for each root separately. Avoid granting a cookie to sibling hosts.
        foreach (var origin in new[] { BrowserCookies.Forum, GatewayConfig.Game })
        {
            var root = new Uri(origin, "/");
            var header = manager.GetCookie(root.AbsoluteUri) ?? "";
            foreach (string pair in header.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = pair.IndexOf('=');
                if (equals > 0) jar.Add(root, new Cookie(pair[..equals], pair[(equals + 1)..], "/") { Secure = true, HttpOnly = true });
            }
        }
        return jar;
    }
    static WebView CreateBrowser(Activity activity, CookieManager manager)
    {
        var web = new WebView(activity) { ImportantForAutofill = ImportantForAutofill.NoExcludeDescendants };
        manager.SetAcceptThirdPartyCookies(web, false);
        // Discuz serves a different form and no game navigation in its mobile template.
        web.Settings.UserAgentString = "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36";
        web.Settings.JavaScriptEnabled = true;
        web.Settings.AllowFileAccess = false; web.Settings.AllowContentAccess = false;
        web.Settings.MixedContentMode = MixedContentHandling.NeverAllow;
        web.Settings.CacheMode = CacheModes.NoCache;
        web.Settings.SetSupportMultipleWindows(false);
        web.Settings.UseWideViewPort = true;
        web.Settings.LoadWithOverviewMode = true;
        web.Settings.BuiltInZoomControls = true;
        web.Settings.DisplayZoomControls = false;
        web.SetWebViewClient(new SiteOnly());
        return web;
    }
    static async Task CloseAsync(WebView web, CookieManager manager)
    {
        web.StopLoading(); web.ClearHistory(); web.ClearCache(true); web.Destroy();
        await ClearAsync(manager);
    }
    static async Task<SignInResult> ConnectAsync(WebView web, CookieManager manager, CancellationToken ct)
    {
        var result = await ForumBrowser.WaitForGameAsync(async token =>
        {
            var cookies = Snapshot(manager);
            using var login = new ForumLogin(cookies);
            return (await login.ResumeAsync(token), cookies);
        }, ct, openGame: () => web.LoadUrl(GatewayConfig.Game.AbsoluteUri));
        return new(result.Session, result.Cookies);
    }
    public override async Task<SignInResult> ManualPasswordAsync(AccountProfile account, string password, Challenge challenge,
        Action<CookieContainer> pending, CancellationToken token)
    {
        var activity = MainActivity.Active ?? throw new InvalidOperationException("请在前台登录");
        var manager = CookieManager.Instance!;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var web = CreateBrowser(activity, manager);
            try
            {
                await ClearAsync(manager); token.ThrowIfCancellationRequested();
                var page = new ForumBrowser((script, ct) => EvaluateAsync(web, script, ct));
                web.LoadUrl(ForumBrowser.LoginPage);
                var image = await page.ReadChallengeAsync(token);
                var code = image.Length == 0 ? "" : await challenge(image, token);
                if (code == null) continue; // Refresh only before any credentials are submitted.
                if (image.Length > 0 && string.IsNullOrWhiteSpace(code)) throw new InvalidOperationException("请输入论坛验证码");
                await page.SubmitAsync(account.Username, password, code, account.Method, account.RememberLogin, token);
                return await ConnectAsync(web, manager, token);
            }
            catch (GameLoginPending)
            {
                throw new GameLoginPending("论坛已登录，游戏还未同步。请用「浏览器登录」，在论坛打开「保卫羊村」后连接游戏。");
            }
            finally { await CloseAsync(web, manager); }
        }
    }
    public override async Task<SignInResult> BrowserAsync(AccountProfile account, CancellationToken token)
    {
        var activity = MainActivity.Active ?? throw new InvalidOperationException("请在前台使用浏览器登录");
        using var life = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = life.Token;
        using var dialog = new Dialog(activity, global::Android.Resource.Style.ThemeMaterialLightNoActionBar);
        dialog.Window?.AddFlags(WindowManagerFlags.Secure);
        var layout = new LinearLayout(activity) { Orientation = Orientation.Vertical, ImportantForAutofill = ImportantForAutofill.NoExcludeDescendants };
        var buttons = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        var home = new Button(activity) { Text = "论坛" };
        var confirm = new Button(activity) { Text = "登录完成，连接游戏" };
        var cancel = new Button(activity) { Text = "取消" };
        buttons.AddView(home); buttons.AddView(confirm); buttons.AddView(cancel);
        var note = new TextView(activity) { Text = "请在此完成安全提问或验证码，再连接游戏。" };
        var manager = CookieManager.Instance!;
        var web = CreateBrowser(activity, manager);
        layout.AddView(buttons); layout.AddView(note); layout.AddView(web, new LinearLayout.LayoutParams(-1, 0, 1f));
        dialog.SetContentView(layout);
        var finished = new TaskCompletionSource<SignInResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        cancel.Click += (_, _) => life.Cancel();
        dialog.CancelEvent += (_, _) => life.Cancel();
        home.Click += (_, _) => web.LoadUrl(BrowserCookies.Forum.AbsoluteUri);
        confirm.Click += async (_, _) =>
        {
            if (ct.IsCancellationRequested || !confirm.Enabled) return;
            confirm.Enabled = home.Enabled = false;
            note.Text = "正在核对论坛登录状态并同步游戏…";
            try
            {
                var result = await ConnectAsync(web, manager, ct);
                if (ct.IsCancellationRequested || !finished.TrySetResult(result)) result.Session.Dispose();
            }
            catch (GameLoginPending) when (!ct.IsCancellationRequested)
            {
                note.Text = "游戏尚未同步。请返回论坛，打开「保卫羊村」后再连接。";
            }
            catch { if (!ct.IsCancellationRequested) note.Text = "连接失败，请检查登录状态后再试。"; }
            finally { if (!ct.IsCancellationRequested) confirm.Enabled = home.Enabled = true; }
        };
        try
        {
            await ClearAsync(manager); ct.ThrowIfCancellationRequested();
            dialog.Show(); web.LoadUrl(BrowserCookies.Forum.AbsoluteUri);
            return await finished.Task.WaitAsync(ct);
        }
        finally
        {
            life.Cancel(); dialog.Dismiss(); layout.RemoveView(web);
            await CloseAsync(web, manager);
        }
    }
}
