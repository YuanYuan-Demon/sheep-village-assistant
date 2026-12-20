using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SheepAssistant.Core;

namespace SheepAssistant.Client;

public sealed partial class AccountItem : ObservableObject
{
    readonly ShellViewModel owner;
    public AccountProfile Profile { get; }
    public ObservableCollection<TaskItem> Tasks { get; } = [];
    internal Dictionary<string, string> FriendNames { get; }
    public string Title => Profile.Name;
    public string Identity => Profile.ExpectedUid.Length == 0 ? "尚未绑定" : "UID " + Profile.ExpectedUid;
    [ObservableProperty] bool enabled;
    [ObservableProperty] bool active;
    [ObservableProperty] string progress = "";
    public AccountItem(ShellViewModel owner, AccountProfile profile)
    {
        this.owner = owner;
        Profile = profile;
        FriendNames = profile.MineFriendNames is { } saved ? new(saved) : [];
        enabled = profile.Enabled;
        foreach (var task in profile.Tasks) Tasks.Add(new(owner, task));
    }
    internal void KeepWhitelistNames()
    {
        // The full roster stays in memory. Only names referenced by this account's tasks go to disk.
        var uids = Tasks.Where(t => t.Spec.Kind == TaskKind.MineHelp)
            .SelectMany(t => t.Spec.Options.MineWhitelist()).Distinct();
        var names = uids.Where(FriendNames.ContainsKey).ToDictionary(uid => uid, uid => FriendNames[uid]);
        Profile.MineFriendNames = names.Count == 0 ? null : names;
    }
    partial void OnEnabledChanged(bool value) => owner.MarkDirty();
    public void Refresh()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Identity));
    }
    [RelayCommand] void Select() => owner.SelectAccount(this);
}

public sealed partial class ColumnOption(string key, string title, bool shown, Action changed) : ObservableObject
{
    public string Key { get; } = key;
    public string Title { get; } = title;
    [ObservableProperty] bool visible = shown;
    partial void OnVisibleChanged(bool value) => changed();
}

public sealed partial class TaskItem : ObservableObject
{
    readonly ShellViewModel owner;
    public TaskSpec Spec { get; private set; }
    TaskSpec? undo;
    public string Title => Spec.DisplayName();
    public string KindLabel => !string.IsNullOrWhiteSpace(Spec.Name) ? TaskLabels.Name(Spec.Kind) : Spec.Kind switch
    {
        TaskKind.Workers => Value("MaxHires") + " 人 · " + TaskLabels.Name(Spec.Options.Price),
        TaskKind.Wolves => $"每次最多 {Spec.Options.MaxWolves} 只",
        _ => Value("Strategy")
    };
    public bool ShowLabel => !owner.Overview || !string.IsNullOrWhiteSpace(Spec.Name);
    public string Summary => string.Join("   ·   ", owner.Columns.Where(c => c.Visible).Select(c => Value(c.Key)).Where(x => x.Length > 0));
    public bool ShowSummary => owner.Overview && Summary.Length > 0;
    public bool Editable => owner.CanEdit;
    [ObservableProperty] bool enabled;
    [ObservableProperty] bool active;
    [ObservableProperty] bool running;
    public TaskItem(ShellViewModel owner, TaskSpec spec)
    {
        this.owner = owner;
        Spec = spec;
        enabled = spec.Enabled;
    }
    partial void OnEnabledChanged(bool value) => owner.MarkDirty();
    string Value(string key)
    {
        var o = Spec.Options;
        if (Spec.Kind == TaskKind.Wolves && key == "MaxWolves") return $"敲狼 ≤ {o.MaxWolves}";
        if (Spec.Kind != TaskKind.Workers) return key == "Strategy" ? Spec.Kind switch
        {
            TaskKind.MineHelp => (o.MineWhitelistOnly ? "仅白名单" : "白名单优先") + $" · {o.MineWhitelist().Length} 人",
            TaskKind.MineExcavation => $"{o.MineHours} 小时 · " + (o.RestartActiveMine ? "取消重开" : "忙时跳过"),
            TaskKind.VisitRewards => "按每日剩余额度",
            _ => ""
        } : "";
        return key switch
        {
            "Strategy" => TaskLabels.Name(o.Order) + " / " + TaskLabels.Name(o.Price),
            "Budget" => "预算 " + (o.Budget?.ToString() ?? "不限"),
            "Reserve" => $"预留 {o.Reserve}", "MinPower" => $"力量 ≥ {o.MinPower}",
            "MaxHires" => (o.FillToTarget ? "补足 " : "新增 ") + o.MaxHires,
            _ => ""
        };
    }
    public void Refresh()
    {
        OnPropertyChanged(nameof(Title)); OnPropertyChanged(nameof(KindLabel));
        OnPropertyChanged(nameof(Summary)); OnPropertyChanged(nameof(ShowSummary)); OnPropertyChanged(nameof(ShowLabel));
        OnPropertyChanged(nameof(Editable));
    }
    public void Commit(TaskSpec draft)
    {
        if (Spec != draft) { undo = Spec; Spec = draft; Refresh(); }
    }
    public void Undo()
    {
        if (undo == null) return;
        Spec = undo; undo = null; Refresh();
    }
    [RelayCommand] void Select() => owner.SelectTask(this);
    [RelayCommand] void Action(string action) => owner.TaskAction(this, action);
    [RelayCommand] Task RunAsync(string action) => owner.RunItemAsync(this, action);
}

// Invalid intermediate text stays in the draft. Validation creates a separate
// immutable-by-convention copy before the queue, history or disk can see edits.
public sealed partial class TaskDraft : ObservableObject
{
    static readonly ITaskHandler[] handlers = TaskRegistry.Default.All.ToArray();
    public static string[] Kinds { get; } = handlers.Select(h => h.Title).ToArray();
    public static string[] Orders { get; } = Enum.GetValues<HireOrder>().Select(TaskLabels.Name).ToArray();
    public static string[] Prices { get; } = Enum.GetValues<HirePrice>().Select(TaskLabels.Name).ToArray();
    public static string[] Durations { get; } = ["4 小时", "8 小时", "12 小时"];
    public TaskKind Kind => Index >= 0 && Index < handlers.Length ? handlers[Index].Kind : 0;
    public bool Workers => Kind == TaskKind.Workers;
    public bool Wolves => Kind == TaskKind.Wolves;
    public bool Visits => Kind == TaskKind.VisitRewards;
    public bool Help => Kind == TaskKind.MineHelp;
    public bool Mine => Kind == TaskKind.MineExcavation;
    [ObservableProperty] string name;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Workers), nameof(Wolves), nameof(Visits), nameof(Help), nameof(Mine))] int index;
    [ObservableProperty] int order;
    [ObservableProperty] int price;
    [ObservableProperty] bool fillToTarget;
    [ObservableProperty] string budget;
    [ObservableProperty] string reserve;
    [ObservableProperty] string power;
    [ObservableProperty] string maxHires;
    [ObservableProperty] string maxWolves;
    [ObservableProperty] bool whitelistOnly;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Whitelist))] string uids;
    [ObservableProperty] int hours;
    [ObservableProperty] bool restart;
    readonly IReadOnlyDictionary<string, string> friendNames;
    public FriendIdentity[] Whitelist
    {
        get
        {
            string[] ids;
            try { ids = new TaskOptions { MineFriendUids = Uids }.MineWhitelist(); }
            catch (InvalidDataException) { return []; } // Incomplete edits are validated on save.
            return ids.Select(uid => new FriendIdentity(uid, friendNames.GetValueOrDefault(uid) ?? "待识别")).ToArray();
        }
    }
    internal void RefreshWhitelist() => OnPropertyChanged(nameof(Whitelist));
    public TaskDraft(TaskSpec task, Action edited, IReadOnlyDictionary<string, string> friendNames)
    {
        this.friendNames = friendNames;
        var o = task.Options;
        name = task.Name; index = Array.FindIndex(handlers, h => h.Kind == task.Kind);
        order = (int)o.Order; price = (int)o.Price - 1; fillToTarget = o.FillToTarget;
        budget = o.Budget?.ToString() ?? ""; reserve = o.Reserve.ToString(); power = o.MinPower.ToString();
        maxHires = o.MaxHires.ToString(); maxWolves = o.MaxWolves.ToString(); whitelistOnly = o.MineWhitelistOnly;
        uids = o.MineFriendUids ?? ""; hours = o.MineHours / 4 - 1; restart = o.RestartActiveMine;
        PropertyChanged += (_, e) => { if (e.PropertyName != nameof(Whitelist)) edited(); };
    }
    public static long Number(string? value, string label, long max = long.MaxValue) =>
        long.TryParse(value?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n <= max
            ? n : throw new InvalidDataException(label + "需填写有效非负整数");
    public TaskSpec Build(TaskSpec original)
    {
        var o = original.Options with { };
        if (Workers)
        {
            if (Price is not (0 or 1)) throw new InvalidDataException("请选择价格范围");
            o.Order = (HireOrder)Order; o.Price = (HirePrice)(Price + 1); o.FillToTarget = FillToTarget;
            o.Budget = string.IsNullOrWhiteSpace(Budget) ? null : Number(Budget, "预算");
            o.Reserve = Number(Reserve, "预留"); o.MinPower = Number(Power, "力量");
            o.MaxHires = (int)Number(MaxHires, "人数", int.MaxValue);
        }
        if (Wolves) o.MaxWolves = (int)Number(MaxWolves, "最大敲狼数", int.MaxValue);
        if (Help) { o.MineWhitelistOnly = WhitelistOnly; o.MineFriendUids = Uids?.Trim() ?? ""; }
        if (Mine) { o.MineHours = (Hours + 1) * 4; o.RestartActiveMine = Restart; }
        var result = original with { Kind = Kind, Options = o, Name = Name?.Trim() ?? "" };
        TaskRegistry.Default.Resolve(Kind).Validate(result);
        return result;
    }
}
