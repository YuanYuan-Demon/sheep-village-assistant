using System.Net;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SheepAssistant.Client;
using SheepAssistant.Core;
using SheepAssistant.Windows;

namespace SheepAssistant.Client.Tests;

static class Program
{
    sealed class FakeLogin : LoginBackend
    {
        public readonly List<DemoSession> Sessions = [];
        public string Uid = "101";
        public bool Captcha;
        public byte[] CaptchaBytes = [1, 2, 3];
        public bool ForumOnly;
        public int ManualAttempts;
        public TaskCompletionSource? LoginStarted;
        public Task? WaitForLogin;
        public override Task<SignInResult> ResumeAsync(AccountProfile account, CookieContainer cookies, CancellationToken token)
        {
            if (ForumOnly) throw new GameLoginPending("forum only");
            throw new ForumSessionExpired("fake");
        }
        public override Task<SignInResult> ManualPasswordAsync(AccountProfile account, string password, Challenge challenge,
            Action<CookieContainer> pending, CancellationToken token)
        {
            ManualAttempts++;
            return base.ManualPasswordAsync(account, password, challenge, pending, token);
        }
        public override async Task<SignInResult> PasswordAsync(AccountProfile account, string password, Challenge challenge,
            Action<CookieContainer> pending, CancellationToken token)
        {
            LoginStarted?.TrySetResult();
            if (WaitForLogin != null) await WaitForLogin.WaitAsync(token);
            if (Captcha) await challenge(CaptchaBytes, token);
            token.ThrowIfCancellationRequested();
            var session = new DemoSession(Uid, loginRewardAvailable: true);
            Sessions.Add(session);
            return new(session, new());
        }
    }
    static int passed;
    static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
        passed++; Console.WriteLine("PASS " + message);
    }
    static async Task Answer(ShellViewModel vm, Task operation, bool ok)
    {
        for (int i = 0; !vm.Prompting && !operation.IsCompleted && i < 100; i++) await Task.Delay(10);
        Check(vm.Prompting, "confirmation required");
        vm.ReplyCommand.Execute(ok ? "ok" : "cancel");
        await operation.WaitAsync(TimeSpan.FromSeconds(5));
    }
    [STAThread]
    static void Main(string[] args)
    {
        string root = Directory.CreateTempSubdirectory("sheep-client-test-").FullName;
        try
        {
            if (args is ["--verify-zip", var zip])
            {
                VerifyPackageAsync(root, zip).GetAwaiter().GetResult();
                return;
            }
            Checks(root).GetAwaiter().GetResult();
            CheckWhitelist(Path.Combine(root, "whitelist")).GetAwaiter().GetResult();
            BackgroundRuns(root).GetAwaiter().GetResult();
            Layout(Path.Combine(root, "layout"));
            Console.WriteLine($"PASS {passed} client checks (isolated, no real network)");
        }
        finally { Directory.Delete(root, true); }
    }
    static async Task VerifyPackageAsync(string root, string zip)
    {
        using var stream = File.OpenRead(zip);
        var digest = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(stream));
        try
        {
            await ReleaseUpdate.VerifyAndExtractAsync(zip, new string('0', 64), root, ReleaseUpdate.Current, default);
            throw new Exception("invalid hash accepted");
        }
        catch (InvalidDataException) { Check(!Directory.EnumerateFileSystemEntries(root).Any(), "wrong digest blocked before extraction"); }
        var path = await ReleaseUpdate.VerifyAndExtractAsync(zip, digest, root, ReleaseUpdate.Current, default);
        Check(Path.GetFileName(path) == "SheepAssistant.exe" && File.Exists(Path.Combine(root, "SheepAssistant.Client.dll")) &&
            File.Exists(Path.Combine(root, "WebView2Loader.dll")), "Windows ZIP hash, paths, version, new entrypoint and WebView2");
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path, "--offline-smoke") { UseShellExecute = false })!;
        Check(process.WaitForExit(45000) && process.ExitCode == 0, "unpacked EXE offline smoke");
    }
    sealed class FakeChannel() : ReleaseChannel("SheepAssistant-Android.apk")
    {
        public override Task InstallAsync(Version version, CancellationToken token) => throw new NotSupportedException();
    }
    static async Task Checks(string root)
    {
        var channel = new FakeChannel();
        static JsonElement Release(string name) => JsonSerializer.SerializeToElement(new { draft = false, prerelease = false, tag_name = "v1.0.1", assets = new[] { new { name } } });
        Check(channel.Parse(Release("SheepAssistant-win-x64.zip"), new(1, 0, 0)) == null &&
              channel.Parse(Release("SheepAssistant-Android.apk"), new(1, 0, 0)) == new Version(1, 0, 1), "update channel rejects WPF-only release");
        Check(channel.Parse(Release("SheepAssistant-Android.apk"), new(1, 0, 1, 0)) == null, "same version is not an update");
        Check(ReleaseUpdate.SafeEntryPath(root, "bin/SheepAssistant.exe") == Path.Combine(root, "bin", "SheepAssistant.exe"),
            "valid update path");
        try
        {
            ReleaseUpdate.SafeEntryPath(root, "../outside.exe");
            throw new Exception("update path escaped staging directory");
        }
        catch (InvalidDataException) { Check(true, "update path traversal blocked"); }
        var login = new FakeLogin();
        var workspace = new Workspace(root, login);
        var store = workspace.Store;
        if (OperatingSystem.IsWindows())
        {
            var p = new AccountProfile { Username = "fixture", ExpectedUid = "99" };
            store.Remember(p, "temporary-secret");
            var jar = new CookieContainer(); jar.Add(BrowserCookies.Forum, new Cookie("session", "demo", "/"));
            var until = DateTimeOffset.UtcNow.AddDays(1);
            store.SaveSession(p, jar, until);
            var reopened = new ProfileStore(root);
            Check(reopened.Restore(p) == "temporary-secret" && reopened.Restore(p with { ExpectedUid = "wrong" }) == null, "DPAPI password bound to UID");
            Check(reopened.RestoreSession(p, out var expiry)?.GetCookies(BrowserCookies.Forum).Count == 1 && expiry == until,
                "v2 session restore does not extend expiry");
            store.Forget(p.Id);

            var phone = new FakeLogin { ForumOnly = true };
            var mobile = new Workspace(Path.Combine(root, "mobile"), phone) { Mobile = true };
            var profile = new AccountProfile { Username = "fixture" };
            mobile.Store.Save([profile]);
            mobile.Store.SaveSession(profile, jar);
            using var model = new ShellViewModel(mobile);
            await model.LoginCommand.ExecuteAsync("password");
            Check(phone.ManualAttempts == 0 && model.Status.Contains("浏览器登录"), "forum-only restore without password offers browser login");
            mobile.Store.Remember(profile, "test-only");
            await model.LoginCommand.ExecuteAsync("password");
            Check(phone.ManualAttempts == 1 && model.Current.Profile.ExpectedUid == "101" && phone.Sessions.Count == 1,
                "forum-only Android session recovers with one manual password login");
            phone.Uid = "202";
            mobile.Store.SaveSession(model.Current.Profile, jar);
            await model.LoginCommand.ExecuteAsync("password");
            Check(phone.ManualAttempts == 2 && model.Accounts.Count == 1 && model.Current.Profile.ExpectedUid == "101" &&
                phone.Sessions.Last().Calls.SequenceEqual(["user.get"]), "reconnect rejects a changed UID before reward or rebinding");
        }
        File.WriteAllText(Path.Combine(root, "profiles.json"), """[{"Name":"旧配置","Tasks":[{"Kind":0,"Options":{"Strategy":2,"Price":0,"Budget":250}}]}]""");
        var old = store.Load().Single();
        Check(old.Tasks.Count == 2 && old.Tasks[0].Options.Order == HireOrder.LowLevel && old.Tasks[1].Options.Price == HirePrice.Discounted,
            "legacy split and price conversion");
        Check(!ReferenceEquals(old.Tasks[0].Options, old.Tasks[1].Options), "split has independent options");
        old.Tasks = TaskRegistry.Default.All.Select(h => new TaskSpec { Kind = h.Kind }).ToList();
        old.Username = "fake"; old.RememberLogin = false; old.ExpectedUid = "101";
        store.Save([old]);
        store.SaveSchedule(new() { Enabled = true, At = new(8, 0), RestoreSavedAccounts = true });
        using var vm = new ShellViewModel(workspace);
        try { using var second = new Workspace(root, login); throw new Exception("instance lock missing"); }
        catch (IOException) { Check(true, "same instance.lock excludes second app"); }
        await vm.TickAsync(new DateTime(2026, 7, 12, 8, 1, 0));
        Check(!vm.Daily && login.Sessions.Count == 0 && !Directory.Exists(store.HistoryFolder), "WPF grant alone cannot trigger writes");
        var task = vm.Current.Tasks[0];
        vm.Draft!.Budget = "15"; Check(vm.Flush(), "commit valid task");
        vm.Draft.Budget = "-1"; Check(!vm.Flush() && store.Load()[0].Tasks[0].Options.Budget == 15, "invalid edit does not overwrite");
        vm.EditTaskCommand.Execute("undo");
        Check(vm.Draft!.Budget == "15", "discard incomplete draft");
        vm.Draft.Budget = ""; vm.EditTaskCommand.Execute("copy");
        vm.Draft!.Budget = "50"; vm.Flush();
        Check(vm.Current.Tasks.Count == 6 && task.Spec.Options.Budget == null && vm.SelectedTask!.Spec.Id != task.Spec.Id, "independent adjacent copy");
        vm.Current.Tasks[1].Enabled = false; vm.Flush();
        var partial = ShellViewModel.PartialPlan(vm.Current.Profile, vm.Current.Tasks[1].Spec.Id, true);
        Check(partial.Tasks.Count == 5 && partial.Tasks.All(t => t.Enabled) && !vm.Current.Profile.Tasks[1].Enabled, "partial run includes unchecked starting task without mutating profile");
        vm.SelectTask(vm.Current.Tasks.Last());
        await Answer(vm, vm.ToggleRestartCommand.ExecuteAsync(null), false);
        Check(!vm.Draft!.Restart, "restart mine opt-in declined");
        await vm.RunCommand.ExecuteAsync("demo");
        Check(vm.Status == "离线模拟 · 成功" && login.Sessions.Count == 0 && vm.Lines.Any(s => s.Contains("挖掘矿山")), "demo runs all five kinds without login");
        Check(JsonSerializer.Deserialize<RunHistory>(File.ReadAllBytes(Directory.GetFiles(store.HistoryFolder).Single()))!.Outcome == "成功", "v2 history");
        await Answer(vm, vm.RunCommand.ExecuteAsync("execute"), false);
        Check(login.Sessions.Count == 0, "write declined before authentication");
        vm.Password = "never-serialize-me";
        await vm.RunCommand.ExecuteAsync("preview");
        Check(vm.Status == "联网预览 · 成功" && login.Sessions.Single().Calls.All(x => x is "user.get" or "user.get_camp" or "sys.get_config" or "user.get_slaves" or "user.get_friends"), "fake preview issues only read RPCs");
        Check(login.ManualAttempts == 0, "queue does not use interactive WebView");
        await vm.QueryCommand.ExecuteAsync(null);
        Check(vm.Board?.Towers.Single().Tower.Place == "1_2", "frontline loads through verified fake session");
        vm.Board!.Towers[0].Selected = true; vm.Board.Target = "4";
        await Answer(vm, vm.AssignCommand.ExecuteAsync("auto"), false);
        Check(!login.Sessions.Single().Calls.Contains("umap.upgrade_building"), "declined dispatch never submitted");
        vm.User = "another"; vm.Password = "fake2"; vm.Flush();
        Check(store.Load().Single().Username == "fake", "unverified login cannot overwrite UID binding");
        login.Uid = "202"; await vm.LoginCommand.ExecuteAsync("password");
        Check(vm.Accounts.Count == 2 && vm.Current.Profile.ExpectedUid == "202" && vm.Accounts[0].Tasks.Count == 6, "manual UID switch isolates tasks");
        Check(login.Sessions.Last().Calls.SequenceEqual(["user.get", "user.everyday_gift"]) &&
            vm.Lines.Any(line => line.Contains("已领取每日登录奖励") && line.Contains("银币 ×100")), "manual login claims and logs the verified role's daily reward");
        vm.User = "fake"; vm.Password = "fake3"; login.Uid = "101";
        await vm.LoginCommand.ExecuteAsync("password");
        Check(vm.Current.Tasks.Count == 6 && vm.Accounts.Count == 2, "existing UID selected");
        Check(login.Sessions.Last().Calls.SequenceEqual(["user.get", "user.everyday_gift"]), "preview and frontline query leave the daily reward for manual login");
        await vm.AccountActionCommand.ExecuteAsync("logout");
        vm.Password = "fake"; login.Uid = "wrong";
        await vm.RunCommand.ExecuteAsync("preview");
        Check(vm.Status.Contains("失败") && login.Sessions.Last().Calls.SequenceEqual(["user.get"]), "mismatched account cannot run tasks");
        login.Captcha = true;
        var verify = vm.LoginCommand.ExecuteAsync("password");
        Check(vm.HasImage, "captcha surfaced"); vm.StopCommand.Execute(null); await verify.WaitAsync(TimeSpan.FromSeconds(3));
        Check(!vm.Busy && !vm.Prompting, "cancel releases challenge and execution gate");
        vm.Daily = true; vm.RestoreSaved = false; vm.At = "08:00";
        await Answer(vm, vm.SaveScheduleCommand.ExecuteAsync(null), true);
        int before = Directory.GetFiles(store.HistoryFolder).Length;
        var tick = new DateTime(2026, 7, 13, 8, 2, 0);
        vm.Foreground = false; await vm.TickAsync(tick);
        Check(Directory.GetFiles(store.HistoryFolder).Length == before, "background tick ignored");
        vm.Foreground = true; await vm.TickAsync(tick); await vm.TickAsync(tick);
        Check(Directory.GetFiles(store.HistoryFolder).Length == before + 1 && !store.Claim(DateOnly.FromDateTime(tick)), "durable daily claim even on failure");
        var bytes = new MemoryStream();
        Check(vm.IsLocalData(Path.Combine(root, "profiles.json")) && !vm.IsLocalData(Path.Combine(root + "-export", "profiles.json")), "export cannot replace live profile");
        await Answer(vm, vm.ExportAsync(() =>
        {
            vm.Suspend(false); // Android's external file picker takes focus.
            vm.Foreground = true;
            return Task.FromResult<Stream?>(bytes);
        }), true);
        var exported = bytes.ToArray();
        Check(exported.Length > 0, "system file picker does not cancel export");
        Check(!Encoding.UTF8.GetString(exported).Contains("never-serialize-me") && !Directory.GetFiles(root, "*.json", SearchOption.AllDirectories).Any(f => File.ReadAllText(f).Contains("never-serialize-me")), "no password in profiles, export or history");
        using var other = new ShellViewModel(new Workspace(Path.Combine(root, "import"), login));
        await Answer(other, other.ImportAsync(() => Task.FromResult<Stream?>(new MemoryStream(exported))), true);
        Check(other.Accounts.Count == 3 && other.Accounts.Skip(1).All(a => !a.Enabled && !a.Profile.RememberLogin) && other.Accounts[1].Profile.Id != old.Id, "import strips grants and regenerates identity");
        await other.ImportAsync(() => Task.FromResult<Stream?>(new MemoryStream(exported)));
        Check(other.Accounts.Count == 3, "duplicate import leaves storage alone");
        var bad = new Workspace(Path.Combine(root, "malformed"), login);
        string path = Path.Combine(bad.Root, "profiles.json"); File.WriteAllText(path, "[broken");
        using (var broken = new ShellViewModel(bad)) Check(!broken.CanEdit && !broken.Flush(), "malformed profile fail-closed");
        Check(File.ReadAllText(path) == "[broken", "broken file unchanged");
    }
    sealed class TestRun(Action release) : IDisposable
    {
        public void Dispose() => release();
    }
    static async Task BackgroundRuns(string root)
    {
        foreach (var scenario in new[] { "execute", "preview", "stop", "finish", "timeout", "unavailable" })
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var login = new FakeLogin { LoginStarted = started, WaitForLogin = gate.Task };
            int starts = 0, releases = 0;
            Action? timeout = null;
            var workspace = new Workspace(Path.Combine(root, scenario), login)
            {
                Mobile = true,
                BeginBackgroundWork = stop =>
                {
                    if (scenario == "unavailable") throw new InvalidOperationException();
                    starts++; timeout = stop;
                    return new TestRun(() => releases++);
                }
            };
            workspace.Store.Save([new AccountProfile { Username = "fixture", ExpectedUid = "101", RememberLogin = false }]);
            using var vm = new ShellViewModel(workspace) { Password = "test-only" };
            bool preview = scenario == "preview";
            var run = vm.RunCommand.ExecuteAsync(preview ? "preview" : "execute");
            if (!preview)
            {
                Check(starts == 0 && vm.Prompting && !started.Task.IsCompleted, "no background work before confirmation");
                vm.ReplyCommand.Execute("ok");
            }
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (scenario == "unavailable")
                Check(vm.Status.Contains("后台运行可能受限"), "service failure explained");
            vm.Suspend(false);
            if (scenario != "unavailable")
            {
                vm.Foreground = true;
                vm.Suspend(false);
                Check(vm.Busy && !vm.Foreground && starts == 1 && releases == 0, "HOME and resume keep one run: " + scenario);
            }
            switch (scenario)
            {
                case "execute" or "preview" or "unavailable": gate.SetResult(); break;
                case "stop": vm.StopCommand.Execute(null); break;
                case "finish": vm.Suspend(true); break;
                case "timeout": timeout!(); break;
            }
            await run.WaitAsync(TimeSpan.FromSeconds(5));
            var label = preview ? "联网预览" : "联网执行";
            bool stopped = scenario is "stop" or "finish" or "timeout";
            Check(vm.CanEdit && releases == starts && Directory.GetFiles(workspace.Store.HistoryFolder).Length == 1 &&
                (stopped ? vm.Status == label + " · 停止" && login.Sessions.Count == 0 :
                    vm.Status == label + " · 成功" && login.Sessions.Single().Calls.Count(x => x == "user.everyday_gift") == (preview ? 0 : 1)),
                "background result and cleanup: " + scenario);
        }
    }
    static void CheckQueueButtons(MainView root, int width)
    {
        var buttons = root.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();
        var overview = buttons.OfType<CheckBox>().Single(b => b.Content as string == "参数总览");
        var selectAll = buttons.Single(b => b.Content as string == "全选");
        var glyph = overview.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "NormalRectangle");
        var boxCenter = glyph.TranslatePoint(new Point(0, glyph.Bounds.Height / 2), selectAll);
        Check(boxCenter is { } box && Math.Abs(box.Y - selectAll.Bounds.Height / 2) <= 1 &&
            Math.Abs(overview.Bounds.Center.Y - selectAll.Bounds.Center.Y) <= 1, $"{width}px checkbox aligned with queue buttons");
        foreach (var title in new[] { "全选", "清空", "＋ 添加任务", "离线模拟", "联网预览", "联网执行…" })
        {
            var button = buttons.Single(b => b.Content as string == title);
            var label = button.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == title);
            // A stretched TextBlock can be centered while its line is drawn at the top.
            var line = label.TextLayout;
            var center = label.TranslatePoint(new Point(label.Padding.Left + line.Width / 2, label.Padding.Top + line.Height / 2), button);
            Check(center is { } p && Math.Abs(p.Y - button.Bounds.Height / 2) <= 1 &&
                Math.Abs(p.X - button.Bounds.Width / 2) <= 1 && button.Bounds.Height >= (width < 980 ? 44 : 38),
                $"{width}px {title}: centered label and full button height (center={center}, size={button.Bounds.Size})");
        }
    }
    static void CheckShortQueue(Window window, MainView root, ShellViewModel vm)
    {
        void Layout()
        {
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            // Hit testing uses the committed visual tree, not just the measured bounds.
            using var frame = window.CaptureRenderedFrame();
        }
        var queue = root.GetVisualDescendants().OfType<QueueView>().Single(q => q.IsEffectivelyVisible);
        Button ButtonFor(string title) => queue.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && b.Content as string == title);
        Button Row(TaskItem item) => queue.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && b.DataContext == item && b.Classes.Contains("flat"));
        bool Reachable(Control control)
        {
            if (control.Bounds.Width <= 0 || control.Bounds.Height <= 0) return false;
            // A child can have positive bounds even if clipped by its scroll port or covered by the footer.
            foreach (double y in new[] { 3, control.Bounds.Height / 2, control.Bounds.Height - 3 })
            {
                var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, y), window);
                var hit = point is { } p ? window.InputHitTest(p) as Visual : null;
                if (hit == null || (hit != control && !hit.GetVisualAncestors().Contains(control)))
                {
                    Console.WriteLine($"Missed {control} at {point}, hit {hit}");
                    return false;
                }
            }
            return true;
        }

        // 1280x720 at 320 dpi leaves 640x336 after the Android status bar.
        foreach (var (width, height) in new[] { (640, 336), (568, 296), (740, 320), (360, 450), (360, 640) })
        {
            window.Width = width; window.Height = height; Layout();
            var size = $"{width}x{height}";
            var first = Row(vm.Current.Tasks[0]);
            var scroll = first.GetVisualAncestors().OfType<ScrollViewer>().First();
            scroll.ScrollToHome(); Layout();
            Check(scroll.Viewport.Height >= first.Bounds.Height && Reachable(first),
                $"{size} first task is tappable (viewport {scroll.Viewport.Height}, task {first.Bounds.Height})");
            foreach (var title in new[] { "全选", "清空", "参数总览", "＋ 添加任务", "离线模拟", "联网预览", "联网执行…" })
                Check(Reachable(ButtonFor(title)), $"{size} {title} not clipped or covered");
            Check(Reachable(queue.GetVisualDescendants().OfType<ComboBox>().Single(c => c.IsEffectivelyVisible)),
                $"{size} run scope accessible");
            vm.Overview = true; Layout();
            scroll.ScrollToEnd(); Layout();
            Check(Reachable(Row(vm.Current.Tasks.Last())), $"{size} overview scrolls to last task");
            vm.Overview = false; Layout(); scroll.ScrollToHome(); Layout();
            vm.SelectTask(vm.Current.Tasks[0]); Layout();
            var name = queue.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "TaskName");
            Check(Reachable(name) && Reachable(ButtonFor("返回队列")), $"{size} editor and back accessible");
            vm.BackCommand.Execute(null); Layout();
            Check(!vm.Editing && Reachable(first), $"{size} return to task list");
        }
        // Split view can be too narrow for a rail and too short for a fixed footer.
        window.Width = 480; window.Height = 320; Layout();
        var page = Row(vm.Current.Tasks[0]).GetVisualAncestors().OfType<ScrollViewer>().Last();
        Check(page.Extent.Height > page.Viewport.Height && Reachable(Row(vm.Current.Tasks[0])),
            "480x320 split view keeps a usable task row");
        page.ScrollToEnd(); Layout();
        Check(Reachable(ButtonFor("离线模拟")) && Reachable(ButtonFor("联网执行…")),
            "480x320 split view scrolls to actions");
        window.Width = 360; window.Height = 640; Layout();
        Check(page.Offset.Y == 0 && Reachable(ButtonFor("全选")) && Reachable(ButtonFor("离线模拟")),
            "portrait restores the fixed toolbar and footer after scrolling");
        window.Width = 980; window.Height = 510; Layout();
        Check(vm.Wide && Reachable(Row(vm.Current.Tasks[0])) &&
            Reachable(queue.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "TaskName")),
            "short desktop keeps queue and editor side by side");
    }
    static void CheckTouchDrag(Window window, MainView root, ShellViewModel vm, string folder)
    {
        void Render()
        {
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            using var frame = window.CaptureRenderedFrame();
        }
        Point Handle(object item)
        {
            var handle = root.GetVisualDescendants().OfType<TextBlock>().Single(t =>
                t.IsEffectivelyVisible && t.Classes.Contains("handle") && t.DataContext == item);
            return handle.TranslatePoint(new Point(handle.Bounds.Width / 2, handle.Bounds.Height / 2), window)!.Value;
        }
        bool OnlyHighlighted(object expected)
        {
            var highlighted = root.GetVisualDescendants().OfType<Border>().Where(b =>
                b.IsEffectivelyVisible && b.Classes.Contains("row") && b.DataContext?.GetType() == expected.GetType() &&
                b.Background is Avalonia.Media.ISolidColorBrush { Color.A: > 0 });
            return highlighted.Select(b => b.DataContext).SequenceEqual([expected]);
        }
        void WaitForDrop()
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            do
            {
                Render();
                if (!root.GetVisualDescendants().OfType<ItemsControl>().Any(c => c.Classes.Contains("reordering"))) return;
                Thread.Sleep(16);
            } while (timer.ElapsedMilliseconds < 1000);
            throw new TimeoutException("Drag style still active after drop animation");
        }
        Point RowPoint(object item, string area)
        {
            var row = root.GetVisualDescendants().OfType<Border>().Single(b =>
                b.IsEffectivelyVisible && b.Classes.Contains("row") && b.DataContext == item);
            Control part = area switch
            {
                "title" => row.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("flat")),
                "check" => row.GetVisualDescendants().OfType<CheckBox>().Single(),
                _ => row
            };
            return part.TranslatePoint(new Point(part == row ? 3 : part.Bounds.Width / 2, part.Bounds.Height / 2), window)!.Value;
        }
        void DragRow<T>(IList<T> rows, string area, bool touch = false) where T : class
        {
            var item = rows[0];
            var start = RowPoint(item, area); var end = RowPoint(rows[1], area);
            if (touch)
            {
                using var finger = window.TouchBegin(start);
                Thread.Sleep(350); Render();
                window.TouchMove(finger, end); window.TouchEnd(finger, end);
            }
            else
            {
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(end, RawInputModifiers.LeftMouseButton); window.MouseUp(end, MouseButton.Left);
            }
            Render(); Thread.Sleep(170); Render();
            Check(rows[1] == item && !vm.Editing, $"{typeof(T).Name} drag from {area} (touch={touch})");
        }
        void Drag<T>(IList<T> rows, bool cancel) where T : class
        {
            var first = rows[0]; var second = rows[1];
            object selected = first is TaskItem ? vm.SelectedTask! : vm.Current;
            var start = Handle(first); var end = Handle(second);
            using var finger = window.TouchBegin(start);
            window.TouchMove(finger, end); Render();
            Check(OnlyHighlighted(first), $"{typeof(T).Name} only the moving row is highlighted");
            Check(Math.Abs(Handle(first).Y - end.Y) < 2 && rows[0] == first,
                $"{typeof(T).Name} follows touch before committing");
            Thread.Sleep(170); Render();
            Check(Handle(second).Y < end.Y - 10, "neighbor slides into the gap");
            var release = new Point(end.X, end.Y - 12);
            window.TouchMove(finger, release); Render();
            var before = Handle(first).Y;
            if (cancel) root.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            window.TouchEnd(finger, release);
            var after = Handle(first).Y;
            // Headless may render the first easing frame inside TouchEnd.
            Check(Math.Abs(before - release.Y) < 2 && (cancel
                ? after > start.Y && after <= before + 1
                : after >= before - 1 && after < end.Y), "release eases from the last touch position");
            WaitForDrop();
            Check(rows[0] == (cancel ? first : second) && rows[1] == (cancel ? second : first) &&
                Math.Abs(Handle(rows[0]).Y - start.Y) < 2, cancel ? "Escape restores rows" : "drop commits once and settles");
            Check(OnlyHighlighted(selected), cancel ? "Escape restores the original highlight" : "drop restores the original highlight");
        }
        void DragPastTop<T>(IList<T> rows) where T : class
        {
            var moving = rows[^1]; var previous = rows[0];
            object selected = moving is TaskItem ? vm.SelectedTask! : vm.Current;
            var start = RowPoint(moving, "title"); var first = RowPoint(previous, "title");
            var above = new Point(first.X, 1);
            window.MouseDown(start, MouseButton.Left);
            if (vm.DragDelaySeconds > 0) Thread.Sleep(550);
            window.MouseMove(first, RawInputModifiers.LeftMouseButton); Render();
            window.MouseMove(above, RawInputModifiers.LeftMouseButton); Render();
            Thread.Sleep(170); Render();
            Check(OnlyHighlighted(moving), $"{typeof(T).Name} only the lifted row is highlighted above the viewport");
            Check(rows[0] == previous && Math.Abs(RowPoint(moving, "title").Y - first.Y) < 2 &&
                RowPoint(previous, "title").Y > first.Y + 20, $"{typeof(T).Name} keeps the top gap open above the viewport");
            window.MouseUp(above, MouseButton.Left); WaitForDrop();
            Check(rows[0] == moving && rows[1] == previous && Math.Abs(RowPoint(moving, "title").Y - first.Y) < 2,
                $"{typeof(T).Name} settles at the top after overshooting");
            Check(OnlyHighlighted(selected), $"{typeof(T).Name} selection highlight returns after settling");
        }
        window.Width = 1160; window.Height = 800; Render();
        Check(vm.DragDelaySeconds == 0.5m, "drag guard defaults to half a second");
        var original = vm.Current.Tasks.ToArray();
        var hint = root.FindControl<TextBlock>("DragHintText")!;
        var handle = Handle(original[0]);
        using (var tap = window.TouchBegin(handle)) window.TouchEnd(tap, handle);
        Render();
        Check(!hint.IsEffectivelyVisible, "tapping the handle does not show a drag warning");
        var selectedTask = vm.SelectedTask!;
        var movingTask = original.First(t => t != selectedTask);
        var from = RowPoint(movingTask, "title"); var to = RowPoint(selectedTask, "title");
        window.MouseDown(from, MouseButton.Left);
        window.MouseMove(to, RawInputModifiers.LeftMouseButton); Render();
        Check(OnlyHighlighted(movingTask) && OnlyHighlighted(vm.Current) && vm.SelectedTask == selectedTask,
            "dragging another task hides the selected task highlight but keeps the account and editor");
        window.MouseUp(to, MouseButton.Left);
        WaitForDrop();
        Check(vm.Current.Tasks.SequenceEqual(original) && !vm.Editing, "quick mouse drag neither reorders nor edits");
        Check(OnlyHighlighted(selectedTask), "short drag restores the selected task highlight");
        Check(hint.IsEffectivelyVisible && hint.Text == $"按住不足 {0.5m:0.0} 秒，顺序未改变", "short drag explains why order stayed unchanged");
        vm.DragDelaySeconds = 0.825m;
        using (var finger = window.TouchBegin(Handle(original[0])))
        {
            var destination = Handle(original[1]);
            window.TouchMove(finger, destination); window.TouchEnd(finger, destination);
            Render(); Thread.Sleep(170); Render();
            Check(vm.Current.Tasks.SequenceEqual(original), "quick touch handle drag preserves order");
            Check(hint.IsEffectivelyVisible && hint.Text!.Contains($"{0.825m:0.000} 秒"), "touch warning reflects the millisecond threshold");
        }
        // Process native timer events; RunJobs alone only drains queued dispatcher operations.
        using (var wait = new CancellationTokenSource(TimeSpan.FromMilliseconds(2200)))
            Dispatcher.UIThread.MainLoop(wait.Token);
        Render();
        Check(!hint.IsEffectivelyVisible, "short drag warning disappears automatically");
        vm.DragDelaySeconds = 0.5m;
        DragPastTop(vm.Current.Tasks);
        Check(!hint.IsEffectivelyVisible, "successful drop does not show a warning");
        vm.Page = 4; Render();
        var delay = root.GetVisualDescendants().OfType<NumericUpDown>().Single(n => n.Name == "DragDelay");
        Check(delay.Value == 0.5m, "settings show the default drag guard");
        Check(delay.Increment == 0.001m && delay.FormatString == "0.000", "drag guard uses millisecond steps and three decimal places");
        delay.SetCurrentValue(NumericUpDown.ValueProperty, (decimal?)0.125m); Render();
        Check(vm.DragDelaySeconds == 0.125m && new ProfileStore(folder).LoadDragDelay() == 0.125m, "drag guard saves milliseconds automatically");
        vm.DragDelaySeconds = 0.0005m;
        Check(vm.DragDelaySeconds == 0.001m && new ProfileStore(folder).LoadDragDelay() == 0.001m, "drag guard rounds to the nearest millisecond");
        delay.SetCurrentValue(NumericUpDown.ValueProperty, (decimal?)0m); Render();
        Check(vm.DragDelaySeconds == 0 && new ProfileStore(folder).LoadDragDelay() == 0, "zero disables the drag guard");
        vm.Page = 0; Render();
        var topItem = vm.Current.Tasks[0];
        var below = new Point(Handle(topItem).X, window.Height - 1);
        using (var finger = window.TouchBegin(Handle(topItem)))
        {
            window.TouchMove(finger, below); Render();
            window.TouchEnd(finger, below); Render(); Thread.Sleep(170); Render();
            Check(vm.Current.Tasks[^1] == topItem, "touch drop far below the list moves to the end");
        }
        var edge = Handle(vm.Current.Tasks[0]);
        using (var finger = window.TouchBegin(Handle(topItem)))
        {
            window.TouchMove(finger, edge); Render();
            window.TouchEnd(finger, new Point(edge.X, 1)); Render(); Thread.Sleep(170); Render();
            Check(vm.Current.Tasks[0] == topItem, "releasing far above the list keeps the top slot");
        }
        var side = new Point(1, Handle(vm.Current.Tasks[1]).Y);
        using (var finger = window.TouchBegin(Handle(topItem)))
        {
            window.TouchMove(finger, side); Render();
            Check(Math.Abs(Handle(topItem).Y - side.Y) < 2, "drag outside the side still follows pointer height");
            window.TouchEnd(finger, side); Render(); Thread.Sleep(170); Render();
            Check(vm.Current.Tasks[1] == topItem, "sideways drop keeps the row at the current height");
        }
        window.Width = 360; window.Height = 730; Render();
        Drag(vm.Current.Tasks, true);
        Check(!hint.IsEffectivelyVisible, "Escape does not show a drag warning");
        Drag(vm.Current.Tasks, false);
        var tasks = vm.Current.Tasks;
        var saved = tasks.ToArray();
        var last = Handle(tasks[2]); var first = Handle(tasks[0]);
        using (var finger = window.TouchBegin(last))
        {
            window.TouchMove(finger, first); Render();
            Check(Math.Abs(Handle(tasks[2]).Y - first.Y) < 2, "upward drag across multiple rows");
            window.Width = 390; Render();
            window.TouchEnd(finger, first); Render();
            Check(tasks.SequenceEqual(saved) && Math.Abs(Handle(tasks[2]).Y - last.Y) < 2,
                "resize during drag cancels and clears transforms");
        }
        using (var finger = window.TouchBegin(new Point(155, last.Y)))
        {
            window.TouchMove(finger, new Point(155, first.Y)); Render();
            window.TouchEnd(finger, new Point(155, first.Y)); Render();
            Check(tasks.SequenceEqual(saved) && !vm.Editing, "quick swipe scrolls without reordering or editing");
        }
        DragRow(tasks, "title");
        DragRow(tasks, "padding");
        DragRow(tasks, "title", touch: true);
        var item = tasks[0]; var enabled = item.Enabled;
        DragRow(tasks, "check");
        Check(item.Enabled == enabled, "dragging a checkbox does not toggle it");
        var check = RowPoint(item, "check");
        window.MouseDown(check, MouseButton.Left); window.MouseUp(check, MouseButton.Left); Render();
        Check(item.Enabled != enabled, "checkbox click still toggles");
        var title = RowPoint(item, "title");
        using (var finger = window.TouchBegin(title)) window.TouchEnd(finger, title);
        Render();
        Check(vm.Editing && vm.SelectedTask == item, "task tap still opens the editor");
        vm.BackCommand.Execute(null); Render();
        vm.AddAccountCommand.Execute(null); Render();
        var current = vm.Current;
        DragRow(vm.Accounts, "title", touch: true);
        Check(vm.Current == current, "dragging an account title does not select it");
        Drag(vm.Accounts, false);
        window.Width = 1160; window.Height = 800; Render();
        DragPastTop(vm.Accounts);
        Check(vm.Current == current && vm.Flush(), "account drag preserves selected account");
    }
    static void CheckBackgroundCaptcha(Window window, string folder)
    {
        using var image = Avalonia.Platform.AssetLoader.Open(new Uri("avares://SheepAssistant.Client/Assets/SheepAssistant.png"));
        using var data = new MemoryStream(); image.CopyTo(data);
        var login = new FakeLogin { Captcha = true, CaptchaBytes = data.ToArray(), LoginStarted = new() };
        var mobile = new Workspace(folder, login) { Mobile = true };
        mobile.Store.Save([new AccountProfile { Username = "fixture", ExpectedUid = "101", RememberLogin = false }]);
        using var vm = new ShellViewModel(mobile) { Password = "test-only" };
        var root = new MainView { DataContext = vm };
        window.Content = root; window.Width = 360; window.Height = 640;
        void Render()
        {
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            using var frame = window.CaptureRenderedFrame();
        }
        // Resume and reply can post their continuations after the first headless frame.
        bool RenderUntil(Func<bool> ready) => SpinWait.SpinUntil(() =>
        {
            Render();
            return ready();
        }, TimeSpan.FromSeconds(5));
        Render();
        var run = vm.RunCommand.ExecuteAsync("preview");
        vm.Suspend(false); Render();
        Check(login.LoginStarted.Task.IsCompleted && vm.Busy && !vm.Prompting && !vm.HasImage,
            "mobile challenge waits without laying out the prompt in background");
        vm.Foreground = true;
        var field = root.FindControl<TextBox>("CodeField")!;
        var captcha = root.FindControl<Image>("Captcha")!;
        Check(RenderUntil(() => vm.Prompting && captcha.Source != null && field.IsEffectivelyVisible),
            "pending captcha opens on resume");
        field.Text = "demo";
        Point Center(Control c) => c.TranslatePoint(new(c.Bounds.Width / 2, c.Bounds.Height / 2), window)!.Value;
        Button Action(string text) => root.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && b.Content as string == text);
        foreach (var (width, height) in new[] { (360, 450), (320, 240), (640, 160), (360, 640) })
        {
            window.Width = width; window.Height = height; Render();
            var actions = new[] { Action("换一张"), Action("取消"), Action("确认") };
            bool Tappable(Control c) => window.InputHitTest(Center(c)) is Visual hit && (hit == c || hit.GetVisualAncestors().Contains(c));
            Check(actions.All(b => Tappable(b) && b.Bounds.Height >= 44 && Center(b).Y + b.Bounds.Height / 2 <= height) &&
                Tappable(field) && Center(captcha).Y >= captcha.Bounds.Height / 2 && Center(field).Y < Center(actions[0]).Y,
                $"{width}x{height} captcha input and all three actions accessible");
        }
        vm.Suspend(false); vm.Foreground = true; Render();
        Check(vm.Code == "demo" && vm.Prompting, "second HOME preserves input");
        var confirm = Center(Action("确认"));
        using var touch = window.TouchBegin(confirm); window.TouchEnd(touch, confirm);
        Check(RenderUntil(() => run.IsCompleted) && run.IsCompletedSuccessfully &&
            vm.Status == "联网预览 · 成功" && !vm.Prompting && login.Sessions.Count == 1,
            "tapping confirm continues the waiting queue once");
    }
    static async Task CheckWhitelist(string folder)
    {
        var work = new Workspace(folder, new FakeLogin());
        TaskSpec Help(string ids) => new() { Kind = TaskKind.MineHelp, Options = new() { MineFriendUids = ids } };
        work.Store.Save([
            new AccountProfile { Username = "fixture", ExpectedUid = "101", RememberLogin = false, Tasks = [Help("b，a,b missing")] },
            new AccountProfile { ExpectedUid = "202", Tasks = [Help("b")] }
        ]);
        using var vm = new ShellViewModel(work) { Password = "test-only" };
        var draft = vm.Draft!;
        Check(draft.Whitelist.Select(f => f.Uid).SequenceEqual(["b", "a", "missing"]), "old whitelist keeps UID priority and removes duplicates");
        await vm.RosterCommand.ExecuteAsync(null);
        Check(draft.Whitelist.Select(f => f.Name).SequenceEqual(["好友 B", "好友 A", "待识别"]), "roster resolves existing whitelist with fallback");
        vm.PickFriendCommand.Execute(vm.Friends.Single(f => f.Uid == "c"));
        Check(draft.Whitelist.Last() == new FriendIdentity("c", "好友 C"), "picked friend shows name immediately");
        draft.Uids = "c\nb";
        Check(vm.Flush() && work.Store.Load()[0].MineFriendNames is { Count: 2 } saved && saved["c"] == "好友 C" && saved["b"] == "好友 B",
            "save only selected names after edits");
        vm.SelectAccount(vm.Accounts[1]);
        Check(vm.Draft!.Whitelist.Single().Name == "待识别", "whitelist names do not leak across accounts");
        vm.SelectAccount(vm.Accounts[0]);
        Check(vm.Draft!.Whitelist.Select(f => f.Name).SequenceEqual(["好友 C", "好友 B"]), "whitelist names follow edited order after switching back");
        using var export = new MemoryStream();
        await Answer(vm, vm.ExportAsync(() => Task.FromResult<Stream?>(export)), true);
        var exported = ProfileStore.DecodeProfiles(export.ToArray())[0];
        Check(exported.MineFriendNames == null && exported.Tasks[0].Options.MineFriendUids == "c\nb", "export contains UIDs but not cached names");
    }
    static void CheckWhitelistView(Window window, string folder)
    {
        var login = new FakeLogin();
        using var vm = new ShellViewModel(new Workspace(folder, login));
        var root = new MainView { DataContext = vm };
        window.Content = root;
        vm.SelectTask(vm.Current.Tasks[0]);
        foreach (var width in new[] { 1180, 360 })
        {
            window.Width = width; window.Height = 770;
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            using var frame = window.CaptureRenderedFrame();
            var names = root.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible && t.DataContext is FriendIdentity)
                .Select(t => t.Inlines!.OfType<Avalonia.Controls.Documents.Run>().First().Text);
            Check(names.SequenceEqual(["好友 C", "好友 B"]) && login.Sessions.Count == 0, $"{width}px cached whitelist rendered offline after restart");
            if (Environment.GetEnvironmentVariable("SHEEP_RENDER_TESTS") is { Length: > 0 } output)
                frame!.Save(Path.Combine(output, $"whitelist-{width}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }
        window.Content = null;
    }
    static void Layout(string folder)
    {
        App.OpenWorkspace = () => new Workspace(folder, new FakeLogin());
        AppBuilder.Configure<App>().UseSkia().UseHarfBuzz().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
        using var vm = ((App)Application.Current!).Shell!;
        vm.Current.Profile.Name = "测试";
        vm.Current.Profile.ExpectedUid = "1234567890";
        vm.Current.Refresh();
        var root = new MainView { DataContext = vm };
        var window = new Window { Content = root, Width = 1180, Height = 770 };
        window.Show(); Dispatcher.UIThread.RunJobs();
        Check(vm.Wide && root.GetVisualDescendants().OfType<QueueView>().Any(v => v.IsEffectivelyVisible), "desktop queue rendered");
        foreach (var width in new[] { 1180, 392, 360 })
        {
            window.Width = width; window.Height = width == 392 ? 871 : 730;
            for (int i = 0; i < 5; i++)
            {
                vm.Page = i; Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                if (Environment.GetEnvironmentVariable("SHEEP_RENDER_TESTS") is { Length: > 0 } output)
                {
                    Directory.CreateDirectory(output);
                    using var frame = window.CaptureRenderedFrame();
                    frame!.Save(Path.Combine(output, $"{width}-{i}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                }
                var page = root.GetVisualDescendants().OfType<TabControl>().Single();
                Check(page.SelectedIndex == i && page.Bounds.Width <= width && page.Bounds.Width > 200, $"{width}px tab {i}");
                if (i == 0) CheckQueueButtons(root, width);
                if (i == 1)
                {
                    var list = root.GetVisualDescendants().OfType<AccountList>().Single(v => v.IsEffectivelyVisible);
                    var uid = list.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "UID 1234567890");
                    Check(uid.TextLayout.TextLines.Count == 1 && !uid.TextLayout.TextLines[0].HasCollapsed &&
                        uid.TextLayout.Width <= uid.Bounds.Width + 1, $"{width}px short account name leaves room for full UID");
                }
                if (i == 4)
                {
                    var delay = root.GetVisualDescendants().OfType<NumericUpDown>().Single(n => n.Name == "DragDelay");
                    var editor = delay.GetVisualDescendants().OfType<TextBox>().Single();
                    var scroll = editor.GetVisualDescendants().OfType<ScrollViewer>().Single();
                    Check(editor.Text == $"{0.5m:0.000}" && scroll.Viewport.Width > 0 && scroll.Extent.Width <= scroll.Viewport.Width,
                        $"{width}px drag delay fits all three decimals without horizontal scrolling");
                }
            }
            if (width == 360)
            {
                Check(vm.Compact, "narrow layout active");
                vm.Page = 0; vm.AddTaskCommand.Execute(null); Dispatcher.UIThread.RunJobs();
                Check(root.GetVisualDescendants().OfType<TextBox>().Any(v => v.Name == "TaskName" && v.IsEffectivelyVisible && v.Bounds.Width > 160), "mobile task editor opens");
                vm.BackCommand.Execute(null); Check(!vm.Editing, "back to queue");
            }
        }
        CheckShortQueue(window, root, vm);
        Check(vm.Flush() && vm.Current.Tasks.Count == 3 && vm.Current.Tasks.All(t => t.Spec.Options.MaxHires == 3), "switching widths and tabs retains drafts");
        CheckTouchDrag(window, root, vm, folder);
        CheckWhitelistView(window, Path.Combine(Path.GetDirectoryName(folder)!, "whitelist"));
        CheckBackgroundCaptcha(window, Path.Combine(folder, "challenge"));
        window.Close();
    }
}
