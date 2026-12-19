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
    readonly DispatcherTimer autoSave = new() { Interval = TimeSpan.FromMilliseconds(500) };
    bool loadingAccount, accountEdited;
    LoginMethod loginMethod;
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
    bool closeAfterStop, startupHandled, closed;
    readonly CancellationTokenSource lifetime = new();
    bool autoCheck = true;
    public MainWindow() : this(new ProfileStore()) { }
    public MainWindow(ProfileStore profileStore) : this(profileStore, ResumeForumAsync) { }
    internal MainWindow(ProfileStore profileStore, Func<CookieContainer, CancellationToken, Task<IGameSession>> resume,
        PasswordSignIn? signIn = null)
    {
        store = profileStore;
        this.resume = resume;
        this.signIn = signIn ?? SignInAsync;
        vm = new MainViewModel(Run, Log);
        InitializeComponent(); DataContext = vm;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.IsBusy)) { UpdateState(); UpdateIdentity(); } };
        execution = new(sessions);
        SetupTaskMenu();
        logView = new ListCollectionView(vm.Logs) { Filter = item => MatchesLog((LogEntry)item) };
        Logs.ItemsSource = logView;
        SetupOverview();
        try { foreach (var p in store.Load()) profiles.Add(p); }
        catch { configValid = false; Log("配置读取失败；为避免覆盖原配置，保存和执行已禁用。"); }
        if (profiles.Count == 0) profiles.Add(new AccountProfile { Name = "默认账号" });
        Accounts.ItemsSource = profiles; Accounts.SelectedIndex = 0;
        ProfileName.TextChanged += AccountEdited;
        Username.TextChanged += AccountEdited;
        Password.PasswordChanged += AccountEdited;
        autoSave.Tick += (_,_) => { if (!busy) FlushEdits(background:true); };
        TaskReorder = new LiveReorder(Tasks, node => Ancestor<DataGridRowHeader>(node) == null ? null : Ancestor<DataGridRow>(node),
            () => vm.CanEdit && CommitTasks(), (from, to) => MoveTask((TaskSpec)Tasks.Items[from], to));
        AccountReorder = new LiveReorder(Accounts, node => !busy && Ancestor<CheckBox>(node) == null ? Ancestor<ListBoxItem>(node) : null,
            () => !busy && CommitTasks(), (from, to) => { profiles.Move(from, to); TrySave(); });
        try { schedule = store.LoadSchedule(); } catch { Log("定时配置读取失败，定时运行已禁用。"); }
        timer.Tick += ScheduleTick;
        timer.Tick += DispatchTick;
        timer.Start();
        try { autoCheck = store.LoadAutoCheck(); } catch { autoCheck = false; }
        Loaded += async (_, _) =>
        {
            if (startupHandled) return; startupHandled = true;
            if (autoCheck && !closeAfterStop && !closed) await CheckOnStartup();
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
        try
        {
            return WorkspaceDialog.ShowMessage(this, title, message, confirm: true, warning: icon == MessageBoxImage.Warning)
                ? MessageBoxResult.Yes : MessageBoxResult.No;
        }
        finally { modalDepth--; }
    }
    void Error(Exception e) => Log(e is OperationCanceledException ? "已停止，请核对在途请求的游戏状态。" :
        e is InvalidDataException or InvalidOperationException or ReadFailure ? e.Message : "操作未完成，请检查网络或本机配置。");
    void UpdateState()
    {
        AccountPanel.IsEnabled = vm.CanBrowse; Editor.IsEnabled = !busy && selected != null;
        if (!configValid) SaveState.Text = "自动保存已停用";
        ScheduleButton.IsEnabled = !busy && configValid;
        ScheduleButton.Content = schedule.Enabled ? "定时 " + schedule.At.ToString("HH:mm") : "定时设置";
        StateDot.Fill = !configValid ? Brushes.IndianRed : busy ? Brushes.DarkOrange : (Brush)FindResource("Pine");
        Status.Text = vm.RunningQueue ? "运行中  ·  可切换账号查看进度" : busy ? "正在处理，请稍候" : configValid ? "就绪    ·    左键设置任务，右键更多操作，拖动行头排序" : "配置异常，请修复 profiles.json 后重启";
        StopButton.Content = vm.RunningQueue ? "全部停止" : "停止";
    }
    async Task Busy(Func<CancellationToken, Task> action, bool queue = false)
    {
        if (busy || closeAfterStop || closed) return;
        try { await vm.RunExclusiveAsync(action,queue); }
        catch (Exception e) { Error(e); }
        finally
        {
            UpdateState(); UpdateIdentity();
            // Cancellation can complete inline inside Closing. Wait for that event to return.
            if (closeAfterStop) _ = Dispatcher.InvokeAsync(() => { if (!closed && closeAfterStop) Close(); });
        }
    }
    void UpdateIdentity()
    {
        vm.UpdateReadyAccounts(sessions);
        UpdateDispatchState();
        var ready = selected != null && vm.ReadyAccounts.Contains(selected.Id);
        if (CurrentEditor is { } editor) editor.CanPickMineFriends = ready;
        IdentityBadge.Visibility = selected == null ? Visibility.Collapsed : Visibility.Visible;
        IdentityBadge.Background = ready ? (Brush)FindResource("Mint") : Brushes.WhiteSmoke;
        Identity.Foreground = (Brush)FindResource(ready ? "Pine" : "Quiet");
        Identity.Text = selected == null ? "" : ready ? "已登录  ·  UID " + selected.ExpectedUid :
            store.HasSession(selected) ? "已保存登录状态  ·  执行时恢复" :
            store.HasPassword(selected) ? "已记住密码  ·  执行时自动登录" : "填写账号密码后自动保存";
    }
    void SelectAccount(object sender, SelectionChangedEventArgs e)
    {
        if (!vm.CanBrowse || ReferenceEquals(Accounts.SelectedItem,selected)) return;
        if (!busy && selected != null && profiles.Contains(selected) && !FlushEdits())
        { Accounts.SelectedItem = selected; return; }
        DisplayAccount(Accounts.SelectedItem as AccountProfile);
    }
    void DisplayAccount(AccountProfile? profile, bool restore = true)
    {
        autoSave.Stop();
        accountEdited = false;
        SaveState.Text = "自动保存";
        loadingAccount = true;
        selected = profile;
        vm.SelectAccount(selected?.Id);
        RefreshLogScope();
        ProfileName.Text = selected?.Name ?? "";
        alternateInput = selected?.AlternateLogin ?? "";
        ShowLoginMethod(selected?.Method ?? LoginMethod.Username, selected?.Username ?? "", restore);
        loadingAccount = false;
        BindTasks();
        if (vm.RunningQueue && selected != null && vm.AccountProgress.TryGetValue(selected.Id,out var state)) HighlightTask(state);
        UpdateIdentity(); UpdateState();
    }
    void ShowLoginMethod(LoginMethod method, string user, bool restore = true)
    {
        Password.Clear(); Remember.IsChecked = selected?.RememberLogin ?? true; filledUsername = null;
        loginMethod = method;
        ByUsername.IsChecked = method == LoginMethod.Username;
        ByEmail.IsChecked = method == LoginMethod.Email;
        LoginLabel.Text = method == LoginMethod.Email ? "邮箱地址" : "论坛用户名";
        Username.Text = user;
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
        if (!FlushEdits())
        {
            ByUsername.IsChecked = loginMethod == LoginMethod.Username;
            ByEmail.IsChecked = loginMethod == LoginMethod.Email;
            return;
        }
        var user = alternateInput;
        alternateInput = Username.Text.Trim();
        loadingAccount = true;
        ShowLoginMethod(method, user);
        loadingAccount = false;
        AccountEdited(sender,e);
        Username.Focus();
    }
    bool Apply(bool saveLogin = true)
    {
        if (selected == null || !configValid) return false;
        var name = ProfileName.Text.Trim(); var user = Username.Text.Trim();
        if (!saveLogin && name.Length == 0) name = selected.Name;
        if (name.Length == 0) { Log("配置名不能为空"); return false; }
        if (selected.Name != name)
        {
            selected.Name = name;
            Accounts.Items.Refresh();
        }
        if (!saveLogin || user.Length == 0) return true;
        if (selected.Username != user || selected.Method != loginMethod)
        {
            // A different login typed over an existing account must be verified before replacing it.
            if (selected.Username.Length > 0 && selected.ExpectedUid.Length > 0 && selected.LoginFor(loginMethod) != user)
            {
                Log("账号已改动，请点「登录」核对角色，或点「+」新建配置。");
                return false;
            }
            if (selected.Method != loginMethod) selected.AlternateLogin = selected.Username;
            selected.Method = loginMethod;
            selected.Username = user;
        }
        selected.RememberLogin = Remember.IsChecked == true;
        return SavePassword(selected);
    }
    bool SavePassword(AccountProfile profile)
    {
        if (Remember.IsChecked != true || Password.Password.Length == 0) return true;
        try
        {
            store.Remember(profile, Password.Password);
            filledUsername = profile.Username;
            return true;
        }
        catch { Log("无法加密保存密码，请检查本机配置。"); return false; }
    }
    void AccountEdited(object sender, RoutedEventArgs e)
    {
        if (loadingAccount || busy || closed || !configValid || selected == null) return;
        accountEdited = true;
        QueueSave();
    }
    void AccountEnabledChanged(object sender, RoutedEventArgs e) => QueueSave();
    void QueueSave()
    {
        if (closed || !configValid) return;
        SaveState.Text = "待保存";
        autoSave.Stop();
        autoSave.Start();
    }
    bool FlushEdits(bool background = false)
    {
        if (!autoSave.IsEnabled && !accountEdited && CurrentEditor?.IsDirty != true) return true;
        autoSave.Stop();
        if (!configValid || selected == null) return false;
        var user = Username.Text.Trim();
        // Unverified input for a different account must not replace this role's saved login.
        bool switching = selected.ExpectedUid.Length > 0 && selected.Username.Length > 0 &&
            user.Length > 0 && (selected.Username != user || selected.Method != loginMethod);
        bool missingName = accountEdited && ProfileName.Text.Trim().Length == 0;
        if (accountEdited && !missingName && !Apply(saveLogin:!switching))
        {
            SaveState.Text = "保存失败";
            return false;
        }
        // An unfinished field keeps its last valid value on disk. Do not steal focus during typing.
        bool valid = CommitTasks(focusError:!background);
        if (!WriteProfiles())
        {
            SaveState.Text = "保存失败";
            return false;
        }
        accountEdited = missingName;
        SaveState.Text = missingName ? "请填写配置名" : !valid ? "请修正任务参数" :
            switching ? "请验证新账号" : "已自动保存";
        UpdateIdentity();
        return valid && !missingName;
    }
    bool TrySave(bool forRun = false)
    {
        if (!configValid || !CommitTasks()) { Log("配置或任务参数无效，未保存"); return false; }
        return WriteProfiles(forRun);
    }
    bool WriteProfiles(bool forRun = false)
    {
        try
        {
            // The runner validates each account separately before it can issue requests.
            if (!forRun) foreach (var p in profiles) foreach (var t in p.Tasks) t.Options.Validate();
            store.Save(profiles);
            return true;
        }
        catch (Exception e) { Error(e); return false; }
    }
    void AddAccount(object s, RoutedEventArgs e)
    {
        if (!configValid || !FlushEdits()) return;
        var p = new AccountProfile { Name = "账号 " + (profiles.Count + 1) }; profiles.Add(p); Accounts.SelectedItem = p; TrySave();
    }
    void RemoveAccount(object s, RoutedEventArgs e)
    {
        if (!configValid || selected == null || !CommitTasks() || Confirm("删除该配置、会话和已保存的密码？", "确认") != MessageBoxResult.Yes) return;
        var p = selected;
        try
        {
            store.Forget(p.Id); store.ClearBrowser(p.Id); sessions.Detach(p.Id); profiles.Remove(p);
            if (profiles.Count == 0) profiles.Add(new AccountProfile { Name = "默认账号" });
            Accounts.SelectedIndex = 0; TrySave();
        }
        catch (Exception ex) { Error(ex); }
    }
    void MoveAccount(int delta)
    {
        if (busy || selected == null || !CommitTasks()) return;
        int i = profiles.IndexOf(selected), j = i + delta; if (j >= 0 && j < profiles.Count) { profiles.Move(i, j); TrySave(); }
    }
    void AccountUp(object s, RoutedEventArgs e) => MoveAccount(-1);
    void AccountDown(object s, RoutedEventArgs e) => MoveAccount(1);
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
        var column = Ancestor<DataGridCell>(node)?.Column;
        if (column is DataGridTextColumn { Binding: Binding { ConverterParameter: string field } })
        {
            e.Handled = true;
            OpenEditor(t,field);
        }
        else if (column == Tasks.Columns[1] && OverviewVisible)
        {
            e.Handled = true;
            OpenEditor(t,null);
        }
    }
    static BitmapImage DecodeCaptcha(byte[] bytes)
    {
        var image = new BitmapImage(); image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad;
        using var stream = new MemoryStream(bytes); image.StreamSource = stream; image.EndInit(); image.Freeze();
        return image;
    }
    internal async Task CompleteLoginAsync(IGameSession session, CancellationToken ct,
        (LoginMethod Method, string User, string? PasswordToSave, CookieContainer Cookies)? login = null)
    {
        var source = selected ?? throw new InvalidOperationException("请选择账号配置");
        var identity = await sessions.IdentifyAsync(session, ct);
        var (uid, name) = identity;
        ct.ThrowIfCancellationRequested();
        var existing = profiles.FirstOrDefault(x => x.ExpectedUid == uid);
        var added = existing == null && source.ExpectedUid.Length != 0;
        var p = existing ?? (added ? new AccountProfile { Enabled = !schedule.Enabled } : source);
        var previous = (p.ExpectedUid, p.Name, p.Username, p.Method, p.AlternateLogin, p.RememberLogin);
        if (added || (existing == null && p.Name == "默认账号"))
            p.Name = string.IsNullOrWhiteSpace(name) ? "UID " + uid : name;
        p.ExpectedUid = uid;
        if (login is { } verified)
        {
            if (existing == null) p.AlternateLogin = "";
            else if (p.Method != verified.Method) p.AlternateLogin = p.Username;
            p.Method = verified.Method;
            p.Username = verified.User;
            p.RememberLogin = verified.PasswordToSave != null;
        }
        if (added) profiles.Add(p);
        if (!TrySave())
        {
            if (added) profiles.Remove(p);
            (p.ExpectedUid, p.Name, p.Username, p.Method, p.AlternateLogin, p.RememberLogin) = previous;
            throw new InvalidOperationException("无法保存角色配置，未切换登录");
        }
        sessions.Attach(p, session, uid); loggedOut.Remove(p.Id);
        // Busy disables user selection events. Update the list, editor and log scope together.
        Accounts.Items.Refresh();
        Accounts.SelectedItem = p;
        DisplayAccount(p, restore:false);
        Accounts.ScrollIntoView(p);
        var action = existing == null ? "，已创建角色配置" : p == source ? "" : "，已切换到已有配置";
        LogAccount(p, $"登录成功{action} · {name} · UID {uid}");
        if (added && !p.Enabled) LogAccount(p, "定时任务已开启，新账号暂未勾选。");
        await sessions.ClaimLoginRewardAsync(p, identity, line => LogAccount(p, line), ct);
        if (login is not { } credentials) return;
        Remember.IsChecked = credentials.PasswordToSave != null;
        try
        {
            if (credentials.PasswordToSave is { } password)
            {
                store.Remember(p, password);
                filledUsername = p.Username;
                Password.Password = password;
                store.SaveSession(p, credentials.Cookies);
                LogAccount(p, "已加密保存登录状态，下次登录或执行时可直接复用。");
            }
            else store.Forget(p.Id);
        }
        catch { LogAccount(p, "登录成功，但密码或登录状态未能保存或清除。"); }
    }
    async void BrowserLoginClick(object s, RoutedEventArgs e)
    {
        if (busy || !FlushEdits() || !Apply(saveLogin:false) || selected == null || !TrySave()) return;
        var p = selected; Password.Clear();
        await Busy(async ct =>
        {
            var dialog = new BrowserLoginWindow(store.BrowserFolder(p.Id)) { Owner = this };
            using var cancel = ct.Register(() => Dispatcher.BeginInvoke(new Action(() => { if (dialog.IsVisible) dialog.Close(); })));
            if (dialog.ShowDialog() != true || dialog.Session is not IGameSession session) return;
            try { await CompleteLoginAsync(session,ct); }
            catch { session.Dispose(); throw; }
            if (selected is { RememberLogin: true } target && dialog.SessionCookies is { } cookies)
            {
                try { store.SaveSession(target,cookies); }
                catch { LogAccount(target,"本次已登录，但未能保存登录状态。"); }
            }
        });
    }
    void ClearBrowserClick(object s, RoutedEventArgs e)
    {
        if (busy || selected == null || Confirm("清除此账号的专属浏览器资料及当前会话？下次需重新登录。", "清除浏览器登录") != MessageBoxResult.Yes) return;
        sessions.Detach(selected.Id); loggedOut.Add(selected.Id); UpdateIdentity();
        try { store.ForgetSession(selected.Id); store.ClearBrowser(selected.Id); Log("专属浏览器资料及自动恢复的登录状态已清除"); }
        catch { Log("浏览器资料尚未释放，请关闭助手后重试清除"); }
    }
    void Logout(object s, RoutedEventArgs e)
    {
        if (selected == null) return;
        sessions.Detach(selected.Id); loggedOut.Add(selected.Id); Password.Clear(); UpdateIdentity();
        try { store.ForgetSession(selected.Id); Log("已退出登录并清除自动恢复状态，已记住的密码仍保留。"); }
        catch { Log("已退出当前会话，但本机登录状态清除失败，请检查存储权限。"); }
    }
    void UsernameChanged(object s, TextChangedEventArgs e)
    {
        if (filledUsername != null && Username.Text.Trim() != filledUsername) { filledUsername = null; Password.Clear(); }
    }
    void RememberClick(object s,RoutedEventArgs e)
    {
        AccountEdited(s,e);
        if (selected == null || selected.Method != loginMethod ||
            selected.Username != Username.Text.Trim()) return;
        selected.RememberLogin = Remember.IsChecked == true;
        if (selected.RememberLogin) return;
        try { store.Forget(selected.Id); UpdateIdentity(); Log("已取消记住密码并删除本机密码和登录状态"); }
        catch (Exception ex) { Error(ex); }
    }
    void ImportLegacyClick(object s,RoutedEventArgs e)
    {
        if (busy || selected == null) return;
        if (!File.Exists(ProfileStore.LegacyFile)) { Log("未找到旧版 forum.bin"); return; }
        if (Confirm("读取当前 Windows 用户的旧版加密凭据并填入登录框？不会自动登录或删除旧文件。","导入旧版凭据") != MessageBoxResult.Yes) return;
        try
        {
            var (user,password) = ProfileStore.ReadLegacy(ProfileStore.LegacyFile);
            alternateInput = ""; ShowLoginMethod(LoginFields.Infer(user), user, restore:false);
            Password.Password = password; filledUsername = user;
            Remember.IsChecked = false; Log("旧版凭据已填入，执行时将自动登录。");
        }
        catch { Log("无法读取旧版凭据，请手动输入"); }
    }
    void ForgetPassword(object s, RoutedEventArgs e)
    {
        if (selected == null) return;
        try { store.Forget(selected.Id); Password.Clear(); Remember.IsChecked = selected.RememberLogin = false; UpdateIdentity(); Log("已清除该账号的本机密码和登录状态"); } catch (Exception ex) { Error(ex); }
    }
    static async Task<IGameSession> ResumeForumAsync(CookieContainer jar, CancellationToken ct)
    {
        using var login = new ForumLogin(jar);
        return await login.ResumeAsync(ct);
    }
    async void RestoreAccountsClick(object s, RoutedEventArgs e)
    {
        if (!Apply() || !TrySave()) return;
        await Busy(async ct =>
        {
            foreach (var p in profiles.Where(p => p.Enabled && p.Tasks.Any(t => t.Enabled)))
                await EnsureLoginAsync(p, ct, false);
        });
    }
    void HistoryClick(object s, RoutedEventArgs e)
    {
        try { Directory.CreateDirectory(store.HistoryFolder); Process.Start(new ProcessStartInfo(store.HistoryFolder) { UseShellExecute = true }); }
        catch (Exception ex) { Error(ex); }
    }
    (WorkspaceDialog Dialog, Button Save) SettingsDialog(string title, string note, params FrameworkElement[] fields)
    {
        var dialog = new WorkspaceDialog { Owner = this, Title = title };
        var panel = new StackPanel();
        dialog.Body = panel;
        foreach (var field in fields)
        {
            if (field is CheckBox box)
            {
                box.Style = (Style)FindResource("Tick");
                box.Content = new TextBlock { Text = box.Content.ToString(), Foreground = (Brush)FindResource("Ink"), Margin = new Thickness(8, 0, 0, 0) };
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
            "可最小化窗口，关闭助手后定时任务停止。到点后 5 分钟内空闲时，已保存的勾选账号并行执行各自的任务。单个账号失败不影响其他账号。执行可能消耗游戏资源，过期不补跑，失败不重试。",
            enabled, timeField, restore);
        save.Click += (_, _) =>
        {
            if (!TimeOnly.TryParseExact(at.Text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            {
                WorkspaceDialog.ShowMessage(dialog, "定时设置", "时间格式应为 HH:mm", warning: true);
                at.Focus();
                return;
            }
            var next = new DailySchedule { Enabled = enabled.IsChecked == true, At = time, RestoreSavedAccounts = restore.IsChecked == true };
            if (next.Enabled && !WorkspaceDialog.ShowMessage(dialog, "定时授权", "确认允许每天自动执行联网写入任务？", confirm: true, warning: true)) return;
            try { store.SaveSchedule(next); schedule = next; UpdateState(); dialog.DialogResult = true; }
            catch (Exception ex) { Error(ex); }
        };
        dialog.ShowDialog();
    }
    async void ScheduleTick(object? s, EventArgs e)
    {
        if (closed || closeAfterStop || busy || autoSave.IsEnabled || modalDepth != 0 || !configValid || !IsLoaded || !IsEnabled || schedule.DueDay(DateTime.Now) is not DateOnly day) return;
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
        if (task == null) return;
        Tasks.SelectedItem = task;
        Tasks.ScrollIntoView(task);
    }
    void ReportAccount(QueueProgress state)
    {
        vm.Report(state);
        HighlightTask(state);
        if (state.Phase == QueuePhase.Failed) UpdateIdentity();
    }
    internal async Task RunPlan(bool execute, bool demo, IEnumerable<AccountProfile> source, bool scheduled)
    {
        // Selection can change while accounts run. A one-time password belongs only to the starting profile.
        (Guid Id, string Password) temporary = !demo && !scheduled && selected is { RememberLogin: false } profile &&
            profile.Username == Username.Text.Trim() && profile.Method == loginMethod
            ? (profile.Id, Password.Password) : (Guid.Empty, "");
        var snapshot = source.Select(p => p with { Tasks = p.Tasks.Select(t => t with { Options = t.Options with { } }).ToList() }).ToArray();
        var started = DateTimeOffset.Now; var mode = demo ? "离线模拟" : scheduled ? "每日定时" : execute ? "联网执行" : "联网预览";
        await Busy(async ct =>
        {
            runLines = []; var outcome = "失败";
            try
            {
                Log(mode + (demo ? "（不连接服务器，状态每轮重置）" : execute ? "" : "（不发送写请求）"));
                await execution.RunAsync(snapshot,execute,demo,LogAccount,ReportAccount,ct,
                    !scheduled || schedule.RestoreSavedAccounts
                        ? (p,token) => EnsureLoginAsync(p,token,scheduled,p.Id == temporary.Id ? temporary.Password : null)
                        : null);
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
    async Task CheckOnStartup()
    {
        try
        {
            var release = await ReleaseUpdate.CheckAsync(lifetime.Token);
            if (!closed && release != null) Log("发现新版 " + release.Version + "，点击检查更新下载安装");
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
        if (next == null || closeAfterStop || closed) return;
        if (!Apply() || !TrySave()) { Log("配置未保存，不启动新版"); return; }
        try
        {
            var info = new ProcessStartInfo(next) { UseShellExecute = false };
            info.ArgumentList.Add("--wait-for-pid"); info.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            Process.Start(info); Close();
        }
        catch (Exception ex) { Error(ex); }
    }
    void UpdateSettingsClick(object s, RoutedEventArgs e)
    {
        if (busy) return;
        var check = new CheckBox { Content = "启动时自动检查正式更新", IsChecked = autoCheck };
        var (dialog, save) = SettingsDialog("更新设置", "发现新版本时，助手会在运行日志中提示。点击“检查更新”并确认后才会下载安装。", check);
        save.Click += (_,_) =>
        {
            try { store.SaveAutoCheck(check.IsChecked == true); autoCheck = check.IsChecked == true; dialog.Close(); }
            catch (Exception ex) { Error(ex); }
        };
        dialog.ShowDialog();
    }
    void OnClosing(object? s, CancelEventArgs e)
    {
        if (busy)
        {
            e.Cancel = true;
            if (closeAfterStop) return;
            closeAfterStop = true;
            Status.Text = "正在停止并退出…";
            vm.Cancel();
            return;
        }
        if (configValid && (!FlushEdits() || !TrySave()) && Confirm("配置未保存，仍然退出？", "确认") != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            closeAfterStop = false;
            return;
        }
        closed = true; lifetime.Cancel(); timer.Stop(); autoSave.Stop(); sessions.Dispose();
    }
}
