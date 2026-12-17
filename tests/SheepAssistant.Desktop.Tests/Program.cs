using System.IO;
using System.Net;
using System.Reflection;
using System.Windows.Threading;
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
            var configPath = Path.Combine(dir,"profiles.json");
            Directory.CreateDirectory(dir);
            File.WriteAllText(configPath, """
                [{"Tasks":[{"Kind":2},{"Kind":0,"Enabled":false,"Options":{"Budget":345,"MaxWolves":7}},
                            {"Kind":1},{"Kind":0}]}]
                """);
            var migrated = store.Load().Single();
            var tasksAfter = migrated.Tasks;
            Check(tasksAfter.Select(t => (int)t.Kind).SequenceEqual([2,1,2,1,1,2]) &&
                  tasksAfter.Select(t => t.Enabled).SequenceEqual([true,false,false,true,true,true]), "expand legacy tasks in place");
            Check(tasksAfter[1].Options.Budget == 345 && tasksAfter[2].Options.MaxWolves == 7 &&
                !ReferenceEquals(tasksAfter[1].Options,tasksAfter[2].Options) && tasksAfter.Select(t => t.Id).Distinct().Count() == 6,
                "independent settings and ids after migration");
            store.Save([migrated]);
            Check(store.Load().Single().Tasks.SequenceEqual(tasksAfter), "migration preserves ids on reload and does not expand twice");
            var profile = new AccountProfile { Name = "测试", Username = "test", ExpectedUid = "uid", Tasks = [new() { Kind = TaskKind.Wolves }, new() { Kind = TaskKind.Workers, Enabled = false }] };
            store.Save([profile]); var p = store.Load().Single();
            Check(p.Id == profile.Id && p.Tasks[0].Kind == TaskKind.Wolves && !p.Tasks[1].Enabled, "account and task order persistence");
            store.Remember(profile, "fake-password");
            Check(store.Restore(profile) == "fake-password", "DPAPI roundtrip");
            Check(store.Restore(profile with { Username = "other" }) == null, "credential account binding");
            Check(store.Restore(profile with { Method = LoginMethod.Email }) == null, "credential method binding");
            Check(store.Restore(profile with { ExpectedUid = "other" }) == null, "credential role binding");
            var legacyEmail = System.Text.Json.JsonSerializer.Deserialize<AccountProfile>("""{"Username":"test@example.invalid"}""")!;
            Check(legacyEmail.Method == LoginMethod.Email, "legacy email login");
            store.Save([legacyEmail with { Method = LoginMethod.Username, AlternateLogin = "alternate@example.invalid" }]);
            var explicitName = store.Load().Single();
            Check(explicitName.Method == LoginMethod.Username && explicitName.LoginFor(LoginMethod.Email) == "alternate@example.invalid", "explicit username with @");
            store.Save([profile]);
            var cookies = new CookieContainer();
            cookies.Add(new Cookie("forum","mock-forum","/",BrowserCookies.Forum.Host){ Secure = true, HttpOnly = true });
            cookies.Add(new Cookie("game","mock-game","/",GatewayConfig.Game.Host){ Secure = true, Expires = DateTime.UtcNow.AddDays(1) });
            cookies.Add(new Cookie("outside","irrelevant","/","example.invalid"));
            var until = DateTimeOffset.UtcNow.AddDays(1);
            store.SaveSession(profile,cookies,until);
            var reopened = new ProfileStore(dir);
            var jar = reopened.RestoreSession(p, out var restoredUntil);
            Check(jar != null && restoredUntil == until && jar.Count == 2 &&
                jar.GetCookies(BrowserCookies.Forum)["forum"] is { Secure:true, HttpOnly:true, Value:"mock-forum" } &&
                jar.GetCookies(GatewayConfig.Game)["game"]?.Value == "mock-game" &&
                jar.GetCookies(GatewayConfig.Game)["forum"] == null, "reopen scoped session and preserve flags");
            Check(store.RestoreSession(p with { ExpectedUid = "wrong" },out _) == null &&
                store.RestoreSession(p with { Method = LoginMethod.Email },out _) == null &&
                store.RestoreSession(p with { Username = "wrong" },out _) == null, "session binding");
            store.SaveSession(p,cookies,DateTimeOffset.UtcNow.AddMinutes(-1));
            Check(store.RestoreSession(p,out _) == null,"expired session");
            store.SaveSession(p,cookies,until);
            store.ForgetSession(p.Id);
            Check(!store.HasSession(p) && store.Restore(p) == "fake-password","logout preserves only password");
            store.SaveSession(p,cookies,until);
            store.Forget(profile.Id); Check(store.Restore(profile) == null, "forget credential");
            Check(Directory.GetFiles(dir,"*.session.bin").Length == 0,"forget also removes session");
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
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ThemesDictionary());
            app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ControlsDictionary());
            foreach (var kind in Enum.GetValues<TaskKind>())
            {
                var panel = new TaskEditor(new TaskSpec { Kind = kind });
                var selector = (ComboBox)panel.FindName("Kind");
                Check(selector.Items.Count == Enum.GetValues<TaskKind>().Length && Equals(selector.SelectedValue,kind), "task kind selection independent of enum ordinal");
                Check((((StackPanel)panel.FindName("Visits")).Visibility == Visibility.Visible) == (kind == TaskKind.VisitRewards), "visit instructions");
                Check((((Grid)panel.FindName("Workers")).Visibility == Visibility.Visible) == (kind == TaskKind.Workers) &&
                      (((StackPanel)panel.FindName("Wolves")).Visibility == Visibility.Visible) == (kind == TaskKind.Wolves), "task settings visibility");
                Check((((Grid)panel.FindName("MineSettings")).Visibility == Visibility.Visible) == (kind == TaskKind.MineHelp),
                    "mine settings visibility");
                if (kind == TaskKind.MineHelp) continue;
                if (kind == TaskKind.VisitRewards)
                {
                    ((TextBox)panel.FindName("MaxWolves")).Text = "-1";
                    Check(panel.TryRead(out var visit) && visit.Kind == kind && visit.Options.MaxWolves == 60,"visit task ignores hidden inputs");
                    var values = new TaskValueConverter();
                    foreach (var column in new[] { "MaxWolves", "Strategy", "MaxHires", "Budget", "MinPower", "Reserve" })
                        Check(Equals(values.Convert(visit,typeof(string),column,System.Globalization.CultureInfo.InvariantCulture),"—"),"hide unrelated visit settings");
                    continue;
                }
                var amount = (TextBox)panel.FindName(kind == TaskKind.Workers ? "Budget" : "MaxWolves");
                amount.Text = "-1";
                Check(!panel.TryRead(out _), "invalid task amount");
                amount.Text = "71";
                Check(panel.TryRead(out var edit) && (kind == TaskKind.Workers ? edit.Options.Budget : edit.Options.MaxWolves) == 71, "task changes");
            }
            var browserFolder = store.BrowserFolder(profile.Id);
            Directory.CreateDirectory(browserFolder); File.WriteAllText(Path.Combine(browserFolder,"fake"),"not a credential");
            Check(browserFolder != store.BrowserFolder(Guid.NewGuid()),"isolated browser storage");
            store.ClearBrowser(profile.Id); Check(!Directory.Exists(browserFolder),"browser profile cleanup");
            var wrong = new AccountProfile { Name = "错配", Username = "other", ExpectedUid = "other" };
            var expired = new AccountProfile { Name = "过期", Username = "expired", ExpectedUid = "expired" };
            store.Save([profile,wrong,expired]);
            foreach (var account in new[] {profile, wrong, expired})
            {
                store.Remember(account,"mockpass");
                store.SaveSession(account,cookies,account == expired ? DateTimeOffset.UtcNow.AddHours(-1) : until);
            }
            var opened = new List<DemoSession>();
            store.SaveSchedule(new DailySchedule());
            store.SaveOverview(["Budget","MaxWolves"]);
            var main = new MainWindow(new ProfileStore(dir),(saved,_) => {
                Check(saved.GetCookies(BrowserCookies.Forum)["forum"]?.Value == "mock-forum","use stored cookie");
                var game = new DemoSession(profile.ExpectedUid);
                opened.Add(game);
                return Task.FromResult<IGameSession>(game);
            });
            main.WindowStartupLocation = WindowStartupLocation.Manual;
            main.ShowInTaskbar = false;
            main.ShowActivated = false;
            main.Left = main.Top = -5000;
            main.Show();
            main.UpdateLayout();
            app.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
            Check(((MainViewModel)main.DataContext).ReadyAccounts.SetEquals([profile.Id]) &&
                opened.Count == 2 && opened.All(game => game.Calls.SequenceEqual(["user.get"])), "startup only verifies UID and refuses mismatches");
            Check(!store.HasSession(wrong) && !store.HasSession(expired) &&
                store.RestoreSession(profile,out var afterStartup) != null && afterStartup == until,"startup removes expired and mismatched sessions without extending expiry");
            Check(main.DataContext is MainViewModel && main.Content != null, "Fluent main window XAML and view model constructed");
            CheckWorkspaceDialog(main);
            CheckMinePicker(main, store, profile.Id);
            var username = (TextBox)main.FindName("Username");
            var byEmail = (RadioButton)main.FindName("ByEmail");
            var byUsername = (RadioButton)main.FindName("ByUsername");
            Check(byUsername.IsChecked == true && username.IsReadOnly && username.Text == "test","bound username");
            byEmail.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent,byEmail));
            Check(byEmail.IsChecked == true && !username.IsReadOnly && username.Text == "","switch to new email");
            Check(((PasswordBox)main.FindName("Password")).Password.Length == 0,"no password reuse on unverified email");
            username.Text = "new@example.invalid";
            byUsername.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent,byUsername));
            Check(byUsername.IsChecked == true && username.Text == "test" && username.IsReadOnly,"return to bound username");
            var tasks = (DataGrid)main.FindName("Tasks");
            Check(tasks.Columns.Count == 8 && tasks.Columns[0] is DataGridTemplateColumn, "single-click task toggles");
            Check(tasks.Columns.Count(c => c.Visibility == Visibility.Visible) == 2, "compact queue by default");
            ClickButton(main, "ShowOverview");
            var options = ((Button)main.FindName("OverviewButton")).ContextMenu.Items.OfType<MenuItem>().ToList();
            Check(tasks.Columns.Where(c => c.Visibility == Visibility.Visible).Select(c => c.Header.ToString())
                .SequenceEqual(["启用","任务","预算","最大敲狼"]), "restore selected overview columns");
            var budget = options.Single(x => Equals(x.Tag,"Budget"));
            budget.IsChecked = false;
            budget.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent,budget));
            Check(store.LoadOverview()!.SequenceEqual(["MaxWolves"]) && tasks.Columns[3].Visibility == Visibility.Collapsed, "hide a column and persist");
            options.Last().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent,options.Last()));
            Check(tasks.Columns.All(c => c.Visibility == Visibility.Visible) && store.LoadOverview()!.Length == 6, "restore all overview columns");
            var accounts = (ListBox)main.FindName("Accounts");
            var bound = (AccountProfile)accounts.SelectedItem;
            bound.ExpectedUid = "changed-by-login";
            accounts.SelectedIndex = 1;
            Check(accounts.SelectedIndex == 1 && username.Text == "other" && accounts.SelectedItems.Count == 1, "switch account after login");
            bound.ExpectedUid = profile.ExpectedUid;
            accounts.SelectedIndex = 0;
            Check(accounts.SelectedIndex == 0 && username.Text == "test", "return to logged in account");
            main.UpdateLayout();
            var firstTask = (TaskSpec)tasks.Items[0];
            main.OpenEditor(firstTask,"MaxWolves");
            var pane = (ContentControl)main.FindName("TaskSettings");
            var editor = (TaskEditor)pane.Content;
            Check(pane.IsVisible && editor.Original == firstTask && tasks.Columns.Count(c => c.Visibility == Visibility.Visible) == 2,
                "overview opens settings alongside the compact queue");
            ((TextBox)editor.FindName("MaxWolves")).Text = "-1";
            tasks.SelectedIndex = 1;
            Check(tasks.SelectedIndex == 0 && ReferenceEquals(pane.Content,editor), "invalid value blocks selection change");
            ((TextBox)editor.FindName("MaxWolves")).Text = "37";
            ((Button)editor.FindName("Save")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(firstTask.Options.MaxWolves == 37 && store.Load().First().Tasks[0].Options.MaxWolves == 37,"save task settings");
            main.OpenEditor(firstTask,null);
            editor = (TaskEditor)pane.Content;
            ((TextBox)editor.FindName("MaxWolves")).Text = "99";
            ((Button)editor.FindName("Cancel")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(firstTask.Options.MaxWolves == 37, "cancel task settings");
            tasks.SelectedIndex = 1;
            main.UpdateLayout();
            main.Width = main.MinWidth;
            main.Height = main.MinHeight;
            main.UpdateLayout();
            app.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
            var budgetBox = (TextBox)((TaskEditor)pane.Content).FindName("Budget");
            Check(budgetBox.IsVisible && budgetBox.ActualWidth > 100 && ((Button)main.FindName("AddTaskButton")).IsVisible,
                "compact window keeps settings and task controls available");
            main.Width = 1320;
            main.Height = 840;
            tasks.SelectedIndex = 0;
            main.UpdateLayout();
            var moving = (DataGridRow)tasks.ItemContainerGenerator.ContainerFromIndex(0);
            var next = (DataGridRow)tasks.ItemContainerGenerator.ContainerFromIndex(1);
            Check(main.TaskReorder.Begin(0,15),"start task drag");
            main.TaskReorder.Update(next.TranslatePoint(new Point(0,16),tasks).Y);
            Check(moving.RenderTransform is System.Windows.Media.TranslateTransform { Y: > 25 } &&
                next.RenderTransform.HasAnimatedProperties && ReferenceEquals(tasks.Items[0],firstTask),"live preview without changing order");
            main.TaskReorder.Finish(false);
            Check(ReferenceEquals(tasks.Items[0],firstTask) && !next.RenderTransform.HasAnimatedProperties, "cancel drag restores offsets");
            Check(main.TaskReorder.Begin(0,15),"restart task drag");
            main.TaskReorder.Update(next.TranslatePoint(new Point(0,16),tasks).Y);
            main.TaskReorder.Finish(true);
            Check(ReferenceEquals(tasks.Items[1],firstTask) && store.Load()[0].Tasks[1].Id == firstTask.Id,"drop saves task order");
            Check(main.AccountReorder.Begin(0,15),"start account drag");
            main.AccountReorder.Update(80);
            main.AccountReorder.Finish(true);
            Check(ReferenceEquals(accounts.Items[1],bound) && store.Load()[1].Id == bound.Id,"drop saves account order");
            var display = new TaskValueConverter();
            Check(Equals(display.Convert(profile.Tasks[0],typeof(string),"Budget",System.Globalization.CultureInfo.InvariantCulture),"—") &&
                  Equals(display.Convert(profile.Tasks[1],typeof(string),"MaxWolves",System.Globalization.CultureInfo.InvariantCulture),"—"),
                  "irrelevant parameters are hidden without modifying the task");
            var logs = (ListBox)main.FindName("Logs");
            Check(logs.SelectionMode == SelectionMode.Extended && logs.ContextMenu?.Items.Count == 3, "log selection and copy menu");
            Check(store.PasswordLoginFolder(profile.Id) != store.BrowserFolder(profile.Id) &&
                store.PasswordLoginFolder(profile.Id) != store.PasswordLoginFolder(Guid.NewGuid()), "private password login isolation");
            var progress = (ProgressBar?)main.FindName("Progress");
            Check(progress != null, "main progress bar is named for binding regression checks");
            Check(BindingOperations.GetBinding(progress!, RangeBase.ValueProperty)?.Mode == BindingMode.OneWay,
                "read-only Completed progress binding must be one-way");
            Check(BindingOperations.GetBinding(progress!, RangeBase.MaximumProperty)?.Mode == BindingMode.OneWay,
                "read-only Total progress binding must be one-way");
            CheckRunningAccounts(main,bound,((MainViewModel)main.DataContext).Profiles.Single(p => p.Id == wrong.Id));
            Check(!app.Windows.Cast<Window>().Contains(main),"running window closed without another click");
            var idleStore = new ProfileStore(Path.Combine(dir,"idle"));
            idleStore.SaveAutoCheck(false);
            idleStore.Save([new AccountProfile { Name = "拜访测试", Tasks = [] }]);
            var idle = new MainWindow(idleStore) { WindowStartupLocation = WindowStartupLocation.Manual,
                ShowActivated = false, ShowInTaskbar = false, Left = -5000, Top = -5000 };
            idle.Show();
            CheckVisitQueue(idle,idleStore);
            CheckTaskActions(idle,idleStore);
            idle.Close();
            Check(!app.Windows.Cast<Window>().Contains(idle) && idleStore.Load().Count == 1,"idle close saves and exits instead of hiding");
            app.Shutdown();
            Console.WriteLine("All Windows desktop storage and dialog checks passed.");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
    static void ClickButton(FrameworkElement view, string name) =>
        ((Button)view.FindName(name)).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    static void ClickItem(MenuItem item) => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent,item));
    static void CheckWorkspaceDialog(MainWindow owner)
    {
        foreach (var accept in new[] { false, true })
        {
            var interaction = owner.Dispatcher.InvokeAsync(() =>
            {
                var dialog = owner.OwnedWindows.OfType<WorkspaceDialog>().Single(window => window.IsVisible);
                try
                {
                    Check(dialog.Background.ToString() == owner.Background.ToString() &&
                          Equals(dialog.FontFamily, owner.FontFamily), "dialog shares workspace background and font");
                    var body = (StackPanel)((Border)dialog.FindName("Card")).Child;
                    var actions = ((StackPanel)body.Children[1]).Children.OfType<Button>().ToArray();
                    Check(actions[0].IsCancel && actions[1].IsDefault, "confirmation has cancel and default actions");
                    if (accept)
                        actions[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent, actions[1]));
                }
                finally
                {
                    if (dialog.IsVisible) dialog.Close();
                }
            }, DispatcherPriority.ApplicationIdle);
            var result = WorkspaceDialog.ShowMessage(owner, "确认联网执行", "确认继续？", confirm: true, warning: true);
            interaction.Task.GetAwaiter().GetResult();
            Check(result == accept, "only explicit confirmation accepts the dialog");
        }
    }
    static void CheckMinePicker(MainWindow window, ProfileStore store, Guid owner)
    {
        var addTask = ((Button)window.FindName("AddTaskButton")).ContextMenu.Items.OfType<MenuItem>()
            .Single(item => item.Tag is TaskKind.MineHelp);
        ClickItem(addTask);
        var editor = (TaskEditor)((ContentControl)window.FindName("TaskSettings")).Content;
        var whitelist = (TextBox)editor.FindName("MineFriendUids");
        whitelist.Text = "a，a";
        ((ComboBox)editor.FindName("MineMode")).SelectedIndex = 1;
        var picker = (Button)editor.FindName("PickMineFriends");
        Check(picker.IsEnabled, "picker uses the current logged-in account");
        var interaction = window.Dispatcher.InvokeAsync(() =>
        {
            var dialog = window.OwnedWindows.OfType<WorkspaceDialog>().Single(item => item.IsVisible);
            try
            {
                var content = (DockPanel)((Border)dialog.FindName("Card")).Child;
                content.Children.OfType<TextBox>().Single().Text = "好友 B";
                var list = content.Children.OfType<ListBox>().Single();
                Check(list.Items.Count == 1, "picker searches the current account's friend names");
                list.SelectedIndex = 0;
                var add = content.Children.OfType<StackPanel>().Single().Children.OfType<Button>().Single(button => button.IsDefault);
                add.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, add));
            }
            finally
            {
                if (dialog.IsVisible) dialog.Close();
            }
        }, DispatcherPriority.ApplicationIdle);
        ClickButton(editor, "PickMineFriends");
        Check(interaction.Task.IsCompleted, "friend picker opened for the verified session");
        interaction.Task.GetAwaiter().GetResult();
        ClickButton(editor, "Save");
        var saved = store.Load().Single(profile => profile.Id == owner).Tasks.Single(task => task.Kind == TaskKind.MineHelp);
        Check(saved.Options.MineWhitelistOnly && saved.Options.MineFriendUids == "a\nb", "picker adds stable UIDs and saves deduplicated order and mode");
        var tasks = (DataGrid)window.FindName("Tasks");
        ClickItem(tasks.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "删除")));
    }

    static void CheckVisitQueue(MainWindow window, ProfileStore store)
    {
        window.UpdateLayout();
        var types = ((Button)window.FindName("AddTaskButton")).ContextMenu.Items.Cast<MenuItem>();
        var add = types.Single(item => item.Tag is TaskKind.VisitRewards);
        Check(Equals(add.Header,"访问好友奖励"),"visit reward is selectable");
        ClickItem(add);
        ClickItem(add);
        var save = (Button)window.FindName("SaveButton");
        save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent,save));
        var saved = store.Load().Single();
        Check(saved.Tasks.Count == 2 && saved.Tasks.All(t => t.Enabled && t.Kind == TaskKind.VisitRewards),
            "visit queue persists independently of the old tasks");
        var demo = (Button)window.FindName("DemoButton");
        window.Dispatcher.InvokeAsync(() => demo.Command.Execute(null));
        window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => {}));
        var vm = (MainViewModel)window.DataContext;
        Check(!vm.IsBusy && vm.Completed == 2 && vm.Total == 2,"demo completed both visit tasks");
        var lines = ((ListBox)window.FindName("Logs")).Items.Cast<LogEntry>().Where(entry => entry.AccountId == saved.Id)
            .Select(entry => entry.Text).ToList();
        Check(lines.Any(s => s.Contains("本次确认领取 4 份")) && lines.Any(s => s.Contains("本次确认领取 0 份")),
            "second visit task cannot claim the same friends twice");
        var file = Directory.GetFiles(store.HistoryFolder,"*.json").Single();
        var history = System.Text.Json.JsonSerializer.Deserialize<RunHistory>(File.ReadAllBytes(file))!;
        Check(history.Mode == "离线模拟" && history.Outcome == "成功" && lines.All(history.Lines.Contains),
            "history includes the confirmed visit counts");
    }
    static void CheckTaskActions(MainWindow window, ProfileStore store)
    {
        var vm = (MainViewModel)window.DataContext;
        var account = vm.Profiles.Single();
        var tasks = (DataGrid)window.FindName("Tasks");
        var pane = (ContentControl)window.FindName("TaskSettings");
        MenuItem Action(string name) => tasks.ContextMenu.Items.OfType<MenuItem>().Single(x => Equals(x.Header,name));
        void RunDemo(string name)
        {
            var item = Action(name).Items.Cast<MenuItem>().Single(x => x.Tag is "Demo");
            window.Dispatcher.InvokeAsync(() => ClickItem(item));
            window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => {}));
        }
        var types = ((Button)window.FindName("AddTaskButton")).ContextMenu.Items.Cast<MenuItem>();
        ClickItem(types.Single(item => item.Tag is TaskKind.Workers));
        var editor = (TaskEditor)pane.Content;
        ((TextBox)editor.FindName("Budget")).Text = "3200";
        ClickItem(Action("复制"));
        Check(tasks.SelectedIndex == 3 && account.Tasks[2].Id != account.Tasks[3].Id &&
            !ReferenceEquals(account.Tasks[2].Options,account.Tasks[3].Options) && account.Tasks[3].Options.Budget == 3200,
            "copy after original has independent settings");
        ClickItem(Action("重命名"));
        editor = (TaskEditor)pane.Content;
        ((TextBox)editor.FindName("TaskName")).Text = "第二轮";
        ((TextBox)editor.FindName("Budget")).Text = "1200";
        tasks.SelectedIndex = 0;
        Check(((TaskEditor)pane.Content).Original == account.Tasks[0] && account.Tasks[3].Name == "第二轮" &&
            account.Tasks[2].Options.Budget == 3200 && account.Tasks[3].Options.Budget == 1200,
            "switch task commits edits to the original row");
        ClickButton(window,"ClearTasks");
        Check(store.Load().Single().Tasks is { Count: 4 } uncheckedTasks && uncheckedTasks.All(t => !t.Enabled),
            "clear only unchecks the queue");
        ClickButton(window,"SelectAllTasks");
        Check(store.Load().Single().Tasks.All(t => t.Enabled), "select all persisted");
        tasks.SelectedIndex = 3;
        ClickItem(Action("上移"));
        Check(tasks.SelectedIndex == 2 && store.Load().Single().Tasks[2].Name == "第二轮","move up persists");
        ClickItem(Action("下移"));
        Check(tasks.SelectedIndex == 3 && store.Load().Single().Tasks[3].Name == "第二轮","move down persists");
        window.UpdateLayout();
        var draft = (TaskEditor)pane.Content;
        ((TextBox)draft.FindName("Budget")).Text = "invalid";
        window.Dispatcher.InvokeAsync(() => window.RunPlan(true,true,store.Load(),true));
        window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => {}));
        Check(!vm.IsBusy && vm.Completed == 4 && ReferenceEquals(draft,pane.Content) &&
            ((TextBox)draft.FindName("Budget")).Text == "invalid", "scheduled run uses disk settings and preserves unfinished form");
        ClickButton(draft,"Cancel");
        account.Enabled = false;
        window.UpdateLayout();
        foreach (int i in new[] { 1, 2 })
        {
            var cell = (ContentPresenter)tasks.Columns[0].GetCellContent(account.Tasks[i]);
            var check = (CheckBox)cell.ContentTemplate.FindName("EnabledCheck",cell);
            check.IsChecked = false;
            check.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        }
        Check(((TextBlock)window.FindName("TaskCount")).Text == "2 / 4" &&
            store.Load().Single().Tasks.Select(t => t.Enabled).SequenceEqual([true,false,false,true]), "row toggles persist and update count");
        tasks.SelectedIndex = 1;
        RunDemo("单次运行");
        Check(!vm.IsBusy && vm.Total == 1 && vm.Completed == 1 && vm.AccountProgress[account.Id].TaskId == account.Tasks[1].Id,
            "single run includes the clicked task even if unchecked");
        RunDemo("从此处运行");
        var saved = store.Load().Single();
        Check(!vm.IsBusy && vm.Total == 2 && vm.Completed == 2 && vm.AccountProgress[account.Id].TaskId == account.Tasks[3].Id &&
            vm.Logs.Any(l => l.Text.Contains("开始任务：第二轮（抓苦工）")),"from here skips earlier and unchecked subsequent tasks");
        Check(!saved.Enabled && saved.Tasks.Select(t => t.Enabled).SequenceEqual([true,false,false,true]),"partial runs leave checks unchanged");
        ClickItem(Action("删除"));
        Check(store.Load().Single().Tasks.Count == 3 && tasks.SelectedIndex == 2,"delete selects adjacent task");
    }
    sealed class PausedSession(string uid) : IGameSession
    {
        readonly DemoSession game = new(uid);
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<Reply> CallAsync(string method, Dictionary<string,object?>? args, CancellationToken stop)
        {
            if (method == "user.get_friends")
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(stop);
            }
            return await game.CallAsync(method,args,stop);
        }
        public void Dispose() => game.Dispose();
    }
    static void CheckRunningAccounts(MainWindow main,AccountProfile first,AccountProfile second)
    {
        var sessions = (AccountSessions)typeof(MainWindow).GetField("sessions",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(main)!;
        var one = new PausedSession(first.ExpectedUid);
        var two = new PausedSession(second.ExpectedUid);
        sessions.Attach(first,one,first.ExpectedUid);
        sessions.Attach(second,two,second.ExpectedUid);
        var model = (MainViewModel)main.DataContext;
        var accounts = (ListBox)main.FindName("Accounts");
        var tasks = (DataGrid)main.FindName("Tasks");
        var logs = (ListBox)main.FindName("Logs");
        var all = (CheckBox)main.FindName("AllAccountLogs");
        bool Visible(AccountProfile p) => logs.Items.Cast<LogEntry>().Any(x => x.AccountId == p.Id && x.Text.Contains($"[{p.Name}] 开始任务"));
        var frame = new DispatcherFrame();
        var check = main.Dispatcher.InvokeAsync(async () =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            accounts.SelectedItem = first;
            var run = main.RunPlan(true,false,[first,second],false);
            try
            {
                await Task.WhenAll(one.Entered.Task,two.Entered.Task).WaitAsync(timeout.Token);
                Check(model.RunningQueue && accounts.IsEnabled && !((FrameworkElement)main.FindName("Editor")).IsEnabled &&
                    !main.AccountReorder.Begin(0,15),"only browse while running");
                Check(model.Total == 1 && Visible(first) && !Visible(second),"first account scope");
                accounts.SelectedItem = second;
                Check(model.Total == 2 && model.Completed == 0 && model.Current.Contains(second.Name),"switch live progress " + model.Current);
                Check(ReferenceEquals(tasks.SelectedItem,second.Tasks[0]),"switch live task");
                Check(Visible(second) && !Visible(first),"switch live logs");
                all.IsChecked = true;
                all.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent,all));
                Check(Visible(first) && Visible(second),"combined account logs");
                all.IsChecked = false;
                all.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent,all));
                accounts.SelectedItem = first;
                two.Release.SetResult();
                while (model.AccountProgress[second.Id].Completed != 2) await Task.Delay(10,timeout.Token);
                Check(!run.IsCompleted && model.Completed == 0 && model.Total == 1 && !Visible(second),"other account can finish independently");
                accounts.SelectedItem = second;
                Check(model.Completed == 2 && model.Current.Contains("已完成") && Visible(second),"inspect finished account while running");
            }
            finally
            {
                one.Release.TrySetResult();
                two.Release.TrySetResult();
                await run.WaitAsync(timeout.Token);
            }
            Check(!model.IsBusy && model.Completed == 2 && model.Total == 2,"retain selected account progress");
            var left = new PausedSession(first.ExpectedUid);
            var right = new PausedSession(second.ExpectedUid);
            sessions.Attach(first,left,first.ExpectedUid);
            sessions.Attach(second,right,second.ExpectedUid);
            var preview = main.RunPlan(false,false,[first,second],false);
            await Task.WhenAll(left.Entered.Task,right.Entered.Task).WaitAsync(timeout.Token);
            Check(model.StopCommand.CanExecute(null) && Equals(((Button)main.FindName("StopButton")).Content,"全部停止"),
                "global stop is available while both accounts are running");
            model.StopCommand.Execute(null);
            await preview.WaitAsync(timeout.Token);
            Check(!model.IsBusy && model.AccountProgress.Count == 2 &&
                model.AccountProgress.Values.All(p => p.Phase == QueuePhase.Stopped),"stop cancels both accounts");
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            main.Closed += (_,_) => closed.TrySetResult();
            var running = main.RunPlan(false,false,[first,second],false);
            while (model.AccountProgress.Values.Count(p => p.Phase == QueuePhase.RunningTask) < 2)
                await Task.Delay(10,timeout.Token);
            main.Close();
            await Task.WhenAll(closed.Task,running).WaitAsync(timeout.Token);
            Check(model.AccountProgress.Values.All(p => p.Phase == QueuePhase.Stopped) &&
                !sessions.IsReady(first.Id,first.ExpectedUid) && !sessions.IsReady(second.Id,second.ExpectedUid),
                "one close cancels both accounts and releases sessions before exiting");
        }).Task.Unwrap();
        _ = check.ContinueWith(_ => main.Dispatcher.BeginInvoke(new Action(() => frame.Continue = false)),TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        check.GetAwaiter().GetResult();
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
