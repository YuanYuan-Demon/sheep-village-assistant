using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using SheepAssistant.Core;
namespace SheepAssistant.Desktop;

// UI-independent execution state; the view supplies confirmation and credential dialogs.
public sealed class MainViewModel : INotifyPropertyChanged
{
    public ObservableCollection<AccountProfile> Profiles { get; } = [];
    public IReadOnlySet<Guid> ReadyAccounts { get; private set; } = new HashSet<Guid>();
    public void UpdateReadyAccounts(AccountSessions sessions)
    {
        ReadyAccounts = Profiles.Where(p => sessions.IsReady(p.Id, p.ExpectedUid)).Select(p => p.Id).ToHashSet();
        Changed(nameof(ReadyAccounts));
    }
    public ObservableCollection<string> Logs { get; } = [];
    public event PropertyChangedEventHandler? PropertyChanged;
    bool busy, valid = true;
    string status = "就绪", current = "等待执行";
    int completed, total = 1;
    CancellationTokenSource? active;
    public bool IsBusy { get => busy; private set { busy = value; Changed(); Changed(nameof(CanEdit)); RefreshCommands(); } }
    public bool ConfigValid { get => valid; set { valid = value; Changed(); Changed(nameof(CanEdit)); RefreshCommands(); } }
    public bool CanEdit => !IsBusy && ConfigValid;
    public string Status { get => status; private set { status = value; Changed(); } }
    public string Current { get => current; private set { current = value; Changed(); } }
    public int Completed { get => completed; private set { completed = value; Changed(); } }
    public int Total { get => total; private set { total = value; Changed(); } }
    public ICommand DemoCommand { get; }
    public ICommand PreviewCommand { get; }
    public ICommand ExecuteCommand { get; }
    public ICommand StopCommand { get; }
    public MainViewModel(Func<bool,bool,Task> run, Action<string> log)
    {
        async Task SafeRun(bool execute,bool demo) { try { await run(execute,demo); } catch { log("操作未完成，请检查配置与运行日志"); } }
        DemoCommand = new AsyncCommand(() => SafeRun(true,true), () => CanEdit);
        PreviewCommand = new AsyncCommand(() => SafeRun(false,false), () => CanEdit);
        ExecuteCommand = new AsyncCommand(() => SafeRun(true,false), () => CanEdit);
        StopCommand = new AsyncCommand(() => { active?.Cancel(); log("已请求停止，不会发出后续任务请求"); return Task.CompletedTask; }, () => IsBusy);
    }
    void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    void RefreshCommands() { foreach (var c in new[] { DemoCommand, PreviewCommand, ExecuteCommand, StopCommand }) ((AsyncCommand)c).Refresh(); }
    public async Task RunExclusiveAsync(Func<CancellationToken,Task> work)
    {
        if (IsBusy) return;
        using var cts = new CancellationTokenSource(); active = cts;
        IsBusy = true; Status = "正在运行"; Current = "准备执行"; Completed = 0; Total = 1;
        try { await work(cts.Token); }
        finally
        {
            active = null;
            if (Current == "准备执行") Current = "等待执行";
            IsBusy = false;
            Status = ConfigValid ? "就绪" : "配置异常";
        }
    }
    public void Cancel() => active?.Cancel();
    public void Report(QueueProgress p)
    {
        Total = Math.Max(1,p.Total); Completed = p.Completed;
        Current = p.Phase switch { QueuePhase.Verifying => "验证 " + p.AccountName, QueuePhase.SwitchingAccount => "切换 " + p.AccountName, QueuePhase.RunningTask => p.AccountName + " / " + p.TaskName, _ => "已完成 " + p.TaskName };
    }
    public void Finish(string outcome) => Current = outcome;
    sealed class AsyncCommand(Func<Task> action, Func<bool> allowed) : ICommand
    {
        bool executing;
        public event EventHandler? CanExecuteChanged;
        public bool CanExecute(object? parameter) => !executing && allowed();
        public async void Execute(object? parameter)
        {
            if (!CanExecute(parameter)) return;
            executing = true; Refresh();
            try { await action(); }
            finally { executing = false; Refresh(); }
        }
        public void Refresh() => CanExecuteChanged?.Invoke(this,EventArgs.Empty);
    }
}
