using System.IO;
using System.Windows;
using SheepAssistant.Core;
using SheepAssistant.Desktop;
static class Program
{
    static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    [STAThread]
    static void Main()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sheep-desktop-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ProfileStore(dir);
            var profile = new AccountProfile { Name = "测试", Username = "test", ExpectedUid = "uid", Tasks = [new() { Kind = TaskKind.Wolves }, new() { Kind = TaskKind.Workers, Enabled = false }] };
            store.Save([profile]); var p = store.Load().Single();
            Check(p.Id == profile.Id && p.Tasks[0].Kind == TaskKind.Wolves && !p.Tasks[1].Enabled, "account and task order persistence");
            store.Remember(profile, "fake-password");
            Check(store.Restore(profile) == "fake-password", "DPAPI roundtrip");
            Check(store.Restore(profile with { Username = "other" }) == null, "credential account binding");
            store.Forget(profile.Id); Check(store.Restore(profile) == null, "forget credential");
            var schedule = new DailySchedule { Enabled = true, At = new TimeOnly(23, 58), RestoreSavedAccounts = true };
            store.SaveSchedule(schedule); Check(store.LoadSchedule() == schedule, "schedule roundtrip");
            var day = new DateOnly(2026,12,16);
            Check(store.Claim(day) && !new ProfileStore(dir).Claim(day) && store.Claim(day.AddDays(1)), "durable per-day claim");
            var time = DateTimeOffset.Now;
            store.SaveHistory(new RunHistory(Guid.NewGuid(), time, time, "离线模拟", "成功", ["测试"], ["finished"]));
            Check(Directory.GetFiles(store.HistoryFolder, "*.json").Length == 1, "history persistence");
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            foreach (var kind in Enum.GetValues<TaskKind>())
            {
                var dialog = new TaskSettingsWindow(new TaskSpec { Kind = kind });
                Check(dialog.Content != null && dialog.Result == null, "task dialog constructed");
                dialog.Close();
            }
            app.Shutdown();
            Console.WriteLine("All Windows desktop storage and dialog checks passed.");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
