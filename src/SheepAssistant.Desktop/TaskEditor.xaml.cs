using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using SheepAssistant.Core;

namespace SheepAssistant.Desktop;

public partial class TaskEditor : UserControl
{
    readonly TaskSpec original;
    public event Action<bool>? Finished;

    public TaskEditor(TaskSpec task)
    {
        InitializeComponent();
        original = task;
        Kind.ItemsSource = TaskRegistry.Default.All;
        Kind.SelectedValue = task.Kind;
        foreach (var choice in Enum.GetValues<Core.Strategy>())
            Strategy.Items.Add(new ComboBoxItem { Tag = choice, Content = TaskValueConverter.StrategyTitle(choice), ToolTip = TaskLabels.Name(choice) });
        var o = task.Options;
        Strategy.SelectedValue = o.Strategy;
        Budget.Text = o.Budget.ToString(CultureInfo.InvariantCulture);
        Reserve.Text = o.Reserve.ToString(CultureInfo.InvariantCulture);
        MinPower.Text = o.MinPower.ToString(CultureInfo.InvariantCulture);
        MaxHires.Text = o.MaxHires.ToString(CultureInfo.InvariantCulture);
        MaxWolves.Text = o.MaxWolves.ToString(CultureInfo.InvariantCulture);
    }

    void SlideOpen(object sender, RoutedEventArgs e)
    {
        if (!SystemParameters.ClientAreaAnimation) { BringIntoView(); return; }
        var slide = new DoubleAnimation(0, 125, TimeSpan.FromMilliseconds(170))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop
        };
        slide.Completed += (_, _) => { if (IsLoaded) BringIntoView(); };
        BeginAnimation(MaxHeightProperty, slide);
    }

    void KindChanged(object sender, SelectionChangedEventArgs e)
    {
        bool hires = Equals(Kind.SelectedValue, TaskKind.Workers);
        Workers.Visibility = hires ? Visibility.Visible : Visibility.Collapsed;
        Wolves.Visibility = Equals(Kind.SelectedValue, TaskKind.Wolves) ? Visibility.Visible : Visibility.Collapsed;
        Visits.Visibility = Equals(Kind.SelectedValue, TaskKind.VisitRewards) ? Visibility.Visible : Visibility.Collapsed;
        Hint.Foreground = (Brush)FindResource("Quiet");
        Hint.Text = Kind.SelectedValue switch
        {
            TaskKind.Workers => "预算和预留按银币计算",
            TaskKind.Wolves => "只处理好友名单中的间谍狼",
            _ => "预览只估算奖励，不进入好友地图"
        };
    }

    public void FocusField(string? key)
    {
        if (key == null || FindName(key) is not Control field || !field.IsVisible) return;
        field.Focus();
        if (field is TextBox text) text.SelectAll();
    }

    public bool TryRead(out TaskSpec result)
    {
        result = original;
        long Number(TextBox field, string label, long max = long.MaxValue)
        {
            if (long.TryParse(field.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n <= max) return n;
            Hint.Foreground = Brushes.IndianRed;
            Hint.Text = label + "请输入非负整数，最大值为 " + max;
            field.Focus();
            field.SelectAll();
            throw new FormatException();
        }
        try
        {
            var kind = (TaskKind)Kind.SelectedValue;
            var options = original.Options with { };
            if (kind == TaskKind.Workers)
            {
                options.Strategy = (Core.Strategy)Strategy.SelectedValue;
                options.Budget = Number(Budget,"预算");
                options.Reserve = Number(Reserve,"预留");
                options.MinPower = Number(MinPower,"最低力量");
                options.MaxHires = (int)Number(MaxHires,"最大雇佣",int.MaxValue);
            }
            else if (kind == TaskKind.Wolves) options.MaxWolves = (int)Number(MaxWolves,"最大敲狼",int.MaxValue);
            result = original with { Kind = kind, Options = options };
            return true;
        }
        catch (FormatException) { return false; }
    }

    void SaveClick(object sender, RoutedEventArgs e) => Finished?.Invoke(true);
    void CancelClick(object sender, RoutedEventArgs e) => Finished?.Invoke(false);
    void EditKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape && (e.Key != Key.Enter || e.OriginalSource is not TextBox)) return;
        e.Handled = true;
        Finished?.Invoke(e.Key == Key.Enter);
    }
}
