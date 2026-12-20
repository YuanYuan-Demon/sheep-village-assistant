using System.Collections.ObjectModel;
using System.Net;
using System.Net.Mail;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SheepAssistant.Core;

namespace SheepAssistant.Client;

public sealed partial class ShellViewModel
{
    readonly HashSet<Guid> loggedOut = [];
    [ObservableProperty] string profileName = "";
    [ObservableProperty] string user = "";
    [ObservableProperty] string password = "";
    [ObservableProperty] bool email;
    [ObservableProperty] bool remember;
    [ObservableProperty] string identity = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(FilteredFriends))] string search = "";
    public ObservableCollection<FriendIdentity> Friends { get; } = [];
    public IEnumerable<FriendIdentity> FilteredFriends => Friends.Where(f => string.IsNullOrWhiteSpace(Search) ||
        f.Name.Contains(Search, StringComparison.OrdinalIgnoreCase) || f.Uid.Contains(Search, StringComparison.OrdinalIgnoreCase));
    LoginMethod Method => Email ? LoginMethod.Email : LoginMethod.Username;
    string LoginName => User?.Trim() ?? "";
    bool ChangingLogin => Current.Profile is { ExpectedUid.Length: > 0 } p && (p.Username != LoginName || p.Method != Method);
    partial void OnProfileNameChanged(string value) => MarkDirty();
    partial void OnPasswordChanged(string value) => MarkDirty();
    partial void OnRememberChanged(bool value)
    {
        if (!loading && CanEdit && !value && !ChangingLogin)
        {
            try { Store.Forget(Current.Profile.Id); RefreshIdentity(); }
            catch { Status = "无法清除已保存的密码与登录状态"; }
        }
        MarkDirty();
    }
    partial void OnUserChanged(string value) { if (!loading) Password = ""; MarkDirty(); }
    partial void OnEmailChanged(bool value)
    {
        if (!loading) { User = Current.Profile.LoginFor(Method); Password = ""; MarkDirty(); }
    }
    void LoadAccount()
    {
        var p = Current.Profile;
        ProfileName = p.Name; User = p.Username; Password = "";
        Email = p.Method == LoginMethod.Email; Remember = p.RememberLogin;
    }
    void RefreshIdentity()
    {
        var p = Current.Profile;
        Identity = Current.Identity + "   ·   " + (sessions.IsReady(p.Id, p.ExpectedUid) ? "已登录" :
            Store.HasSession(p) ? "可恢复会话" : Store.HasPassword(p) ? "已记住密码" : "未登录");
        foreach (var (id, work) in dispatches.ToArray())
            if (!sessions.IsCurrent(id, work.Owner, work.Session)) dispatches.Remove(id);
        OnPropertyChanged(nameof(DispatchStatus));
    }
    void ApplyAccount()
    {
        if (string.IsNullOrWhiteSpace(ProfileName)) throw new InvalidDataException("请填写配置名");
        var p = Current.Profile;
        p.Name = ProfileName.Trim();
        if (ChangingLogin) return; // Only verified manual login can replace this binding.
        if (p.Username != LoginName || p.Method != Method)
        {
            if (p.Method != Method) p.AlternateLogin = p.Username;
            p.Method = Method; p.Username = LoginName;
        }
        if (!Remember && p.RememberLogin) Store.Forget(p.Id);
        p.RememberLogin = Remember;
        if (Remember && LoginName.Length > 0 && !string.IsNullOrEmpty(Password)) Store.Remember(p, Password);
    }
    [RelayCommand] void AddAccount()
    {
        if (!CanEdit || !Flush()) return;
        var row = new AccountItem(this, new() { Name = $"账号 {Accounts.Count + 1}", Enabled = !schedule.Enabled });
        Accounts.Add(row); Display(row); Page = 1; MarkDirty();
    }
    [RelayCommand] void MoveAccount(string direction)
    {
        int i = Accounts.IndexOf(Current) + (direction == "up" ? -1 : 1);
        if (i >= 0 && i < Accounts.Count) Reorder(Current, Accounts[i]);
    }
    [RelayCommand] async Task AccountActionAsync(string action)
    {
        if (!CanEdit || !Flush()) return;
        var p = Current.Profile;
        try
        {
            if (action == "import" && Windows)
            {
                if (!await ConfirmAsync("从当前 Windows 用户的 forum.bin 填入凭据？不提交、不删除原文件。")) return;
                var credentials = ProfileStore.ReadLegacy(ProfileStore.LegacyFile);
                loading = true;
                Email = LoginFields.Infer(credentials.Username) == LoginMethod.Email;
                User = credentials.Username; Password = credentials.Password; Remember = false;
                loading = false; Status = "已填入旧版凭据，尚未登录"; return;
            }
            if (action == "forget")
            {
                Store.Forget(p.Id); Password = ""; Remember = false; p.RememberLogin = false;
                MarkDirty(); Flush(); Status = "已清除密码与恢复状态"; return;
            }
            if (action == "delete" && !await ConfirmAsync($"删除「{p.Name}」及其本机密码和会话？")) return;
            if (action == "clear" && !await ConfirmAsync("清除该账号的独立浏览器资料和当前会话？")) return;
            sessions.Detach(p.Id); loggedOut.Add(p.Id); Board = null; Password = "";
            Store.ForgetSession(p.Id);
            if (action is "clear" or "delete") Store.ClearBrowser(p.Id);
            if (action == "delete")
            {
                Store.Forget(p.Id); Accounts.Remove(Current);
                if (Accounts.Count == 0) Accounts.Add(new(this, new() { Name = "默认账号", Enabled = !schedule.Enabled }));
                Display(Accounts[0]); MarkDirty(); Flush(); Status = "已删除账号";
            }
            else Status = "已退出，定时恢复已暂停";
        }
        catch (Exception ex) { NotifyError(ex); }
        finally { RefreshIdentity(); }
    }
    async Task<SignInResult?> RestoreAsync(AccountProfile p, CancellationToken ct)
    {
        if (!p.RememberLogin) return null;
        var jar = Store.RestoreSession(p, out var until);
        if (jar == null) return null;
        try { return (await workspace.Login.ResumeAsync(p, jar, ct)) with { Until = until }; }
        catch (ForumSessionExpired) { Store.ForgetSession(p.Id); return null; }
    }
    Task<SignInResult> AuthenticateAsync(AccountProfile p, string? password, bool scheduled, CancellationToken ct, bool manual = false)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrWhiteSpace(p.Username))
            throw new InvalidOperationException("请先填写账号与密码或使用浏览器登录");
        if (p.Method == LoginMethod.Email && (!MailAddress.TryCreate(p.Username, out var address) || address.Address != p.Username))
            throw new InvalidOperationException("请输入完整邮箱");
        Task<string?> Captcha(byte[] bytes, CancellationToken token) => scheduled
            ? throw new InvalidOperationException("需要验证码，请手动登录")
            : AskAsync($"{p.Name} · 请输入论坛验证码", bytes, token);
        void Pending(CookieContainer jar)
        {
            if (!ct.IsCancellationRequested && p.RememberLogin && Accounts.Any(a => a.Profile.Id == p.Id &&
                a.Profile.Username == p.Username && a.Profile.Method == p.Method)) Store.SaveSession(p, jar);
        }
        return manual ? workspace.Login.ManualPasswordAsync(p, password, Captcha, Pending, ct)
                      : workspace.Login.PasswordAsync(p, password, Captcha, Pending, ct);
    }
    async Task EnsureLoginAsync(AccountProfile p, bool scheduled, string? temporary, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (scheduled && (loggedOut.Contains(p.Id) || p.ExpectedUid.Length == 0)) throw new InvalidOperationException("定时执行前请先登录核对角色");
        if (sessions.IsReady(p.Id, p.ExpectedUid))
        {
            try { await sessions.SwitchAsync(p, ct); return; }
            catch (SessionVerificationFailure) { Log(p, "会话已失效，正在恢复"); }
        }
        var restored = await RestoreAsync(p, ct);
        var result = restored ?? await AuthenticateAsync(p, p.RememberLogin ? Store.Restore(p) : temporary, scheduled, ct);
        try
        {
            var (uid, _) = await sessions.IdentifyAsync(result.Session, ct);
            ct.ThrowIfCancellationRequested();
            var original = Accounts.Single(a => a.Profile.Id == p.Id).Profile;
            if (original.Username != p.Username || original.Method != p.Method || original.ExpectedUid != p.ExpectedUid ||
                (p.ExpectedUid.Length > 0 && uid != p.ExpectedUid) || Accounts.Any(a => a.Profile.Id != p.Id && a.Profile.ExpectedUid == uid))
            {
                Store.ForgetSession(p.Id);
                throw new SessionIdentityMismatch("UID 不符或角色已有配置，停止该账号。请手动登录核对。");
            }
            if (p.ExpectedUid.Length == 0)
            {
                var secret = p.RememberLogin ? Store.Restore(p) : null;
                original.ExpectedUid = uid;
                try { SaveProfiles(); } catch { original.ExpectedUid = ""; throw; }
                p.ExpectedUid = uid;
                if (secret != null) Store.Remember(original, secret);
                Accounts.Single(a => a.Profile == original).Refresh();
            }
            sessions.Attach(original, result.Session, uid);
        }
        catch { result.Session.Dispose(); throw; }
        loggedOut.Remove(p.Id); RememberSession(p, result);
    }
    void RememberSession(AccountProfile p, SignInResult result)
    {
        if (!p.RememberLogin) return;
        try { Store.SaveSession(p, result.Cookies, result.Until); }
        catch { Log(p, "登录成功，但未能加密保存会话"); }
    }
    [RelayCommand] Task LoginAsync(string mode)
    {
        if (!CanEdit || !Flush()) return Task.CompletedTask;
        return ExclusiveAsync(async ct =>
        {
            var source = Current.Profile;
            bool browser = mode == "browser";
            var input = source with { Username = LoginName, Method = Method, RememberLogin = Remember };
            SignInResult? saved = null;
            bool reconnect = false;
            if (!browser && !ChangingLogin && string.IsNullOrEmpty(Password))
            {
                try { saved = await RestoreAsync(input, ct); }
                catch (GameLoginPending) when (workspace.Mobile)
                {
                    // Older Android builds saved forum-only sessions. No password was submitted by RestoreAsync.
                    reconnect = true;
                    Status = "旧会话未连接游戏，正在重新登录论坛…";
                }
            }
            string? secret = browser ? null : Password;
            if (!browser && string.IsNullOrEmpty(secret) && Remember && !ChangingLogin)
            {
                // A valid restored session remains usable if an old password cannot be decrypted.
                try { secret = Store.Restore(input); }
                catch when (saved != null) { Log(source, "已恢复会话，无法读取旧密码"); }
            }
            if (reconnect && string.IsNullOrEmpty(secret))
                throw new InvalidOperationException("旧会话未连接游戏，请填写密码或使用浏览器登录。");
            var result = saved ?? (browser ? await workspace.Login.BrowserAsync(source, ct) : await AuthenticateAsync(input, secret, false, ct, manual: true));
            try
            {
                var identity = await sessions.IdentifyAsync(result.Session, ct);
                var (uid, name) = identity;
                ct.ThrowIfCancellationRequested();
                if ((saved != null || reconnect) && source.ExpectedUid.Length > 0 && source.ExpectedUid != uid)
                {
                    Store.ForgetSession(source.Id); throw new SessionIdentityMismatch("恢复的 UID 不符，请重新登录");
                }
                var existing = Accounts.FirstOrDefault(a => a.Profile.ExpectedUid == uid);
                bool add = existing == null && source.ExpectedUid.Length > 0;
                var target = existing ?? (add ? new AccountItem(this, new() { Enabled = !schedule.Enabled }) : Current);
                var p = target.Profile;
                var old = p with { };
                if (add || (existing == null && p.Name == "默认账号")) p.Name = name.Length == 0 ? "UID " + uid : name;
                p.ExpectedUid = uid;
                if (!browser)
                {
                    if (p.Method != input.Method) p.AlternateLogin = p.Username;
                    p.Method = input.Method; p.Username = input.Username; p.RememberLogin = input.RememberLogin;
                }
                else if (add) p.RememberLogin = Remember;
                if (add) Accounts.Add(target);
                try { SaveProfiles(); }
                catch
                {
                    if (add) Accounts.Remove(target);
                    (p.Name, p.ExpectedUid, p.Method, p.Username, p.AlternateLogin, p.RememberLogin) =
                        (old.Name, old.ExpectedUid, old.Method, old.Username, old.AlternateLogin, old.RememberLogin);
                    throw;
                }
                sessions.Attach(p, result.Session, uid); loggedOut.Remove(p.Id);
                target.Refresh(); Display(target);
                try
                {
                    if (!p.RememberLogin) Store.Forget(p.Id);
                    else if (!browser && !string.IsNullOrEmpty(secret)) Store.Remember(p, secret);
                    RememberSession(p, result);
                }
                catch { Log(p, "登录成功，但本机凭据保存或清理失败"); }
                Status = $"已核对 {p.Name} · UID {uid}"; Log(p, Status);
                await sessions.ClaimLoginRewardAsync(p, identity, line => Log(p, line), ct);
            }
            catch { result.Session.Dispose(); throw; }
        });
    }
    [RelayCommand] Task RosterAsync()
    {
        if (!ReadyForNetwork() || Draft?.Help != true) return Task.CompletedTask;
        return ExclusiveAsync(async ct =>
        {
            var p = Current.Profile;
            await EnsureLoginAsync(p, false, Password, ct);
            var session = await sessions.SwitchAsync(p, ct);
            var list = await FriendTasks.ReadRosterAsync(session, p.ExpectedUid, ct);
            Friends.Clear(); Current.FriendNames.Clear();
            foreach (var friend in list)
            {
                Friends.Add(friend);
                if (!string.IsNullOrWhiteSpace(friend.Name)) Current.FriendNames[friend.Uid] = friend.Name;
            }
            Draft?.RefreshWhitelist();
            SaveProfiles();
            OnPropertyChanged(nameof(FilteredFriends)); Status = $"已读取 {list.Length} 位好友";
        });
    }
    [RelayCommand] void PickFriend(FriendIdentity friend)
    {
        if (CanEdit && Draft?.Help == true) Draft.Uids = (Draft.Uids + "\n" + friend.Uid).Trim();
    }
    bool ReadyForNetwork()
    {
        if (!CanEdit || !Flush()) return false;
        if (!ChangingLogin) return true;
        Status = "请先登录核对新账号，避免误用当前角色的任务"; return false;
    }
}
