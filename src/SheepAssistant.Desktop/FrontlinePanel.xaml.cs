using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using SheepAssistant.Core;

namespace SheepAssistant.Desktop;

public partial class FrontlinePanel : UserControl
{
    readonly FrontlineSnapshot snapshot;
    public TowerDispatch? Plan { get; private set; }
    public SingleDispatch? Once { get; private set; }
    public bool Reload { get; private set; }

    public FrontlinePanel(FrontlineSnapshot state, string? running)
    {
        InitializeComponent();
        snapshot = state;
        WolfInfo.Text = state.Wolves;
        var local = state.ReceivedAt.ToLocalTime();
        string Estimate(DateTimeOffset? timestamp, string label)
        {
            if (timestamp is not DateTimeOffset time || time <= state.Now) return "";
            var eta = state.EstimateLocal(time);
            return $"，预计{label} " + eta.ToString(eta.Date == local.Date ? "HH:mm:ss" : "MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
        MapInfo.Text = $"地图 {Data.SafeName(state.MapId)}　银币 {(state.Gold >= 0 ? state.Gold : "未知")}　查询时间 {local:HH:mm:ss}（本机时区）";
        WorkerHeader.Text = $"苦工 {state.Workers.Length} 人　可派工 {state.Workers.Count(w => w.Available(state.Now))} 人";
        Workers.Text = state.Workers.Length == 0 ? "暂无苦工" : string.Join("\n", state.Workers.Select(w => w.Describe(state.Now) + (w.Valid ? Estimate(w.FreeAt, "空闲") : "")));
        TowerHeader.Text = $"前线塔 {state.Towers.Length} 座　施工或待结算 {state.Towers.Count(t => t.Busy(state.Now))} 座";
        var tiles = new Dictionary<(int X, int Y), CheckBox>();
        foreach (var tower in state.Towers)
        {
            var detail = tower.Describe(state.Now) + (tower.Valid ? Estimate(tower.Done, "完工") : "");
            var check = new CheckBox
            {
                Tag = tower.Place, Style = (Style)FindResource("Tick"), IsEnabled = tower.CanSelect && state.CanDispatch && running == null,
                Content = new TextBlock { Text = detail, MaxWidth = 660, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 4, 0, 4) }
            };
            check.Checked += SelectionChanged;
            check.Unchecked += SelectionChanged;
            Towers.Children.Add(check);
            if (TryPosition(tower.Place, out var position)) tiles.Add(position, CreateTile(tower, check, detail));
        }
        if (state.Towers.Length == 0) Towers.Children.Add(new TextBlock { Text = "当前前线没有塔" });
        DrawMap(tiles);
        if (running != null || !state.CanDispatch || !state.Towers.Any(t => t.CanSelect))
        {
            Manual.Visibility = AutoSettings.Visibility = Visibility.Collapsed;
            Hint.Text = running ?? (!state.CanDispatch ? "地图状态不适合自动派工，仅显示查询结果。" : "暂无可继续升级的前线塔。");
        }
    }

    void SelectionChanged(object sender, RoutedEventArgs e) =>
        SelectionCount.Text = $"已选 {Towers.Children.OfType<CheckBox>().Count(c => c.IsChecked == true)} 座";

    // Preserve the exact place key for dispatch. Never expand the grid for unbounded or ambiguous keys.
    static bool TryPosition(string place, out (int X, int Y) position)
    {
        position = default;
        if (place.Split('_') is not [var col, var row] ||
            !int.TryParse(col, NumberStyles.None, CultureInfo.InvariantCulture, out var x) || x > 63 ||
            !int.TryParse(row, NumberStyles.None, CultureInfo.InvariantCulture, out var y) || y > 63 ||
            place != $"{x}_{y}") return false;
        position = (x, y);
        return true;
    }

    CheckBox CreateTile(TowerState tower, CheckBox check, string detail)
    {
        var (status, background, foreground) = tower switch
        {
            { Valid: false } => ("状态未知", "#EBEEF0", "#505B65"),
            { Done: { } end } when end > snapshot.Now =>
                ($"{(tower.Level == 0 ? "建造中" : "升级中")} → {tower.Level + tower.Rise}级", "#FFF0D8", "#914B04"),
            { Rise: > 0 } => ("待结算", "#FFF0D8", "#914B04"),
            _ when tower.Level == tower.MaxLevel => ("已满级", "#E4EFFF", "#28578F"),
            _ => ("已建成", "#E1F5EB", "#11654C")
        };
        var level = tower.Level < 0 ? "?" : tower.Level.ToString(CultureInfo.InvariantCulture);
        var label = new StackPanel { MaxWidth = 84 };
        label.Children.Add(new TextBlock { Text = $"{tower.Name} {level}级", FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        label.Children.Add(new TextBlock { Text = status, TextAlignment = TextAlignment.Center, FontSize = 12 });
        var tile = new CheckBox
        {
            Tag = tower.Place, Style = (Style)FindResource("TowerTile"), Content = label, ToolTip = detail, IsEnabled = check.IsEnabled,
            Background = (Brush)new BrushConverter().ConvertFromString(background)!,
            Foreground = (Brush)new BrushConverter().ConvertFromString(foreground)!
        };
        AutomationProperties.SetName(tile, detail);
        // Both views share the existing selection and confirmation path. A tile click never starts a plan.
        tile.SetBinding(CheckBox.IsCheckedProperty, new Binding(nameof(CheckBox.IsChecked)) { Source = check, Mode = BindingMode.TwoWay });
        return tile;
    }

    void DrawMap(Dictionary<(int X, int Y), CheckBox> tiles)
    {
        if (tiles.Count == 0)
        {
            MapHint.Text = snapshot.Towers.Length == 0 ? "当前前线没有塔" : "无法识别塔坐标，请切换到详细列表。";
            return;
        }
        MapHint.Text = "横轴为列，纵轴为行。悬停查看详情，点击选中或取消，不会直接派工。";
        if (tiles.Count != snapshot.Towers.Length) MapHint.Text += $" 另有 {snapshot.Towers.Length - tiles.Count} 座仅在详细列表显示。";
        int left = tiles.Keys.Min(p => p.X), right = tiles.Keys.Max(p => p.X);
        int top = tiles.Keys.Min(p => p.Y), bottom = tiles.Keys.Max(p => p.Y);
        void Add(UIElement item, int x, int y)
        {
            Grid.SetColumn(item, x - left + 1);
            Grid.SetRow(item, y - top + 1);
            TowerMap.Children.Add(item);
        }
        TextBlock Axis(int n) => new() { Text = n.ToString(CultureInfo.InvariantCulture), Style = (Style)FindResource("Caption"),
            HorizontalAlignment = HorizontalAlignment.Center };
        TowerMap.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        TowerMap.RowDefinitions.Add(new RowDefinition { Height = new GridLength(22) });
        for (int x = left; x <= right; x++)
        {
            TowerMap.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100) });
            Add(Axis(x), x, top - 1);
        }
        for (int y = top; y <= bottom; y++)
        {
            TowerMap.RowDefinitions.Add(new RowDefinition { Height = new GridLength(50) });
            Add(Axis(y), left - 1, y);
            for (int x = left; x <= right; x++)
                Add(tiles.TryGetValue((x, y), out var tile) ? tile : new Border
                    { Background = (Brush)FindResource("WorkspaceBackground"), CornerRadius = new CornerRadius(6), Margin = new Thickness(2) }, x, y);
        }
    }

    void RefreshClick(object sender, RoutedEventArgs e)
    {
        Reload = true;
        Window.GetWindow(this)!.DialogResult = true;
    }

    string[] SelectedPlaces() => Towers.Children.OfType<CheckBox>().Where(x => x.IsEnabled && x.IsChecked == true)
        .Select(x => (string)x.Tag).ToArray();

    void ManualClick(object sender, RoutedEventArgs e)
    {
        var ids = SelectedPlaces();
        var towers = snapshot.Towers.Where(t => ids.Contains(t.Place)).ToArray();
        var busy = towers.Where(t => t.Busy(snapshot.Now)).Select(t => t.Place).ToArray();
        var available = snapshot.Workers.Count(w => w.Available(snapshot.Now));
        string? error = ids.Length == 0 ? "请先在地图或列表勾选要升级的塔。" :
            busy.Length > 0 ? $"请取消勾选施工中或待结算的塔：{string.Join("、", busy)}。单次指派不等待完工。" :
            available < ids.Length ? $"只有 {available} 名可用苦工，每座塔至少需要一名。请减少选塔数量或稍后重新查询。" : null;
        if (error != null) { Hint.Foreground = Brushes.IndianRed; Hint.Text = error; return; }
        var window = Window.GetWindow(this)!;
        var editor = new SingleDispatchPanel(snapshot, towers);
        var dialog = new WorkspaceDialog { Owner = window, Title = "单次指派 · 逐塔设置", Width = Math.Min(740, SystemParameters.WorkArea.Width - 32), Body = editor };
        if (dialog.ShowDialog() != true || editor.Plan == null) return;
        Once = editor.Plan;
        window.DialogResult = true;
    }

    void StartClick(object sender, RoutedEventArgs e)
    {
        long Read(TextBox field, string label)
        {
            if (long.TryParse(field.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return n;
            throw new InvalidDataException($"请填写{label}（非负整数）");
        }
        try
        {
            var level = Read(Target, "目标等级");
            long? budget = string.IsNullOrWhiteSpace(Budget.Text) ? null : Read(Budget, "总预算");
            var keep = Read(Reserve, "保留银币");
            var ids = SelectedPlaces();
            var plan = new TowerDispatch(snapshot, ids, level, budget, keep, Team.SelectedIndex + 1);
            var window = Window.GetWindow(this)!;
            if (!WorkspaceDialog.ShowMessage(window, "确认自动派工",
                $"允许助手在本次登录期间自动使用银币，将地图 {Data.SafeName(snapshot.MapId)} 的 {ids.Length} 座选中塔逐级升到 {level} 级（不超过各自上限）？\n总预算 {plan.BudgetText}，保留 {keep} 银币，每塔最多 {Team.SelectedIndex + 1} 人。请勿同时在游戏中操作。费用按配置估算，实际扣款以游戏为准。",
                confirm: true, warning: true)) return;
            Plan = plan;
            window.DialogResult = true;
        }
        catch (InvalidDataException ex) { Hint.Foreground = Brushes.IndianRed; Hint.Text = ex.Message; }
    }
}
