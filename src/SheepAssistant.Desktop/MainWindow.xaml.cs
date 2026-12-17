using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Globalization;
using System.Diagnostics;
using SheepAssistant.Core;

namespace SheepAssistant.Desktop;
public partial class MainWindow : Wpf.Ui.Controls.FluentWindow
{
    readonly ProfileStore store;
    readonly Func<CookieContainer, CancellationToken, Task<IGameSession>> resume;
    readonly MainViewModel vm;
    ObservableCollection<AccountProfile> profiles => vm.Profiles;
    readonly AccountSessions sessions = new();
    readonly QueueExecutionService execution;
    readonly ListCollectionView logView;
    AccountProfile? selected;
    PasswordLogin? pending;
    readonly DispatcherTimer reconnectExpiry = new() { Interval = TimeSpan.FromMinutes(2) };
    Guid pendingId;
    string pendingUser = "";
    LoginMethod loginMethod, pendingMethod;
    string alternateInput = "";
    string? filledUsername;
    bool busy => vm.IsBusy;
    bool configValid { get => vm.ConfigValid; set => vm.ConfigValid = value; }
    DailySchedule schedule = new();
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(10) };
    DateOnly? consideredDay;
    int modalDepth;
    readonly HashSet<Guid> loggedOut = [];
    internal LiveReorder TaskReorder { get; }
    internal LiveReorder AccountReorder { get; }
    List<string>? runLines;
    DesktopLifecycle? lifecycle;
    bool exitRequested, startupHandled, closed;
    readonly CancellationTokenSource lifetime = new();
    bool autoCheck = true;
    public MainWindow() : this(new ProfileStore()) { }
    public MainWindow(ProfileStore profileStore) : this(profileStore, ResumeForumAsync) { }
    internal MainWindow(ProfileStore profileStore, Func<CookieContainer, CancellationToken, Task<IGameSession>> resume)
    {
        store = profileStore;
        this.resume = resume;
        vm = new MainViewModel(Run, Log);
        InitializeComponent(); DataContext = vm;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.IsBusy)) { UpdateState(); UpdateIdentity(); } };
        execution = new(sessions);
        TaskTypes.ItemsSource = TaskRegistry.Default.All; TaskTypes.SelectedIndex = 0;
        logView = new ListCollectionView(vm.Logs) { Filter = item => MatchesLog((LogEntry)item) };
        Logs.ItemsSource = logView;
        SetupOverview();
        try { foreach (var p in store.Load()) profiles.Add(p); }
        catch { configValid = false; Log("配置读取失败；为避免覆盖原配置，保存和执行已禁用。"); }
        if (profiles.Count == 0) profiles.Add(new AccountProfile { Name = "默认账号" });
        Accounts.ItemsSource = profiles; Accounts.SelectedIndex = 0;
        TaskReorder = new LiveReorder(Tasks, node => Ancestor<DataGridRowHeader>(node) == null ? null : Ancestor<DataGridRow>(node),
            CommitTasks, (from, to) => MoveTask((TaskSpec)Tasks.Items[from], to));
        AccountReorder = new LiveReorder(Accounts, node => !busy && Ancestor<CheckBox>(node) == null ? Ancestor<ListBoxItem>(node) : null,
            () => !busy && CommitTasks(), (from, to) => { profiles.Move(from, to); TrySave(); });
        try { schedule = store.LoadSchedule(); } catch { Log("定时配置读取失败，定时运行已禁用。"); }
        timer.Tick += ScheduleTick; timer.Start();
        reconnectExpiry.Tick += (_, _) =>
        {
            ClearPending();
            Log("游戏重连已超时，请重新获取验证码登录。");
        };
        try { autoCheck = store.LoadAutoCheck(); } catch { autoCheck = false; }
        Loaded += async (_, _) =>
        {
            if (startupHandled) return; startupHandled = true;
            try { lifecycle = new DesktopLifecycle(() => Dispatcher.Invoke(ShowFromTray), () => Dispatcher.Invoke(vm.Cancel), () => Dispatcher.Invoke(ExitFromTray)); }
            catch { Log("系统托盘初始化失败，窗口关闭将直接退出。"); }
            if (lifecycle != null && Environment.GetCommandLineArgs().Contains("--tray")) Hide();
            if (configValid && profiles.Any(store.HasSession)) await Busy(RestoreAtStartupAsync);
            if (autoCheck) await CheckOnStartup();
        };
        UpdateState();
    }
    void OpenMenu(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.ContextMenu.PlacementTarget = button;
        button.ContextMenu.Placement = PlacementMode.Bottom;
        button.ContextMenu.IsOpen = true;
    }
    bool MatchesLog(LogEntry entry) => AllAccountLogs.IsChecked == true || entry.AccountId == null || selected?.Id == entry.AccountId;
    void LogScopeChanged(object sender, RoutedEventArgs e) => RefreshLogScope();
    void RefreshLogScope()
    {
        logView.Refresh();
        if (Logs.Items.Count > 0) Logs.ScrollIntoView(Logs.Items[Logs.Items.Count-1]);
    }
    void Log(string line) => AppendLog(null,line);
    void LogAccount(AccountProfile p, string line) => AppendLog(p.Id,$"[{p.Name}] {line}");
    void AppendLog(Guid? owner, string line)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(() => AppendLog(owner,line)); return; }
        var entry = new LogEntry(owner,DateTime.Now.ToString("HH:mm:ss") + "  " + line);
        vm.Logs.Add(entry); if (runLines is { Count: < 10000 }) runLines.Add(entry.Text);
        if (vm.Logs.Count > 2500) vm.Logs.RemoveAt(0);
        if (MatchesLog(entry)) Logs.ScrollIntoView(entry);
    }
    void LogsRightClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject node && Ancestor<ListBoxItem>(node) is { IsSelected: false } item)
            Logs.SelectedItem = item.DataContext;
    }
    void LogsKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        if (e.Key == Key.A) Logs.SelectAll();
        else if (e.Key == Key.C) CopySelectedLogs(sender, e);
        else return;
        e.Handled = true;
    }
    void SelectAllLogs(object sender, RoutedEventArgs e) => Logs.SelectAll();
    void CopyAllLogs(object sender, RoutedEventArgs e) => CopyLogs(Logs.Items.Cast<LogEntry>());
    void CopySelectedLogs(object sender, RoutedEventArgs e)
    {
        var selectedLines = Logs.SelectedItems.Cast<LogEntry>().ToHashSet();
        CopyLogs(Logs.Items.Cast<LogEntry>().Where(selectedLines.Contains));
    }
    void CopyLogs(IEnumerable<LogEntry> lines)
    {
        var text = string.Join(Environment.NewLine, lines.Select(entry => entry.Text));
        if (text.Length == 0) return;
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.ExternalException) { Log("剪贴板正忙，请稍后再复制。"); }
    }
    MessageBoxResult Confirm(string message, string title, MessageBoxImage icon = MessageBoxImage.Question)
    {
        modalDepth++;
        try { return MessageBox.Show(this, message, title, MessageBoxButton.YesNo, icon); }
        finally { modalDepth--; }
    }
    void Error(Exception e) => Log(e is OperationCanceledException ? "已停止，请核对在途请求的游戏状态。" :
        e is InvalidDataException or InvalidOperationException or ReadFailure ? e.Message : "操作未完成，请检查网络或本机配置。");
    void UpdateState()
    {
        AccountPanel.IsEnabled = vm.CanBrowse; Editor.IsEnabled = !busy && selected != null;
        SaveButton.IsEnabled = !busy && configValid;
        ScheduleButton.IsEnabled = !busy && configValid;
        ScheduleButton.Content = schedule.Enabled ? "定时 " + schedule.At.ToString("HH:mm") : "定时设置";
        StateDot.Fill = !configValid ? Brushes.IndianRed : busy ? Brushes.DarkOrange : (Brush)FindResource("Pine");
        Status.Text = vm.RunningQueue ? "运行中  ·  可切换账号查看进度" : busy ? "正在处理，请稍候" : configValid ? "就绪    ·    点击任务展开编辑，拖动行头调整顺序" : "配置异常，请修复 profiles.json 后重启";
        StopButton.Content = vm.RunningQueue ? "全部停止" : "停止";
    }
    async Task Busy(Func<CancellationToken, Task> action, bool queue = false)
    {
        if (busy) return;
        try { await vm.RunExclusiveAsync(action,queue); }
        catch (Exception e) { Error(e); }
        finally { UpdateState(); UpdateIdentity(); }
    }
    bool CommitTasks() => CloseEditor(true) && Tasks.CommitEdit(DataGridEditingUnit.Cell, true) && Tasks.CommitEdit(DataGridEditingUnit.Row, true);
    void ClearPending()
    {
        reconnectExpiry.Stop();
        if (pending?.ForumAuthenticated == true) Password.Clear();
        pending?.Dispose(); pending = null; pendingId = Guid.Empty; pendingUser = ""; CaptchaImage.Source = null; Captcha.Clear();
        Password.IsEnabled = Remember.IsEnabled = Captcha.IsEnabled = true;
        UpdateIdentity();
    }
    void UpdateIdentity()
    {
        vm.UpdateReadyAccounts(sessions);
        var ready = selected != null && vm.ReadyAccounts.Contains(selected.Id);
        IdentityBadge.Visibility = selected == null ? Visibility.Collapsed : Visibility.Visible;
        IdentityBadge.Background = ready ? (Brush)FindResource("Mint") : Brushes.WhiteSmoke;
        Identity.Foreground = (Brush)FindResource(ready ? "Pine" : "Quiet");
        LoginButton.Content = pending?.ForumAuthenticated == true ? "重连游戏" : ready ? "重新登录" : "登录";
        Identity.Text = selected == null ? "" : selected.ExpectedUid.Length == 0 ? "尚未绑定角色" :
            (ready ? "已登录" : "未登录") + "  ·  UID " + selected.ExpectedUid;
    }
    void SelectAccount(object sender, SelectionChangedEventArgs e)
    {
        if (!vm.CanBrowse || ReferenceEquals(Accounts.SelectedItem,selected)) return;
        if (!busy && !CommitTasks()) { Log("请先修正任务参数"); Accounts.SelectedItem = selected; return; }
        selected = Accounts.SelectedItem as AccountProfile;
        vm.SelectAccount(selected?.Id);
        RefreshLogScope();
        ProfileName.Text = selected?.Name ?? "";
        alternateInput = selected?.AlternateLogin ?? "";
        ShowLoginMethod(selected?.Method ?? LoginMethod.Username, selected?.Username ?? "");
        Tasks.ItemsSource = selected?.Tasks;
        if (vm.RunningQueue && selected != null && vm.AccountProgress.TryGetValue(selected.Id,out var state)) HighlightTask(state);
        UpdateIdentity(); UpdateState();
    }
    void ShowLoginMethod(LoginMethod method, string user, bool restore = true)
    {
        ClearPending(); Password.Clear(); Remember.IsChecked = false; filledUsername = null;
        loginMethod = method;
        ByUsername.IsChecked = method == LoginMethod.Username;
        ByEmail.IsChecked = method == LoginMethod.Email;
        LoginLabel.Text = method == LoginMethod.Email ? "邮箱地址" : "论坛用户名";
        Username.Text = user;
        Username.IsReadOnly = selected != null && selected.ExpectedUid.Length > 0 && selected.LoginFor(method).Length > 0;
        if (!restore || selected == null || method != selected.Method || user != selected.Username) return;
        FillRememberedPassword(selected);
    }
    void FillRememberedPassword(AccountProfile profile)
    {
        try
        {
            var secret = store.Restore(profile);
            if (secret != null) { Password.Password = secret; filledUsername = profile.Username; Remember.IsChecked = true; }
        }
        catch { Log("已保存密码无法解密，可手动输入。"); }
    }
    void ChooseLoginMethod(object sender, RoutedEventArgs e)
    {
        var method = sender == ByEmail ? LoginMethod.Email : LoginMethod.Username;
        if (busy || selected == null || method == loginMethod) return;
        var user = alternateInput;
        alternateInput = Username.Text.Trim();
        ShowLoginMethod(method, user);
        if (method != selected.Method && selected.ExpectedUid.Length > 0)
            Log("切换登录方式后，请重新获取验证码。核对角色 UID 一致后才会保存新的登录方式。");
        if (Username.IsReadOnly) Password.Focus(); else Username.Focus();
    }
    bool Apply()
    {
        if (selected == null || !configValid) return false;
        var name = ProfileName.Text.Trim(); var user = Username.Text.Trim();
        if (name.Length == 0) { Log("配置名不能为空"); return false; }
        if (selected.ExpectedUid.Length > 0)
        {
            var known = selected.LoginFor(loginMethod);
            if (known.Length > 0 && known != user) { Log("已绑定的登录账号不可修改，请新增配置。"); return false; }
            // Commit a different login identifier only after verifying the bound game UID.
            selected.Name = name; Accounts.Items.Refresh(); return true;
        }
        if (selected.Username != user || selected.Method != loginMethod)
        {
            try { store.Forget(selected.Id); store.ClearBrowser(selected.Id); } catch { Log("旧登录资料无法清除，未修改账号"); return false; }
            sessions.Detach(selected.Id); ClearPending();
        }
        selected.Name = name; selected.Method = loginMethod; selected.Username = user; Accounts.Items.Refresh(); return true;
    }
    void ApplyProfile(object s, RoutedEventArgs e) { if (Apply()) TrySave(); }
    bool TrySave(bool forRun = false)
    {
        if (!configValid || !CommitTasks()) { Log("配置或任务参数无效，未保存"); return false; }
        try
        {
            // The runner validates each account separately before it can issue requests.
            if (!forRun) foreach (var p in profiles) foreach (var t in p.Tasks) t.Options.Validate();
            store.Save(profiles);
            return true;
        }
        catch (Exception e) { Error(e); return false; }
    }
    void SaveClick(object s, RoutedEventArgs e) { if (Apply() && TrySave()) Log("配置已保存"); }
    void AddAccount(object s, RoutedEventArgs e)
    {
        if (!configValid || !CommitTasks()) return;
        var p = new AccountProfile { Name = "账号 " + (profiles.Count + 1) }; profiles.Add(p); Accounts.SelectedItem = p; TrySave();
    }
    void RemoveAccount(object s, RoutedEventArgs e)
    {
        if (!configValid || selected == null || !CommitTasks() || Confirm("删除该配置、会话和已保存的密码？", "确认") != MessageBoxResult.Yes) return;
        var p = selected;
        try { store.Forget(p.Id); store.ClearBrowser(p.Id); sessions.Detach(p.Id); profiles.Remove(p); Accounts.SelectedIndex = profiles.Count > 0 ? 0 : -1; TrySave(); } catch (Exception ex) { Error(ex); }
    }
    void MoveAccount(int delta)
    {
        if (busy || selected == null || !CommitTasks()) return;
        int i = profiles.IndexOf(selected), j = i + delta; if (j >= 0 && j < profiles.Count) { profiles.Move(i, j); TrySave(); }
    }
    void AccountUp(object s, RoutedEventArgs e) => MoveAccount(-1);
    void AccountDown(object s, RoutedEventArgs e) => MoveAccount(1);
    void RefreshTasks(TaskSpec? item = null) { Tasks.Items.Refresh(); Tasks.SelectedItem = item; TrySave(); }
    void Add(TaskKind kind) { if (selected == null || !CommitTasks()) return; var t = new TaskSpec { Kind = kind }; selected.Tasks.Add(t); RefreshTasks(t); }
    void AddRegisteredTask(object s, RoutedEventArgs e) { if (TaskTypes.SelectedItem is ITaskHandler handler) Add(handler.Kind); }
    void RemoveTask(object s, RoutedEventArgs e) { if (selected != null && CommitTasks() && Tasks.SelectedItem is TaskSpec t) { selected.Tasks.Remove(t); RefreshTasks(); } }
    void MoveTask(TaskSpec t, int j)
    {
        if (busy || selected == null || !CommitTasks()) return;
        var list = selected.Tasks; var i = list.IndexOf(t); if (i < 0 || j < 0 || j >= list.Count || i == j) return;
        list.RemoveAt(i); list.Insert(j, t); RefreshTasks(t);
    }
    void TaskUp(object s, RoutedEventArgs e) { if (selected != null && Tasks.SelectedItem is TaskSpec t) MoveTask(t, selected.Tasks.IndexOf(t) - 1); }
    void TaskDown(object s, RoutedEventArgs e) { if (selected != null && Tasks.SelectedItem is TaskSpec t) MoveTask(t, selected.Tasks.IndexOf(t) + 1); }
    static T? Ancestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node != null) { if (node is T t) return t; node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node); }
        return null;
    }
    void TaskMouseDown(object s, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject node || Ancestor<DataGridRow>(node)?.Item is not TaskSpec t) return;
        if (Ancestor<DataGridCell>(node)?.Column is DataGridTextColumn { Binding: Binding { ConverterParameter: string field } })
        {
            e.Handled = true;
            OpenEditor(t,field);
        }
    }
    async void PrepareLogin(object s, RoutedEventArgs e)
    {
        var user = Username.Text.Trim();
        if (user.Length == 0) { Log("请填写" + LoginLabel.Text); Username.Focus(); return; }
        if (loginMethod == LoginMethod.Email && (!System.Net.Mail.MailAddress.TryCreate(user, out var email) || email.Address != user))
        { Log("请输入完整的邮箱地址"); Username.Focus(); return; }
        if (!Apply() || selected == null || !TrySave()) return;
        var p = selected; ClearPending();
        await Busy(async ct =>
        {
            var form = new PasswordLogin(new System.Windows.Interop.WindowInteropHelper(this).Handle, store.PasswordLoginFolder(p.Id), Log);
            try
            {
                var bytes = await form.PrepareAsync(ct); ct.ThrowIfCancellationRequested();
                if (bytes.Length > 0)
                {
                    var image = new BitmapImage(); image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad;
                    using var stream = new MemoryStream(bytes); image.StreamSource = stream; image.EndInit(); image.Freeze(); CaptchaImage.Source = image;
                }
                pending = form; pendingId = p.Id; pendingUser = user; pendingMethod = loginMethod;
                Log((form.UsingBrowser ? "独立浏览器登录表单已就绪" : "未安装 WebView2，使用 HTTP 表单") +
                    (form.NeedsCode ? "，请输入图中的验证码。" : "，本次无需验证码。"));
            }
            catch { form.Dispose(); throw; }
        });
        if (pending == null) return;
        if (Remember.IsChecked == true && Password.Password.Length == 0 && p.Method == loginMethod && p.Username == user)
            FillRememberedPassword(p);
        if (Password.Password.Length == 0) Password.Focus();
        else if (pending.NeedsCode) Captcha.Focus();
        else LoginButton.Focus();
    }
    void CaptchaKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.IsRepeat || busy) return;
        e.Handled = true;
        Login(sender,e);
    }
    async Task<bool> BindVerifiedAsync(AccountProfile p, IGameSession session, CancellationToken ct,
        (LoginMethod Method, string User)? login = null)
    {
        var (uid, name) = await sessions.IdentifyAsync(session, ct);
        if (p.ExpectedUid.Length > 0 && uid != p.ExpectedUid) throw new InvalidDataException("角色 UID 与配置不符，登录未切换");
        if (profiles.Any(x => x.Id != p.Id && x.ExpectedUid == uid)) throw new InvalidDataException("此角色已绑定其他账号");
        if (p.ExpectedUid.Length == 0 && Confirm($"确认绑定角色 {name}（UID {uid}）？", "核对角色") != MessageBoxResult.Yes) return false;
        ct.ThrowIfCancellationRequested();
        var previous = (p.ExpectedUid, p.Username, p.Method, p.AlternateLogin);
        p.ExpectedUid = uid;
        if (login is { } verified)
        {
            if (p.Method != verified.Method) p.AlternateLogin = p.Username;
            p.Method = verified.Method;
            p.Username = verified.User;
        }
        if (!TrySave())
        {
            (p.ExpectedUid, p.Username, p.Method, p.AlternateLogin) = previous;
            throw new InvalidOperationException("无法保存 UID，未建立会话");
        }
        sessions.Attach(p, session, uid); loggedOut.Remove(p.Id);
        alternateInput = p.AlternateLogin;
        if (login == null) ShowLoginMethod(p.Method, p.Username, restore:false);
        else Username.IsReadOnly = true;
        LogAccount(p,"登录成功 · " + name + " · UID " + uid); return true;
    }
    async void BrowserLoginClick(object s, RoutedEventArgs e)
    {
        if (busy || !Apply() || selected == null || !TrySave()) return;
        var p = selected; ClearPending(); Password.Clear();
        await Busy(async ct =>
        {
            var dialog = new BrowserLoginWindow(store.BrowserFolder(p.Id)) { Owner = this };
            using var cancel = ct.Register(() => Dispatcher.BeginInvoke(new Action(() => { if (dialog.IsVisible) dialog.Close(); })));
            if (dialog.ShowDialog() != true || dialog.Session is not IGameSession session) return;
            bool attached = false;
            try { attached = await BindVerifiedAsync(p,session,ct); }
            finally { if (!attached) session.Dispose(); }
        });
    }
    void ClearBrowserClick(object s, RoutedEventArgs e)
    {
        if (busy || selected == null || Confirm("清除此账号的专属浏览器资料及当前会话？下次需重新登录。", "清除浏览器登录") != MessageBoxResult.Yes) return;
        sessions.Detach(selected.Id); loggedOut.Add(selected.Id); ClearPending(); UpdateIdentity();
        try { store.ForgetSession(selected.Id); store.ClearBrowser(selected.Id); Log("专属浏览器资料及自动恢复的登录状态已清除"); }
        catch { Log("浏览器资料尚未释放，请关闭助手后重试清除"); }
    }
    async void Login(object s, RoutedEventArgs e)
    {
        if (busy || selected == null || pending == null || pendingId != selected.Id || pendingMethod != loginMethod || pendingUser != Username.Text.Trim())
        { Log("请先为当前账号获取验证码"); return; }
        if (!pending.ForumAuthenticated && Password.Password.Length == 0) { Log("请填写密码"); Password.Focus(); return; }
        if (pending.NeedsCode && string.IsNullOrWhiteSpace(Captcha.Text)) { Log("请输入验证码"); Captcha.Focus(); return; }
        var p = selected; var form = pending; pending = null;
        var user = pendingUser; var method = pendingMethod;
        var password = Password.Password; var code = Captcha.Text; bool remember = Remember.IsChecked == true;
        Password.Clear(); ClearPending();
        await Busy(async ct =>
        {
            IGameSession? session = null;
            try
            {
                session = form.ForumAuthenticated
                    ? await form.ReconnectAsync(ct)
                    : await form.LoginAsync(user, password, code, ct, method, remember);
                if (!await BindVerifiedAsync(p,session,ct,(method,user))) return;
                session = null;
                try
                {
                    if (remember)
                    {
                        store.Remember(p, password);
                        store.SaveSession(p, form.SessionCookies);
                        Log("已加密保存登录状态，下次启动将自动核对角色。");
                    }
                    else store.Forget(p.Id);
                }
                catch { Log("登录成功，但密码或登录状态未能保存或清除。"); }
            }
            catch (Exception ex) when (form.ForumAuthenticated && !ct.IsCancellationRequested && ex is GameLoginPending or ReadFailure)
            {
                pending = form; pendingId = p.Id; pendingUser = user; pendingMethod = method;
                if (remember) Password.Password = password;
                Password.IsEnabled = Remember.IsEnabled = Captcha.IsEnabled = false;
                reconnectExpiry.Start();
                Log(ex.Message);
                Log("2 分钟内可点「重连游戏」，无需重新输入密码和验证码。切换账号将结束本次重连。");
            }
            finally
            {
                session?.Dispose();
                if (pending != form) form.Dispose();
            }
        });
    }
    void Logout(object s, RoutedEventArgs e)
    {
        if (selected == null) return;
        sessions.Detach(selected.Id); loggedOut.Add(selected.Id); ClearPending(); Password.Clear(); UpdateIdentity();
        try { store.ForgetSession(selected.Id); Log("已退出登录并清除自动恢复状态，已记住的密码仍保留。"); }
        catch { Log("已退出当前会话，但本机登录状态清除失败，请检查存储权限。"); }
    }
    void UsernameChanged(object s, TextChangedEventArgs e)
    {
        if (pending != null && Username.Text.Trim() != pendingUser) ClearPending();
        if (filledUsername != null && Username.Text.Trim() != filledUsername) { filledUsername = null; Password.Clear(); Remember.IsChecked = false; }
    }
    void RememberClick(object s,RoutedEventArgs e)
    {
        if (Remember.IsChecked == true || selected == null) return;
        try { store.Forget(selected.Id); Log("已取消记住密码并删除本机密码和登录状态"); }
        catch (Exception ex) { Error(ex); }
    }
    void ImportLegacyClick(object s,RoutedEventArgs e)
    {
        if (busy || selected == null || selected.ExpectedUid.Length > 0) { Log("请选择尚未绑定 UID 的账号配置"); return; }
        if (!File.Exists(ProfileStore.LegacyFile)) { Log("未找到旧版 forum.bin"); return; }
        if (Confirm("读取当前 Windows 用户的旧版加密凭据并填入登录框？不会自动登录或删除旧文件。","导入旧版凭据") != MessageBoxResult.Yes) return;
        try
        {
            var (user,password) = ProfileStore.ReadLegacy(ProfileStore.LegacyFile);
            alternateInput = ""; ShowLoginMethod(LoginFields.Infer(user), user, restore:false);
            Password.Password = password; filledUsername = user;
            Remember.IsChecked = false; ClearPending(); Log("旧版凭据已填入，请获取验证码并核对角色");
        }
        catch { Log("无法读取旧版凭据，请手动输入"); }
    }
    void ForgetPassword(object s, RoutedEventArgs e)
    {
        if (selected == null) return;
        try { store.Forget(selected.Id); Password.Clear(); Remember.IsChecked = false; Log("已清除该账号的本机密码和登录状态"); } catch (Exception ex) { Error(ex); }
    }
    internal async Task RestoreAtStartupAsync(CancellationToken ct)
    {
        foreach (var p in profiles.Where(store.HasSession))
        {
            ct.ThrowIfCancellationRequested();
            LogAccount(p,"正在恢复登录状态…");
            try
            {
                if (!await ResumeSavedAsync(p, ct)) LogAccount(p,"登录状态已失效，请手动登录。");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (SessionIdentityMismatch) { LogAccount(p,"角色 UID 不符，已阻止恢复。"); }
            catch (ReadFailure) { LogAccount(p,"暂时无法连接，可稍后恢复已保存账号。"); }
            catch { LogAccount(p,"登录状态未通过验证，请重新登录。"); }
        }
    }
    static async Task<IGameSession> ResumeForumAsync(CookieContainer jar, CancellationToken ct)
    {
        using var login = new ForumLogin(jar);
        return await login.ResumeAsync(ct);
    }
    async Task<bool> ResumeSavedAsync(AccountProfile p, CancellationToken ct)
    {
        var jar = store.RestoreSession(p, out var until);
        if (jar == null) return false;
        IGameSession? session = null;
        try
        {
            // Only reuse the existing forum session. Never submit a password at startup.
            session = await resume(jar, ct);
            var (uid, _) = await sessions.IdentifyAsync(session, ct);
            ct.ThrowIfCancellationRequested();
            if (uid != p.ExpectedUid)
            {
                store.ForgetSession(p.Id);
                throw new SessionIdentityMismatch("角色 UID 不符，停止恢复");
            }
            sessions.Attach(p, session, uid); session = null;
            loggedOut.Remove(p.Id);
            UpdateIdentity();
            LogAccount(p,"已恢复登录，角色核对通过。");
            try { store.SaveSession(p, jar, until); }
            catch { LogAccount(p,"登录状态已恢复，但未能更新本机副本。"); }
            return true;
        }
        catch (Exception e) when (e is InvalidDataException or GameLoginPending) { return false; }
        finally { session?.Dispose(); }
    }
    Task RestoreAccountsAsync(CancellationToken ct) => RestoreAccountsAsync(profiles, ct, false);
    async Task RestoreAccountsAsync(IEnumerable<AccountProfile> plan, CancellationToken ct, bool scheduled)
    {
        foreach (var p in plan.Where(p => p.Enabled && p.Tasks.Any(t => t.Enabled)))
        {
            ct.ThrowIfCancellationRequested();
            if (scheduled && loggedOut.Contains(p.Id)) throw new InvalidOperationException(p.Name + " 已手动退出，请先登录");
            if (sessions.IsReady(p.Id, p.ExpectedUid))
            {
                try { await sessions.SwitchAsync(p, ct); continue; }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (SessionVerificationFailure) { LogAccount(p,"会话未通过验证，尝试重新登录"); }
            }
            if (p.ExpectedUid.Length == 0) throw new InvalidOperationException(p.Name + " 尚未绑定 UID，请手动登录");
            if (await ResumeSavedAsync(p, ct)) continue;
            var password = store.Restore(p);
            if (string.IsNullOrEmpty(password)) throw new InvalidOperationException(p.Name + " 未保存密码，请手动登录");
            var cookies = new CookieContainer(300, 100, 8192);
            using var form = new ForumLogin(cookies);
            var challenge = await form.PrepareAsync(ct);
            if (challenge.Length != 0) throw new InvalidOperationException(p.Name + " 需要验证码，请手动登录");
            IGameSession? session = null;
            try
            {
                session = await form.LoginAsync(p.Username, password, "", ct, p.Method, remember:true);
                var (uid, _) = await sessions.IdentifyAsync(session, ct);
                if (uid != p.ExpectedUid) throw new InvalidOperationException(p.Name + " UID 不符，停止恢复");
                sessions.Attach(p, session, uid); loggedOut.Remove(p.Id); session = null; LogAccount(p,"会话已恢复");
                try { store.SaveSession(p, cookies); }
                catch { LogAccount(p,"登录成功，但登录状态未能保存。"); }
            }
            finally { session?.Dispose(); }
        }
    }
    async void RestoreAccountsClick(object s, RoutedEventArgs e)
    {
        if (!Apply() || !TrySave()) return;
        if (Confirm("恢复所有勾选且有任务的账号。优先核对已保存的登录状态，失效时尝试已保存的密码。需要验证码时停止。", "恢复会话") != MessageBoxResult.Yes) return;
        await Busy(RestoreAccountsAsync);
    }
    void HistoryClick(object s, RoutedEventArgs e)
    {
        try { Directory.CreateDirectory(store.HistoryFolder); Process.Start(new ProcessStartInfo(store.HistoryFolder) { UseShellExecute = true }); }
        catch (Exception ex) { Error(ex); }
    }
    (Window Dialog, Button Save) SettingsDialog(string title, string note, params FrameworkElement[] fields)
    {
        var dialog = new Window
        {
            Owner = this, Title = title, Width = 460, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            Background = Brushes.White, FontFamily = FontFamily, FontSize = FontSize, Foreground = (Brush)FindResource("Ink")
        };
        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        dialog.Content = panel;
        foreach (var field in fields)
        {
            if (field is CheckBox box)
            {
                box.Style = (Style)FindResource("Tick");
                box.Content = new TextBlock { Text = box.Content.ToString(), Margin = new Thickness(8, 0, 0, 0) };
            }
            field.Margin = new Thickness(0, 0, 0, 16);
            panel.Children.Add(field);
        }
        panel.Children.Add(new Border
        {
            Background = (Brush)FindResource("Mint"), CornerRadius = new CornerRadius(8), Padding = new Thickness(13, 11, 13, 11),
            Child = new TextBlock { Text = note, TextWrapping = TextWrapping.Wrap, LineHeight = 21, Foreground = (Brush)FindResource("Pine") }
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var save = new Button { Content = "保存", Style = (Style)FindResource("Primary"), Width = 84, IsDefault = true };
        buttons.Children.Add(new Button { Content = "取消", Style = (Style)FindResource("Action"), Width = 76, Margin = new Thickness(0, 0, 9, 0), IsCancel = true });
        buttons.Children.Add(save);
        panel.Children.Add(buttons);
        return (dialog, save);
    }
    void ScheduleClick(object s, RoutedEventArgs e)
    {
        if (busy || !configValid) return;
        var enabled = new CheckBox { Content = "启用每日定时联网执行", IsChecked = schedule.Enabled };
        var at = new TextBox { Text = schedule.At.ToString("HH:mm"), Style = (Style)FindResource("Field") };
        var restore = new CheckBox { Content = "必要时使用已保存密码恢复账号（不自动输入验证码）", IsChecked = schedule.RestoreSavedAccounts };
        var timeField = new StackPanel();
        timeField.Children.Add(new TextBlock { Text = "本机时间（HH:mm）", Style = (Style)FindResource("Caption"), Margin = new Thickness(0, 0, 0, 6) });
        timeField.Children.Add(at);
        var (dialog, save) = SettingsDialog("每日定时执行",
            "请保持助手运行。到点后 5 分钟内空闲时，已保存的勾选账号并行执行各自的任务。单个账号失败不影响其他账号。执行可能消耗游戏资源，过期不补跑，失败不重试。",
            enabled, timeField, restore);
        save.Click += (_, _) =>
        {
            if (!TimeOnly.TryParseExact(at.Text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) { MessageBox.Show(dialog, "时间格式应为 HH:mm"); return; }
            var next = new DailySchedule { Enabled = enabled.IsChecked == true, At = time, RestoreSavedAccounts = restore.IsChecked == true };
            if (next.Enabled && MessageBox.Show(dialog, "确认允许每天自动执行联网写入任务？", "定时授权", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            try { store.SaveSchedule(next); schedule = next; UpdateState(); dialog.DialogResult = true; }
            catch (Exception ex) { Error(ex); }
        };
        dialog.ShowDialog();
    }
    async void ScheduleTick(object? s, EventArgs e)
    {
        if (busy || modalDepth != 0 || !configValid || pending != null || !IsLoaded || !IsEnabled || schedule.DueDay(DateTime.Now) is not DateOnly day) return;
        if (consideredDay == day) return;
        // Do not start unattended work while a dialog is open or another window is active.
        if (Application.Current.Windows.OfType<Window>().Any(w => w != this && w.IsVisible)) return;
        consideredDay = day;
        try
        {
            if (!store.Claim(day)) return;
            // Use the persisted plan, not half-edited UI data.
            var plan = store.Load();
            Log("每日定时触发");
            await RunPlan(true, false, plan, true);
        }
        catch (Exception ex) { Error(ex); }
    }
    async Task Run(bool execute, bool demo)
    {
        if (busy || !configValid || !Apply() || !TrySave(forRun:true)) return;
        if (execute && !demo && Confirm("勾选的账号将并行执行，各账号按自己的任务顺序运行。个别账号失败时其他账号会继续，可能消耗游戏资源。确认继续？", "确认联网执行", MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        await RunPlan(execute, demo, profiles, false);
    }
    void HighlightTask(QueueProgress state)
    {
        if (state.AccountId != selected?.Id) return;
        var task = selected.Tasks.FirstOrDefault(t => t.Id == state.TaskId);
        Tasks.SelectedItem = task;
        if (task != null) Tasks.ScrollIntoView(task);
    }
    void ReportAccount(QueueProgress state)
    {
        vm.Report(state);
        HighlightTask(state);
        if (state.Phase == QueuePhase.Failed) UpdateIdentity();
    }
    internal async Task RunPlan(bool execute, bool demo, IEnumerable<AccountProfile> source, bool scheduled)
    {
        var snapshot = source.Select(p => p with { Tasks = p.Tasks.Select(t => t with { Options = t.Options with { } }).ToList() }).ToArray();
        var started = DateTimeOffset.Now; var mode = demo ? "离线模拟" : scheduled ? "每日定时" : execute ? "联网执行" : "联网预览";
        await Busy(async ct =>
        {
            runLines = []; var outcome = "失败";
            try
            {
                Log(mode + (demo ? "（不连接服务器，状态每轮重置）" : execute ? "" : "（不发送写请求）"));
                await execution.RunAsync(snapshot,execute,demo,LogAccount,ReportAccount,ct,
                    scheduled && schedule.RestoreSavedAccounts ? (p,token) => RestoreAccountsAsync([p],token,true) : null);
                ct.ThrowIfCancellationRequested(); Log("队列完成"); outcome = "成功";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { outcome = "停止"; Error(new OperationCanceledException(ct)); }
            catch (Exception ex)
            {
                if (vm.AccountProgress.Values.Any(p => p.Phase == QueuePhase.TaskCompleted && p.Completed == p.Total)) outcome = "部分失败";
                Error(ex);
            }
            finally
            {
                vm.Finish(outcome); var lines = runLines?.ToArray() ?? []; runLines = null;
                try { store.SaveHistory(new RunHistory(Guid.NewGuid(), started, DateTimeOffset.Now, mode, outcome, snapshot.Where(p => p.Enabled && p.Tasks.Any(t => t.Enabled)).Select(p => p.Name).ToArray(), lines)); }
                catch { Log("运行历史写入失败，请检查本机存储"); }
            }
        },queue:true);
    }
    void ShowFromTray() { Show(); if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal; Activate(); }
    void ExitFromTray() { if (modalDepth != 0 || Application.Current.Windows.OfType<Window>().Any(w => w != this && w.IsVisible)) return; exitRequested = true; Close(); }
    async Task CheckOnStartup()
    {
        try
        {
            var release = await ReleaseUpdate.CheckAsync(lifetime.Token);
            if (!closed && release != null) { Log("发现新版 " + release.Version + "，点击检查更新下载安装"); lifecycle?.Notify("发现新版本 " + release.Version); }
        }
        catch (OperationCanceledException) { }
        catch { if (!closed) Log("启动时版本检查未完成，可手动检查更新。"); }
    }
    async void UpdateClick(object s, RoutedEventArgs e)
    {
        if (busy || !configValid) return;
        string? next = null;
        await Busy(async ct =>
        {
            var release = await ReleaseUpdate.CheckAsync(ct);
            if (release == null) { Log("没有可用的正式更新"); return; }
            if (Confirm("发现版本 " + release.Version + "，下载并校验后重启？旧版本文件保留。", "软件更新") != MessageBoxResult.Yes) return;
            next = await ReleaseUpdate.StageAsync(release,ct); Log("更新下载及校验完成");
        });
        if (next == null) return;
        if (!Apply() || !TrySave()) { Log("配置未保存，不启动新版"); return; }
        try
        {
            var info = new ProcessStartInfo(next) { UseShellExecute = false };
            info.ArgumentList.Add("--wait-for-pid"); info.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            Process.Start(info); exitRequested = true; Close();
        }
        catch (Exception ex) { Error(ex); }
    }
    void BackgroundClick(object s, RoutedEventArgs e)
    {
        if (busy) return;
        var startup = new CheckBox { Content = "登录 Windows 时启动到系统托盘" };
        var check = new CheckBox { Content = "启动时自动检查正式更新", IsChecked = autoCheck };
        try { startup.IsChecked = DesktopLifecycle.AutoStart; } catch (Exception ex) { Error(ex); }
        var (dialog, save) = SettingsDialog("后台设置", "关闭窗口后助手会隐藏到托盘，定时任务仍可运行。要完全退出，请右键点击托盘图标，选择“退出”。", startup, check);
        save.Click += (_,_) => { try { DesktopLifecycle.SetAutoStart(startup.IsChecked == true); store.SaveAutoCheck(check.IsChecked == true); autoCheck = check.IsChecked == true; dialog.Close(); } catch(Exception ex) { Error(ex); } };
        dialog.ShowDialog();
    }
    void OnClosing(object? s, CancelEventArgs e)
    {
        if (!exitRequested && lifecycle != null) { e.Cancel = true; Hide(); return; }
        if (busy) { e.Cancel = true; exitRequested = false; vm.Cancel(); Log("请在停止完成后从托盘退出"); return; }
        if (configValid && !TrySave() && Confirm("配置未保存，仍然退出？", "确认") != MessageBoxResult.Yes) { e.Cancel = true; exitRequested = false; return; }
        closed = true; lifetime.Cancel(); timer.Stop(); ClearPending(); sessions.Dispose(); lifecycle?.Dispose();
    }
}
