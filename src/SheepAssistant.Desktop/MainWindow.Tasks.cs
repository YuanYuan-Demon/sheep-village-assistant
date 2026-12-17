using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using SheepAssistant.Core;

namespace SheepAssistant.Desktop;

public partial class MainWindow
{
    readonly Dictionary<string, DataGridColumn> overview = new();
    DataGridRow? expandedRow;
    TaskEditor? editor;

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
    }

    void SaveOverview()
    {
        try { store.SaveOverview(overview.Where(x => x.Value.Visibility == Visibility.Visible).Select(x => x.Key)); }
        catch { Log("总览已更新，但未能保存显示设置。"); }
    }

    void ExpandTask(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is TaskSpec task) OpenEditor(task, null);
    }

    void TaskKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.F2) || e.OriginalSource is not DataGridCell cell || cell.DataContext is not TaskSpec task) return;
        e.Handled = true;
        OpenEditor(task, ((cell.Column as DataGridTextColumn)?.Binding as Binding)?.ConverterParameter as string);
    }

    internal void OpenEditor(TaskSpec task, string? field)
    {
        if (busy || selected == null) return;
        if (ReferenceEquals(expandedRow?.Item,task) && editor != null)
        {
            if (field == null) FinishEdit(true);
            else editor.FocusField(field);
            return;
        }
        if (!CloseEditor(true)) return;
        Tasks.SelectedItem = task;
        Tasks.ScrollIntoView(task);
        Tasks.UpdateLayout();
        if (Tasks.ItemContainerGenerator.ContainerFromItem(task) is not DataGridRow row) return;
        // On compact windows borrow enough space from the log to keep the save button visible.
        LogRow.MinHeight = 90;
        EditorRow.MinHeight = 420;
        expandedRow = row;
        editor = new TaskEditor(task);
        editor.Finished += FinishEdit;
        row.Tag = editor;
        row.DetailsVisibility = Visibility.Visible;
        Tasks.UpdateLayout();
        editor.FocusField(field);
    }

    void FinishEdit(bool save)
    {
        if (CloseEditor(save) && save) TrySave();
    }

    bool CloseEditor(bool save)
    {
        if (editor == null || expandedRow == null) return true;
        var task = (TaskSpec)expandedRow.Item;
        TaskSpec updated = task;
        if (save && !editor.TryRead(out updated)) return false;
        expandedRow.DetailsVisibility = Visibility.Collapsed;
        expandedRow.Tag = null;
        EditorRow.MinHeight = 330;
        LogRow.MinHeight = 142;
        editor.Finished -= FinishEdit;
        editor = null;
        expandedRow = null;
        if (updated != task)
        {
            task.Kind = updated.Kind;
            task.Options = updated.Options;
            Tasks.Items.Refresh();
        }
        return true;
    }
}
