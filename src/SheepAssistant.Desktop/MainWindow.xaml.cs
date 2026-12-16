using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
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
    readonly MainViewModel vm;
    ObservableCollection<AccountProfile> profiles => vm.Profiles;
    readonly AccountSessions sessions = new();
    readonly QueueExecutionService execution;
    ObservableCollection<string> logs => vm.Logs;
    AccountProfile? selected;
    ForumLogin? pending;
    Guid pendingId;
    string pendingUser = "";
    string? filledUsername;
    bool busy => vm.IsBusy;
    bool configValid { get => vm.ConfigValid; set => vm.ConfigValid = value; }
    DailySchedule schedule = new();
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(10) };
    DateOnly? consideredDay;
    int modalDepth;
    readonly HashSet<Guid> loggedOut = [];
    List<string>? runLines;
    DesktopLifecycle? lifecycle;
    bool exitRequested, startupHandled, closed;
    readonly CancellationTokenSource lifetime = new();
    bool autoCheck = true;
    Point dragStart;
    TaskSpec? dragItem;
    public MainWindow() : this(new ProfileStore()) { }
    public MainWindow(ProfileStore profileStore)
    {
        store = profileStore;
        vm = new MainViewModel(Run, Log);
        InitializeComponent(); DataContext = vm;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.IsBusy)) { UpdateState(); UpdateIdentity(); } };
        execution = new(sessions);
        TaskTypes.ItemsSource = TaskRegistry.Default.All; TaskTypes.SelectedIndex = 0;
        Tasks.Columns.Add(new DataGridCheckBoxColumn { Header = "启用", Binding = new Binding("Enabled") { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged } });
        Tasks.Columns.Add(new DataGridTextColumn { Header = "任务", IsReadOnly = true, Binding = new Binding("Kind") { Converter = new LabelConverter() }, Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
        Tasks.Columns.Add(new DataGridTextColumn { Header = "雇佣策略", IsReadOnly = true, Binding = new Binding("Options.Strategy") { Converter = new LabelConverter() }, Width = new DataGridLength(2.5, DataGridLengthUnitType.Star) });
        foreach (var (header, path) in new[] { ("预算", "Budget"), ("预留", "Reserve"), ("最低力量", "MinPower"), ("最大雇佣", "MaxHires"), ("最大敲狼", "MaxWolves") })
            Tasks.Columns.Add(new DataGridTextColumn { Header = header, IsReadOnly = true, Binding = new Binding("Options." + path), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        Logs.ItemsSource = logs;
        try { foreach (var p in store.Load()) profiles.Add(p); }
        catch { configValid = false; Log("配置读取失败；为避免覆盖原配置，保存和执行已禁用。"); }
        if (profiles.Count == 0) profiles.Add(new AccountProfile { Name = "默认账号" });
        Accounts.ItemsSource = profiles; Accounts.SelectedIndex = 0;
        try { schedule = store.LoadSchedule(); } catch { Log("定时配置读取失败，定时运行已禁用。"); }
        timer.Tick += ScheduleTick; timer.Start();
        try { autoCheck = store.LoadAutoCheck(); } catch { autoCheck = false; }
        Loaded += async (_, _) =>
        {
            if (startupHandled) return; startupHandled = true;
            try { lifecycle = new DesktopLifecycle(() => Dispatcher.Invoke(ShowFromTray), () => Dispatcher.Invoke(vm.Cancel), () => Dispatcher.Invoke(ExitFromTray)); }
            catch { Log("系统托盘初始化失败，窗口关闭将直接退出。"); }
            if (lifecycle != null && Environment.GetCommandLineArgs().Contains("--tray")) Hide();
            if (autoCheck) await CheckOnStartup();
        };
        UpdateState();
    }
    sealed class LabelConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch { TaskKind k => TaskLabels.Name(k), Strategy s => TaskLabels.Name(s), _ => "" };
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }
    void Log(string line)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(() => Log(line)); return; }
        var entry = DateTime.Now.ToString("HH:mm:ss") + "  " + line;
        logs.Add(entry); if (runLines is { Count: < 10000 }) runLines.Add(entry);
        if (logs.Count > 2500) logs.RemoveAt(0);
        Logs.ScrollIntoView(logs[^1]);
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
        Accounts.IsEnabled = !busy; Editor.IsEnabled = !busy && selected != null;
        // Disable the account-list controls as well as the list during execution.
        if (Accounts.Parent is DockPanel panel) panel.IsEnabled = !busy;
        SaveButton.IsEnabled = !busy && configValid;
        ScheduleButton.IsEnabled = !busy && configValid;
        ScheduleButton.Content = schedule.Enabled ? "定时 " + schedule.At.ToString("HH:mm") : "定时设置";
        Status.Text = busy ? "正在运行，停止后才可修改账号或任务" : configValid ? "就绪 · 双击任务编辑参数" : "配置异常，请修复 profiles.json 后重启";
    }
    async Task Busy(Func<CancellationToken, Task> action)
    {
        if (busy) return;
        try { await vm.RunExclusiveAsync(action); }
        catch (Exception e) { Error(e); }
        finally { UpdateState(); UpdateIdentity(); }
    }
    bool CommitTasks() => Tasks.CommitEdit(DataGridEditingUnit.Cell, true) && Tasks.CommitEdit(DataGridEditingUnit.Row, true);
    void ClearPending()
    {
        pending?.Dispose(); pending = null; pendingId = Guid.Empty; pendingUser = ""; CaptchaImage.Source = null; Captcha.Clear();
    }
    void UpdateIdentity() => Identity.Text = selected == null ? "" : sessions.IsReady(selected.Id, selected.ExpectedUid) ? "已登录 · UID " + selected.ExpectedUid : selected.ExpectedUid.Length == 0 ? "尚未绑定角色" : "未登录 · UID " + selected.ExpectedUid;
    void SelectAccount(object sender, SelectionChangedEventArgs e)
    {
        if (busy) return;
        if (!CommitTasks()) { Log("请先修正任务参数"); Accounts.SelectedItem = selected; return; }
        ClearPending(); Password.Clear(); Remember.IsChecked = false; filledUsername = null;
        selected = Accounts.SelectedItem as AccountProfile;
        ProfileName.Text = selected?.Name ?? ""; Username.Text = selected?.Username ?? "";
        Username.IsReadOnly = selected?.ExpectedUid.Length > 0;
        Tasks.ItemsSource = selected?.Tasks;
        if (selected != null) try { var secret = store.Restore(selected); if (secret != null) { Password.Password = secret; filledUsername = selected.Username; Remember.IsChecked = true; } } catch { Log("已保存密码无法解密，可手动输入。"); }
        UpdateIdentity(); UpdateState();
    }
    bool Apply()
    {
        if (selected == null || !configValid) return false;
        var name = ProfileName.Text.Trim(); var user = Username.Text.Trim();
        if (name.Length == 0) { Log("配置名不能为空"); return false; }
        if (selected.ExpectedUid.Length > 0 && selected.Username != user) { Log("已绑定的账号不可修改用户名，请新增配置。"); return false; }
        if (selected.Username != user)
        {
            try { store.Forget(selected.Id); store.ClearBrowser(selected.Id); } catch { Log("旧登录资料无法清除，未修改账号"); return false; }
            sessions.Detach(selected.Id); ClearPending(); Remember.IsChecked = false;
        }
        selected.Name = name; selected.Username = user; Accounts.Items.Refresh(); return true;
    }
    void ApplyProfile(object s, RoutedEventArgs e) { if (Apply()) TrySave(); }
    bool TrySave()
    {
        if (!configValid || !CommitTasks()) { Log("配置或任务参数无效，未保存"); return false; }
        try { foreach (var p in profiles) foreach (var t in p.Tasks) t.Options.Validate(); store.Save(profiles); return true; }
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
        if (!configValid || selected == null || Confirm("删除该配置、会话和已保存的密码？", "确认") != MessageBoxResult.Yes) return;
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
    void EditTask(object s, RoutedEventArgs e)
    {
        if (busy || selected == null || !CommitTasks() || Tasks.SelectedItem is not TaskSpec t) return;
        var dialog = new TaskSettingsWindow(t) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Result is TaskSpec result)
        { selected.Tasks[selected.Tasks.IndexOf(t)] = result; RefreshTasks(result); }
    }
    void TaskDoubleClick(object s, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && Ancestor<DataGridCell>(d) is DataGridCell cell && cell.Column is not DataGridCheckBoxColumn)
            EditTask(s, e);
    }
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
        dragStart = e.GetPosition(Tasks); dragItem = null;
        if (e.OriginalSource is DependencyObject node && Ancestor<DataGridRowHeader>(node) != null && Ancestor<DataGridRow>(node)?.Item is TaskSpec t) dragItem = t;
    }
    void TaskMouseMove(object s, MouseEventArgs e)
    {
        if (busy || e.LeftButton != MouseButtonState.Pressed || dragItem == null) return;
        var pos = e.GetPosition(Tasks);
        if (Math.Abs(pos.X - dragStart.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(pos.Y - dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var item = dragItem; dragItem = null; DragDrop.DoDragDrop(Tasks, item, DragDropEffects.Move);
    }
    void TaskDrop(object s, DragEventArgs e)
    {
        if (selected == null || e.Data.GetData(typeof(TaskSpec)) is not TaskSpec t || e.OriginalSource is not DependencyObject node || Ancestor<DataGridRow>(node)?.Item is not TaskSpec target) return;
        MoveTask(t, selected.Tasks.IndexOf(target)); e.Handled = true;
    }
    async void PrepareLogin(object s, RoutedEventArgs e)
    {
        if (!Apply() || selected == null || selected.Username.Length == 0 || !TrySave()) { Log("请填写论坛账号"); return; }
        var p = selected; ClearPending();
        await Busy(async ct =>
        {
            var form = new ForumLogin();
            try
            {
                var bytes = await form.PrepareAsync(ct); ct.ThrowIfCancellationRequested();
                if (bytes.Length > 0)
                {
                    var image = new BitmapImage(); image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad;
                    using var stream = new MemoryStream(bytes); image.StreamSource = stream; image.EndInit(); image.Freeze(); CaptchaImage.Source = image;
                }
                pending = form; pendingId = p.Id; pendingUser = p.Username; Log("登录表单已准备，请输入验证码（如有）");
            }
            catch { form.Dispose(); throw; }
        });
    }
    async Task<bool> BindVerifiedAsync(AccountProfile p, IGameSession session, CancellationToken ct)
    {
        var (uid, name) = await sessions.IdentifyAsync(session, ct);
        if (p.ExpectedUid.Length > 0 && uid != p.ExpectedUid) throw new InvalidDataException("角色 UID 与配置不符，登录未切换");
        if (profiles.Any(x => x.Id != p.Id && x.ExpectedUid == uid)) throw new InvalidDataException("此角色已绑定其他账号");
        if (p.ExpectedUid.Length == 0 && Confirm($"确认绑定角色 {name}（UID {uid}）？", "核对角色") != MessageBoxResult.Yes) return false;
        ct.ThrowIfCancellationRequested(); var previous = p.ExpectedUid; p.ExpectedUid = uid;
        if (!TrySave()) { p.ExpectedUid = previous; throw new InvalidOperationException("无法保存 UID，未建立会话"); }
        sessions.Attach(p, session, uid); loggedOut.Remove(p.Id); Username.IsReadOnly = true;
        Log("登录成功 · " + name + " · UID " + uid); return true;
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
        try { store.ClearBrowser(selected.Id); Log("专属浏览器资料已清除"); }
        catch { Log("浏览器资料尚未释放，请关闭助手后重试清除"); }
    }
    async void Login(object s, RoutedEventArgs e)
    {
        if (busy || selected == null || pending == null || pendingId != selected.Id || pendingUser != Username.Text.Trim())
        { Log("请先为当前账号获取验证码"); return; }
        var p = selected; var form = pending; pending = null;
        var password = Password.Password; var code = Captcha.Text; bool remember = Remember.IsChecked == true;
        Password.Clear(); ClearPending();
        await Busy(async ct =>
        {
            using (form)
            {
                IGameSession? session = null;
                try
                {
                    session = await form.LoginAsync(p.Username, password, code, ct);
                    if (!await BindVerifiedAsync(p,session,ct)) return;
                    session = null;
                    try { if (remember) store.Remember(p, password); else store.Forget(p.Id); }
                    catch { Log("登录成功，但密码保存或清除失败。"); }
                }
                finally { session?.Dispose(); }
            }
        });
    }
    void Logout(object s, RoutedEventArgs e) { if (selected != null) { sessions.Detach(selected.Id); loggedOut.Add(selected.Id); ClearPending(); Password.Clear(); UpdateIdentity(); Log("已退出当前账号会话，本次启动期间不再自动恢复该账号"); } }
    void UsernameChanged(object s, TextChangedEventArgs e)
    {
        if (filledUsername != null && Username.Text.Trim() != filledUsername) { filledUsername = null; Password.Clear(); }
    }
    void RememberClick(object s,RoutedEventArgs e)
    {
        if (Remember.IsChecked == true || selected == null) return;
        try { store.Forget(selected.Id); Log("已取消记住密码并删除本机副本"); }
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
            Username.Text = user; Password.Password = password; filledUsername = user;
            Remember.IsChecked = false; ClearPending(); Log("旧版凭据已填入，请获取验证码并核对角色");
        }
        catch { Log("无法读取旧版凭据，请手动输入"); }
    }
    void ForgetPassword(object s, RoutedEventArgs e)
    {
        if (selected == null) return;
        try { store.Forget(selected.Id); Password.Clear(); Remember.IsChecked = false; Log("已清除该账号的本机密码"); } catch (Exception ex) { Error(ex); }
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
                catch (SessionVerificationFailure) { Log(p.Name + " 会话未通过验证，尝试重新登录"); }
            }
            if (p.ExpectedUid.Length == 0) throw new InvalidOperationException(p.Name + " 尚未绑定 UID，请手动登录");
            var password = store.Restore(p);
            if (string.IsNullOrEmpty(password)) throw new InvalidOperationException(p.Name + " 未保存密码，请手动登录");
            using var form = new ForumLogin();
            var challenge = await form.PrepareAsync(ct);
            if (challenge.Length != 0) throw new InvalidOperationException(p.Name + " 需要验证码，请手动登录");
            IGameSession? session = null;
            try
            {
                session = await form.LoginAsync(p.Username, password, "", ct);
                var (uid, _) = await sessions.IdentifyAsync(session, ct);
                if (uid != p.ExpectedUid) throw new InvalidOperationException(p.Name + " UID 不符，停止恢复");
                sessions.Attach(p, session, uid); loggedOut.Remove(p.Id); session = null; Log(p.Name + " 会话已恢复");
            }
            finally { session?.Dispose(); }
        }
    }
    async void RestoreAccountsClick(object s, RoutedEventArgs e)
    {
        if (!Apply() || !TrySave()) return;
        if (Confirm("尝试恢复所有勾选且有任务的账号。仅使用本机已保存密码；需要验证码时停止。", "恢复会话") != MessageBoxResult.Yes) return;
        await Busy(RestoreAccountsAsync);
    }
    void HistoryClick(object s, RoutedEventArgs e)
    {
        try { Directory.CreateDirectory(store.HistoryFolder); Process.Start(new ProcessStartInfo(store.HistoryFolder) { UseShellExecute = true }); }
        catch (Exception ex) { Error(ex); }
    }
    void ScheduleClick(object s, RoutedEventArgs e)
    {
        if (busy || !configValid) return;
        var dialog = new Window { Owner = this, Title = "每日定时执行", Width = 460, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize };
        var panel = new StackPanel { Margin = new Thickness(20) }; dialog.Content = panel;
        var enabled = new CheckBox { Content = "启用每日定时联网执行", IsChecked = schedule.Enabled };
        var at = new TextBox { Text = schedule.At.ToString("HH:mm") };
        var restore = new CheckBox { Content = "必要时使用已保存密码恢复账号（不自动输入验证码）", IsChecked = schedule.RestoreSavedAccounts };
        panel.Children.Add(enabled); panel.Children.Add(new TextBlock { Text = "本机时间（HH:mm）", Margin = new Thickness(0, 10, 0, 0) }); panel.Children.Add(at); panel.Children.Add(restore);
        panel.Children.Add(new TextBlock { Text = "需保持助手运行。到点 5 分钟内空闲时尝试一次，过期不补跑；使用届时已保存的勾选账号与任务。可能消耗游戏资源，失败不重跑。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 10) });
        var save = new Button { Content = "保存", IsDefault = true }; panel.Children.Add(save);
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
        if (busy || !configValid || !Apply() || !TrySave()) return;
        if (execute && !demo && Confirm("将按勾选顺序执行全部已登录账号的任务。此操作会消耗游戏资源，确认继续？", "确认联网执行", MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        await RunPlan(execute, demo, profiles, false);
    }
    async Task RunPlan(bool execute, bool demo, IEnumerable<AccountProfile> source, bool scheduled)
    {
        var snapshot = source.Select(p => p with { Tasks = p.Tasks.Select(t => t with { Options = t.Options with { } }).ToList() }).ToArray();
        var started = DateTimeOffset.Now; var mode = demo ? "离线模拟" : scheduled ? "每日定时" : execute ? "联网执行" : "联网预览";
        await Busy(async ct =>
        {
            runLines = []; var outcome = "失败";
            try
            {
            if (scheduled && schedule.RestoreSavedAccounts) await RestoreAccountsAsync(snapshot, ct, true);
            await execution.RunAsync(snapshot, execute, demo, Log, vm.Report, ct);
            ct.ThrowIfCancellationRequested(); Log("队列完成"); outcome = "成功";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { outcome = "停止"; Error(new OperationCanceledException(ct)); }
            catch (Exception ex) { Error(ex); }
            finally
            {
                vm.Finish(outcome); var lines = runLines?.ToArray() ?? []; runLines = null;
                try { store.SaveHistory(new RunHistory(Guid.NewGuid(), started, DateTimeOffset.Now, mode, outcome, snapshot.Where(p => p.Enabled && p.Tasks.Any(t => t.Enabled)).Select(p => p.Name).ToArray(), lines)); }
                catch { Log("运行历史写入失败，请检查本机存储"); }
            }
        });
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
        var dialog = new Window { Owner = this, Title = "后台设置", Width = 420, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var p = new StackPanel { Margin = new Thickness(20) }; dialog.Content = p;
        var startup = new CheckBox { Content = "登录 Windows 时启动到系统托盘" };
        var check = new CheckBox { Content = "启动时自动检查正式更新", IsChecked = autoCheck };
        try { startup.IsChecked = DesktopLifecycle.AutoStart; } catch (Exception ex) { Error(ex); }
        p.Children.Add(startup); p.Children.Add(check); p.Children.Add(new TextBlock { Text = "关闭窗口仅隐藏至托盘；通过托盘菜单退出。后台仍可按授权的每日计划运行。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,10,0,10) });
        var save = new Button { Content = "保存" }; p.Children.Add(save);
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
