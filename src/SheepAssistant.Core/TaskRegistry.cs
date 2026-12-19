namespace SheepAssistant.Core;

public interface ITaskHandler
{
    TaskKind Kind { get; }
    string Title { get; }
    void Validate(TaskSpec spec);
    string Summarize(TaskResult result) => "完成：" + Title;
    Task<TaskResult> ExecuteAsync(IGameSession session, string uid, TaskSpec spec, bool execute, Action<string> log, CancellationToken stop);
}

public sealed class TaskRegistry
{
    readonly Dictionary<TaskKind, ITaskHandler> handlers;
    public TaskRegistry(IEnumerable<ITaskHandler> items)
    {
        handlers = items.ToDictionary(x => x.Kind);
    }
    public ITaskHandler Resolve(TaskKind kind) => handlers.TryGetValue(kind, out var handler)
        ? handler : throw new InvalidDataException("未注册的任务类型：" + kind);
    public IReadOnlyList<ITaskHandler> All => handlers.Values.ToArray();
    public static TaskRegistry Default { get; } = new([
        new FriendTaskHandler(TaskKind.Workers),
        new FriendTaskHandler(TaskKind.Wolves),
        new FriendTaskHandler(TaskKind.VisitRewards),
        new FriendTaskHandler(TaskKind.MineHelp),
        new MineExcavation()
    ]);
    sealed class FriendTaskHandler(TaskKind kind) : ITaskHandler
    {
        public TaskKind Kind => kind;
        public string Title => TaskLabels.Name(kind);
        public string Summarize(TaskResult r) => Kind switch
        {
            TaskKind.Workers => $"抓苦工{(r.Preview ? "预览，预计" : "完成，")}雇佣 {r.Hires} 人，估价 {r.Silver} 银币，跳过 {r.Skipped} 人",
            TaskKind.Wolves => r.Preview ? $"敲狼预览，预计敲狼 {r.Wolves} 只" : $"敲狼完成，敲狼 {r.Wolves} 只，跳过 {r.Skipped} 人{r.RewardSummary}",
            TaskKind.VisitRewards => r.Preview ? $"访问好友奖励预览，可领取 {r.Visits} 份" : $"访问好友奖励完成，本次确认领取 {r.Visits} 份",
            TaskKind.MineHelp => r.Preview ? $"好友矿山加速预览，预计可帮助 {r.MineHelps} 位好友" : $"好友矿山加速完成，本次确认帮助 {r.MineHelps} 位好友{r.RewardSummary}",
            _ => throw new InvalidDataException("未知好友任务")
        };
        public void Validate(TaskSpec spec)
        {
            if (spec.Kind != Kind) throw new InvalidDataException("任务类型不匹配");
            spec.Options.Validate();
            if (Kind == TaskKind.MineHelp) spec.Options.MineWhitelist();
        }
        public Task<TaskResult> ExecuteAsync(IGameSession session, string uid, TaskSpec spec, bool execute, Action<string> log, CancellationToken stop)
            => FriendTasks.RunAsync(session, uid, spec, execute, log, stop);
    }
}
public enum QueuePhase { Verifying, RunningTask, TaskCompleted, Failed, Stopped }
public sealed record QueueProgress(QueuePhase Phase, Guid AccountId, string AccountName, Guid? TaskId, string TaskName, int Completed, int Total);
