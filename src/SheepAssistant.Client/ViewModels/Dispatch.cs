using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SheepAssistant.Core;
using static SheepAssistant.Client.TaskDraft;

namespace SheepAssistant.Client;

public sealed partial class WorkerChoice(WorkerState worker) : ObservableObject
{
    public string Id => worker.Id;
    public string Title => $"{worker.Name} · 力量 {worker.Power} · 最多升 {worker.MaxRise} 级";
    [ObservableProperty] bool assigned;
}

public sealed partial class TowerChoice(FrontlineSnapshot state, TowerState tower) : ObservableObject
{
    public TowerState Tower => tower;
    public string Summary => tower.Describe(state.Now) + (tower.Done > state.Now ? $"，预计 {state.EstimateLocal(tower.Done.Value):MM-dd HH:mm} 完工" : "");
    public string Tile => $"{tower.Place} · {tower.Level} 级";
    public string Color => !tower.Valid ? "#ECEDEF" : tower.Busy(state.Now) ? "#FFE5C2" : tower.Level == tower.MaxLevel ? "#D6EDFF" : "#D6F5E6";
    public WorkerChoice[] Team { get; } = state.Workers.Where(w => w.Available(state.Now)).Select(w => new WorkerChoice(w)).ToArray();
    [ObservableProperty] string rise = "1";
    [ObservableProperty] bool selected;
    public TowerUpgrade Estimate() => TowerUpgrade.Estimate(state, tower.Place, (int)Number(Rise, "升级级数", 10000), Team.Where(w => w.Assigned).Select(w => w.Id));
}

public sealed partial class BoardViewModel(FrontlineSnapshot state, IGameSession session) : ObservableObject
{
    public FrontlineSnapshot State => state;
    public IGameSession Session => session;
    public string Summary => $"{state.Wolves}\n银币 {state.Gold}  ·  力量 {state.Power}  ·  查询 {state.ReceivedAt.ToLocalTime():HH:mm:ss}";
    public string Roster => string.Join("\n", state.Workers.Select(w => w.Describe(state.Now) +
        (w.FreeAt > state.Now ? $"，预计 {state.EstimateLocal(w.FreeAt.Value):MM-dd HH:mm} 空闲" : "")));
    public TowerChoice[] Towers { get; } = state.Towers.Select(t => new TowerChoice(state, t)).ToArray();
    public IEnumerable<TowerChoice> Selected => Towers.Where(t => t.Selected);
    [ObservableProperty] bool details;
    [ObservableProperty] string target = "";
    [ObservableProperty] string budget = "";
    [ObservableProperty] string keep = "0";
    [ObservableProperty] string size = "3";
}

public sealed partial class ShellViewModel
{
    sealed record ActiveDispatch(string Owner, IGameSession Session, TowerDispatch Plan, DateTimeOffset Due);
    readonly Dictionary<Guid, ActiveDispatch> dispatches = [];
    [ObservableProperty] BoardViewModel? board;
    public string DispatchStatus => dispatches.TryGetValue(Current.Profile.Id, out var job)
        ? $"自动派工 · {job.Plan.RemainingText} · {job.Due.ToLocalTime():HH:mm:ss} 复查" : "未开启自动派工";
    [RelayCommand] Task QueryAsync()
    {
        if (!ReadyForNetwork()) return Task.CompletedTask;
        Board = null;
        return ExclusiveAsync(async ct =>
        {
            var p = Current.Profile;
            try
            {
                await EnsureLoginAsync(p, false, Password, ct);
                var session = await sessions.SwitchAsync(p, ct);
                var state = await Frontline.ReadAsync(session, p.ExpectedUid, ct);
                ct.ThrowIfCancellationRequested(); Board = new(state, session);
                Status = $"查询完成 · {state.Towers.Length} 座塔"; Log(p, state.Wolves);
            }
            catch { dispatches.Remove(p.Id); throw; }
        });
    }
    [RelayCommand] Task AssignAsync(string mode)
    {
        if (!ReadyForNetwork() || Board is not { } board) return Task.CompletedTask;
        var p = Current.Profile;
        return ExclusiveAsync(async ct =>
        {
            if (dispatches.ContainsKey(p.Id)) throw new InvalidOperationException("请先停止自动派工");
            if (!sessions.IsCurrent(p.Id, board.State.Owner, board.Session) || p.ExpectedUid != board.State.Owner)
                throw new InvalidOperationException("会话已变化，请重新查询");
            var keep = Number(board.Keep, "预留银币");
            if (mode == "once")
            {
                var jobs = board.Selected.Select(t => t.Estimate()).ToArray();
                var once = new SingleDispatch(board.State, jobs, keep);
                var quotes = string.Join("\n", jobs.Select(j => $"{j.Description} · {j.Seconds} 秒，预计 {DateTime.Now.AddSeconds(j.Seconds):MM-dd HH:mm:ss} 完工"));
                if (!await ConfirmAsync($"确认单次联网指派？已提交的升级不可撤销。\n{quotes}\n合计 {once.Total} 银币，预留 {keep}")) return;
                Board = null;
                int count = 0;
                try
                {
                    AllowBackgroundRun();
                    await once.ExecuteAsync(board.Session, line => { count++; Log(p, line); }, ct);
                    Status = $"已确认 {count} 座，合计 {once.Total} 银币";
                }
                catch { Log(p, $"已确认 {count}/{once.Count} 座，请重新查询，勿直接重发"); throw; }
            }
            else if (mode == "auto")
            {
                var places = board.Selected.Select(t => t.Tower.Place).ToArray();
                var plan = new TowerDispatch(board.State, places, Number(board.Target, "目标等级"),
                    string.IsNullOrWhiteSpace(board.Budget) ? null : Number(board.Budget, "预算"), keep, (int)Number(board.Size, "人数", 3));
                if (!await ConfirmAsync($"授权联网自动派工？{p.Name} · 塔位 {string.Join("、", places)}\n目标 {board.Target} 级，每塔最多 {board.Size} 人，预算 {plan.BudgetText}，保留 {keep} 银币。将持续派工，已提交不可撤销。")) return;
                Board = null;
                dispatches[p.Id] = new(p.ExpectedUid, board.Session, plan, DateTimeOffset.UtcNow);
                await StepAsync(p, ct);
            }
        });
    }
    [RelayCommand] void StopDispatch()
    {
        if (CanEdit && dispatches.Remove(Current.Profile.Id))
        {
            Log(Current.Profile, "已停止后续派工，已提交的升级不会撤销"); RefreshIdentity();
        }
    }
    async Task<bool> DispatchTickAsync()
    {
        var due = dispatches.OrderBy(x => x.Value.Due).FirstOrDefault();
        if (due.Value == null || due.Value.Due > DateTimeOffset.UtcNow) return false;
        var row = Accounts.FirstOrDefault(a => a.Profile.Id == due.Key);
        if (row == null) dispatches.Remove(due.Key);
        else await ExclusiveAsync(ct => StepAsync(row.Profile, ct));
        return true;
    }
    async Task StepAsync(AccountProfile p, CancellationToken ct)
    {
        // Consume the grant before I/O. Only a successful, verified step can rearm it.
        if (!dispatches.Remove(p.Id, out var work)) return;
        try
        {
            if (p.ExpectedUid != work.Owner || !sessions.IsCurrent(p.Id, work.Owner, work.Session))
                throw new InvalidOperationException("会话已变化，自动派工停止");
            AllowBackgroundRun();
            var result = await work.Plan.StepAsync(work.Session, ct);
            ct.ThrowIfCancellationRequested();
            if (result.CheckAfter is { } wait) dispatches[p.Id] = work with { Due = DateTimeOffset.UtcNow + wait };
            Status = result.Message; Log(p, result.Message);
        }
        catch { Log(p, "自动派工已停止，请核对游戏状态，不自动重发"); throw; }
    }
}
