using Microsoft.Win32;
using System.IO;
using System.Windows;
using Forms = System.Windows.Forms;
namespace SheepAssistant.Desktop;

public sealed class DesktopLifecycle : IDisposable
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "SheepAssistant";
    readonly Forms.NotifyIcon icon;
    public DesktopLifecycle(Action show, Action stop, Action exit)
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("显示羊村助手", null, (_,_) => show());
        menu.Items.Add("停止当前任务", null, (_,_) => stop());
        menu.Items.Add("退出", null, (_,_) => exit());
        icon = new Forms.NotifyIcon { Text = "羊村助手", Icon = System.Drawing.SystemIcons.Application, ContextMenuStrip = menu, Visible = true };
        icon.DoubleClick += (_,_) => show();
    }
    public static bool AutoStart
    {
        get { using var key = Registry.CurrentUser.OpenSubKey(RunKey); return key?.GetValue(Name) is string; }
    }
    public static void SetAutoStart(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (!enabled) { key.DeleteValue(Name, false); return; }
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定程序路径");
        if (!Path.GetFileName(exe).Equals("SheepAssistant.exe",StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("请使用发布版 EXE 设置开机启动");
        key.SetValue(Name, "\"" + exe + "\" --tray");
    }
    public void Notify(string message) => icon.ShowBalloonTip(5000,"羊村助手",message,Forms.ToolTipIcon.Info);
    public void Dispose() { icon.Visible = false; icon.ContextMenuStrip?.Dispose(); icon.Dispose(); }
}
