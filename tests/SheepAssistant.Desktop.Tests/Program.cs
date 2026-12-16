using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Reflection;
using System.Windows.Threading;
using SheepAssistant.Core;
using SheepAssistant.Desktop;
static class Program
{
    static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--verify-publish") { VerifyPublish(args[1]).GetAwaiter().GetResult(); return; }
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
            var legacy = Path.Combine(dir,"forum.bin");
            File.WriteAllBytes(legacy,System.Security.Cryptography.ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes("old-user\nold-password"),null,System.Security.Cryptography.DataProtectionScope.CurrentUser));
            Check(ProfileStore.ReadLegacy(legacy) == ("old-user","old-password") && File.Exists(legacy),"legacy DPAPI import leaves source intact");
            var schedule = new DailySchedule { Enabled = true, At = new TimeOnly(23, 58), RestoreSavedAccounts = true };
            store.SaveSchedule(schedule); Check(store.LoadSchedule() == schedule, "schedule roundtrip");
            var day = new DateOnly(2026,12,16);
            Check(store.Claim(day) && !new ProfileStore(dir).Claim(day) && store.Claim(day.AddDays(1)), "durable per-day claim");
            var time = DateTimeOffset.Now;
            store.SaveHistory(new RunHistory(Guid.NewGuid(), time, time, "离线模拟", "成功", ["测试"], ["finished"]));
            Check(Directory.GetFiles(store.HistoryFolder, "*.json").Length == 1, "history persistence");
            Check(store.LoadAutoCheck(),"automatic version check default");
            store.SaveAutoCheck(false); Check(!store.LoadAutoCheck(),"version check opt out");
            Check(ReleaseUpdate.Current == new Version(1,0,0,0), "application version is 1.0.0");
            Check(ReleaseUpdate.IsNewer(new Version(1,1,0),new Version(1,0,0,0)) && !ReleaseUpdate.IsNewer(new Version(1,0,0),new Version(1,0,0,0)), "version comparison");
            Check(ReleaseUpdate.SafeEntryPath(dir,"bin/SheepAssistant.exe").StartsWith(dir), "valid update path");
            bool rejected = false; try { ReleaseUpdate.SafeEntryPath(dir,"../evil.exe"); } catch (InvalidDataException) { rejected = true; }
            Check(rejected,"update traversal rejected");
            var vm = new MainViewModel((_,_) => Task.CompletedTask,_ => {});
            Check(vm.ExecuteCommand.CanExecute(null) && !vm.StopCommand.CanExecute(null), "idle commands");
            vm.RunExclusiveAsync(ct =>
            {
                Check(vm.IsBusy && vm.StopCommand.CanExecute(null) && !vm.ExecuteCommand.CanExecute(null), "busy commands");
                vm.Report(new(QueuePhase.TaskCompleted,Guid.NewGuid(),"测试",Guid.NewGuid(),"任务",1,2));
                Check(vm.Completed == 1 && vm.Total == 2, "progress binding");
                vm.Cancel(); Check(ct.IsCancellationRequested,"view model cancellation");
                return Task.CompletedTask;
            }).GetAwaiter().GetResult();
            Check(!vm.IsBusy,"busy reset");
            var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown }; app.InitializeComponent();
            foreach (var kind in Enum.GetValues<TaskKind>())
            {
                var dialog = new TaskSettingsWindow(new TaskSpec { Kind = kind });
                Check(dialog.Content != null && dialog.Result == null, "task dialog constructed");
                dialog.Close();
            }
            var browserFolder = store.BrowserFolder(profile.Id);
            Directory.CreateDirectory(browserFolder); File.WriteAllText(Path.Combine(browserFolder,"fake"),"not a credential");
            Check(browserFolder != store.BrowserFolder(Guid.NewGuid()),"isolated browser storage");
            store.ClearBrowser(profile.Id); Check(!Directory.Exists(browserFolder),"browser profile cleanup");
            store.SaveAutoCheck(false);
            var main = new MainWindow(store);
            Check(main.DataContext is MainViewModel && main.Content != null, "Fluent main window XAML and view model constructed");
            var progress = (ProgressBar?)main.FindName("Progress");
            Check(progress != null, "main progress bar is named for binding regression checks");
            Check(BindingOperations.GetBinding(progress!, RangeBase.ValueProperty)?.Mode == BindingMode.OneWay,
                "read-only Completed progress binding must be one-way");
            Check(BindingOperations.GetBinding(progress!, RangeBase.MaximumProperty)?.Mode == BindingMode.OneWay,
                "read-only Total progress binding must be one-way");
            main.Show();
            main.UpdateLayout();
            app.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
            typeof(MainWindow).GetField("exitRequested", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(main, true);
            main.Close();
            app.Shutdown();
            Console.WriteLine("All Windows desktop storage and dialog checks passed.");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
    static async Task VerifyPublish(string publish)
    {
        var root = Path.Combine(Path.GetTempPath(),"sheep-update-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var zip = Path.Combine(root,"release.zip"); var stage = Path.Combine(root,"stage");
            Directory.CreateDirectory(stage);
            System.IO.Compression.ZipFile.CreateFromDirectory(publish,zip);
            string hash;
            using (var stream = File.OpenRead(zip)) hash = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(stream));
            bool rejected = false;
            try { await ReleaseUpdate.VerifyAndExtractAsync(zip,new string('0',64),stage,ReleaseUpdate.Current,default); }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected && !Directory.EnumerateFileSystemEntries(stage).Any(),"bad checksum blocked before extraction");
            var exe = await ReleaseUpdate.VerifyAndExtractAsync(zip,hash,stage,ReleaseUpdate.Current,default);
            Check(File.Exists(exe) && File.Exists(Path.Combine(stage,"SheepAssistant.dll")),"real release ZIP verified");
            Console.WriteLine("Actual published ZIP checksum and update extraction passed.");
        }
        finally { Directory.Delete(root,true); }
    }
}
