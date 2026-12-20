using System.IO;
using System.Net;
using Microsoft.Web.WebView2.Core;
using SheepAssistant.Core;

namespace SheepAssistant.Windows;

// The forum completes game sign-in in the browser after its AJAX form returns.
// Keep this interactive login separate from the manual browser window.
public sealed class PasswordLogin(IntPtr owner, string folder, Action<string>? log = null) : IDisposable
{
    static ForumBrowser Page(CoreWebView2 web) => new((script, ct) => web.ExecuteScriptAsync(script).WaitAsync(ct));
    CoreWebView2Controller? controller;
    ForumLogin? direct;
    bool ready, posted;
    public bool UsingBrowser => controller != null;
    public bool NeedsCode { get; private set; }
    public bool ForumAuthenticated { get; private set; }
    public CookieContainer SessionCookies { get; private set; } = new(300, 100, 8192);

    async Task<CoreWebView2?> OpenAsync(CancellationToken stop)
    {
        if (direct != null || controller != null) throw new InvalidOperationException("请重新获取验证码");
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: folder);
            stop.ThrowIfCancellationRequested();
            var options = env.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            controller = await env.CreateCoreWebView2ControllerAsync(owner, options);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            return null;
        }

        stop.ThrowIfCancellationRequested();
        controller.IsVisible = false;
        var web = controller.CoreWebView2;
        if (!web.Profile.IsInPrivateModeEnabled) throw new InvalidOperationException("无法创建独立的登录会话");
        web.CookieManager.DeleteAllCookies(); // Only this isolated InPrivate profile.
        web.Settings.IsPasswordAutosaveEnabled = false;
        web.Settings.IsGeneralAutofillEnabled = false;
        web.Settings.AreDevToolsEnabled = false;
        web.Settings.AreDefaultScriptDialogsEnabled = false;
        web.ScriptDialogOpening += (_, _) => { };
        web.NewWindowRequested += (_, e) => e.Handled = true;
        web.DownloadStarting += (_, e) => e.Cancel = true;
        web.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        web.NavigationStarting += (_, e) =>
        {
            if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) || !BrowserCookies.IsAllowedPage(uri)) e.Cancel = true;
        };
        return web;
    }

    internal async Task<IGameSession> ResumeGameAsync(CookieContainer saved, CancellationToken stop)
    {
        var web = await OpenAsync(stop) ?? throw new GameLoginPending("请安装 WebView2 以完成游戏同步。");
        foreach (Cookie cookie in saved.GetAllCookies())
            web.CookieManager.AddOrUpdateCookie(web.CookieManager.CreateCookieWithSystemNetCookie(cookie));
        web.Navigate(BrowserCookies.Forum.AbsoluteUri);
        await Page(web).WaitForForumAsync(stop);
        ForumAuthenticated = true;
        return await ReconnectAsync(stop);
    }

    public async Task<byte[]> PrepareAsync(CancellationToken stop)
    {
        var web = await OpenAsync(stop);
        if (web == null)
        {
            direct = new ForumLogin(SessionCookies);
            var bytes = await direct.PrepareAsync(stop);
            NeedsCode = bytes.Length != 0;
            ready = true;
            return bytes;
        }
        web.Navigate(ForumBrowser.LoginPage);
        var image = await Page(web).ReadChallengeAsync(stop);
        NeedsCode = image.Length != 0;
        ready = true;
        return image;
    }

    public async Task<IGameSession> LoginAsync(string user, string password, string code, CancellationToken stop, LoginMethod method, bool remember)
    {
        stop.ThrowIfCancellationRequested();
        if (!ready || posted || string.IsNullOrWhiteSpace(user) || password.Length == 0 || (NeedsCode && string.IsNullOrWhiteSpace(code)))
            throw new InvalidOperationException("请刷新验证码并填写登录信息");
        posted = true;
        if (direct != null) return await direct.LoginAsync(user, password, code, stop, method, remember);
        await Page(controller!.CoreWebView2).SubmitAsync(user, password, code, method, remember, stop);

        ForumAuthenticated = true;
        NeedsCode = false;
        log?.Invoke("论坛登录成功，正在连接游戏并核对角色…");
        return await ReconnectAsync(stop);
    }

    public async Task<IGameSession> ReconnectAsync(CancellationToken stop)
    {
        if (!ForumAuthenticated || controller == null) throw new InvalidOperationException("请先登录论坛");
        var connection = await BrowserConnection.ConnectAsync(controller.CoreWebView2, stop, log, jar => SessionCookies = jar);
        SessionCookies = connection.Cookies;
        return connection.Session;
    }

    public void Dispose()
    {
        direct?.Dispose();
        controller?.Close();
        controller = null;
        ForumAuthenticated = false;
        ready = false;
    }
}
