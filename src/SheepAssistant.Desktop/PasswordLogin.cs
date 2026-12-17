using System.IO;
using System.Net;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using SheepAssistant.Core;

namespace SheepAssistant.Desktop;

// The forum completes game sign-in in the browser after its AJAX form returns.
// Keep this interactive login separate from the manual browser window.
public sealed class PasswordLogin(IntPtr owner, string folder, Action<string>? log = null) : IDisposable
{
    const string LoginPage = "https://www.tdsheepvillage.com/member.php?mod=logging&action=login";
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
        await WaitForPageAsync(web, """
            document.readyState === 'complete' && document.querySelector('a[href*="action=logout"]') ? 'ok' : ''
            """, "论坛会话尚未恢复，请稍后重试。", stop);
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
        web.Navigate(LoginPage);
        // Display the exact image already loaded by the page. A second GET can change the code.
        var image = await WaitForPageAsync(web, """
            (() => {
              const f = document.forms.namedItem('login');
              if (!f || document.readyState === 'loading') return '';
              if (!f.querySelector('[id^="seccode_"]')) return 'none';
              const img = f.querySelector('[id^="vseccode_"] img');
              if (!img?.complete || !img.naturalWidth || img.naturalWidth > 1024 || img.naturalHeight > 512) return '';
              const c = document.createElement('canvas');
              c.width = img.naturalWidth; c.height = img.naturalHeight;
              c.getContext('2d').drawImage(img, 0, 0);
              return c.toDataURL('image/png').split(',')[1];
            })()
            """, "论坛登录表单加载超时，请刷新验证码或使用浏览器登录。", stop);
        NeedsCode = image != "none";
        ready = true;
        return NeedsCode ? Convert.FromBase64String(image) : [];
    }

    static async Task<string> WaitForPageAsync(CoreWebView2 web, string script, string timeout, CancellationToken stop)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        cts.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            while (true)
            {
                await Task.Delay(200, cts.Token);
                var value = await web.ExecuteScriptAsync(script).WaitAsync(cts.Token);
                if (JsonSerializer.Deserialize<string>(value) is { Length: > 0 } result) return result;
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new ReadFailure(timeout); }
    }

    public async Task<IGameSession> LoginAsync(string user, string password, string code, CancellationToken stop, LoginMethod method, bool remember)
    {
        stop.ThrowIfCancellationRequested();
        if (!ready || posted || string.IsNullOrWhiteSpace(user) || password.Length == 0 || (NeedsCode && string.IsNullOrWhiteSpace(code)))
            throw new InvalidOperationException("请刷新验证码并填写登录信息");
        posted = true;
        if (direct != null) return await direct.LoginAsync(user, password, code, stop, method, remember);
        var web = controller!.CoreWebView2;
        // Check the current document and form destination inside the same script as submission.
        // JSON serialization quotes all user input. Never log the script or page contents.
        var values = JsonSerializer.Serialize(new { user = user.Trim(), password, code = code.Trim(), field = method.Field(), remember });
        var sent = await web.ExecuteScriptAsync($$"""
            (() => {
              if (location.href !== '{{LoginPage}}') return false;
              const f = document.forms.namedItem('login');
              if (!f || f.method !== 'post') return false;
              const url = new URL(f.action);
              const q = url.searchParams;
              if (url.origin !== location.origin || url.username || url.password || url.pathname !== '/member.php'
                  || q.get('mod') !== 'logging' || q.get('action') !== 'login' || q.get('loginsubmit') !== 'yes'
                  || !/^\w{1,64}$/.test(q.get('loginhash')) || !f.elements.formhash?.value) return false;
              const v = {{values}};
              const field = f.elements.loginfield;
              const type = v.field;
              // Discuz simulateSelect may leave just the current option in the native select.
              if (field instanceof HTMLSelectElement && ![...field.options].some(o => o.value === type))
                field.add(new Option(type, type));
              field.value = type;
              if (f.elements.cookietime?.type === 'checkbox') f.elements.cookietime.checked = v.remember;
              f.elements.username.value = v.user;
              f.elements.password.value = v.password;
              if (v.code) f.elements.seccodeverify.value = v.code;
              f.requestSubmit();
              return true;
            })()
            """).WaitAsync(stop);
        if (sent != "true") throw new InvalidDataException("论坛登录表单已变化，请使用浏览器登录。");

        var result = await WaitForPageAsync(web, """
            (() => {
              if (document.readyState === 'complete' && document.querySelector('a[href*="action=logout"]')) return 'ok';
              const msg = document.querySelector('[id^="returnmessage_"], #messagetext, #fwin_dialog')?.innerText || '';
              if (/验证码.{0,12}(错误|不正确|有误|过期)/.test(msg)) return 'code';
              if (/登录失败|密码错误|密码不正确|安全提问|尝试次数过多/.test(msg)) return 'failed';
              return '';
            })()
            """, "论坛未确认登录，请检查账号、密码和验证码。需要额外验证时请使用浏览器登录。", stop);
        if (result != "ok") throw new InvalidDataException(result == "code" ? "验证码有误或已过期。请重新启动本次操作以获取新验证码。" : "论坛未接受登录，请检查账号密码或使用浏览器登录。");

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
