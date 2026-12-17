using System.Net;
using Microsoft.Web.WebView2.Core;
using SheepAssistant.Core;

namespace SheepAssistant.Desktop;

internal static class BrowserConnection
{
    public static Task<(IGameSession Session, CookieContainer Cookies)> ConnectAsync(
        CoreWebView2 web, CancellationToken stop, Action<string>? log, Action<CookieContainer>? snapshotReady = null)
    {
        bool openedGame = false;
        return WaitForGameAsync(async ct =>
        {
            // A game-domain cookie can exist before the forum finishes signing in.
            // Re-read the isolated browser each time and never reuse a rejected jar.
            var snapshot = await web.CookieManager.GetCookiesAsync("").WaitAsync(ct);
            var cookies = BrowserCookies.Import(snapshot.Select(c => c.ToSystemNetCookie()));
            snapshotReady?.Invoke(cookies);
            using var login = new ForumLogin(cookies);
            try { return (await login.ResumeAsync(ct), cookies); }
            catch (GameLoginPending) when (!openedGame && snapshotReady != null)
            {
                // Let the site's own entry page run in the same hidden session as the forum.
                openedGame = true;
                log?.Invoke("论坛已登录，正在后台打开游戏入口…");
                web.Navigate(GatewayConfig.Game.AbsoluteUri);
                throw;
            }
        }, stop, log);
    }

    internal static async Task<(IGameSession Session, CookieContainer Cookies)> WaitForGameAsync(
        Func<CancellationToken, Task<(IGameSession Session, CookieContainer Cookies)>> readSession,
        CancellationToken stop, Action<string>? log)
    {
        // Only the forum status and game entry GETs are retried. No form or RPC submission.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(38));
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                limit.Token.ThrowIfCancellationRequested();
                try { return await readSession(limit.Token); }
                catch (GameLoginPending) when (attempt < 2)
                {
                    log?.Invoke($"论坛已登录，等待游戏同步后重新核对（{attempt+1}/2）…");
                }
                catch (ReadFailure e) when (attempt < 2)
                {
                    log?.Invoke($"{e.Message}，正在重试连接（{attempt+1}/2）…");
                }
                await Task.Delay(attempt == 0 ? 1200 : 2800, limit.Token);
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            throw new ReadFailure("论坛已登录，但连接游戏超时，请稍后重试。");
        }
    }
}
