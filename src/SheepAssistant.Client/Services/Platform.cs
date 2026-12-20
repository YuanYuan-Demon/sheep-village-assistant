using System.Net;
using SheepAssistant.Core;
using SheepAssistant.Desktop;

namespace SheepAssistant.Client;

public record SignInResult(IGameSession Session, CookieContainer Cookies, DateTimeOffset? Until = null);
public delegate Task<string?> Challenge(byte[] image, CancellationToken token);

// A backend owns only the exchange. A successful session is handed to AccountSessions
// after UID verification. Never retry a password submission or a game write here.
public class LoginBackend
{
    public virtual async Task<SignInResult> ResumeAsync(AccountProfile account, CookieContainer cookies, CancellationToken token)
    {
        using var forum = new ForumLogin(cookies);
        return new(await forum.ResumeAsync(token), cookies);
    }

    // Only the explicit login button may use the app-wide Android WebView cookie store.
    public virtual Task<SignInResult> ManualPasswordAsync(AccountProfile account, string password, Challenge challenge,
        Action<CookieContainer> pending, CancellationToken token) => PasswordAsync(account, password, challenge, pending, token);

    public virtual async Task<SignInResult> PasswordAsync(AccountProfile account, string password, Challenge challenge,
        Action<CookieContainer> pending, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var cookies = new CookieContainer(300, 100, 8192);
            using var forum = new ForumLogin(cookies);
            var image = await forum.PrepareAsync(token);
            var code = image.Length == 0 ? "" : await challenge(image, token);
            if (code == null) continue; // Explicit refresh, before POST.
            try { return new(await forum.LoginAsync(account.Username, password, code, token, account.Method, account.RememberLogin), cookies); }
            catch (GameLoginPending) { pending(cookies); }
            for (var attempt = 1; ; attempt++)
            {
                await Task.Delay(attempt * 1400, token);
                try { return await ResumeAsync(account, cookies, token); }
                catch (Exception e) when (attempt < 2 && e is GameLoginPending or ReadFailure) { }
            }
        }
    }

    public virtual Task<SignInResult> BrowserAsync(AccountProfile account, CancellationToken token) =>
        throw new InvalidOperationException("此平台没有可用的浏览器");
}

public interface IUpdates
{
    Task<Version?> CheckAsync(CancellationToken token);
    Task InstallAsync(Version version, CancellationToken token);
}

public sealed class Workspace : IDisposable
{
    readonly FileStream instance;
    public string Root { get; }
    public ProfileStore Store { get; }
    public LoginBackend Login { get; }
    public IUpdates? Updates { get; init; }
    public bool Mobile { get; init; }
    // Keeps a user-started operation alive until disposed. The host can request cancellation on timeout.
    public Func<Action, IDisposable>? BeginBackgroundWork { get; init; }
    public Workspace(string folder, LoginBackend login, ISecretProtection? protection = null)
    {
        Root = folder;
        Directory.CreateDirectory(folder);
        instance = File.Open(Path.Combine(folder, "instance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Login = login;
        Store = new ProfileStore(folder, protection);
    }
    public void Dispose() => instance.Dispose();
}
