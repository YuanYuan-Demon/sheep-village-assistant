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
using SheepAssistant.Core;

namespace SheepAssistant.Desktop;
public partial class MainWindow : Window
{
    readonly ProfileStore store = new();
    readonly ObservableCollection<AccountProfile> profiles = [];
    readonly AccountSessions sessions = new();
    readonly QueueRunner runner;
    readonly ObservableCollection<string> logs = [];
    AccountProfile? selected;
    ForumLogin? pending;
    Guid pendingId;
    string pendingUser = "";
    CancellationTokenSource? active;
    bool busy, configValid = true;
    Point dragStart;
    TaskSpec? dragItem;
    public MainWindow()
    {
        InitializeComponent();
        runner = new(sessions);
        Tasks.Columns.Add(new DataGridCheckBoxColumn { Header = "启用", Binding = new Binding("Enabled") { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged } });
        Tasks.Columns.Add(new DataGridComboBoxColumn { Header = "任务", ItemsSource = Enum.GetValues<TaskKind>(), SelectedItemBinding = new Binding("Kind"), Width = new DataGridLength(1.3, DataGridLengthUnitType.Star) });
        Tasks.Columns.Add(new DataGridComboBoxColumn { Header = "雇佣策略", ItemsSource = Enum.GetValues<Strategy>(), SelectedItemBinding = new Binding("Options.Strategy"), Width = new DataGridLength(1.4, DataGridLengthUnitType.Star) });
        foreach (var (header, path) in new[] { ("预算", "Budget"), ("预留", "Reserve"), ("最低力量", "MinPower"), ("最大雇佣", "MaxHires"), ("最大敲狼", "MaxWolves") })
            Tasks.Columns.Add(new DataGridTextColumn { Header = header, Binding = new Binding("Options." + path) { ValidatesOnExceptions = true, UpdateSourceTrigger = UpdateSourceTrigger.LostFocus }, Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        Logs.ItemsSource = logs;
        try { foreach (var p in store.Load()) profiles.Add(p); }
        catch { configValid = false; Log("配置读取失败；为避免覆盖原配置，保存和执行已禁用。"); }
        if (profiles.Count == 0) profiles.Add(new AccountProfile { Name = "默认账号" });
        Accounts.ItemsSource = profiles; Accounts.SelectedIndex = 0;
        UpdateState();
    }
    void Log(string line)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(() => Log(line)); return; }
        logs.Add(DateTime.Now.ToString("HH:mm:ss") + "  " + line);
        if (logs.Count > 2500) logs.RemoveAt(0);
        Logs.ScrollIntoView(logs[^1]);
    }
    void Error(Exception e) => Log(e is OperationCanceledException ? "已停止，请核对在途请求的游戏状态。" :
        e is InvalidDataException or InvalidOperationException or ReadFailure ? e.Message : "操作未完成，请检查网络或本机配置。");
    void UpdateState()
    {
        Accounts.IsEnabled = !busy; Editor.IsEnabled = !busy && selected != null;
        // Disable the account-list controls as well as the list during execution.
        if (Accounts.Parent is DockPanel panel) panel.IsEnabled = !busy;
        SaveButton.IsEnabled = PreviewButton.IsEnabled = ExecuteButton.IsEnabled = DemoButton.IsEnabled = !busy && configValid;
        StopButton.IsEnabled = busy;
        Status.Text = busy ? "正在运行，停止后才可修改账号或任务" : configValid ? "就绪 · HighLevel 高等级 / LowLevel 低等级 / DiscountOnly 仅 10%" : "配置异常，请修复 profiles.json 后重启";
    }
    async Task Busy(Func<CancellationToken, Task> action)
    {
        if (busy) return;
        using var cts = new CancellationTokenSource(); active = cts; busy = true; UpdateState();
        try { await action(cts.Token); }
        catch (Exception e) { Error(e); }
        finally { active = null; busy = false; UpdateState(); UpdateIdentity(); }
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
        ClearPending(); Password.Clear(); Remember.IsChecked = false;
        selected = Accounts.SelectedItem as AccountProfile;
        ProfileName.Text = selected?.Name ?? ""; Username.Text = selected?.Username ?? "";
        Username.IsReadOnly = selected?.ExpectedUid.Length > 0;
        Tasks.ItemsSource = selected?.Tasks;
        if (selected != null) try { var secret = store.Restore(selected); if (secret != null) { Password.Password = secret; Remember.IsChecked = true; } } catch { Log("已保存密码无法解密，可手动输入。"); }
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
            try { store.Forget(selected.Id); } catch { Log("旧密码无法清除，未修改账号"); return false; }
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
        if (!configValid || selected == null || MessageBox.Show("删除该配置、会话和已保存的密码？", "确认", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        var p = selected;
        try { store.Forget(p.Id); sessions.Detach(p.Id); profiles.Remove(p); Accounts.SelectedIndex = profiles.Count > 0 ? 0 : -1; TrySave(); } catch (Exception ex) { Error(ex); }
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
    void AddBoth(object s, RoutedEventArgs e) => Add(TaskKind.Both);
    void AddWorkers(object s, RoutedEventArgs e) => Add(TaskKind.Workers);
    void AddWolves(object s, RoutedEventArgs e) => Add(TaskKind.Wolves);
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
                    var (uid, name) = await sessions.IdentifyAsync(session, ct);
                    if (p.ExpectedUid.Length > 0 && uid != p.ExpectedUid) throw new InvalidDataException("角色 UID 与配置不符，登录未切换");
                    if (profiles.Any(x => x.Id != p.Id && x.ExpectedUid == uid)) throw new InvalidDataException("此角色已绑定其他账号");
                    if (p.ExpectedUid.Length == 0 && MessageBox.Show($"确认绑定角色 {name}（UID {uid}）？", "核对角色", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
                    ct.ThrowIfCancellationRequested(); var previous = p.ExpectedUid; p.ExpectedUid = uid;
                    if (!TrySave()) { p.ExpectedUid = previous; throw new InvalidOperationException("无法保存 UID，未建立会话"); }
                    sessions.Attach(p, session, uid); session = null; Username.IsReadOnly = true;
                    try { if (remember) store.Remember(p, password); else store.Forget(p.Id); }
                    catch { Log("登录成功，但密码保存或清除失败。"); }
                    Log("登录成功 · " + name + " · UID " + uid);
                }
                finally { session?.Dispose(); }
            }
        });
    }
    void Logout(object s, RoutedEventArgs e) { if (selected != null) { sessions.Detach(selected.Id); ClearPending(); Password.Clear(); UpdateIdentity(); Log("已退出当前账号会话"); } }
    void ForgetPassword(object s, RoutedEventArgs e)
    {
        if (selected == null) return;
        try { store.Forget(selected.Id); Password.Clear(); Remember.IsChecked = false; Log("已清除该账号的本机密码"); } catch (Exception ex) { Error(ex); }
    }
    async Task Run(bool execute, bool demo)
    {
        if (busy || !configValid || !Apply() || !TrySave()) return;
        if (execute && !demo && MessageBox.Show("将按勾选顺序执行全部已登录账号的任务。此操作会消耗游戏资源，确认继续？", "确认联网执行", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        await Busy(async ct =>
        {
            if (demo)
            {
                using var isolated = new AccountSessions();
                var plan = profiles.Where(p => p.Enabled).Select(p => p with { ExpectedUid = "demo-" + p.Id.ToString("N") }).ToArray();
                foreach (var p in plan) isolated.Attach(p, new DemoSession(p.ExpectedUid), p.ExpectedUid);
                Log("离线模拟（不连接服务器，状态每轮重置）");
                await new QueueRunner(isolated).RunAsync(plan, true, Log, ct);
            }
            else { Log(execute ? "联网执行" : "联网预览（不发送写请求）"); await runner.RunAsync(profiles, execute, Log, ct); }
            Log("队列完成");
        });
    }
    async void DemoClick(object s, RoutedEventArgs e) => await Run(true, true);
    async void PreviewClick(object s, RoutedEventArgs e) => await Run(false, false);
    async void ExecuteClick(object s, RoutedEventArgs e) => await Run(true, false);
    void StopClick(object s, RoutedEventArgs e) { active?.Cancel(); Log("已请求停止，不会发出后续任务请求"); }
    void OnClosing(object? s, CancelEventArgs e)
    {
        if (busy) { e.Cancel = true; active?.Cancel(); Log("请在停止完成后关闭窗口"); return; }
        if (configValid && !TrySave() && MessageBox.Show("配置未保存，仍然退出？", "确认", MessageBoxButton.YesNo) != MessageBoxResult.Yes) { e.Cancel = true; return; }
        ClearPending(); sessions.Dispose();
    }
}
