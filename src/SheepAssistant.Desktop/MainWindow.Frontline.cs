using System.IO;
using System.Windows;
using System.Windows.Controls;
using SheepAssistant.Core;

namespace SheepAssistant.Desktop;

public partial class MainWindow
{
    sealed record ActiveDispatch(AccountProfile Profile, string Owner, IGameSession Session, TowerDispatch Plan)
    {
        public DateTimeOffset Due { get; set; } = DateTimeOffset.UtcNow;
        public string Status => $"自动派工中，{Plan.RemainingText}，预计 {Due.ToLocalTime():HH:mm:ss} 复查。关闭窗口后可在账号设置中停止派工。";
    }
    readonly Dictionary<Guid, ActiveDispatch> dispatches = new();

    void UpdateDispatchState()
    {
        foreach (var item in dispatches.Values.ToArray())
        {
            if (profiles.Contains(item.Profile) && item.Profile.ExpectedUid == item.Owner &&
                sessions.IsCurrent(item.Profile.Id, item.Owner, item.Session)) continue;
            dispatches.Remove(item.Profile.Id);
            LogAccount(item.Profile, "账号或登录会话已变化，自动派工已停止");
        }
        StopDispatchButton.Visibility = selected != null && dispatches.ContainsKey(selected.Id) ? Visibility.Visible : Visibility.Collapsed;
    }

    async void FrontlineClick(object sender, RoutedEventArgs e)
    {
        if (busy || !configValid || selected is not { } profile || !FlushEdits() || !Apply() || !TrySave()) return;
        while (!closed && !closeAfterStop && selected == profile)
        {
            FrontlineSnapshot? state = null;
            IGameSession? session = null;
            await Busy(async stop =>
            {
                LogAccount(profile, "正在查询自己的前线、苦工和塔…");
                await EnsureLoginAsync(profile, stop, false, profile.RememberLogin ? null : Password.Password);
                session = await sessions.SwitchAsync(profile, stop);
                var snapshot = await Frontline.ReadAsync(session, profile.ExpectedUid, stop);
                stop.ThrowIfCancellationRequested();
                state = snapshot;
                LogAccount(profile, $"{state.Wolves}；苦工空闲 {state.Workers.Count(w => w.Available(state.Now))}/{state.Workers.Length} 人；前线塔施工或待结算 {state.Towers.Count(t => t.Busy(state.Now))}/{state.Towers.Length} 座");
            });
            if (state == null || session == null || closed || closeAfterStop || selected != profile)
            {
                if (dispatches.Remove(profile.Id)) LogAccount(profile, "查询未完成，自动派工已停止");
                UpdateDispatchState();
                return;
            }
            var current = dispatches.GetValueOrDefault(profile.Id);
            var panel = new FrontlinePanel(state, current?.Status);
            var dialog = new WorkspaceDialog { Owner = this, Width = Math.Min(960, SystemParameters.WorkArea.Width - 32), Title = $"前线与派工 · {profile.Name}",
                Body = new ScrollViewer { Content = panel, MaxHeight = Math.Min(860, SystemParameters.WorkArea.Height - 120), VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
            if (dialog.ShowDialog() != true) return;
            if (panel.Reload) continue;
            if (current != null || selected != profile || profile.ExpectedUid != state.Owner || !sessions.IsCurrent(profile.Id, state.Owner, session)) return;
            if (panel.Once is { } once)
            {
                await RunSingleDispatch(profile, state.Owner, session, once);
                return;
            }
            if (panel.Plan == null) return;
            var item = new ActiveDispatch(profile, state.Owner, session, panel.Plan);
            dispatches.Add(profile.Id, item);
            LogAccount(profile, $"已授权自动派工，本次总预算 {item.Plan.BudgetText}");
            await RunDispatch(item);
            return;
        }
    }

    async Task RunSingleDispatch(AccountProfile profile, string owner, IGameSession session, SingleDispatch once)
    {
        var results = new List<string>();
        string? failure = null;
        await Busy(async stop =>
        {
            try
            {
                if (!sessions.IsCurrent(profile.Id, owner, session) || profile.ExpectedUid != owner || dispatches.ContainsKey(profile.Id))
                    throw new InvalidOperationException("账号会话或派工状态已变化");
                Status.Text = $"{profile.Name} · 正在复核并提交单次指派，请等待结果";
                await once.ExecuteAsync(session, message =>
                {
                    results.Add(message);
                    LogAccount(profile, "单次指派已确认：" + message);
                }, stop);
            }
            catch (Exception ex)
            {
                var reason = ex is OperationCanceledException ? "已取消" : ex is InvalidDataException or InvalidOperationException or ReadFailure ? ex.Message : "网络或数据错误";
                failure = $"单次指派停止：{reason}。已确认 {results.Count}/{once.Count} 座。不会重发，已提交的升级不会撤销，请重新查询核对。";
                LogAccount(profile, failure);
            }
        });
        if (closed || closeAfterStop) return;
        WorkspaceDialog.ShowMessage(this, "单次指派 · " + profile.Name,
            failure ?? $"已确认 {results.Count} 座塔，合计 {once.Total} 银币。可退出助手，稍后打开前线查看进度。\n\n{string.Join("\n", results)}",
            warning: failure != null);
    }

    void StopDispatchClick(object sender, RoutedEventArgs e)
    {
        if (busy || selected == null || !dispatches.Remove(selected.Id)) return;
        LogAccount(selected, "自动派工已停止，已开工的升级不受影响");
        UpdateDispatchState();
    }

    async void DispatchTick(object? sender, EventArgs e)
    {
        if (dispatches.Count == 0 || busy || closed || closeAfterStop || !configValid || !IsLoaded || !IsEnabled ||
            modalDepth != 0 || autoSave.IsEnabled || Application.Current.Windows.OfType<Window>().Any(w => w != this && w.IsVisible)) return;
        UpdateDispatchState();
        var item = dispatches.Values.OrderBy(d => d.Due).FirstOrDefault();
        if (item != null && item.Due <= DateTimeOffset.UtcNow) await RunDispatch(item);
    }

    Task RunDispatch(ActiveDispatch item) => Busy(async stop =>
    {
        var profile = item.Profile;
        try
        {
            if (!sessions.IsCurrent(profile.Id, item.Owner, item.Session) || item.Owner != profile.ExpectedUid)
                throw new InvalidOperationException("登录角色已变化");
            Status.Text = $"{profile.Name} · 正在核对前线并自动派工";
            var result = await item.Plan.StepAsync(item.Session, stop);
            stop.ThrowIfCancellationRequested();
            if (result.CheckAfter is TimeSpan wait) item.Due = DateTimeOffset.UtcNow.Add(wait);
            else dispatches.Remove(profile.Id);
            LogAccount(profile, result.Message + (result.CheckAfter == null ? "" : $"，预计 {item.Due.ToLocalTime():HH:mm:ss} 复查"));
        }
        catch (Exception ex)
        {
            dispatches.Remove(profile.Id);
            var reason = ex is OperationCanceledException ? "已取消" : ex is InvalidDataException or InvalidOperationException or ReadFailure ? ex.Message : "网络或数据错误";
            LogAccount(profile, $"自动派工已停止：{reason}。请核对游戏状态，不自动重发升级请求。");
        }
    });
}
