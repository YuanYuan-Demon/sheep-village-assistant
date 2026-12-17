using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using SheepAssistant.Core;
using SheepAssistant.Desktop;
static class Program
{
    static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--verify-publish") { VerifyPublish(args[1]).GetAwaiter().GetResult(); return; }
        if (args.SequenceEqual(new[] { "--public-form" })) { CheckPublicForm(); return; }
        var dir = Path.Combine(Path.GetTempPath(), "sheep-desktop-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ProfileStore(dir);
            CheckBrowserConnection().GetAwaiter().GetResult();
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
            Check(ReleaseUpdate.IsNewer(new Version(2,1,0),new Version(2,0,0,0)) && !ReleaseUpdate.IsNewer(new Version(2,0,0),new Version(2,0,0,0)), "version comparison");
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
            var main = new MainWindow(store);
            Check(main.DataContext is MainViewModel && main.Content != null, "Fluent main window XAML and view model constructed");
            Check(store.PasswordLoginFolder(profile.Id) != store.BrowserFolder(profile.Id) &&
                store.PasswordLoginFolder(profile.Id) != store.PasswordLoginFolder(Guid.NewGuid()), "private password login isolation");
            main.Close();
            app.Shutdown();
            Console.WriteLine("All Windows desktop storage and dialog checks passed.");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
    static async Task CheckBrowserConnection()
    {
        int reads = 0;
        var log = new List<string>();
        var jar = new CookieContainer();
        using var session = new DemoSession("mock");
        var connected = await BrowserConnection.WaitForGameAsync(ct =>
        {
            if (++reads == 1) throw new GameLoginPending("mock");
            if (reads == 2) throw new ReadFailure("mock network");
            return Task.FromResult(((IGameSession)session,jar));
        },default,log.Add);
        Check(reads == 3 && log.Count == 2 && ReferenceEquals(connected.Cookies,jar) && session.Calls.Count == 0,
            "delayed browser handoff and transient failure only retry reads");
        using var stop = new CancellationTokenSource();
        reads = 0;
        try
        {
            await BrowserConnection.WaitForGameAsync(ct => { reads++; throw new GameLoginPending("mock"); },stop.Token,_ => stop.Cancel());
            throw new Exception("browser connection cancellation ignored");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { Check(reads == 1,"cancel browser retry"); }
        reads = 0;
        try
        {
            await BrowserConnection.WaitForGameAsync(ct => { reads++; throw new InvalidDataException("mock"); },default,null);
            throw new Exception("invalid session accepted");
        }
        catch (InvalidDataException) { Check(reads == 1,"unverified forum cannot trigger retries"); }
    }
    static void CheckPublicForm()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var window = new Window();
        var handle = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
        Exception? error = null;
        app.Startup += async (_, _) =>
        {
            try
            {
                using var form = new PasswordLogin(handle, Path.Combine(Path.GetTempPath(), "sheep-public-form-check"));
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                var bytes = await form.PrepareAsync(stop.Token);
                Check(form.UsingBrowser && form.NeedsCode && bytes.AsSpan().StartsWith(new byte[]{137,80,78,71}), "WebView2 captcha");
                Console.WriteLine("Public login form and captcha loaded. No credentials submitted.");
            }
            catch (Exception e) { error = e; }
            finally { app.Shutdown(); }
        };
        app.Run();
        if (error != null) throw error;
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
