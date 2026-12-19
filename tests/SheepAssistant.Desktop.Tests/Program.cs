using System.IO;
using System.Net;
using System.Reflection;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
                [{"Tasks":[{"Kind":2,"Options":{"SkipFriendMap":true}},{"Kind":0,"Enabled":false,"Options":{"Budget":345,"MaxWolves":7,"Strategy":2}},
                            {"Kind":1,"Options":{"Strategy":3,"SkipFriendMap":false}},{"Kind":0,"Options":{"Strategy":1}},
                            {"Kind":1,"Options":{"Price":0,"Order":2,"Budget":678}},{"Kind":1,"Options":{"Price":1}},{"Kind":1,"Options":{"Price":2}}]}]
                """);
            var migrated = store.Load().Single();
            var tasksAfter = migrated.Tasks;
            Check(tasksAfter.Select(t => (int)t.Kind).SequenceEqual([2,1,2,1,1,2,1,1,1]) &&
                  tasksAfter.Select(t => t.Enabled).SequenceEqual([true,false,false,true,true,true,true,true,true]), "expand legacy tasks in place");
            Check(tasksAfter[1].Options.Budget == 345 && tasksAfter[2].Options.MaxWolves == 7 &&
                !ReferenceEquals(tasksAfter[1].Options,tasksAfter[2].Options) && tasksAfter.Select(t => t.Id).Distinct().Count() == tasksAfter.Count,
                "independent settings and ids after migration");
            Check(tasksAfter[1].Options is { Order: HireOrder.LowLevel, Price: HirePrice.AllowFull, FillToTarget: false } &&
                tasksAfter[3].Options is { Order: HireOrder.HighLevel, Price: HirePrice.Discounted } &&
                tasksAfter[4].Options is { Order: HireOrder.HighLevel, Price: HirePrice.AllowFull }, "legacy strategy migration");
            Check(tasksAfter[6].Options is { Price: HirePrice.Discounted, Order: HireOrder.HighPower, Budget: 678 } &&
                tasksAfter[7].Options.Price == HirePrice.Discounted && tasksAfter[8].Options.Price == HirePrice.AllowFull,
                "migrate only the removed one-tenth price option");
            store.Save([migrated]);
            var savedConfig = File.ReadAllText(configPath);
            Check(!savedConfig.Contains("\"Strategy\"") && !savedConfig.Contains("\"SkipFriendMap\"") && !savedConfig.Contains("\"Price\": 0"),
                "obsolete options are omitted on save");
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
                Check((((StackPanel)panel.FindName("ExcavationSettings")).Visibility == Visibility.Visible) == (kind == TaskKind.MineExcavation),
                    "excavation settings visibility");
                Check(panel.FindName("SkipFriendMap") == null, "map skipping is built in");
                if (kind == TaskKind.Workers)
                {
                    var price = (ComboBox)panel.FindName("Price");
                    Check(price.Items.Cast<ComboBoxItem>().Select(item => item.Content).SequenceEqual(["仅折扣", "接受全价"]) &&
                        Equals(price.SelectedValue, HirePrice.Discounted), "only the two supported price options, discounted by default");
                }
                if (kind == TaskKind.MineHelp) continue;
                if (kind == TaskKind.MineExcavation)
                {
                    var duration = (ComboBox)panel.FindName("MineDuration");
                    var restart = (CheckBox)panel.FindName("RestartActiveMine");
                    Check(restart.IsChecked == false && Equals(duration.SelectedValue, 4), "mine defaults to retaining the active excavation");
                    duration.SelectedValue = 12;
                    foreach (var enable in new[] { false, true })
                    {
                        var interaction = panel.Dispatcher.InvokeAsync(() =>
                        {
                            var warning = Application.Current.Windows.OfType<WorkspaceDialog>().Single(w => w.IsVisible);
                            try
                            {
                                Check(warning.Title == "启用取消并重开" && panel.TryRead(out var pending) && !pending.Options.RestartActiveMine,
                                    "mine restart is not saved before enabling");
                                if (enable)
                                {
                                    var body = (StackPanel)((Border)warning.FindName("Card")).Child;
                                    var button = ((StackPanel)body.Children[1]).Children.OfType<Button>().Single(b => Equals(b.Content, "启用"));
                                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
                                }
                            }
                            finally
                            {
                                if (warning.IsVisible) warning.Close();
                            }
                        }, DispatcherPriority.ApplicationIdle);
                        restart.IsChecked = true;
                        restart.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent, restart));
                        interaction.Task.GetAwaiter().GetResult();
                        Check(restart.IsChecked == enable, "mine restart requires confirmation when checked");
                    }
                    Check(panel.IsDirty && panel.TryRead(out var mine) && mine.Options is { MineHours: 12, RestartActiveMine: true } &&
                        ((TextBlock)panel.FindName("Hint")).Text.Contains("放弃本轮进度和奖励"), "mine settings and destructive action reminder");
                    continue;
                }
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
                Check(panel.IsDirty && !panel.TryRead(out _), "invalid task amount marks the editor dirty");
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
            Check(main.FindName("SidebarLogo") is Image { Source: BitmapSource { PixelWidth: >= 256, PixelHeight: >= 256 } },
                "sidebar logo uses a high-resolution image source");
            var startupModel = (MainViewModel)main.DataContext;
            Check(startupModel.ReadyAccounts.Count == 0 && opened.Count == 0 && store.HasSession(expired) && store.HasSession(wrong),
                "startup does not contact the forum, verify roles or consume saved sessions");
            ClickButton(main,"LoginButton");
            Check(startupModel.ReadyAccounts.SetEquals([profile.Id]) && opened.Count == 1 && opened[0].Calls.SequenceEqual(["user.get"]) &&
                store.RestoreSession(profile,out var afterLogin) != null && afterLogin == until,
                "manual login restores only the selected account without running tasks or extending expiry");
            var loginAccounts = (ListBox)main.FindName("Accounts");
            loginAccounts.SelectedIndex = 1;
            ClickButton(main,"LoginButton");
            Check(!store.HasSession(wrong) && store.HasSession(expired) && startupModel.ReadyAccounts.SetEquals([profile.Id]) &&
                opened.Count == 2 && opened[1].Calls.SequenceEqual(["user.get"]), "manual resume refuses mismatches and leaves other accounts alone");
            loginAccounts.SelectedIndex = 0;
            Check(main.DataContext is MainViewModel && main.Content != null, "Fluent main window XAML and view model constructed");
            CheckWorkspaceDialog(main);
            CheckFrontline(main, opened[0]);
            CheckMinePicker(main, store, profile.Id);
            var username = (TextBox)main.FindName("Username");
            var byEmail = (RadioButton)main.FindName("ByEmail");
            var byUsername = (RadioButton)main.FindName("ByUsername");
            Check(byUsername.IsChecked == true && !username.IsReadOnly && username.Text == "test","editable saved username");
            byEmail.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent,byEmail));
            Check(byEmail.IsChecked == true && !username.IsReadOnly && username.Text == "","switch to new email");
            Check(((PasswordBox)main.FindName("Password")).Password.Length == 0,"no password reuse on unverified email");
            username.Text = "new@example.invalid";
            byUsername.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent,byUsername));
            Check(byUsername.IsChecked == true && username.Text == "test" && !username.IsReadOnly,"return to editable username");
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
            WaitForAutoSave(main);
            Check(store.Load().First().Tasks[0].Options.MaxWolves == firstTask.Options.MaxWolves &&
                ((TextBlock)main.FindName("SaveState")).Text == "请修正任务参数","incomplete edits preserve saved task");
            tasks.SelectedIndex = 1;
            Check(tasks.SelectedIndex == 0 && ReferenceEquals(pane.Content,editor), "invalid value blocks selection change");
            ((TextBox)editor.FindName("MaxWolves")).Text = "37";
            WaitForAutoSave(main);
            Check(firstTask.Options.MaxWolves == 37 && store.Load().First().Tasks[0].Options.MaxWolves == 37,"autosave task settings");
            main.OpenEditor(firstTask,null);
            editor = (TaskEditor)pane.Content;
            ((TextBox)editor.FindName("MaxWolves")).Text = "99";
            WaitForAutoSave(main);
            Check(store.Load().First().Tasks[0].Options.MaxWolves == 99,"second task edit auto-saved");
            ((Button)editor.FindName("Cancel")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(firstTask.Options.MaxWolves == 37 && store.Load().First().Tasks[0].Options.MaxWolves == 37, "undo auto-saved settings");
            tasks.SelectedIndex = 1;
            main.UpdateLayout();
            main.Width = main.MinWidth;
            main.Height = main.MinHeight;
            main.UpdateLayout();
            app.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
            var workerEditor = (TaskEditor)pane.Content;
            var budgetBox = (TextBox)workerEditor.FindName("Budget");
            Check(budgetBox.Text == "" && ((TextBlock)workerEditor.FindName("Hint")).Text.Contains("自动保存"), "blank worker budget and persistence hint");
            ((ComboBox)workerEditor.FindName("Strategy")).SelectedValue = HireOrder.LowLevel;
            ((ComboBox)workerEditor.FindName("Price")).SelectedValue = HirePrice.Discounted;
            var hireMode = (ComboBox)workerEditor.FindName("HireMode");
            void CheckHireModeLabel(string label)
            {
                main.UpdateLayout();
                var presenter = (ContentPresenter)hireMode.Template.FindName("PART_ContentPresenter", hireMode);
                Check(VisualTreeHelper.GetChild(presenter, 0) is TextBlock text && text.Text == label &&
                    text.ActualWidth <= presenter.ActualWidth, $"compact hire mode displays all of {label}");
            }
            CheckHireModeLabel("每次新增");
            hireMode.SelectedIndex = 1;
            CheckHireModeLabel("补足到");
            WaitForAutoSave(main);
            Check(store.Load()[0].Tasks[1].Options is { Order: HireOrder.LowLevel, Price: HirePrice.Discounted, FillToTarget: true, Budget: null },
                "independent worker settings auto-save without typing");
            budgetBox.Text = "0";
            WaitForAutoSave(main);
            Check(store.Load()[0].Tasks[1].Options.Budget == 0, "explicit zero worker budget is retained");
            budgetBox.Clear();
            WaitForAutoSave(main);
            Check(store.Load()[0].Tasks[1].Options.Budget == null, "clearing a saved budget restores unlimited");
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
            CheckDirectLogin(Path.Combine(dir,"direct-login"), cookies);
            CheckAutomaticLogin(Path.Combine(dir,"auto-login"));
            app.Shutdown();
            Console.WriteLine("All Windows desktop storage and dialog checks passed.");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
    static void WaitForAutoSave(MainWindow window)
    {
        var frame = new DispatcherFrame();
        var timeout = new DispatcherTimer(DispatcherPriority.ApplicationIdle,window.Dispatcher) { Interval = TimeSpan.FromMilliseconds(720) };
        timeout.Tick += (_,_) => { timeout.Stop(); frame.Continue = false; };
        timeout.Start();
        Dispatcher.PushFrame(frame);
    }
    static void CheckAutomaticLogin(string folder)
    {
        var store = new ProfileStore(folder);
        store.SaveAutoCheck(false);
        var a = new AccountProfile { Name = "第一", ExpectedUid = "A", Tasks = [new() { Kind = TaskKind.Wolves }] };
        var b = new AccountProfile { Name = "第二", Tasks = [new() { Enabled = false },new() { Kind = TaskKind.Wolves }] };
        store.Save([a,b]);
        int logins = 0, resumes = 0;
        string? unexpected = null;
        CookieContainer Jar(string id)
        {
            var jar = new CookieContainer();
            jar.Add(new Cookie("forum",id,"/",BrowserCookies.Forum.Host) { Secure = true });
            return jar;
        }
        MainWindow Open()
        {
            var window = new MainWindow(store,(cookies,_) =>
            {
                resumes++;
                var id = cookies.GetCookies(BrowserCookies.Forum)["forum"]!.Value;
                if (id == "expired") throw new ForumSessionExpired("expired");
                return Task.FromResult<IGameSession>(new DemoSession(id));
            },(p,password,scheduled,_) =>
            {
                logins++;
                var id = p.Id == a.Id ? "A" : "B";
                Check(!scheduled && p.Username == "account-" + id && password == "secret-" + id,"automatic login isolation");
                return Task.FromResult(((IGameSession)new DemoSession(unexpected ?? id),Jar(id)));
            }) { WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false, ShowInTaskbar = false,
                Left = -5000, Top = -5000 };
            window.Show();
            window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle,new Action(() => {}));
            return window;
        }
        void Run(MainWindow window, bool demo = false)
        {
            var model = (MainViewModel)window.DataContext;
            var frame = new DispatcherFrame();
            var work = window.Dispatcher.InvokeAsync(() => window.RunPlan(true,demo,model.Profiles,false)).Task.Unwrap();
            _ = work.ContinueWith(_ => window.Dispatcher.BeginInvoke(new Action(() => frame.Continue = false)),TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
            work.GetAwaiter().GetResult();
        }
        var main = Open();
        Check(main.FindName("LoginButton") is Button { IsVisible: true, Content: "登录" } && main.FindName("Captcha") == null &&
            main.FindName("CaptchaImage") == null, "manual login is available but captcha stays in a dialog");
        var refreshCode = main.Dispatcher.InvokeAsync(() =>
        {
            var dialog = main.OwnedWindows.OfType<WorkspaceDialog>().Single();
            try
            {
                var body = (StackPanel)((Border)dialog.FindName("Card")).Child;
                var button = ((StackPanel)body.Children[0]).Children.OfType<Button>().Single();
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent,button));
            }
            finally { if (dialog.IsVisible) dialog.Close(); }
        },DispatcherPriority.ApplicationIdle);
        var sample = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==");
        Check(main.PromptCaptcha(a,sample,default) == null,"refresh without submitting a code");
        refreshCode.Task.GetAwaiter().GetResult();
        var enterCode = main.Dispatcher.InvokeAsync(() =>
        {
            var dialog = main.OwnedWindows.OfType<WorkspaceDialog>().Single();
            try
            {
                var body = (StackPanel)((Border)dialog.FindName("Card")).Child;
                var submit = ((StackPanel)body.Children[^1]).Children.OfType<Button>().Single(button => button.IsDefault);
                Check(!submit.IsEnabled && dialog.Title.Contains(a.Name),"captcha identifies the account and requires input");
                body.Children.OfType<TextBox>().Single().Text = " 1234 ";
                Check(submit.IsEnabled,"captcha prompt accepts typed code");
                submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent,submit));
            }
            finally { if (dialog.IsVisible) dialog.Close(); }
        },DispatcherPriority.ApplicationIdle);
        var code = main.PromptCaptcha(a,sample,default);
        enterCode.Task.GetAwaiter().GetResult();
        Check(code == "1234","in-app captcha returns user input only");
        var accounts = (ListBox)main.FindName("Accounts");
        foreach (var id in new[] { "A","B" })
        {
            accounts.SelectedIndex = id == "A" ? 0 : 1;
            ((TextBox)main.FindName("Username")).Text = "account-" + id;
            ((PasswordBox)main.FindName("Password")).Password = "secret-" + id;
            Check(((CheckBox)main.FindName("Remember")).IsChecked == true,"remember login by default");
            ((TextBox)main.FindName("ProfileName")).Text = "profile-" + id;
            if (id == "B") WaitForAutoSave(main);
        }
        var saved = store.Load();
        Check(saved[0].Name == "profile-A" && saved[1].Name == "profile-B" &&
            store.Restore(saved[0]) == "secret-A" && store.Restore(saved[1]) == "secret-B" &&
            !File.ReadAllText(Path.Combine(folder,"profiles.json")).Contains("secret-"),"save encrypted credentials before game login");
        Run(main,true);
        Check(logins == 0 && resumes == 0,"offline queue never logs in");
        var model = (MainViewModel)main.DataContext;
        ClickButton(main,"LoginButton");
        Check(logins == 1 && resumes == 0 && model.ReadyAccounts.SetEquals([b.Id]) && model.AccountProgress.Count == 0,
            "manual password login identifies the selected account without starting its queue");
        Run(main);
        saved = store.Load();
        Check(logins == 2 && model.ReadyAccounts.Count == 2 && model.AccountProgress.Values.All(x => x.Completed == 1) &&
            saved[1].ExpectedUid == "B" && saved[1].Tasks.SequenceEqual(b.Tasks) && store.Restore(saved[1]) == "secret-B",
            "execute signs into both profiles, preserving disabled tasks and first-login password");
        ((TextBox)main.FindName("ProfileName")).Text = "renamed";
        WaitForAutoSave(main);
        Check(saved.All(store.HasSession), "saving unchanged passwords preserves cookies");
        ((TextBox)main.FindName("ProfileName")).Text = "saved-on-close";
        main.Close();
        Check(store.Load()[1].Name == "saved-on-close","close flushes pending account edits");
        main = Open();
        Check(resumes == 0 && logins == 2 && ((MainViewModel)main.DataContext).ReadyAccounts.Count == 0,
            "restart leaves valid sessions untouched until an explicit action");
        Run(main);
        Check(resumes == 2 && logins == 2 && ((MainViewModel)main.DataContext).ReadyAccounts.Count == 2,
            "restart and execute reuse cookies without password submissions");
        main.Close();
        store.SaveSession(saved[0],Jar("A"),DateTimeOffset.UtcNow.AddDays(-1));
        main = Open();
        Check(resumes == 2 && logins == 2 && store.HasSession(saved[0]),"startup leaves even expired sessions untouched");
        Run(main);
        Check(logins == 3 && ((MainViewModel)main.DataContext).ReadyAccounts.Count == 2,"expired session falls back to saved password");
        main.Close();
        store.SaveSession(saved[0],Jar("expired"));
        main = Open();
        Run(main);
        Check(logins == 4 && store.HasSession(saved[0]),"server logout triggers password login on execute");
        main.Close();
        store.ForgetSession(a.Id);
        unexpected = "B";
        main = Open();
        Run(main);
        model = (MainViewModel)main.DataContext;
        Check(model.AccountProgress[a.Id].Phase == QueuePhase.Failed && model.AccountProgress[b.Id].Completed == 1 &&
            !store.HasSession(a) && store.Load()[0].ExpectedUid == "A","wrong automatic identity never runs another profile's tasks");
        var remember = (CheckBox)main.FindName("Remember");
        remember.IsChecked = false;
        remember.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        ((PasswordBox)main.FindName("Password")).Password = "not-stored";
        WaitForAutoSave(main);
        saved = store.Load();
        Check(!saved[0].RememberLogin && store.Restore(saved[0]) == null && store.Restore(saved[1]) == "secret-B",
            "autosave respects the selected profile's password opt-out");
        unexpected = null;
        ((PasswordBox)main.FindName("Password")).Password = "secret-A";
        Run(main);
        Check(model.AccountProgress[a.Id].Completed == 1 && !store.HasSession(a) && store.Restore(saved[0]) == null,
            "one-time password works during execution without storing a password or cookies");
        main.Close();
    }
    static void CheckDirectLogin(string folder, CookieContainer cookies)
    {
        var store = new ProfileStore(folder);
        store.SaveAutoCheck(false);
        var first = new AccountProfile { Name = "原配置", Username = "one", ExpectedUid = "A",
            Tasks = [new() { Name = "原任务", Options = new() { Budget = 456 } }] };
        var second = new AccountProfile { Name = "另一配置", Username = "two", ExpectedUid = "B", Enabled = false,
            Tasks = [new() { Name = "另一任务", Kind = TaskKind.Wolves, Enabled = false }] };
        var draft = new AccountProfile { Name = "预设任务", Tasks = [new() { Name = "预设" }] };
        store.Save([first,second,draft]);
        store.Remember(first,"one-password");
        var window = new MainWindow(store) { WindowStartupLocation = WindowStartupLocation.Manual,
            ShowActivated = false, ShowInTaskbar = false, Left = -5000, Top = -5000 };
        window.Show();
        var vm = (MainViewModel)window.DataContext;
        var accounts = (ListBox)window.FindName("Accounts");
        var tasks = (DataGrid)window.FindName("Tasks");
        var username = (TextBox)window.FindName("Username");
        AccountProfile Current() => (AccountProfile)accounts.SelectedItem;
        var rewarded = new HashSet<string>();
        void Login(string uid, string? email = null, string? save = null)
        {
            var game = new DemoSession(uid, loginRewardAvailable: uid != "D");
            try
            {
                vm.RunExclusiveAsync(ct => window.CompleteLoginAsync(game,ct,
                    email == null ? null : (LoginMethod.Email,email,save,cookies))).GetAwaiter().GetResult();
            }
            catch { game.Dispose(); throw; }
            string[] expected = uid != "D" && rewarded.Add(uid) ? ["user.get", "user.everyday_gift"] : ["user.get"];
            Check(game.Calls.SequenceEqual(expected) && Current().ExpectedUid == uid &&
                vm.ReadyAccounts.Contains(Current().Id) && ReferenceEquals(tasks.ItemsSource,Current().Tasks),
                "manual login selects verified account and only claims an available daily reward once");
        }
        username.Text = "other";
        Check(((PasswordBox)window.FindName("Password")).Password.Length == 0 && Current().Username == "one",
            "editing username clears autofill without changing original login");
        Login("B","two@example.invalid","two-password");
        Check(accounts.Items.Count == 3 && Current().Id == second.Id && Current().Name == second.Name &&
            !Current().Enabled && Current().AlternateLogin == "two" && username.Text == "two@example.invalid" &&
            store.Restore(first) == "one-password" && store.Restore(Current()) == "two-password" &&
            store.HasSession(Current()) && !store.HasSession(first), "credentials follow verified role only");
        username.Text = "three@example.invalid";
        Check(((PasswordBox)window.FindName("Password")).Password.Length == 0 && store.HasSession(Current()),
            "changing login input clears autofill without erasing previous session");
        Login("C","three@example.invalid");
        var created = Current();
        Check(accounts.Items.Count == 4 && created.Name == "离线角色" && created.Tasks.Count == 2 &&
            created.Tasks.All(t => t.Id != second.Tasks[0].Id) && !store.HasSession(created),
            "new role receives independent defaults");
        Login("A");
        Check(Current().Id == first.Id && username.Text == "one" && vm.ReadyAccounts.Count == 3,
            "browser switch preserves previous sessions and login identifiers");
        accounts.SelectedIndex = 2;
        Login("C");
        Check(Current().Id == created.Id && vm.Profiles[2].ExpectedUid == "", "existing UID takes priority over draft");
        accounts.SelectedIndex = 2;
        Login("D");
        Check(Current().Id == draft.Id && accounts.Items.Count == 4, "first login reuses selected draft");
        bool unidentified = false;
        try { Login(""); } catch (InvalidDataException) { unidentified = true; }
        Check(unidentified && Current().Id == draft.Id && accounts.Items.Count == 4, "missing UID cannot select or create a role");
        using (File.Open(Path.Combine(folder,"profiles.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            bool rejected = false;
            try { Login("E"); } catch (InvalidOperationException) { rejected = true; }
            Check(rejected && accounts.Items.Count == 4 && Current().Id == draft.Id && vm.ReadyAccounts.Count == 4,
                "save failure rolls back provisional profile");
            rejected = false;
            try { Login("B","other@example.invalid","replacement"); } catch (InvalidOperationException) { rejected = true; }
            Check(rejected && Current().Id == draft.Id && vm.Profiles[1].Username == "two@example.invalid" &&
                store.Restore(vm.Profiles[1]) == "two-password", "save failure preserves existing role and credentials");
        }
        window.Close();
        var saved = store.Load();
        Check(saved.Count == 4 && saved[0].Tasks.SequenceEqual(first.Tasks) && saved[1].Tasks.SequenceEqual(second.Tasks) &&
            saved[2].Tasks.SequenceEqual(draft.Tasks) && saved[2].Name == draft.Name &&
            saved[2].ExpectedUid == "D" && saved[3].Id == created.Id && store.Restore(saved[1]) == "two-password",
            "switching and adding roles preserves task IDs, order, settings, and stored credentials on disk");
    }
    static void ClickButton(FrameworkElement view, string name) =>
        ((Button)view.FindName(name)).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    static void ClickItem(MenuItem item) => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent,item));
    static void CheckWorkspaceDialog(MainWindow owner)
    {
        foreach (var (accept, keepDefault) in new[] { (false, false), (true, false), (false, true), (true, true) })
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
                    Check(actions[0].IsCancel && actions[0].IsDefault == keepDefault && actions[1].IsDefault != keepDefault,
                        "confirmation has the expected safe and default actions");
                    if (keepDefault)
                        Check(Equals(actions[0].Content, "返回") && Equals(actions[1].Content, "启用"), "mine action labels");
                    if (accept)
                        actions[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent, actions[1]));
                }
                finally
                {
                    if (dialog.IsVisible) dialog.Close();
                }
            }, DispatcherPriority.ApplicationIdle);
            var result = WorkspaceDialog.ShowMessage(owner, "确认联网执行", "确认继续？", confirm: true, warning: true,
                acceptText: keepDefault ? "启用" : null, keepText: keepDefault ? "返回" : null);
            interaction.Task.GetAwaiter().GetResult();
            Check(result == accept, "only explicit confirmation accepts the dialog");
        }
    }
    static void CheckTowerMap()
    {
        var now = DateTimeOffset.UtcNow;
        var ready = new TowerState("11_6", "shaota", "哨塔", 63, 0, null, 100, 244, 1000, true);
        var state = new FrontlineSnapshot("test", "m4A", "test_m4A", now, 1000, 24, true, "", [],
        [
            ready, ready with { Place = "4_5", Level = 58, Rise = 19, Done = now.AddMinutes(8) },
            ready with { Place = "4_2", Level = 0, Rise = 1, Done = now.AddMinutes(3) },
            ready with { Place = "7_8", Level = 100 }, ready with { Place = "8_3", Valid = false },
            ready with { Place = "6_5", Rise = 1, Done = now }, ready with { Place = "999999999_8" },
            ready with { Place = "04_5" }, ready with { Place = "bad" }
        ]);
        var panel = new FrontlinePanel(state, null);
        var map = (Grid)panel.FindName("TowerMap");
        var tiles = map.Children.OfType<CheckBox>().ToDictionary(c => (string)c.Tag);
        string Text(string place) => string.Join(" ", ((StackPanel)tiles[place].Content).Children.OfType<TextBlock>().Select(t => t.Text));
        Check(tiles.Count == 6 && map.ColumnDefinitions.Count == 9 && map.RowDefinitions.Count == 8 &&
            Grid.GetColumn(tiles["11_6"]) == 8 && Grid.GetRow(tiles["11_6"]) == 5 &&
            Grid.GetColumn(tiles["4_5"]) == 1 && Grid.GetRow(tiles["4_5"]) == 4, "tower map uses x columns, y rows, and keeps empty gaps");
        Check(Text("4_5").Contains("哨塔 58级 升级中 → 77级") && Text("4_2").Contains("建造中") && Text("6_5").Contains("待结算") &&
            Text("11_6").Contains("已建成") && tiles["11_6"].ToolTip.ToString()!.Contains("244 银币") &&
            Text("7_8").Contains("已满级") && !tiles["7_8"].IsEnabled && Text("8_3").Contains("状态未知") && !tiles["8_3"].IsEnabled,
            "tower map status, levels, prices and disabled tiles");
        Check(((TextBlock)panel.FindName("MapHint")).Text.Contains("3 座仅在详细列表") &&
            ((StackPanel)panel.FindName("Towers")).Children.Count == 9, "bad or oversized coordinates retained in list only");
        foreach (var locked in new[] { new FrontlinePanel(state, "running"), new FrontlinePanel(state with { CanDispatch = false }, null) })
            Check(((Grid)locked.FindName("TowerMap")).Children.OfType<CheckBox>().All(x => !x.IsEnabled), "locked map cannot select towers");
        var empty = new FrontlinePanel(state with { Towers = [] }, null);
        Check(((TextBlock)empty.FindName("MapHint")).Text.Contains("没有塔"), "empty map");
    }

    static void CheckSingleDispatch(MainWindow window)
    {
        using var mock = new DemoSession("test");
        var roster = mock.CallAsync("user.get_slaves", null, default).Result;
        var people = Data.Row(Data.Row(roster.Data).Get("slaves"));
        foreach (var name in new[] { "甲", "乙", "丙" })
            people[name] = Amf.Obj(("slave_name", name), ("catch_time", roster.Now), ("work_time", name == "丙" ? roster.Now.AddHours(1) : null), ("power", 100), ("lev", 12));
        var original = Frontline.ReadAsync(mock, "test", default).Result;
        var state = original with { Towers = [original.Towers.Single(), original.Towers.Single() with { Place = "3_4" }] };
        var count = mock.Calls.Count;
        var panel = new FrontlinePanel(state, null);
        var dialog = new WorkspaceDialog { Owner = window, Width = 870 };
        ((Border)dialog.FindName("Card")).Child = panel;
        var interaction = window.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                foreach (var tile in ((Grid)panel.FindName("TowerMap")).Children.OfType<CheckBox>()) tile.IsChecked = true;
                var edit = window.Dispatcher.InvokeAsync(() =>
                {
                    var settings = dialog.OwnedWindows.OfType<WorkspaceDialog>().Single(x => x.IsVisible);
                    try
                    {
                        var editor = (SingleDispatchPanel)((Border)settings.FindName("Card")).Child;
                        var cards = ((StackPanel)editor.FindName("Rows")).Children.OfType<Border>().Select(b => (StackPanel)b.Child).ToArray();
                        var first = cards[0].Children.OfType<CheckBox>().ToArray();
                        var second = cards[1].Children.OfType<CheckBox>().ToArray();
                        var submit = (Button)editor.FindName("Submit");
                        Check(!submit.IsEnabled && first.Length == 2 && second.Length == 2 && first.All(c => c.IsChecked == false), "no default workers; busy worker excluded");
                        first[0].IsChecked = true;
                        Check(!second[0].IsEnabled && !submit.IsEnabled, "worker cannot be assigned to two towers");
                        first[0].IsChecked = false;
                        Check(second[0].IsEnabled, "unchecking releases worker");
                        first[1].IsChecked = true;
                        second[0].IsChecked = true;
                        var levels = ((DockPanel)cards[0].Children[0]).Children.OfType<TextBox>().Single();
                        levels.Text = "5";
                        Check(!submit.IsEnabled && cards[0].Children.OfType<TextBlock>().Single().Text.Contains("最多升 4 级"), "per-worker cap");
                        levels.Text = "3";
                        var reserve = (TextBox)editor.FindName("Reserve");
                        reserve.Text = "20000";
                        Check(!submit.IsEnabled, "manual reserve");
                        reserve.Text = "100";
                        Check(submit.IsEnabled && cards[0].Children.OfType<TextBlock>().Single().Text.Contains("3 → 6 级") && editor.Plan == null, "preview before confirmation");
                        foreach (var accept in new[] { false, true })
                        {
                            var prompt = window.Dispatcher.InvokeAsync(() =>
                            {
                                var confirm = settings.OwnedWindows.OfType<WorkspaceDialog>().Single(x => x.IsVisible);
                                try
                                {
                                    if (!accept) return;
                                    var content = (StackPanel)((Border)confirm.FindName("Card")).Child;
                                    var ok = ((StackPanel)content.Children[1]).Children.OfType<Button>().Single(x => x.IsDefault);
                                    ok.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, ok));
                                }
                                finally { if (confirm.IsVisible) confirm.Close(); }
                            }, DispatcherPriority.ApplicationIdle);
                            ClickButton(editor, "Submit");
                            Check(prompt.Task.IsCompletedSuccessfully && (editor.Plan != null) == accept, "manual explicit confirmation");
                        }
                    }
                    finally { if (settings.IsVisible) settings.Close(); }
                }, DispatcherPriority.ApplicationIdle);
                ClickButton(panel, "Manual");
                Check(edit.Task.IsCompleted, "manual editor opened");
                edit.Task.GetAwaiter().GetResult();
            }
            finally { if (dialog.IsVisible) dialog.Close(); }
        }, DispatcherPriority.ApplicationIdle);
        var accepted = dialog.ShowDialog();
        interaction.Task.GetAwaiter().GetResult();
        Check(accepted == true && panel.Plan == null && panel.Once?.Count == 2 && panel.Once.Summary.Contains("[1_2] 3 → 6 级，派出 乙") &&
            panel.Once.Summary.Contains("[3_4] 3 → 4 级，派出 甲") && mock.Calls.Count == count, "separate manual plan, no scheduler or requests from editor");
    }

    static void CheckFrontline(MainWindow window, DemoSession game)
    {
        CheckTowerMap();
        CheckSingleDispatch(window);
        var interaction = window.Dispatcher.InvokeAsync(() =>
        {
            var dialog = window.OwnedWindows.OfType<WorkspaceDialog>().Single(x => x.IsVisible);
            try
            {
                var body = (ScrollViewer)((Border)dialog.FindName("Card")).Child;
                var panel = (FrontlinePanel)body.Content;
                Check(((TextBlock)panel.FindName("WolfInfo")).Text.Contains("2/20 波") &&
                    ((TextBlock)panel.FindName("Workers")).Text == "暂无苦工", "frontline query shows waves and workers");
                var tower = ((StackPanel)panel.FindName("Towers")).Children.OfType<CheckBox>().Single();
                Check(tower.IsEnabled && tower.IsChecked == false && ((TextBlock)tower.Content).Text.Contains("哨塔"), "tower is never preselected");
                var tile = ((Grid)panel.FindName("TowerMap")).Children.OfType<CheckBox>().Single();
                Check(tile.IsVisible && tile.ActualWidth > 0 && !tower.IsVisible && tile.IsChecked == false, "tower map opens first");
                var calls = game.Calls.Count;
                var toggle = (System.Windows.Automation.Provider.IToggleProvider)new System.Windows.Automation.Peers.CheckBoxAutomationPeer(tile);
                toggle.Toggle();
                Check(tower.IsChecked == true && ((TextBlock)panel.FindName("SelectionCount")).Text == "已选 1 座", "map click selects matching list entry");
                toggle.Toggle();
                Check(tower.IsChecked == false, "second map click deselects");
                ((RadioButton)panel.FindName("ListView")).IsChecked = true;
                dialog.UpdateLayout();
                Check(!tile.IsVisible && tower.IsVisible, "can switch to tower list");
                tower.IsChecked = true;
                ((RadioButton)panel.FindName("MapView")).IsChecked = true;
                dialog.UpdateLayout();
                Check(tile.IsVisible && tile.IsChecked == true, "list selection persists when switching views");
                ClickButton(panel, "Manual");
                Check(panel.Once == null && ((TextBlock)panel.FindName("Hint")).Text.Contains("0 名可用苦工"), "no manual order when nobody available");
                ((Expander)panel.FindName("AutoSettings")).IsExpanded = true;
                toggle.Toggle();
                Check(game.Calls.Count == calls && panel.Plan == null && tower.IsChecked == false, "selection never queries or dispatches");
                ((TextBox)panel.FindName("Budget")).Text = "100";
                ((TextBox)panel.FindName("Target")).Text = "5";
                ClickButton(panel, "Start");
                Check(panel.Plan == null && ((TextBlock)panel.FindName("Hint")).Text.Contains("请勾选"), "no automation without selected towers");
            }
            finally { dialog.Close(); }
        }, DispatcherPriority.ApplicationIdle);
        ClickButton(window, "FrontlineButton");
        Check(interaction.Task.IsCompleted, "verified frontline query opens dialog");
        interaction.Task.GetAwaiter().GetResult();
        Check(game.Calls.Contains("user.get_umap") && !game.Calls.Contains("umap.upgrade_building"), "status query does not upgrade");
        var roster = game.CallAsync("user.get_slaves", null, default).Result;
        var slaves = Data.Row(Data.Row(roster.Data).Get("slaves"));
        slaves.Add("worker", Amf.Obj(("catch_time", roster.Now), ("work_time", roster.Now.AddMinutes(5)), ("power", 100)));
        var start = window.Dispatcher.InvokeAsync(() =>
        {
            var dialog = window.OwnedWindows.OfType<WorkspaceDialog>().Single(x => x.IsVisible);
            try
            {
                var panel = (FrontlinePanel)((ScrollViewer)((Border)dialog.FindName("Card")).Child).Content;
                ((Grid)panel.FindName("TowerMap")).Children.OfType<CheckBox>().Single().IsChecked = true;
                ((Expander)panel.FindName("AutoSettings")).IsExpanded = true;
                ((TextBox)panel.FindName("Target")).Text = "5";
                Check(((TextBox)panel.FindName("Budget")).Text == "", "auto dispatch budget defaults to blank");
                var confirm = window.Dispatcher.InvokeAsync(() =>
                {
                    var prompt = dialog.OwnedWindows.OfType<WorkspaceDialog>().Single(x => x.IsVisible);
                    try
                    {
                        var content = (StackPanel)((Border)prompt.FindName("Card")).Child;
                        var accept = ((StackPanel)content.Children[1]).Children.OfType<Button>().Single(x => x.IsDefault);
                        accept.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, accept));
                    }
                    finally { if (prompt.IsVisible) prompt.Close(); }
                }, DispatcherPriority.ApplicationIdle);
                ClickButton(panel, "Start");
                Check(confirm.Task.IsCompletedSuccessfully && panel.Plan is { Remaining: null, BudgetText: "无上限" }, "blank dispatch budget still requires confirmation");
            }
            finally { if (dialog.IsVisible) dialog.Close(); }
        }, DispatcherPriority.ApplicationIdle);
        ClickButton(window, "FrontlineButton");
        Check(start.Task.IsCompleted, "dispatch settings opened");
        start.Task.GetAwaiter().GetResult();
        var cancel = (Button)window.FindName("StopDispatchButton");
        Check(cancel.IsVisible && !game.Calls.Contains("umap.upgrade_building"), "waiting plan can be stopped without a write");
        ClickButton(window, "StopDispatchButton");
        Check(!cancel.IsVisible, "stop removes the waiting plan");
        slaves.Clear();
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
        WaitForAutoSave(window);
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
            Check(Path.GetFileName(exe) == "羊村助手.exe" && File.Exists(exe), "published ZIP contains the Chinese-named launcher");
            Console.WriteLine("Actual published ZIP checksum and update extraction passed.");
        }
        finally { Directory.Delete(root,true); }
    }
}
