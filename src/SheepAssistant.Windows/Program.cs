using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using SheepAssistant.Client;
using SheepAssistant.Desktop;

namespace SheepAssistant.Windows;

internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Contains("--tray")) return 0;
        if (args is ["--wait-for-pid", var id] && int.TryParse(id, out var pid))
        {
            try { using var old = Process.GetProcessById(pid); if (!old.WaitForExit(30000)) return 2; }
            catch (ArgumentException) { }
        }
        App.SmokeTest = args.SequenceEqual(["--offline-smoke"]);
        App.OpenWorkspace = () =>
        {
            // Smoke runs cannot open a customer's profile, check for updates or restore a schedule.
            if (App.SmokeTest) return new Workspace(Directory.CreateTempSubdirectory("sheep-smoke-").FullName, new LoginBackend());
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SheepAssistant", "v2");
            return new Workspace(root, new EdgeLogin(root)) { Updates = new WindowsUpdates() };
        };
        return AppBuilder.Configure<App>().UseWin32().UseSkia().UseHarfBuzz().StartWithClassicDesktopLifetime(args);
    }
    internal static Window MainWindow => Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { } window }
        ? window : throw new InvalidOperationException("主窗口尚未初始化");
}

// Never install a legacy WPF package into this channel. Use the existing bounded
// download, hash, archive-path and binary-version checks only for Avalonia assets.
internal sealed class WindowsUpdates() : ReleaseChannel(Asset + ".zip", Asset + ".sha256")
{
    const string Asset = "SheepAssistant-Avalonia-win-x64";
    public override async Task InstallAsync(Version version, CancellationToken token)
    {
        string url = $"https://github.com/{Repo}/releases/download/v{version}/{Asset}";
        var exe = await ReleaseUpdate.StageAsync(new(version, new(url + ".zip"), new(url + ".sha256")), token);
        if (Path.GetFileName(exe) != "SheepAssistant.exe" || !File.Exists(Path.Combine(Path.GetDirectoryName(exe)!, "SheepAssistant.Client.dll")))
            throw new InvalidDataException("不是双端版更新包");
        token.ThrowIfCancellationRequested();
        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, ArgumentList = { "--wait-for-pid", Environment.ProcessId.ToString() } });
        Dispatcher.UIThread.Post(Program.MainWindow.Close);
    }
}
