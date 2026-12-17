using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using SheepAssistant.Core;

namespace SheepAssistant.Desktop;

// Dedicated Edge WebView2 data directory; never reads the user's ordinary browser profile.
public sealed class BrowserLoginWindow : WorkspaceDialog
{
    readonly WebView2 browser = new();
    readonly TextBlock status = new() { Text = "正在初始化浏览器…", TextWrapping = TextWrapping.Wrap };
    readonly Button connect = new() { Content = "登录完成，连接游戏", IsEnabled = false };
    readonly Button home = new() { Content = "返回论坛", IsEnabled = false };
    readonly CancellationTokenSource lifetime = new();
    readonly string folder;
    bool closed, connecting;
    public IGameSession? Session { get; private set; }
    public System.Net.CookieContainer? SessionCookies { get; private set; }
    public BrowserLoginWindow(string profileFolder)
    {
        folder = profileFolder;
        Title = "羊友论坛 · 浏览器登录"; Width = 1040; Height = 760; MinWidth = 620; MinHeight = 500;
        SizeToContent = SizeToContent.Manual;
        ResizeMode = ResizeMode.CanResize;
        DialogTitleBar.ShowMaximize = DialogTitleBar.CanMaximize = true;
        home.Style = (Style)FindResource("Action");
        connect.Style = (Style)FindResource("Primary");
        status.Style = (Style)FindResource("Caption");
        var description = new TextBlock
        {
            Text = "在独立的临时窗口登录论坛，完成验证码或安全提问后点击连接游戏。助手将按角色自动切换或创建配置。",
            TextWrapping = TextWrapping.Wrap
        };
        var cancel = new Button { Content = "取消", Style = (Style)FindResource("Action"), IsCancel = true };
        var bar = new WrapPanel { Margin = new Thickness(0, 12, 0, 9) };
        home.Margin = connect.Margin = new Thickness(0, 0, 8, 0);
        bar.Children.Add(home);
        bar.Children.Add(connect);
        bar.Children.Add(cancel);
        var top = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        top.Children.Add(description);
        top.Children.Add(bar);
        top.Children.Add(status);
        var layout = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        layout.Children.Add(top);
        layout.Children.Add(new Border
        {
            BorderBrush = (Brush)FindResource("Line"),
            BorderThickness = new Thickness(1),
            Child = browser
        });
        Body = layout;
        home.Click += (_,_) => browser.CoreWebView2?.Navigate(BrowserCookies.Forum.AbsoluteUri);
        connect.Click += async (_,_) => await ConnectAsync();
        Loaded += async (_,_) => await InitializeAsync();
        Closed += (_,_) => { closed = true; lifetime.Cancel(); browser.Dispose(); };
    }
    async Task InitializeAsync()
    {
        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: folder);
            if (closed) return;
            // The role is unknown until we connect. Never persist a different role's cookies here.
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            await browser.EnsureCoreWebView2Async(environment, options);
            if (closed) return;
            var core = browser.CoreWebView2;
            if (!core.Profile.IsInPrivateModeEnabled) throw new InvalidOperationException("无法创建独立的登录会话");
            core.CookieManager.DeleteAllCookies();
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.NavigationStarting += (_, e) =>
            {
                if (!Uri.TryCreate(e.Uri,UriKind.Absolute,out var uri) || !BrowserCookies.IsAllowedPage(uri))
                { e.Cancel = true; status.Text = "已阻止跳转至非论坛或游戏站点"; }
            };
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                if (Uri.TryCreate(e.Uri,UriKind.Absolute,out var uri) && BrowserCookies.IsAllowedPage(uri)) core.Navigate(uri.AbsoluteUri);
            };
            core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.DownloadStarting += (_, e) => e.Cancel = true;
            core.Navigate(BrowserCookies.Forum.AbsoluteUri);
            home.IsEnabled = connect.IsEnabled = true; status.Text = "请登录论坛，再点击连接游戏。";
        }
        catch { if (!closed) status.Text = "无法初始化 Edge WebView2，请安装 WebView2 Runtime 或使用密码登录。"; }
    }
    async Task ConnectAsync()
    {
        if (connecting || closed || browser.CoreWebView2 == null) return;
        connecting = true; connect.IsEnabled = home.IsEnabled = false; status.Text = "正在验证论坛及游戏会话…";
        IGameSession? session = null;
        try
        {
            var connection = await BrowserConnection.ConnectAsync(browser.CoreWebView2,lifetime.Token,message => status.Text = message);
            session = connection.Session;
            lifetime.Token.ThrowIfCancellationRequested();
            SessionCookies = connection.Cookies;
            Session = session; session = null; DialogResult = true;
        }
        catch (OperationCanceledException) { }
        catch (ReadFailure ex) { if (!closed) status.Text = ex.Message + "，可直接重试连接。"; }
        catch { if (!closed) status.Text = "未能连接游戏。请确认论坛已登录，必要时进入游戏入口后再试。"; }
        finally { session?.Dispose(); connecting = false; if (!closed) connect.IsEnabled = home.IsEnabled = true; }
    }
}
