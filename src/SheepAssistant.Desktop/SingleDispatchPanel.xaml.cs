using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SheepAssistant.Core;

namespace SheepAssistant.Desktop;

public partial class SingleDispatchPanel : UserControl
{
    sealed record Row(TowerState Tower, TextBox Levels, CheckBox[] Workers, TextBlock Preview);
    readonly List<Row> rows = [];
    readonly FrontlineSnapshot snapshot;
    public SingleDispatch? Plan { get; private set; }

    public SingleDispatchPanel(FrontlineSnapshot state, TowerState[] towers)
    {
        InitializeComponent();
        snapshot = state;
        Scroller.MaxHeight = Math.Clamp(SystemParameters.WorkArea.Height - 332, 140, 560);
        Overview.Text = $"地图 {Data.SafeName(state.MapId)}　已选 {towers.Length} 座　当前银币 {state.Gold}　自身力量 {state.Power}";
        var available = state.Workers.Where(w => w.Available(state.Now)).ToArray();
        foreach (var tower in towers) AddRow(tower, available);
        Reserve.TextChanged += (_, _) => UpdatePreview();
        UpdatePreview();
    }

    void AddRow(TowerState tower, WorkerState[] available)
    {
        var card = new StackPanel();
        var header = new DockPanel();
        var levels = new TextBox { Text = "1", Width = 68, Style = (Style)FindResource("Field"), MaxLength = 5, Tag = tower.Place };
        DockPanel.SetDock(levels, Dock.Right);
        header.Children.Add(levels);
        var label = new TextBlock { Text = "本次升几级", Margin = new Thickness(6,0,8,0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(label, Dock.Right);
        header.Children.Add(label);
        header.Children.Add(new TextBlock { Text = $"[{tower.Place}] {tower.Name}　{tower.Level} 级 / 上限 {tower.MaxLevel} 级",
            TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        card.Children.Add(header);
        var checks = new List<CheckBox>();
        foreach (var worker in available)
        {
            var time = Frontline.Duration(worker.Expires!.Value - snapshot.Now);
            var check = new CheckBox { Tag = worker.Id, Style = (Style)FindResource("Tick"), Margin = new Thickness(0,5,0,0),
                Content = new TextBlock { Margin = new Thickness(8,2,0,2), MaxWidth = 515, TextWrapping = TextWrapping.Wrap,
                    Text = $"{worker.Name}　力量 {worker.Power}　单次上限 {worker.MaxRise} 级　可用 {time}" } };
            check.Checked += (_, _) => UpdatePreview();
            check.Unchecked += (_, _) => UpdatePreview();
            card.Children.Add(check);
            checks.Add(check);
        }
        var preview = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,10,0,0), FontWeight = FontWeights.SemiBold };
        card.Children.Add(preview);
        rows.Add(new Row(tower, levels, checks.ToArray(), preview));
        levels.TextChanged += (_, _) => UpdatePreview();
        Rows.Children.Add(new Border { Style = (Style)FindResource("Panel"), Child = card, Padding = new Thickness(14,10,14,12), Margin = new Thickness(0,0,6,8) });
    }

    SingleDispatch? UpdatePreview()
    {
        Submit.IsEnabled = false;
        var jobs = new List<TowerUpgrade>();
        var taken = rows.SelectMany(r => r.Workers).Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToHashSet();
        foreach (var row in rows)
        {
            var ids = row.Workers.Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToArray();
            foreach (var c in row.Workers) c.IsEnabled = c.IsChecked == true || ids.Length < 3 && !taken.Contains((string)c.Tag);
            try
            {
                int.TryParse(row.Levels.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int levels);
                var job = TowerUpgrade.Estimate(snapshot, row.Tower.Place, levels, ids);
                jobs.Add(job);
                var time = TimeSpan.FromSeconds(job.Seconds);
                var finish = (DateTimeOffset.UtcNow + time).ToLocalTime();
                row.Preview.Foreground = (Brush)FindResource("Pine");
                row.Preview.Text = $"{job.Tower.Level} → {job.Tower.Level + levels} 级　约 {job.Cost} 银币　工时 {Frontline.Duration(time)}　预计 {finish:MM-dd HH:mm:ss} 完工";
            }
            catch (InvalidDataException ex)
            {
                row.Preview.Foreground = ids.Length == 0 ? (Brush)FindResource("Quiet") : Brushes.Firebrick;
                row.Preview.Text = ex.Message;
            }
        }
        Summary.Foreground = (Brush)FindResource("Quiet");
        Summary.Text = $"已设置 {jobs.Count}/{rows.Count} 座，请完成每座塔的设置";
        if (jobs.Count != rows.Count) return null;
        try
        {
            if (!long.TryParse(Reserve.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var reserve))
                throw new InvalidDataException("请填写非负整数作为保留银币");
            var plan = new SingleDispatch(snapshot, jobs, reserve);
            Summary.Text = $"共 {plan.Count} 座，约 {plan.Total} 银币，预计剩余 {snapshot.Gold - plan.Total} 银币";
            Summary.Foreground = (Brush)FindResource("Pine");
            Submit.IsEnabled = true;
            return plan;
        }
        catch (InvalidDataException ex)
        {
            Summary.Foreground = Brushes.Firebrick;
            Summary.Text = ex.Message;
            return null;
        }
    }

    void SubmitClick(object sender, RoutedEventArgs e)
    {
        var plan = UpdatePreview();
        if (plan == null) return;
        var dialog = Window.GetWindow(this)!;
        if (!WorkspaceDialog.ShowMessage(dialog, "确认单次指派",
            $"{plan.Summary}\n\n合计预计 {plan.Total} 银币，保留 {Reserve.Text} 银币。\n每座塔只提交一次，开工后不可撤销。若中途停止，已开工的塔仍会继续。确认提交？",
            confirm: true, warning: true)) return;
        Plan = plan;
        dialog.DialogResult = true;
    }
}
