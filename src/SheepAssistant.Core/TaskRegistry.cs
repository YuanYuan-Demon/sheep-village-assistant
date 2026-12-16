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
    public static TaskRegistry Default { get; } = new(new ITaskHandler[]
    {
        new FriendTaskHandler(TaskKind.Both, "好友综合任务"),
        new FriendTaskHandler(TaskKind.Workers, "抓苦工"),
        new FriendTaskHandler(TaskKind.Wolves, "敲间谍狼")
    });
    sealed class FriendTaskHandler(TaskKind kind, string title) : ITaskHandler
    {
        public TaskKind Kind => kind;
        public string Title => title;
        public string Summarize(TaskResult r) => $"完成：雇佣 {r.Hires}，估价 {r.Silver}，敲狼 {r.Wolves}，跳过 {r.Skipped}";
        public void Validate(TaskSpec spec)
        {
            if (spec.Kind != Kind) throw new InvalidDataException("任务类型不匹配");
            spec.Options.Validate();
        }
        public Task<TaskResult> ExecuteAsync(IGameSession session, string uid, TaskSpec spec, bool execute, Action<string> log, CancellationToken stop)
            => FriendTasks.RunAsync(session, uid, spec, execute, log, stop);
    }
}
public enum QueuePhase { Verifying, SwitchingAccount, RunningTask, TaskCompleted }
public sealed record QueueProgress(QueuePhase Phase, Guid AccountId, string AccountName, Guid? TaskId, string TaskName, int Completed, int Total);
