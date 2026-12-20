using System.Net;
using Microsoft.Web.WebView2.Core;
using SheepAssistant.Core;

namespace SheepAssistant.Desktop;

internal static class BrowserConnection
{
    public static Task<(IGameSession Session, CookieContainer Cookies)> ConnectAsync(
        CoreWebView2 web, CancellationToken stop, Action<string>? log, Action<CookieContainer>? snapshotReady = null)
    {
        return ForumBrowser.WaitForGameAsync(async ct =>
        {
            // A game-domain cookie can exist before the forum finishes signing in.
            // Re-read the isolated browser each time and never reuse a rejected jar.
            var snapshot = await web.CookieManager.GetCookiesAsync("").WaitAsync(ct);
            var cookies = BrowserCookies.Import(snapshot.Select(c => c.ToSystemNetCookie()));
            snapshotReady?.Invoke(cookies);
            using var login = new ForumLogin(cookies);
            return (await login.ResumeAsync(ct), cookies);
        }, stop, log, snapshotReady == null ? null : () =>
        {
            log?.Invoke("论坛已登录，正在后台打开游戏入口…");
            web.Navigate(GatewayConfig.Game.AbsoluteUri);
        });
    }

    internal static Task<(IGameSession Session, CookieContainer Cookies)> WaitForGameAsync(
        Func<CancellationToken, Task<(IGameSession Session, CookieContainer Cookies)>> readSession,
        CancellationToken stop, Action<string>? log) => ForumBrowser.WaitForGameAsync(readSession, stop, log);
}
