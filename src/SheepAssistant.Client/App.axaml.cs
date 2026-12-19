using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;

namespace SheepAssistant.Client;

public sealed partial class App : Application
{
    public static Func<Workspace>? OpenWorkspace { get; set; }
    public static bool SmokeTest { get; set; }
    public ShellViewModel? Shell { get; private set; }
    public override void Initialize() => AvaloniaXamlLoader.Load(this);
    public override void OnFrameworkInitializationCompleted()
    {
        try { Shell = new ShellViewModel(OpenWorkspace!()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Shell = null;
        }
        Control CreateView() => Shell == null
            ? new TextBlock { Text = "羊村助手已运行或配置目录不可用。请先关闭其他实例。", Margin = new Thickness(24),
                TextWrapping = Avalonia.Media.TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center }
            : new MainView { DataContext = Shell };
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            using var image = AssetLoader.Open(new Uri("avares://SheepAssistant.Client/Assets/SheepAssistant.png"));
            var window = new Window { Title = "羊村助手 · Avalonia", Width = 1160, Height = 800, MinWidth = 480, MinHeight = 510,
                Content = CreateView(), WindowStartupLocation = WindowStartupLocation.CenterScreen, Icon = new WindowIcon(image) };
            desktop.MainWindow = window;
            window.Closing += async (_, e) =>
            {
                if (Shell == null) return;
                if (Shell.Busy)
                {
                    e.Cancel = true; Shell.Foreground = false; Shell.StopCommand.Execute(null);
                    while (Shell.Busy) await Task.Delay(50);
                    Dispatcher.UIThread.Post(window.Close);
                }
                else if (Shell.Prompting) { e.Cancel = true; Shell.BackCommand.Execute(null); }
                else if (Shell.CanEdit && !Shell.Flush())
                {
                    e.Cancel = true;
                    if (await Shell.ConfirmAsync("有未保存的修改，仍要退出？")) { Shell.Dispose(); window.Close(); }
                }
            };
            desktop.Exit += (_, _) => Shell?.Dispose();
            if (SmokeTest) window.Opened += async (_, _) =>
            {
                int status = 1;
                try
                {
                    await Task.Delay(350);
                    if (Shell != null)
                    {
                        await Shell.RunCommand.ExecuteAsync("demo");
                        await Task.Delay(250);
                        if (Shell.Status == "离线模拟 · 成功" && Shell.Lines.Count > 3) status = 0;
                    }
                }
                finally { desktop.Shutdown(status); }
            };
        }
        else if (ApplicationLifetime is IActivityApplicationLifetime activity) activity.MainViewFactory = CreateView;
        else if (ApplicationLifetime is ISingleViewApplicationLifetime mobile) mobile.MainView = CreateView();
        base.OnFrameworkInitializationCompleted();
    }
}
