using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using SheepAssistant.Core;
namespace SheepAssistant.Desktop;

public sealed class TaskSettingsWindow : Window
{
    readonly ComboBox kind = new(), strategy = new();
    readonly StackPanel workers = new(), wolves = new();
    readonly TextBox budget = new(), reserve = new(), power = new(), hires = new(), maxWolves = new();
    readonly CheckBox enabled = new() { Content = "启用此任务", Margin = new Thickness(0, 8, 0, 8) };
    public TaskSpec? Result { get; private set; }
    public TaskSettingsWindow(TaskSpec spec)
    {
        Title = "任务设置"; Width = 480; SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new StackPanel { Margin = new Thickness(20) }; Content = root;
        root.Children.Add(new TextBlock { Text = "任务类型", FontWeight = FontWeights.Bold });
        foreach (var value in Enum.GetValues<TaskKind>()) kind.Items.Add(new ComboBoxItem { Content = TaskLabels.Name(value), Tag = value });
        foreach (var value in Enum.GetValues<Strategy>()) strategy.Items.Add(new ComboBoxItem { Content = TaskLabels.Name(value), Tag = value });
        kind.SelectedIndex = Array.IndexOf(Enum.GetValues<TaskKind>(), spec.Kind); strategy.SelectedIndex = (int)spec.Options.Strategy - 1; enabled.IsChecked = spec.Enabled;
        root.Children.Add(kind); root.Children.Add(enabled); root.Children.Add(workers); root.Children.Add(wolves);
        workers.Children.Add(new TextBlock { Text = "雇佣策略" }); workers.Children.Add(strategy);
        void Field(Panel panel, string label, TextBox box, long value)
        { panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 5, 0, 0) }); box.Text = value.ToString(CultureInfo.InvariantCulture); panel.Children.Add(box); }
        Field(workers, "预算（银币）", budget, spec.Options.Budget);
        Field(workers, "预留银币", reserve, spec.Options.Reserve);
        Field(workers, "最低力量", power, spec.Options.MinPower);
        Field(workers, "最多雇佣人数", hires, spec.Options.MaxHires);
        Field(wolves, "最多敲狼数量", maxWolves, spec.Options.MaxWolves);
        void VisibilityForKind()
        {
            var k = (kind.SelectedItem as ComboBoxItem)?.Tag;
            workers.Visibility = Equals(k, TaskKind.Wolves) ? Visibility.Collapsed : Visibility.Visible;
            wolves.Visibility = Equals(k, TaskKind.Workers) ? Visibility.Collapsed : Visibility.Visible;
        }
        kind.SelectionChanged += (_, _) => VisibilityForKind(); VisibilityForKind();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = "确定", IsDefault = true }; var cancel = new Button { Content = "取消", IsCancel = true };
        buttons.Children.Add(ok); buttons.Children.Add(cancel); root.Children.Add(buttons);
        ok.Click += (_, _) =>
        {
            try
            {
                long Number(TextBox b) => long.TryParse(b.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : throw new InvalidDataException("请输入非负整数");
                var k = (TaskKind)((ComboBoxItem)kind.SelectedItem).Tag;
                var options = spec.Options with { };
                if (k != TaskKind.Wolves) { options.Strategy = (Strategy)((ComboBoxItem)strategy.SelectedItem).Tag; options.Budget = Number(budget); options.Reserve = Number(reserve); options.MinPower = Number(power); options.MaxHires = checked((int)Number(hires)); }
                if (k != TaskKind.Workers) options.MaxWolves = checked((int)Number(maxWolves));
                options.Validate(); Result = spec with { Kind = k, Enabled = enabled.IsChecked == true, Options = options }; DialogResult = true;
            }
            catch { MessageBox.Show(this, "任务参数无效，请输入合法非负整数。", "任务设置"); }
        };
    }
}
