using System.IO;
using System.Windows;
namespace SheepAssistant.Desktop;
public partial class App : Application
{
    FileStream? instance;
    protected override void OnStartup(StartupEventArgs e)
    {
        // Ignore legacy autostart requests before opening the profile or taking the instance lock.
        if (e.Args.Contains("--tray")) { Shutdown(); return; }
        try
        {
            if (e.Args.Length == 2 && e.Args[0] == "--wait-for-pid" && int.TryParse(e.Args[1],out var pid))
            {
                try { using var old = System.Diagnostics.Process.GetProcessById(pid); if (!old.WaitForExit(30000)) throw new InvalidOperationException("旧进程未退出"); }
                catch (ArgumentException) { }
            }
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SheepAssistant", "v2");
            Directory.CreateDirectory(dir);
            instance = new FileStream(Path.Combine(dir, "instance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            WorkspaceDialog.ShowMessage(null, "羊村助手", "羊村助手已运行，或本机配置目录不可用。", warning: true);
            Shutdown(1);
            return;
        }
        base.OnStartup(e);
    }
    protected override void OnExit(ExitEventArgs e) { instance?.Dispose(); base.OnExit(e); }
}
