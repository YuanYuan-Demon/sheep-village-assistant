using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using SheepAssistant.Core;

namespace SheepAssistant.Desktop;

public partial class MainWindow
{
    internal delegate Task<(IGameSession Session, CookieContainer Cookies)> PasswordSignIn(
        AccountProfile profile, string password, bool scheduled, CancellationToken ct);
    readonly PasswordSignIn signIn;
    readonly SemaphoreSlim captchaPrompt = new(1);

    PasswordLogin LoginForm(AccountProfile p) => new(new System.Windows.Interop.WindowInteropHelper(this).Handle,
        store.PasswordLoginFolder(p.Id), message => LogAccount(p,message));

    // Optional account switch without running any tasks. Use the same challenge dialog as queue execution.
    async void VerifyAccountClick(object sender, RoutedEventArgs e)
    {
        if (busy || selected == null || !FlushEdits()) return;
        var profile = selected;
        var user = Username.Text.Trim();
        var password = Password.Password;
        var input = profile with { Username = user, Method = loginMethod, RememberLogin = Remember.IsChecked == true };
        await Busy(async ct =>
        {
            // Never reuse this profile's cookie when the user entered a different account.
            if (input.RememberLogin && profile.Username == user && profile.Method == input.Method &&
                await ResumeSavedAsync(profile, ct, claimLoginReward: true)) return;
            if (user.Length == 0) throw new InvalidOperationException("请填写" + LoginLabel.Text);
            if (password.Length == 0) throw new InvalidOperationException("请填写密码");
            var (session,cookies) = await signIn(input,password,false,ct);
            try { await CompleteLoginAsync(session,ct,(input.Method,user,input.RememberLogin ? password : null,cookies)); }
            catch { session.Dispose(); throw; }
        });
    }

    void SaveForumState(AccountProfile p, CookieContainer cookies)
    {
        if (cookies.GetCookies(BrowserCookies.Forum).Count == 0) return;
        try
        {
            store.SaveSession(p,cookies);
            LogAccount(p,"已保存论坛登录状态，下次执行时继续连接游戏。");
        }
        catch { LogAccount(p,"未能保存论坛登录状态。"); }
    }

    async Task<bool> ResumeSavedAsync(AccountProfile p, CancellationToken ct, bool claimLoginReward = false)
    {
        var jar = store.RestoreSession(p, out var until);
        if (jar == null) return false;
        IGameSession session;
        try { session = await resume(jar,ct); }
        catch (GameLoginPending)
        {
            // The forum still recognizes this account. Complete the game handoff without another POST.
            using var form = LoginForm(p);
            session = await form.ResumeGameAsync(jar,ct);
            jar = form.SessionCookies;
        }
        catch (ForumSessionExpired) { store.ForgetSession(p.Id); return false; }
        await AttachRestoredAsync(p, session, jar, until, ct, claimLoginReward);
        return true;
    }

    async Task AttachRestoredAsync(AccountProfile p, IGameSession session, CookieContainer cookies,
        DateTimeOffset? until, CancellationToken ct, bool claimLoginReward = false)
    {
        LoginIdentity identity;
        try
        {
            identity = await sessions.IdentifyAsync(session, ct);
            var uid = identity.Uid;
            ct.ThrowIfCancellationRequested();
            var original = profiles.Single(x => x.Id == p.Id);
            if (original.ExpectedUid != p.ExpectedUid || original.Username != p.Username || original.Method != p.Method ||
                (p.ExpectedUid.Length > 0 && uid != p.ExpectedUid))
            {
                store.ForgetSession(p.Id);
                throw new SessionIdentityMismatch("登录角色与当前配置不一致，已停止该账号。请核对账号后点「登录」切换角色。");
            }
            if (p.ExpectedUid.Length == 0)
            {
                // The queue works on a filtered copy. Only record identity on the original, never replace its tasks.
                var other = profiles.FirstOrDefault(x => x.Id != p.Id && x.ExpectedUid == uid);
                if (other != null)
                    throw new SessionIdentityMismatch($"角色已有配置「{other.Name}」，请勾选该配置执行，避免重复操作。");
                var password = store.Restore(p);
                original.ExpectedUid = uid;
                try { store.Save(profiles); }
                catch { original.ExpectedUid = ""; throw; }
                p.ExpectedUid = uid;
                if (password != null) store.Remember(original,password);
            }
            sessions.Attach(original,session,uid);
        }
        catch { session.Dispose(); throw; }
        loggedOut.Remove(p.Id);
        UpdateIdentity();
        LogAccount(p,"登录成功，已核对游戏角色。");
        if (claimLoginReward) await sessions.ClaimLoginRewardAsync(p, identity, line => LogAccount(p, line), ct);
        if (!p.RememberLogin) return;
        try { store.SaveSession(p,cookies,until); }
        catch { LogAccount(p,"本次已登录，但未能保存下次使用的登录状态。"); }
    }

    async Task EnsureLoginAsync(AccountProfile p, CancellationToken ct, bool scheduled, string? temporaryPassword = null)
    {
        ct.ThrowIfCancellationRequested();
        if (scheduled && loggedOut.Contains(p.Id)) throw new InvalidOperationException("已手动退出，请先登录");
        if (sessions.IsReady(p.Id,p.ExpectedUid))
        {
            try { await sessions.SwitchAsync(p,ct); return; }
            catch (SessionVerificationFailure) { LogAccount(p,"会话已失效，正在恢复登录。"); }
        }
        if (scheduled && p.ExpectedUid.Length == 0) throw new InvalidOperationException("请先点「登录」核对角色，再定时执行。");
        if (p.RememberLogin && await ResumeSavedAsync(p,ct)) return;
        var password = p.RememberLogin ? store.Restore(p) : temporaryPassword;
        if (string.IsNullOrEmpty(password) || p.Username.Length == 0)
            throw new InvalidOperationException("请选中此配置并填写账号和密码。需要跨账号自动登录时请勾选「记住密码」。");
        LogAccount(p,"正在自动登录…");
        var (session,cookies) = await signIn(p,password,scheduled,ct);
        await AttachRestoredAsync(p,session,cookies,null,ct);
    }

    async Task<(IGameSession, CookieContainer)> SignInAsync(AccountProfile p, string password, bool scheduled, CancellationToken ct)
    {
        if (p.Method == LoginMethod.Email && (!System.Net.Mail.MailAddress.TryCreate(p.Username, out var email) || email.Address != p.Username))
            throw new InvalidOperationException("请输入完整的邮箱地址");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            using var form = LoginForm(p);
            var image = await form.PrepareAsync(ct);
            string? code = "";
            if (form.NeedsCode)
            {
                if (scheduled) throw new InvalidOperationException("论坛要求验证码，请点「登录」完成验证。");
                await captchaPrompt.WaitAsync(ct);
                try { code = PromptCaptcha(p,image,ct); }
                finally { captchaPrompt.Release(); }
                if (code == null) continue; // Explicit refresh discards the old form before any submission.
            }
            try
            {
                var session = await form.LoginAsync(p.Username,password,code,ct,p.Method,remember:p.RememberLogin);
                return (session,form.SessionCookies);
            }
            catch
            {
                if (p.RememberLogin && form.ForumAuthenticated && !ct.IsCancellationRequested &&
                    profiles.Any(x => x.Id == p.Id && x.Username == p.Username && x.Method == p.Method))
                    SaveForumState(p,form.SessionCookies);
                throw;
            }
        }
    }

    internal string? PromptCaptcha(AccountProfile p, byte[] bytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var input = new TextBox { Style = (Style)FindResource("Field"), MaxLength = 32, Height = 36 };
        var image = new Image { Source = DecodeCaptcha(bytes), Height = 52 };
        var challenge = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        var refresh = new Button { Content = "换一张", Style = (Style)FindResource("Flat"), Margin = new Thickness(14,0,0,0) };
        challenge.Children.Add(image);
        challenge.Children.Add(refresh);
        var (dialog, submit) = SettingsDialog("论坛验证码 · " + p.Name,
            "请输入图中的验证码。验证通过后自动继续，取消只会跳过这个账号。",challenge,input);
        dialog.Owner = this;
        submit.Content = "继续";
        submit.IsEnabled = false;
        bool refreshRequested = false;
        refresh.Click += (_,_) => { refreshRequested = true; dialog.DialogResult = false; };
        input.TextChanged += (_,_) => submit.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
        dialog.Loaded += (_,_) => input.Focus();
        submit.Click += (_,_) => dialog.DialogResult = true;
        using var cancel = ct.Register(() => Dispatcher.InvokeAsync(() => { if (dialog.IsVisible) dialog.Close(); }));
        var accepted = dialog.ShowDialog();
        ct.ThrowIfCancellationRequested();
        if (refreshRequested) return null;
        if (accepted != true) throw new InvalidOperationException("已取消输入验证码。");
        return input.Text.Trim();
    }
}
