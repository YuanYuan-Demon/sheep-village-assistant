using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Web.WebView2.Core;
using SheepAssistant.Client;
using SheepAssistant.Core;
using SheepAssistant.Desktop;

namespace SheepAssistant.Windows;

internal sealed class EdgeLogin(string root) : LoginBackend
{
    readonly ProfileStore store = new(root);
    PasswordLogin Form(AccountProfile p) => new(Program.MainWindow.TryGetPlatformHandle()!.Handle, store.PasswordLoginFolder(p.Id));
    public override async Task<SignInResult> PasswordAsync(AccountProfile account, string password, Challenge challenge,
        Action<CookieContainer> pending, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            using var form = Form(account);
            var image = await form.PrepareAsync(token);
            var code = form.NeedsCode ? await challenge(image, token) : "";
            if (code == null) continue;
            try
            {
                var session = await form.LoginAsync(account.Username, password, code, token, account.Method, account.RememberLogin);
                return new(session, form.SessionCookies);
            }
            catch
            {
                if (form.ForumAuthenticated && !token.IsCancellationRequested) pending(form.SessionCookies);
                throw;
            }
        }
    }
    public override async Task<SignInResult> ResumeAsync(AccountProfile account, CookieContainer cookies, CancellationToken token)
    {
        try { return await base.ResumeAsync(account, cookies, token); }
        catch (GameLoginPending)
        {
            using var form = Form(account);
            return new(await form.ResumeGameAsync(cookies, token), form.SessionCookies);
        }
    }
    public override async Task<SignInResult> BrowserAsync(AccountProfile account, CancellationToken token)
    {
        var home = new Button { Content = "返回论坛", IsEnabled = false };
        var connect = new Button { Content = "登录完成，连接游戏", IsEnabled = false };
        var note = new TextBlock { Text = "正在打开独立浏览器…" };
        var window = new Window
        {
            Title = "羊友论坛 · 临时登录", Width = 1000, Height = 740, MinHeight = 400, MinWidth = 600,
            Content = new StackPanel { Margin = new Thickness(10), VerticalAlignment = VerticalAlignment.Top, Spacing = 5,
                Children = { new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { home, connect } }, note } }
        };
        using var life = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = life.Token;
        CoreWebView2Controller? controller = null;
        void Resize()
        {
            if (controller == null || ct.IsCancellationRequested) return;
            var size = PixelSize.FromSize(window.ClientSize, window.RenderScaling);
            int offset = (int)Math.Ceiling(90 * window.RenderScaling);
            controller.Bounds = new System.Drawing.Rectangle(0, offset, size.Width, Math.Max(1, size.Height - offset));
        }
        window.SizeChanged += (_, _) => Resize();
        window.PositionChanged += (_, _) => { Resize(); controller?.NotifyParentWindowPositionChanged(); };
        window.Opened += async (_, _) =>
        {
            try
            {
                var env = await CoreWebView2Environment.CreateAsync(userDataFolder: store.BrowserFolder(account.Id));
                ct.ThrowIfCancellationRequested();
                var options = env.CreateCoreWebView2ControllerOptions(); options.IsInPrivateModeEnabled = true;
                var created = await env.CreateCoreWebView2ControllerAsync(window.TryGetPlatformHandle()!.Handle, options);
                if (ct.IsCancellationRequested) { created.Close(); return; }
                controller = created;
                var web = created.CoreWebView2;
                if (!web.Profile.IsInPrivateModeEnabled) throw new InvalidOperationException();
                web.CookieManager.DeleteAllCookies();
                web.Settings.IsPasswordAutosaveEnabled = false; web.Settings.IsGeneralAutofillEnabled = false;
                web.Settings.AreDevToolsEnabled = false;
                web.NavigationStarting += (_, e) => e.Cancel = !Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) || !BrowserCookies.IsAllowedPage(uri);
                web.NewWindowRequested += (_, e) => { e.Handled = true; if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) && BrowserCookies.IsAllowedPage(uri)) web.Navigate(e.Uri); };
                web.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
                web.DownloadStarting += (_, e) => e.Cancel = true;
                Resize(); created.IsVisible = true;
                home.Click += (_, _) => web.Navigate(BrowserCookies.Forum.AbsoluteUri);
                connect.Click += async (_, _) =>
                {
                    if (!connect.IsEnabled) return;
                    connect.IsEnabled = home.IsEnabled = false;
                    try
                    {
                        var result = await BrowserConnection.ConnectAsync(web, ct, msg => note.Text = msg);
                        if (ct.IsCancellationRequested) result.Session.Dispose();
                        else window.Close(new SignInResult(result.Session, result.Cookies));
                    }
                    catch { note.Text = "未能连接，请核对登录状态后再试。"; }
                    finally { connect.IsEnabled = home.IsEnabled = true; }
                };
                web.Navigate(BrowserCookies.Forum.AbsoluteUri);
                note.Text = "完成论坛登录与安全提问后点击连接游戏。";
                home.IsEnabled = connect.IsEnabled = true;
            }
            catch { note.Text = "未能启动独立浏览器，请检查 WebView2 Runtime。"; }
        };
        window.Closed += (_, _) => { life.Cancel(); controller?.Close(); controller = null; };
        using var cancel = token.Register(() => Dispatcher.UIThread.Post(window.Close));
        return await window.ShowDialog<SignInResult?>(Program.MainWindow) ?? throw new OperationCanceledException();
    }
}
