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

// The normal password flow uses ForumLogin with one CookieContainer per profile.
// Only an explicit interactive request opens the app's own WebView. Never read
// the system browser. Clear the WebView store before navigation and on dismissal.
internal sealed class MobileLogin : LoginBackend
{
    sealed class Cleared(TaskCompletionSource source) : Java.Lang.Object, IValueCallback
    {
        public void OnReceiveValue(Java.Lang.Object? value) => source.TrySetResult();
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
        var web = new WebView(activity);
        var manager = CookieManager.Instance!;
        manager.SetAcceptThirdPartyCookies(web, false);
        web.Settings.JavaScriptEnabled = true;
        web.Settings.AllowFileAccess = false; web.Settings.AllowContentAccess = false;
        web.Settings.MixedContentMode = MixedContentHandling.NeverAllow;
        web.Settings.CacheMode = CacheModes.NoCache;
        web.Settings.SetSupportMultipleWindows(false);
        web.SetWebViewClient(new SiteOnly());
        layout.AddView(buttons); layout.AddView(note); layout.AddView(web, new LinearLayout.LayoutParams(-1, 0, 1f));
        dialog.SetContentView(layout);
        var finished = new TaskCompletionSource<SignInResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        cancel.Click += (_, _) => life.Cancel();
        dialog.CancelEvent += (_, _) => life.Cancel();
        home.Click += (_, _) => web.LoadUrl(BrowserCookies.Forum.AbsoluteUri);
        confirm.Click += async (_, _) =>
        {
            if (ct.IsCancellationRequested || !confirm.Enabled) return;
            confirm.Enabled = false;
            try
            {
                var result = await ResumeAsync(account, Snapshot(manager), ct);
                if (ct.IsCancellationRequested || !finished.TrySetResult(result)) result.Session.Dispose();
            }
            catch (GameLoginPending) when (!ct.IsCancellationRequested)
            {
                note.Text = "正在同步游戏。加载后请再次连接。";
                web.LoadUrl(GatewayConfig.Game.AbsoluteUri);
            }
            catch { if (!ct.IsCancellationRequested) note.Text = "连接失败，请检查登录状态后再试。"; }
            finally { if (!ct.IsCancellationRequested) confirm.Enabled = true; }
        };
        try
        {
            await ClearAsync(manager); ct.ThrowIfCancellationRequested();
            dialog.Show(); web.LoadUrl(BrowserCookies.Forum.AbsoluteUri);
            return await finished.Task.WaitAsync(ct);
        }
        finally
        {
            life.Cancel(); web.StopLoading(); dialog.Dismiss(); layout.RemoveView(web);
            web.ClearHistory(); web.ClearCache(true); web.Destroy();
            await ClearAsync(manager);
        }
    }
}
