using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SheepAssistant.Core;

namespace SheepAssistant.Client;

public sealed record HistoryFile(string Path, string Title);
public sealed partial class ShellViewModel
{
    readonly List<(Guid? Id, string Line)> logs = [];
    List<string>? recording;
    DailySchedule schedule = new();
    DateOnly? considered;
    bool checkedUpdate;
    public ObservableCollection<string> Lines { get; } = [];
    public ObservableCollection<HistoryFile> History { get; } = [];
    [ObservableProperty] bool allLogs;
    [ObservableProperty] string historyText = "";
    [ObservableProperty] bool daily;
    [ObservableProperty] bool restoreSaved;
    [ObservableProperty] string at = "08:00";
    [ObservableProperty] bool autoCheck;
    [ObservableProperty] string scheduleStatus = "定时关闭";
    decimal dragDelaySeconds = 0.5m;
    public decimal DragDelaySeconds
    {
        get => dragDelaySeconds;
        set
        {
            if (!CanEdit || !SetProperty(ref dragDelaySeconds, NormalizeDragDelay(value))) return;
            try { Store.SaveDragDelay(DragDelaySeconds); }
            catch { Status = "拖拽防误操作时间仅本次生效，无法保存到本机"; }
        }
    }
    static decimal NormalizeDragDelay(decimal seconds) => Math.Round(Math.Clamp(seconds, 0m, 5m), 3, MidpointRounding.AwayFromZero);
    string Authorization => Path.Combine(workspace.Root, "avalonia-schedule.json");
    void LoadSettings()
    {
        try
        {
            var persisted = Store.LoadSchedule();
            // A WPF grant alone must never start unattended writes in a new client.
            var allowed = File.Exists(Authorization) && JsonSerializer.Deserialize<DailySchedule>(File.ReadAllBytes(Authorization)) == persisted;
            schedule = persisted with { Enabled = persisted.Enabled && allowed };
            Daily = schedule.Enabled; RestoreSaved = schedule.RestoreSavedAccounts; At = schedule.At.ToString("HH:mm", CultureInfo.InvariantCulture);
            ScheduleStatus = Daily ? "每日 " + At : persisted.Enabled ? "原版定时未在本端授权" : "定时关闭";
        }
        catch { ScheduleStatus = "定时配置异常，已禁用"; }
        try { AutoCheck = CanUpdate && Store.LoadAutoCheck(); } catch { AutoCheck = false; }
        try { dragDelaySeconds = NormalizeDragDelay(Store.LoadDragDelay()); }
        catch { Status = "无法读取拖拽设置，已使用默认值 0.5 秒"; }
    }
    partial void OnAllLogsChanged(bool value) => RefreshLogs();
    void RefreshLogs()
    {
        Lines.Clear();
        foreach (var (id, line) in logs) if (AllLogs || id == null || id == Current.Profile.Id) Lines.Add(line);
    }
    void Log(AccountProfile? account, string text)
    {
        var line = DateTime.Now.ToString("HH:mm:ss") + "   " + (account == null ? "" : $"[{account.Name}] ") + text;
        logs.Add((account?.Id, line));
        if (recording is { Count: < 10000 }) recording.Add(line);
        bool Visible(Guid? id) => id == null || AllLogs || id == Current?.Profile.Id;
        if (logs.Count > 2500) { if (Visible(logs[0].Id)) Lines.RemoveAt(0); logs.RemoveAt(0); }
        if (Visible(account?.Id)) Lines.Add(line);
    }
    [RelayCommand] void HistoryFolder()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            Directory.CreateDirectory(Store.HistoryFolder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Store.HistoryFolder) { UseShellExecute = true });
        }
        catch { Status = "无法打开历史目录"; }
    }
    [RelayCommand] void ReadHistory()
    {
        History.Clear(); HistoryText = "";
        try
        {
            if (!Directory.Exists(Store.HistoryFolder)) { Status = "暂无历史记录"; return; }
            foreach (var file in Directory.EnumerateFiles(Store.HistoryFolder, "*.json").OrderDescending().Take(200))
                History.Add(new(file, Path.GetFileNameWithoutExtension(file).Split('-') is [var date, var time, ..] ? $"{date}  ·  {time}" : "历史记录"));
        }
        catch { Status = "无法打开历史目录"; }
    }
    [RelayCommand] void OpenHistory(HistoryFile file)
    {
        try
        {
            if (!History.Contains(file) || new FileInfo(file.Path).Length > 16 * 1024 * 1024) throw new InvalidDataException();
            var h = JsonSerializer.Deserialize<RunHistory>(File.ReadAllBytes(file.Path))!;
            HistoryText = $"{h.Started:g} · {h.Mode} · {h.Outcome}\n" + string.Join("\n", h.Lines);
        }
        catch { HistoryText = "记录过大或损坏"; }
    }
    [RelayCommand] async Task SaveScheduleAsync()
    {
        if (!ReadyForNetwork()) return;
        if (!TimeOnly.TryParseExact(At, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        { Status = "请按 HH:mm 填写时间"; return; }
        var next = new DailySchedule { At = time, Enabled = Daily, RestoreSavedAccounts = RestoreSaved };
        if (Daily && !await ConfirmAsync($"授权每天 {At} 自动联网执行勾选的账号和任务？可能花费银币或放弃矿山进度，任务调整也会生效。Windows 与原版共用定时设置。")) return;
        try
        {
            Store.SaveSchedule(next);
            var tmp = Authorization + ".tmp";
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(next)); File.Move(tmp, Authorization, true);
            schedule = next; ScheduleStatus = Daily ? "每日 " + At : "定时关闭";
            Status = "定时配置已保存";
        }
        catch { schedule = new(); ScheduleStatus = "定时保存失败，本次启动已停用"; }
    }
    public async Task TickAsync(DateTime now)
    {
        if (!CanEdit || !Foreground) return;
        if (saveAt != null) { if (saveAt <= Environment.TickCount64) Flush(); return; }
        if (ChangingLogin) return;
        bool saved = schedule.Enabled == Daily && schedule.At.ToString("HH:mm", CultureInfo.InvariantCulture) == At && schedule.RestoreSavedAccounts == RestoreSaved;
        if (saved && schedule.DueDay(now) is DateOnly day && considered != day)
        {
            considered = day;
            try
            {
                if (Store.Claim(day))
                {
                    var plan = Store.Load(); Validate(plan);
                    await RunPlanAsync(plan.ToArray(), "daily");
                }
            }
            catch (Exception ex) { NotifyError(ex); }
            return;
        }
        if (await DispatchTickAsync()) return;
        if (!checkedUpdate && AutoCheck && workspace.Updates != null)
        {
            checkedUpdate = true;
            try
            {
                var version = await workspace.Updates.CheckAsync(lifetime.Token);
                if (version != null && !disposed) Log(null, $"发现新版 {version}，可在设置中更新");
            }
            catch { if (!disposed) Log(null, "启动版本检查未完成"); }
        }
    }
    [RelayCommand] void SaveUpdatePreference()
    {
        try { Store.SaveAutoCheck(AutoCheck); Status = "更新偏好已保存"; } catch { Status = "无法保存更新偏好"; }
    }
    [RelayCommand] Task UpdateAsync()
    {
        if (workspace.Updates is not { } updates || !Flush()) return Task.CompletedTask;
        return ExclusiveAsync(async ct =>
        {
            var version = await updates.CheckAsync(ct);
            if (version == null) { Status = "暂无兼容更新"; return; }
            string prompt = Windows ? $"发现版本 {version}，下载校验后打开新版本？旧版文件将保留。"
                : $"发现版本 {version}，打开官方发布页？请手动下载 APK，由系统验证安装签名。";
            if (await ConfirmAsync(prompt))
                await updates.InstallAsync(version, ct);
        });
    }
    internal static AccountProfile PartialPlan(AccountProfile account, Guid task, bool fromHere)
    {
        int i = account.Tasks.FindIndex(t => t.Id == task);
        if (i < 0) throw new InvalidDataException("请先选择起点任务");
        var tasks = new List<TaskSpec> { account.Tasks[i] with { Enabled = true } };
        if (fromHere) tasks.AddRange(account.Tasks.Skip(i + 1).Where(t => t.Enabled));
        return account with { Enabled = true, Tasks = tasks };
    }
    internal Task RunItemAsync(TaskItem row, string action)
    {
        if (!CanEdit || !Flush() || !Current.Tasks.Contains(row)) return Task.CompletedTask;
        LoadTask(row);
        var parts = action.Split(':');
        return RunSelectionAsync(parts[1], parts[0] == "from" ? 2 : 1);
    }
    [RelayCommand] Task RunAsync(string mode) => RunSelectionAsync(mode, Scope);
    async Task RunSelectionAsync(string mode, int scope)
    {
        if (!CanEdit || !Flush() || mode is not ("demo" or "preview" or "execute")) return;
        if (mode != "demo" && !ReadyForNetwork()) return;
        if (scope != 0 && SelectedTask == null) { Status = "请先选择任务"; return; }
        AccountProfile[] plan = scope == 0 ? Accounts.Select(a => a.Profile).ToArray() :
            [PartialPlan(Current.Profile, SelectedTask!.Spec.Id, scope == 2)];
        var selected = plan.Where(p => p.Enabled && p.Tasks.Any(t => t.Enabled)).ToArray();
        if (selected.Length == 0) { Status = "没有勾选的账号或任务"; return; }
        if (mode == "execute")
        {
            if (selected.Any(a => a.ExpectedUid.Length == 0)) { Status = "请先登录绑定每个执行账号的 UID"; return; }
            var description = string.Join("\n", selected.Select(p => $"{p.Name} · {p.ExpectedUid}：" +
                string.Join(" → ", p.Tasks.Where(t => t.Enabled).Select(t => t.RunTitle(TaskLabels.Name(t.Kind)) +
                    (t.Kind == TaskKind.MineExcavation && t.Options.RestartActiveMine ? "（取消重开）" : "")))));
            var background = workspace.Mobile ? "切到后台后任务会继续执行，可返回点「全部停止」。\n" : "";
            if (!await ConfirmAsync("确认联网写入？可能消耗资源或放弃矿山进度。各账号并行，失败不重发。\n" + background + "\n" + description)) return;
        }
        Page = 3;
        await RunPlanAsync(plan, mode);
    }
    Task RunPlanAsync(AccountProfile[] plan, string mode)
    {
        var temporary = (Current.Profile.Id, Password);
        bool demo = mode == "demo", scheduled = mode == "daily";
        string label = mode switch { "demo" => "离线模拟", "daily" => "每日定时", "execute" => "联网执行", _ => "联网预览" };
        return ExclusiveAsync(async ct =>
        {
            var started = DateTimeOffset.Now;
            var result = "失败"; int completed = 0;
            foreach (var a in Accounts) a.Progress = "";
            recording = [];
            void Report(QueueProgress progress)
            {
                var row = Accounts.Single(a => a.Profile.Id == progress.AccountId);
                foreach (var task in row.Tasks) task.Running = progress.Phase == QueuePhase.RunningTask && task.Spec.Id == progress.TaskId;
                row.Progress = $"{progress.Completed}/{progress.Total}  " + (progress.Phase switch
                {
                    QueuePhase.Verifying => "核对中", QueuePhase.Failed => "失败", QueuePhase.Stopped => "已停止",
                    QueuePhase.TaskCompleted when progress.Completed == progress.Total => "完成", _ => progress.TaskName
                });
                if (progress.Phase == QueuePhase.TaskCompleted && progress.Completed == progress.Total) completed++;
                if (Current == row) OnPropertyChanged(nameof(Current));
            }
            try
            {
                Log(null, label + (demo ? " · 不连接服务器" : mode == "preview" ? " · 不发送游戏写请求" : ""));
                if (!demo) AllowBackgroundRun();
                await queue.RunAsync(plan, mode != "preview", demo, Log, Report, ct,
                    !scheduled || schedule.RestoreSavedAccounts ? (p, token) => EnsureLoginAsync(p, scheduled,
                        !scheduled && p.Id == temporary.Id ? temporary.Password : null, token) : null);
                ct.ThrowIfCancellationRequested(); result = "成功";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { result = "停止"; Log(null, "请核对在途请求的游戏状态"); }
            catch (Exception ex) { if (completed > 0) result = "部分失败"; NotifyError(ex); }
            finally
            {
                Status = label + " · " + result; Log(null, Status);
                var history = new RunHistory(Guid.NewGuid(), started, DateTimeOffset.Now, label, result,
                    plan.Where(p => p.Enabled && p.Tasks.Any(t => t.Enabled)).Select(p => p.Name).ToArray(), recording.ToArray());
                recording = null;
                try { Store.SaveHistory(history); } catch { Log(null, "运行历史保存失败"); }
            }
        }, true);
    }
}
