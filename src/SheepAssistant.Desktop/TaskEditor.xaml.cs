using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SheepAssistant.Core;

namespace SheepAssistant.Desktop;

public partial class TaskEditor : UserControl
{
    internal TaskSpec Original { get; }
    internal TaskSpec? Previous { get; set; }
    string defaultName = "";
    internal bool IsDirty { get; set; }
    public event Action<bool>? Finished;
    internal event Action? Edited;
    internal event Action<TaskEditor>? MineFriendsRequested;
    internal bool CanPickMineFriends { set => PickMineFriends.IsEnabled = value; }

    public TaskEditor(TaskSpec task)
    {
        InitializeComponent();
        Original = task;
        TaskName.Text = task.Name;
        Kind.ItemsSource = TaskRegistry.Default.All;
        Kind.SelectedValue = task.Kind;
        foreach (var order in Enum.GetValues<HireOrder>())
            Strategy.Items.Add(new ComboBoxItem { Tag = order, Content = TaskLabels.Name(order) + "优先" });
        foreach (var price in Enum.GetValues<HirePrice>())
            Price.Items.Add(new ComboBoxItem { Tag = price, Content = TaskLabels.Name(price) });
        foreach (var hours in new[] { 4, 8, 12 })
            MineDuration.Items.Add(new ComboBoxItem { Tag = hours, Content = $"{hours} 小时" });
        var o = task.Options;
        Strategy.SelectedValue = o.Order;
        Price.SelectedValue = o.Price;
        HireMode.SelectedIndex = o.FillToTarget ? 1 : 0;
        Budget.Text = o.Budget?.ToString(CultureInfo.InvariantCulture) ?? "";
        Reserve.Text = o.Reserve.ToString(CultureInfo.InvariantCulture);
        MinPower.Text = o.MinPower.ToString(CultureInfo.InvariantCulture);
        MaxHires.Text = o.MaxHires.ToString(CultureInfo.InvariantCulture);
        MaxWolves.Text = o.MaxWolves.ToString(CultureInfo.InvariantCulture);
        MineMode.SelectedIndex = o.MineWhitelistOnly ? 1 : 0;
        MineFriendUids.Text = o.MineFriendUids ?? "";
        MineDuration.SelectedValue = o.MineHours;
        RestartActiveMine.IsChecked = o.RestartActiveMine;
        ShowHint(task.Kind);
        AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, _) => Changed()));
        Kind.SelectionChanged += (_, _) => Changed();
        Strategy.SelectionChanged += (_, _) => Changed();
        Price.SelectionChanged += (_, _) => Changed();
        HireMode.SelectionChanged += (_, _) => { Changed(); ShowHint(TaskKind.Workers); };
        MineMode.SelectionChanged += (_, _) => { Changed(); UpdateMineHint(); };
        MineDuration.SelectionChanged += (_, _) => Changed();
    }

    void MineRestartClick(object sender, RoutedEventArgs e)
    {
        if (RestartActiveMine.IsChecked == true)
        {
            // Keep any pending autosave on the previous setting while the dialog is open.
            RestartActiveMine.IsChecked = false;
            RestartActiveMine.IsChecked = WorkspaceDialog.ShowMessage(Window.GetWindow(this), "启用取消并重开",
                "启用后，每次手动或定时执行此任务，遇到正在挖掘的矿山都会取消本轮，放弃进度和奖励。" +
                "取消后将按设置的时长重新开工。若没有合适的苦工，矿山将保持空闲。",
                confirm: true, warning: true, acceptText: "启用", keepText: "返回");
        }
        Changed();
        ShowHint(TaskKind.MineExcavation);
    }

    void Changed()
    {
        IsDirty = true;
        Edited?.Invoke();
    }

    void FitSettings(object sender, SizeChangedEventArgs e)
    {
        if (!e.HeightChanged) return;
        bool compact = e.NewSize.Height < 232;
        int gap = compact ? 3 : 11;
        TaskFields.Margin = new Thickness(0, 0, 0, gap);
        WorkerGap.Height = new GridLength(gap);
        foreach (var field in new Control[] { Kind, TaskName, Strategy, Price, HireMode, MinPower, MaxHires, Budget, Reserve, MaxWolves, MineMode, MineDuration })
            field.Height = compact ? 28 : 36;
    }

    void KindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Kind.SelectedValue is not TaskKind kind) return;
        if (TaskName.Text == defaultName) TaskName.Text = TaskLabels.Name(kind);
        defaultName = TaskLabels.Name(kind);
        Workers.Visibility = kind == TaskKind.Workers ? Visibility.Visible : Visibility.Collapsed;
        Wolves.Visibility = kind == TaskKind.Wolves ? Visibility.Visible : Visibility.Collapsed;
        Visits.Visibility = kind == TaskKind.VisitRewards ? Visibility.Visible : Visibility.Collapsed;
        MineSettings.Visibility = kind == TaskKind.MineHelp ? Visibility.Visible : Visibility.Collapsed;
        ExcavationSettings.Visibility = kind == TaskKind.MineExcavation ? Visibility.Visible : Visibility.Collapsed;
        ShowHint(kind);
    }

    void ShowHint(TaskKind kind)
    {
        Hint.Foreground = (Brush)FindResource("Quiet");
        Hint.Text = kind switch
        {
            TaskKind.Workers => HireMode.SelectedIndex == 1
                ? "设置自动保存。每次预算重算，只补缺额，已达标就跳过。"
                : "设置自动保存。每次运行重新计算预算和新增名额。",
            TaskKind.Wolves => "只处理好友名单中的间谍狼",
            TaskKind.VisitRewards => "预览只估算奖励，不进入好友地图",
            TaskKind.MineExcavation => RestartActiveMine.IsChecked == true
                ? "已完工先领奖。手动和定时执行都会取消未完工的挖掘，放弃本轮进度和奖励。"
                : "已完工先领奖再开工，空闲时开工，正在挖掘时跳过。",
            _ => ""
        };
        if (kind == TaskKind.MineHelp) UpdateMineHint();
    }

    void UpdateMineHint()
    {
        Hint.Foreground = (Brush)FindResource("Quiet");
        Hint.Text = MineMode.SelectedIndex == 1 ? "只检查白名单，留空则跳过" : "先检查白名单，剩余额度再帮助其他好友";
    }

    void PickMineFriendsClick(object sender, RoutedEventArgs e) => MineFriendsRequested?.Invoke(this);
    internal void AddMineFriends(IEnumerable<string> uids)
    {
        var text = new TaskOptions { MineFriendUids = MineFriendUids.Text + "\n" + string.Join("\n", uids) };
        MineFriendUids.Text = string.Join(Environment.NewLine, text.MineWhitelist());
    }

    public void FocusField(string? key)
    {
        if (key == null || FindName(key) is not Control field || !field.IsVisible) return;
        field.Focus();
        if (field is TextBox text) text.SelectAll();
    }

    public bool TryRead(out TaskSpec result, bool focusError = true)
    {
        result = Original;
        long Number(TextBox field, string label, long max = long.MaxValue)
        {
            if (long.TryParse(field.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n <= max) return n;
            Hint.Foreground = Brushes.IndianRed;
            Hint.Text = label + "请输入非负整数，最大值为 " + max;
            if (focusError) { field.Focus(); field.SelectAll(); }
            throw new FormatException();
        }
        try
        {
            if (Kind.SelectedValue is not TaskKind kind || (kind == TaskKind.Workers &&
                (Strategy.SelectedValue == null || Price.SelectedValue == null || HireMode.SelectedIndex < 0)))
            {
                Hint.Foreground = Brushes.IndianRed;
                Hint.Text = "请选择有效的任务类型和策略";
                return false;
            }
            var options = Original.Options with { };
            if (kind == TaskKind.Workers)
            {
                options.Order = (HireOrder)Strategy.SelectedValue;
                options.Price = (HirePrice)Price.SelectedValue;
                options.FillToTarget = HireMode.SelectedIndex == 1;
                options.Budget = string.IsNullOrWhiteSpace(Budget.Text) ? null : Number(Budget,"预算");
                options.Reserve = Number(Reserve,"预留");
                options.MinPower = Number(MinPower,"最低力量");
                options.MaxHires = (int)Number(MaxHires,"抓取数量",int.MaxValue);
            }
            else if (kind == TaskKind.Wolves) options.MaxWolves = (int)Number(MaxWolves,"最大敲狼",int.MaxValue);
            else if (kind == TaskKind.MineHelp)
            {
                options.MineWhitelistOnly = MineMode.SelectedIndex == 1;
                options.MineFriendUids = MineFriendUids.Text;
                try { options.MineFriendUids = string.Join("\n", options.MineWhitelist()); }
                catch (InvalidDataException ex)
                {
                    Hint.Foreground = Brushes.IndianRed;
                    Hint.Text = ex.Message;
                    if (focusError) MineFriendUids.Focus();
                    return false;
                }
            }
            else if (kind == TaskKind.MineExcavation)
            {
                if (MineDuration.SelectedValue is not int hours)
                {
                    Hint.Foreground = Brushes.IndianRed;
                    Hint.Text = "请选择挖掘时间";
                    if (focusError) MineDuration.Focus();
                    return false;
                }
                options.MineHours = hours;
                options.RestartActiveMine = RestartActiveMine.IsChecked == true;
            }
            var name = TaskName.Text.Trim();
            ShowHint(kind);
            result = Original with { Name = name == defaultName ? "" : name, Kind = kind, Options = options };
            return true;
        }
        catch (FormatException) { return false; }
    }

    void CancelClick(object sender, RoutedEventArgs e) => Finished?.Invoke(false);
    void EditKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && ReferenceEquals(e.OriginalSource, MineFriendUids) && Keyboard.Modifiers != ModifierKeys.Control) return;
        if (e.Key != Key.Escape && (e.Key != Key.Enter || e.OriginalSource is not TextBox)) return;
        e.Handled = true;
        Finished?.Invoke(e.Key == Key.Enter);
    }
}
