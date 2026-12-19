using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace SheepAssistant.Client;

public sealed partial class FrontView : UserControl
{
    ShellViewModel? model;
    public FrontView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (model != null) model.PropertyChanged -= Refresh;
            model = DataContext as ShellViewModel;
            if (model != null && this.IsAttachedToVisualTree()) model.PropertyChanged += Refresh;
            RenderMap();
        };
        AttachedToVisualTree += (_, _) =>
        {
            if (model != null) { model.PropertyChanged -= Refresh; model.PropertyChanged += Refresh; }
            RenderMap();
        };
        DetachedFromVisualTree += (_, _) => { if (model != null) model.PropertyChanged -= Refresh; };
    }
    void Refresh(object? sender, PropertyChangedEventArgs e) { if (e.PropertyName == nameof(ShellViewModel.Board)) RenderMap(); }
    void RenderMap()
    {
        Map.Children.Clear(); Map.ColumnDefinitions.Clear(); Map.RowDefinitions.Clear();
        if (model?.Board == null) return;
        var tiles = new Dictionary<(int X, int Y), TowerChoice>();
        foreach (var item in model.Board.Towers)
        {
            if (item.Tower.Place.Split('_') is [var col, var row] && int.TryParse(col, out int x) && int.TryParse(row, out int y)
                && x is >= 0 and < 64 && y is >= 0 and < 64 && item.Tower.Place == $"{x}_{y}") tiles.TryAdd((x, y), item);
        }
        if (tiles.Count == 0) { model.Board.Details = true; return; }
        int left = tiles.Keys.Min(p => p.X), top = tiles.Keys.Min(p => p.Y);
        for (int i = left; i <= tiles.Keys.Max(p => p.X); i++) Map.ColumnDefinitions.Add(new(110, GridUnitType.Pixel));
        for (int i = top; i <= tiles.Keys.Max(p => p.Y); i++) Map.RowDefinitions.Add(new(54, GridUnitType.Pixel));
        foreach (var ((x, y), item) in tiles)
        {
            var tile = new CheckBox { DataContext = item, Content = item.Tile, FontSize = 12, IsEnabled = item.Tower.CanSelect,
                Background = Brush.Parse(item.Color), Padding = new Thickness(4), Margin = new Thickness(2), Width = 106 };
            tile.Bind(ToggleButton.IsCheckedProperty, new ReflectionBinding(nameof(TowerChoice.Selected)) { Mode = BindingMode.TwoWay });
            ToolTip.SetTip(tile, item.Summary);
            Grid.SetColumn(tile, x - left); Grid.SetRow(tile, y - top); Map.Children.Add(tile);
        }
    }
}

public sealed partial class LogView : UserControl
{
    ShellViewModel? model;
    bool scrolling;
    public LogView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (model != null) model.Lines.CollectionChanged -= Scroll;
            model = DataContext as ShellViewModel;
            if (model != null && this.IsAttachedToVisualTree()) model.Lines.CollectionChanged += Scroll;
        };
        AttachedToVisualTree += (_, _) =>
        {
            if (model == null) return;
            model.Lines.CollectionChanged -= Scroll; model.Lines.CollectionChanged += Scroll;
            if (LogList.ItemCount > 0) LogList.ScrollIntoView(LogList.ItemCount - 1);
        };
        DetachedFromVisualTree += (_, _) => { if (model != null) model.Lines.CollectionChanged -= Scroll; };
        LogList.KeyDown += (_, e) =>
        {
            if (e.KeyModifiers != KeyModifiers.Control) return;
            if (e.Key == Key.A) LogList.SelectAll(); else if (e.Key == Key.C) Copy(false); else return;
            e.Handled = true;
        };
    }
    void Scroll(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (scrolling) return;
        scrolling = true;
        Dispatcher.UIThread.Post(() => { scrolling = false; if (LogList.ItemCount > 0) LogList.ScrollIntoView(LogList.ItemCount - 1); });
    }
    void HistoryChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { SelectedItem: HistoryFile file }) model?.OpenHistoryCommand.Execute(file);
    }
    void CopySelected(object? sender, RoutedEventArgs e) => Copy(false);
    void CopyAll(object? sender, RoutedEventArgs e) => Copy(true);
    async void Copy(bool all)
    {
        if (model == null || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        var lines = all ? model.Lines.ToArray() : LogList.Selection.SelectedIndexes.Order().Select(i => model.Lines[i]).ToArray();
        if (lines.Length == 0) return;
        try { await clipboard.SetTextAsync(string.Join(Environment.NewLine, lines)); }
        catch { if (model != null) model.Status = "剪贴板不可用"; }
    }
}

public sealed partial class SettingsView : UserControl
{
    static readonly FilePickerFileType Json = new("JSON 配置") { Patterns = ["*.json"], MimeTypes = ["application/json", "text/plain"] };
    public SettingsView() => InitializeComponent();
    async void Import(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ShellViewModel model || TopLevel.GetTopLevel(this) is not { } top) return;
        await model.ImportAsync(async () =>
        {
            var files = await top.StorageProvider.OpenFilePickerAsync(new() { Title = "选择 profiles.json", FileTypeFilter = [Json] });
            return files.Count == 1 ? await files[0].OpenReadAsync() : null;
        });
    }
    async void Export(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ShellViewModel model || TopLevel.GetTopLevel(this) is not { } top) return;
        await model.ExportAsync(async () =>
        {
            // Android's picker appends DefaultExtension to the suggested name.
            var file = await top.StorageProvider.SaveFilePickerAsync(new()
            {
                Title = "导出配置", SuggestedFileName = OperatingSystem.IsAndroid() ? "profiles-export" : "profiles-export.json",
                DefaultExtension = "json", FileTypeChoices = [Json]
            });
            if (file == null) return null;
            if (file.TryGetLocalPath() is { } path && model.IsLocalData(path))
                throw new InvalidDataException("请导出到助手配置目录以外的位置");
            return await file.OpenWriteAsync();
        });
    }
}
