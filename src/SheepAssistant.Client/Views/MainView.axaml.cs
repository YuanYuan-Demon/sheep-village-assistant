using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace SheepAssistant.Client;

public sealed partial class MainView : UserControl
{
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    ShellViewModel? model;
    Bitmap? picture;
    TopLevel? top;
    public MainView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            CancelDrag();
            if (model != null) model.PropertyChanged -= Changed;
            model = DataContext as ShellViewModel;
            if (top != null && model != null) model.PropertyChanged += Changed;
        };
        SizeChanged += (_, e) =>
        {
            CancelDrag();
            if (model != null) model.Compact = e.NewSize.Width < 980;
            Body.Margin = e.NewSize.Height < 420 ? new Thickness(12, 4) : new Thickness(12);
            // With the keyboard up in landscape, keep both the image and input above the fixed actions.
            bool shortPrompt = e.NewSize.Height < 240;
            DockPanel.SetDock(Captcha, shortPrompt ? Dock.Left : Dock.Top);
            Captcha.Width = shortPrompt ? Math.Min(204, e.NewSize.Width * .43) : double.NaN;
            Captcha.Height = shortPrompt ? 44 : 65;
            Captcha.Margin = shortPrompt ? new Thickness(0, 0, 8, 0) : new Thickness(0, 0, 0, 6);
        };
        timer.Tick += async (_, _) => { if (model != null) await model.TickAsync(DateTime.Now); };
        AttachedToVisualTree += (_, _) =>
        {
            top = TopLevel.GetTopLevel(this);
            if (top != null) top.BackRequested += NavigateBack;
            if (model != null) model.PropertyChanged += Changed;
            Changed(this, new(nameof(ShellViewModel.Image)));
            timer.Start();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            CancelDrag();
            timer.Stop();
            if (top != null) top.BackRequested -= NavigateBack;
            if (model != null) model.PropertyChanged -= Changed;
            top = null; Captcha.Source = null; picture?.Dispose(); picture = null;
        };
        AddHandler(KeyDownEvent, HandleKeys, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, BeginDrag, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, MoveDrag, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, EndDrag, RoutingStrategies.Tunnel);
        PointerCaptureLost += (_, e) =>
        {
            if (press?.Pointer == e.Pointer) press = null;
            if (drag?.Pointer == e.Pointer) FinishDrag(null);
        };
    }
    void NavigateBack(object? sender, RoutedEventArgs e)
    {
        if (drag != null) { FinishDrag(null); e.Handled = true; return; }
        if (model == null || (!model.Prompting && model.Page == 0 && !model.Editing)) return;
        model.BackCommand.Execute(null); e.Handled = true;
    }
    void ShowAccounts(object? sender, RoutedEventArgs e) { if (model != null) model.Page = 1; }
    void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.Page) or nameof(ShellViewModel.Current) or nameof(ShellViewModel.CanEdit)) CancelDrag();
        if (e.PropertyName != nameof(ShellViewModel.Image)) return;
        Captcha.Source = null; picture?.Dispose(); picture = null;
        if (model?.Image is not { } bytes) return;
        try
        {
            using var data = new MemoryStream(bytes);
            picture = Bitmap.DecodeToWidth(data, 360); Captcha.Source = picture;
            Dispatcher.UIThread.Post(() =>
            {
                if (model is { Foreground: true, Prompting: true } && model.Image == bytes && top != null)
                    CodeField.Focus();
            }, DispatcherPriority.Loaded);
        }
        catch { model.ReplyCommand.Execute("cancel"); }
    }
    void HandleKeys(object? sender, KeyEventArgs e)
    {
        if (model == null) return;
        if (model.Prompting && model.HasImage && e.Key == Key.Enter) model.ReplyCommand.Execute("ok");
        else if (e.Key == Key.Escape)
        {
            if (drag != null) FinishDrag(null);
            else if (model.Prompting) model.ReplyCommand.Execute("cancel");
            else if (model.Page == 0) model.EditTaskCommand.Execute("undo");
            else return;
        }
        else if (e.Key == Key.F2 && model.Page == 0 && model.CanEdit && model.SelectedTask is { } task)
        {
            model.Overview = false; model.SelectTask(task);
            Dispatcher.UIThread.Post(() =>
            {
                var field = this.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => t.Name == "TaskName");
                field?.Focus(); field?.SelectAll();
            });
        }
        else return;
        e.Handled = true;
    }
}

public sealed partial class AccountView : UserControl { public AccountView() => InitializeComponent(); }
public sealed partial class AccountList : UserControl { public AccountList() => InitializeComponent(); }
public sealed partial class QueueView : UserControl
{
    public QueueView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => FitQueue(e.NewSize);
    }

    void FitQueue(Size available)
    {
        // Measure the tab's usable area, not the screen: system bars, split view and the keyboard can change it.
        bool low = available.Height < 360 && DataContext is ShellViewModel { Compact: true };
        bool singleRow = low && available.Width >= 320;
        QueueLayout.Classes.Set("short", singleRow);
        bool rail = low && available.Width >= 540;
        if (QueueLayout.Classes.Contains("rail") != rail)
        {
            QueueLayout.Classes.Set("rail", rail);
            RunButtons.ColumnDefinitions = new ColumnDefinitions(rail ? "*,*" : "*,*,*");
            RunButtons.RowDefinitions = new RowDefinitions(rail ? "Auto,Auto" : "Auto");
            RunButtons.RowSpacing = rail ? 6 : 0;
            Grid.SetColumn(ExecuteButton, rail ? 0 : 2);
            Grid.SetColumnSpan(ExecuteButton, rail ? 2 : 1);
            Grid.SetRow(ExecuteButton, rail ? 1 : 0);
        }

        // Only scroll the whole page when even one task and the actions cannot fit together.
        double minimum = rail ? 139 : singleRow ? 245 : 340;
        bool overflow = available.Height < minimum;
        QueueLayout.Height = overflow ? minimum : double.NaN;
        PageScroll.VerticalScrollBarVisibility = overflow
            ? Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
            : Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled;
    }
}
