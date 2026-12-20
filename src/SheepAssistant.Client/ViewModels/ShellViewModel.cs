using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SheepAssistant.Core;

namespace SheepAssistant.Client;

public sealed partial class ShellViewModel : ObservableObject, IDisposable
{
    readonly Workspace workspace;
    ProfileStore Store => workspace.Store;
    readonly AccountSessions sessions = new();
    readonly QueueExecutionService queue;
    readonly SemaphoreSlim prompts = new(1);
    readonly CancellationTokenSource lifetime = new();
    CancellationTokenSource? running;
    IDisposable? backgroundWork;
    TaskCompletionSource<string?>? answer;
    long? saveAt;
    bool loading, failed, disposed, queueRunning;
    public ObservableCollection<AccountItem> Accounts { get; } = [];
    public ColumnOption[] Columns { get; }
    [ObservableProperty] AccountItem current = null!;
    [ObservableProperty] TaskItem? selectedTask;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasDraft))] TaskDraft? draft;
    [ObservableProperty] bool overview;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanEdit))] bool busy;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Wide))] bool compact;
    [ObservableProperty] bool editing;
    [ObservableProperty] int page;
    [ObservableProperty] int scope;
    [ObservableProperty] string status = "就绪";
    [ObservableProperty] string saveState = "自动保存";
    [ObservableProperty] string question = "";
    [ObservableProperty] string code = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasImage))] byte[]? image;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanEdit))] bool prompting;
    public bool CanEdit => !failed && !Busy && !Prompting && !disposed;
    public bool Wide => !Compact;
    public bool HasDraft => Draft != null;
    public bool HasImage => Image != null;
    public bool Windows => !workspace.Mobile;
    public bool CanUpdate => workspace.Updates != null;
    TaskCompletionSource? resume;
    public bool Foreground
    {
        get => resume == null;
        set
        {
            if (!value) resume ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            else if (resume is { } pending)
            {
                resume = null;
                pending.TrySetResult();
            }
        }
    }
    public static string[] Scopes { get; } = ["全部勾选账号", "仅选中任务", "从选中任务开始"];
    public ShellViewModel(Workspace workspace)
    {
        this.workspace = workspace;
        queue = new(sessions);
        compact = workspace.Mobile;
        string[]? visible = null;
        try { visible = Store.LoadOverview(); } catch { Log(null, "未能读取参数总览设置"); }
        ColumnOption Column(string key, string title) => new(key, title, visible?.Contains(key) ?? true, ChangeColumns);
        Columns = [Column("Strategy", "顺序与价格"), Column("Budget", "预算"), Column("Reserve", "预留"),
            Column("MinPower", "最低力量"), Column("MaxHires", "抓取数量"), Column("MaxWolves", "最大敲狼")];
        try
        {
            var profiles = Store.Load();
            Validate(profiles);
            foreach (var p in profiles) Accounts.Add(new(this, p));
        }
        catch
        {
            failed = true; SaveState = "只读";
            Status = "profiles.json 无效，已禁止保存和运行。请修复后重启。";
        }
        if (Accounts.Count == 0) Accounts.Add(new(this, new() { Name = "默认账号" }));
        LoadSettings();
        Display(Accounts[0]);
    }

    static void Validate(IEnumerable<AccountProfile> profiles)
    {
        foreach (var p in profiles)
        {
            if (string.IsNullOrWhiteSpace(p.Name) || p.ExpectedUid.Any(char.IsControl)) throw new InvalidDataException("账号配置无效");
            foreach (var task in p.Tasks) TaskRegistry.Default.Resolve(task.Kind).Validate(task);
        }
    }
    partial void OnOverviewChanged(bool value) => RefreshTasks();
    partial void OnBusyChanged(bool value) => RefreshTasks();
    partial void OnPromptingChanged(bool value) => RefreshTasks();
    void RefreshTasks() { if (Current != null) foreach (var task in Current.Tasks) task.Refresh(); }
    void ChangeColumns()
    {
        RefreshTasks();
        try { if (!failed) Store.SaveOverview(Columns.Where(c => c.Visible).Select(c => c.Key)); }
        catch { Status = "总览设置保存失败"; }
    }
    public void MarkDirty()
    {
        if (loading || !CanEdit) return;
        saveAt = Environment.TickCount64 + 500; SaveState = "待保存";
    }
    public bool Flush()
    {
        if (failed || disposed) return false;
        if (saveAt == null) return true;
        try
        {
            var updated = Draft?.Build(SelectedTask!.Spec);
            ApplyAccount();
            if (updated != null) SelectedTask!.Commit(updated);
            SaveProfiles();
            saveAt = null;
            SaveState = ChangingLogin ? "请登录核对新账号" : "已保存";
            return true;
        }
        catch (Exception e)
        {
            saveAt = long.MaxValue;
            SaveState = e is InvalidDataException ? e.Message : "保存失败，请检查本机存储";
            return false;
        }
    }
    void SaveProfiles()
    {
        foreach (var row in Accounts)
        {
            row.Profile.Enabled = row.Enabled;
            row.Profile.Tasks = row.Tasks.Select(t => { t.Spec.Enabled = t.Enabled; return t.Spec; }).ToList();
            row.KeepWhitelistNames();
        }
        Store.Save(Accounts.Select(a => a.Profile));
        Current.Refresh();
        RefreshIdentity();
    }
    public void SelectAccount(AccountItem row)
    {
        if (row == Current || Prompting || !Accounts.Contains(row) || (!CanEdit && !queueRunning)) return;
        if (!queueRunning && !Flush()) return;
        Display(row);
    }
    void Display(AccountItem row)
    {
        loading = true;
        if (Current != null) Current.Active = false;
        Current = row; row.Active = true;
        LoadAccount(); LoadTask(row.Tasks.FirstOrDefault());
        Scope = 0; Editing = false; Board = null;
        RefreshLogs(); RefreshIdentity(); RefreshTasks();
        loading = false;
    }
    void LoadTask(TaskItem? task)
    {
        if (SelectedTask != null) SelectedTask.Active = false;
        SelectedTask = task; Friends.Clear(); Search = "";
        if (task != null) task.Active = true;
        Draft = task == null ? null : new(task.Spec, MarkDirty, Current.FriendNames);
    }
    public void SelectTask(TaskItem task)
    {
        if (!CanEdit || !Current.Tasks.Contains(task) || !Flush()) return;
        Overview = false; LoadTask(task); Editing = true;
    }
    [RelayCommand] void Back()
    {
        if (Prompting) Reply("cancel");
        else if (Editing && Page == 0) { if (Flush()) Editing = false; }
        else Page = 0;
    }
    [RelayCommand] void AddTask()
    {
        if (!CanEdit || !Flush()) return;
        var row = new TaskItem(this, new TaskSpec());
        Current.Tasks.Add(row); Overview = false; LoadTask(row); Editing = true; MarkDirty();
    }
    [RelayCommand] void CheckTasks(string value)
    {
        if (CanEdit) foreach (var task in Current.Tasks) task.Enabled = value == "all";
    }
    [RelayCommand] void EditTask(string action) { if (SelectedTask != null) TaskAction(SelectedTask, action); }
    internal void TaskAction(TaskItem item, string action)
    {
        if (!CanEdit || !Current.Tasks.Contains(item)) return;
        if (action == "undo" && item == SelectedTask)
        {
            if (saveAt == null) item.Undo();
            LoadTask(item); MarkDirty(); Flush(); return;
        }
        if (!Flush()) return;
        var list = Current.Tasks; int index = list.IndexOf(item);
        switch (action)
        {
            case "copy":
                var copy = new TaskItem(this, item.Spec with { Id = Guid.NewGuid(), Options = item.Spec.Options with { } });
                list.Insert(index + 1, copy); LoadTask(copy); break;
            case "up" when index > 0: list.Move(index, index - 1); break;
            case "down" when index < list.Count - 1: list.Move(index, index + 1); break;
            case "delete": _ = DeleteTaskAsync(item); return;
            default: return;
        }
        MarkDirty();
    }
    async Task DeleteTaskAsync(TaskItem item)
    {
        if (!await ConfirmAsync($"从当前账号删除任务「{item.Title}」？")) return;
        Current.Tasks.Remove(item); LoadTask(Current.Tasks.FirstOrDefault()); Editing = false; Scope = 0; MarkDirty();
    }
    public void Reorder(object from, object to)
    {
        if (!CanEdit || !Flush() || from == to) return;
        if (from is TaskItem a && to is TaskItem b && Current.Tasks.Contains(a) && Current.Tasks.Contains(b))
            Current.Tasks.Move(Current.Tasks.IndexOf(a), Current.Tasks.IndexOf(b));
        else if (from is AccountItem c && to is AccountItem d && Accounts.Contains(c) && Accounts.Contains(d))
            Accounts.Move(Accounts.IndexOf(c), Accounts.IndexOf(d));
        else return;
        MarkDirty();
    }
    [RelayCommand] async Task ToggleRestartAsync()
    {
        if (!CanEdit || Draft is not { Mine: true } draft) return;
        if (draft.Restart || await ConfirmAsync("取消正在挖掘的矿山会丢失进度和奖励。确认每次执行（含定时）都取消并重开？"))
            draft.Restart = !draft.Restart;
    }

    internal async Task<bool> ConfirmAsync(string text)
    {
        try { return await AskAsync(text, null, running?.Token ?? lifetime.Token) == "ok"; }
        catch (OperationCanceledException) { return false; }
    }
    async Task<string?> AskAsync(string text, byte[]? captcha, CancellationToken token)
    {
        await prompts.WaitAsync(token);
        try
        {
            // Don't measure or focus a new captcha against a suspended Android surface.
            while (captcha != null && workspace.Mobile && resume is { } pending)
                await pending.Task.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Code = ""; Question = text; Image = captcha; Prompting = true;
            return await answer.Task.WaitAsync(token);
        }
        finally { answer = null; Image = null; Prompting = false; prompts.Release(); }
    }
    [RelayCommand] void Reply(string value)
    {
        if (value == "ok" && HasImage && string.IsNullOrWhiteSpace(Code)) return;
        if (value == "cancel" && HasImage) answer?.TrySetException(new InvalidOperationException("已取消验证码"));
        else answer?.TrySetResult(value == "refresh" ? null : HasImage ? Code.Trim() : value);
    }
    [RelayCommand] void Stop() => running?.Cancel();
    // Only after authorization, never for an idle timer or an interactive login.
    void AllowBackgroundRun()
    {
        if (workspace.BeginBackgroundWork is not { } begin || running == null) return;
        try
        {
            backgroundWork = begin(running.Cancel);
            if (queueRunning) Status = "队列运行中 · 可切到后台继续执行";
        }
        catch
        {
            Status = "后台运行可能受限，建议保持应用在前台";
            Log(null, Status);
        }
    }
    public void Suspend(bool finishing)
    {
        Foreground = false;
        if (finishing || (!choosingFile && !queueRunning && backgroundWork == null)) Stop();
        if (!finishing) return;
        if (Prompting) Reply("cancel");
        dispatches.Clear(); Board = null; Password = "";
        RefreshIdentity();
    }
    async Task ExclusiveAsync(Func<CancellationToken, Task> action, bool isQueue = false)
    {
        if (!CanEdit) return;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        running = source; queueRunning = isQueue; Busy = true;
        Status = isQueue ? "队列运行中 · 可切换账号查看进度" : "正在处理…";
        try { await action(source.Token); }
        catch (Exception ex) { NotifyError(ex); }
        finally
        {
            backgroundWork?.Dispose(); backgroundWork = null;
            running = null; queueRunning = false; Busy = false; RefreshIdentity();
            if (Status == "正在处理…") Status = "就绪";
            if (disposed) Release();
        }
    }
    void NotifyError(Exception ex)
    {
        Status = ex switch
        {
            OperationCanceledException => "已停止，请核对在途请求的游戏状态。",
            InvalidOperationException or InvalidDataException or ReadFailure => ex.Message,
            _ => "操作失败，请检查网络或本机存储。"
        };
        Log(null, Status);
    }
    public void Dispose()
    {
        if (disposed) return;
        if (!Busy) Flush();
        var waitForOperation = Busy;
        disposed = true; lifetime.Cancel();
        if (!waitForOperation) Release();
    }
    void Release() { sessions.Dispose(); workspace.Dispose(); lifetime.Dispose(); }
}
