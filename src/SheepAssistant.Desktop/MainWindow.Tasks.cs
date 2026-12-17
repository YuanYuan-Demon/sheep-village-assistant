using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using SheepAssistant.Core;

namespace SheepAssistant.Desktop;

public partial class MainWindow
{
    readonly Dictionary<string, DataGridColumn> overview = new();
    TaskEditor? CurrentEditor => TaskSettings.Content as TaskEditor;
    // A scheduled run can move the selection while an unfinished form is still open.
    TaskEditor? interruptedEditor;
    bool syncingTasks;
    bool OverviewVisible => OverviewTools.Visibility == Visibility.Visible;

    void SetupOverview()
    {
        string[]? visible = null;
        try { visible = store.LoadOverview(); }
        catch { Log("总览显示设置读取失败，已显示全部参数。"); }
        foreach (var (header, key, width) in new[] {
            ("雇佣策略", "Strategy", 2.15), ("预算", "Budget", 1.15), ("预留", "Reserve", 1.05),
            ("最低力量", "MinPower", 1.16), ("最大雇佣", "MaxHires", 1.16), ("最大敲狼", "MaxWolves", 1.16) })
        {
            var column = new DataGridTextColumn
            {
                Header = header, IsReadOnly = true, ElementStyle = (Style)FindResource("CellText"),
                Binding = new Binding(".") { Converter = (TaskValueConverter)FindResource("TaskValue"), ConverterParameter = key, Mode = BindingMode.OneWay },
                Width = new DataGridLength(width, DataGridLengthUnitType.Star), MinWidth = 62,
                Visibility = visible == null || visible.Contains(key) ? Visibility.Visible : Visibility.Collapsed
            };
            Tasks.Columns.Add(column);
            overview.Add(key,column);
            var option = new MenuItem { Header = header, IsCheckable = true, IsChecked = column.Visibility == Visibility.Visible,
                StaysOpenOnClick = true, Tag = key };
            option.Click += (_, _) =>
            {
                column.Visibility = option.IsChecked ? Visibility.Visible : Visibility.Collapsed;
                SaveOverview();
            };
            OverviewMenu.Items.Add(option);
        }
        OverviewMenu.Items.Add(new Separator());
        var reset = new MenuItem { Header = "显示全部参数" };
        reset.Click += (_, _) =>
        {
            foreach (var item in OverviewMenu.Items.OfType<MenuItem>().Where(m => m.IsCheckable))
            {
                item.IsChecked = true;
                overview[(string)item.Tag].Visibility = Visibility.Visible;
            }
            SaveOverview();
        };
        OverviewMenu.Items.Add(reset);
        SetOverview(false);
    }

    void SaveOverview()
    {
        try { store.SaveOverview(overview.Where(x => x.Value.Visibility == Visibility.Visible).Select(x => x.Key)); }
        catch { Log("总览已更新，但未能保存显示设置。"); }
    }

    void ToggleOverview(object sender, RoutedEventArgs e)
    {
        if (CommitTasks()) SetOverview(!OverviewVisible);
    }

    void SetOverview(bool show)
    {
        Grid.SetColumnSpan(QueuePane, show ? 2 : 1);
        OverviewTools.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SettingsPane.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        Tasks.HeadersVisibility = show ? DataGridHeadersVisibility.All : DataGridHeadersVisibility.Row;
        Tasks.ColumnHeaderHeight = show ? 35 : 0;
        foreach (var option in OverviewMenu.Items.OfType<MenuItem>().Where(m => m.IsCheckable))
            overview[(string)option.Tag].Visibility = show && option.IsChecked ? Visibility.Visible : Visibility.Collapsed;
    }

    void SetupTaskMenu()
    {
        foreach (var handler in TaskRegistry.Default.All)
        {
            var item = new MenuItem { Header = handler.Title, Tag = handler.Kind };
            item.Click += (_, _) =>
            {
                if (!vm.CanEdit || selected == null || !CommitTasks()) return;
                var task = new TaskSpec { Kind = handler.Kind };
                selected.Tasks.Add(task);
                SetOverview(false);
                RefreshTasks(task);
            };
            AddTaskMenu.Items.Add(item);
        }
    }

    void BindTasks()
    {
        syncingTasks = true;
        try
        {
            Tasks.ItemsSource = selected?.Tasks;
            Tasks.SelectedIndex = Tasks.HasItems ? 0 : -1;
        }
        finally { syncingTasks = false; }
        DisplaySettings();
        UpdateTaskCount();
    }

    void UpdateTaskCount()
    {
        var list = selected?.Tasks;
        TaskCount.Text = $"{list?.Count(t => t.Enabled) ?? 0} / {list?.Count ?? 0}";
        SelectAllTasks.IsEnabled = ClearTasks.IsEnabled = Tasks.HasItems;
    }

    void DisplaySettings()
    {
        if (CurrentEditor is { } previous)
        {
            previous.Finished -= FinishEdit;
            if (busy && previous.IsDirty) interruptedEditor = previous;
        }
        if (Tasks.SelectedItem is TaskSpec task)
        {
            var editor = ReferenceEquals(interruptedEditor?.Original, task) ? interruptedEditor! : new TaskEditor(task);
            if (ReferenceEquals(editor, interruptedEditor)) interruptedEditor = null;
            editor.Finished += FinishEdit;
            TaskSettings.Content = editor;
        }
        else TaskSettings.Content = new TextBlock
        {
            Text = "选择左侧任务，查看和编辑参数", Style = (Style)FindResource("Caption"),
            HorizontalAlignment = HorizontalAlignment.Center
        };
    }

    void TaskSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (syncingTasks || e.OriginalSource != Tasks) return;
        if (!busy && CurrentEditor is { } previous && !CommitTasks())
        {
            Tasks.SelectedItem = previous.Original;
            return;
        }
        DisplaySettings();
    }

    void ShowSettings(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is TaskSpec task) OpenEditor(task, null);
    }

    void TaskKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.F2) || Tasks.SelectedItem is not TaskSpec task) return;
        e.Handled = true;
        var column = Tasks.CurrentColumn as DataGridTextColumn;
        OpenEditor(task, e.Key == Key.F2 ? "TaskName" : (column?.Binding as Binding)?.ConverterParameter as string);
    }

    internal void OpenEditor(TaskSpec task, string? field)
    {
        if (!vm.CanEdit || selected == null) return;
        Tasks.SelectedItem = task;
        if (!ReferenceEquals(Tasks.SelectedItem, task)) return;
        SetOverview(false);
        Tasks.ScrollIntoView(task);
        Tasks.UpdateLayout();
        CurrentEditor?.FocusField(field);
    }

    void FinishEdit(bool save)
    {
        if (!save || TrySave()) DisplaySettings();
    }

    bool CommitTasks()
    {
        if (CurrentEditor is not { IsDirty: true } editor) return true;
        if (!editor.TryRead(out var updated)) return false;
        var task = editor.Original;
        editor.IsDirty = false;
        if (updated == task) return true;
        task.Name = updated.Name;
        task.Kind = updated.Kind;
        task.Options = updated.Options;
        RefreshRows(Tasks.SelectedItem as TaskSpec);
        return true;
    }

    // The profile stores a plain List. Refreshing its view must not commit the old editor again.
    void RefreshRows(TaskSpec? item)
    {
        syncingTasks = true;
        try
        {
            Tasks.Items.Refresh();
            Tasks.SelectedItem = item;
        }
        finally { syncingTasks = false; }
        UpdateTaskCount();
    }

    void RefreshTasks(TaskSpec? item)
    {
        RefreshRows(item);
        DisplaySettings();
        if (item != null) Tasks.ScrollIntoView(item);
        TrySave();
    }

    void ToggleTask(object sender, RoutedEventArgs e)
    {
        UpdateTaskCount();
        TrySave();
    }

    void CheckTasks(object sender, RoutedEventArgs e)
    {
        if (!vm.CanEdit || selected == null || !CommitTasks()) return;
        foreach (var task in selected.Tasks) task.Enabled = sender == SelectAllTasks;
        RefreshTasks(Tasks.SelectedItem as TaskSpec);
    }

    void TaskMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (!vm.CanEdit) { e.Handled = true; return; }
        if (e.CursorLeft >= 0)
        {
            var row = Ancestor<DataGridRow>((DependencyObject)e.OriginalSource);
            if (row?.Item is not TaskSpec task) { e.Handled = true; return; }
            Tasks.SelectedItem = task;
            if (!ReferenceEquals(Tasks.SelectedItem, task)) { e.Handled = true; return; }
        }
        if (Tasks.SelectedIndex < 0) { e.Handled = true; return; }
        MoveUpItem.IsEnabled = Tasks.SelectedIndex > 0;
        MoveDownItem.IsEnabled = Tasks.SelectedIndex < Tasks.Items.Count - 1;
    }

    void CopyTask(object sender, RoutedEventArgs e)
    {
        if (!vm.CanEdit || selected == null || Tasks.SelectedItem is not TaskSpec task || !CommitTasks()) return;
        var name = task.DisplayName();
        var copy = task with { Id = Guid.NewGuid(), Options = task.Options with { }, Name = name[..Math.Min(name.Length, 37)] + " 副本" };
        selected.Tasks.Insert(selected.Tasks.IndexOf(task) + 1, copy);
        RefreshTasks(copy);
    }

    void RenameTask(object sender, RoutedEventArgs e)
    {
        if (Tasks.SelectedItem is TaskSpec task) OpenEditor(task, "TaskName");
    }

    void RemoveTask(object sender, RoutedEventArgs e)
    {
        if (!vm.CanEdit || selected == null || Tasks.SelectedItem is not TaskSpec task) return;
        var index = Tasks.SelectedIndex;
        selected.Tasks.Remove(task);
        RefreshTasks(selected.Tasks.ElementAtOrDefault(Math.Min(index, selected.Tasks.Count - 1)));
    }

    static AccountProfile TaskPlan(AccountProfile account, TaskSpec start, bool fromHere)
    {
        // Manual runs include the clicked task even when unchecked. Never toggle the saved queue.
        var tasks = new List<TaskSpec> { start with { Enabled = true } };
        if (fromHere) tasks.AddRange(account.Tasks.Skip(account.Tasks.IndexOf(start) + 1).Where(t => t.Enabled));
        return account with { Enabled = true, Tasks = tasks };
    }

    async void RunTaskClick(object sender, RoutedEventArgs e)
    {
        if (!vm.CanEdit || selected == null || Tasks.SelectedItem is not TaskSpec task ||
            sender is not MenuItem { Tag: "Demo" or "Execute" or "Preview" } item || !Apply() || !TrySave(forRun: true)) return;
        var plan = TaskPlan(selected, task, item.Parent is MenuItem { Tag: "FromHere" });
        bool demo = item.Tag is "Demo", execute = item.Tag is "Execute";
        if (execute)
        {
            var names = string.Join(" → ", plan.Tasks.Take(8).Select(t => t.RunTitle(TaskLabels.Name(t.Kind))));
            if (plan.Tasks.Count > 8) names += " …";
            if (Confirm($"仅执行账号「{plan.Name}」的 {plan.Tasks.Count} 项任务。\n{names}\n本次包含所点任务，即使未勾选。可能消耗游戏资源，确认继续？",
                "确认联网执行", MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        }
        await RunPlan(execute || demo, demo, [plan], false);
    }
}
