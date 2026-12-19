using SheepAssistant.Core;
using static SheepAssistant.Core.Amf;

static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
static async Task Fails(Func<Task> act, string name)
{
    try { await act(); } catch (Exception e) when (e is InvalidDataException or InvalidOperationException or ReadFailure or OperationCanceledException) { return; }
    throw new Exception("应当失败：" + name);
}
var ct = CancellationToken.None;
var now = DateTimeOffset.Parse("2026-12-16T00:00:00Z");
var input = Obj(("text", "羊村"), ("n", 42), ("date", now), ("list", new object?[] { true, null, "a" }));
var packet = Packet("target", "/1", input);
var decoded = Unpack(packet);
Check(decoded.Target == "target" && decoded.Response == "/1", "AMF envelope");
var row = Data.Row(decoded.Value);
Check(Data.Id(row.Get("n")) == "42" && Equals(row.Get("date"), now) && Equals(row.Get("text"), "羊村"), "AMF scalar roundtrip");
Check(Data.Array(row.Get("list")).Count == 3, "AMF list");
await Fails(() => Task.Run(() => Unpack(packet[..^1])), "AMF truncation");
await Fails(() => Task.Run(() => Unpack([..packet, 0])), "AMF trailing bytes");

// Native AMF3 dynamic object: AMF0 marker 17, anonymous dynamic trait, key 'x', int 42.
byte[] amf3 = [0,0,0,0,0,1,0,1,116,0,1,114,0,0,0,9,17,10,11,1,3,120,4,42,1];
Check(Data.Number(Data.Row(Unpack(amf3).Value).Get("x")) == 42, "AMF3 dynamic object");

var config = GatewayConfig.Parse("""
flashvars = { base_url: "https://tdsheep.tdsheepvillage.com/", session_name: "sid", session_value: "fake", pf: "web", xc_publish: "cn_cn" };
""");
Check(config.Key == "undefined" && config.Address.Host == GatewayConfig.Game.Host && config.Address.AbsolutePath == "/gateway/", "gateway config");
await Fails(() => Task.Run(() => GatewayConfig.Parse("""
flashvars = { base_url: "https://example.org/", session_name: "sid", session_value: "fake", pf: "web", xc_publish: "cn_cn" };
""")), "foreign gateway");
int attempts = 0;
using var rpc = new RpcSession(config, (bytes, method, attempt, _) =>
{
    attempts++;
    if (attempt == 1) throw new ReadFailure("timeout");
    var req = Unpack(bytes);
    var body = Data.Row(Data.Array(req.Value)[0]);
    return Task.FromResult(Packet(req.Response + "/onResult", "null", Obj(("method", method), ("params", body.Get("params")), ("return_code", 0), ("server_now", now), ("data", Obj(("uid", "a"))))));
}, delayMs: 0);
Check(Data.Id(Data.Row((await rpc.CallAsync("user.get", null, ct)).Data).Get("uid")) == "a" && attempts == 2, "retry read");
attempts = 0;
await Fails(() => rpc.CallAsync("user.catch_slave", Obj(("slave_id", "b")), ct), "write ambiguity");
Check(attempts == 1, "writes must not retry");
attempts = 0;
await Fails(() => rpc.CallAsync("user.get_umap", Obj(("uid", "b")), ct), "visit receipt lost");
Check(attempts == 1, "entering a friend's map must not retry");
await LoginRewardChecks.RunAsync(config);
await VisitRewardChecks.RunAsync(config);
await MineHelpChecks.RunAsync(config);
await MineExcavationChecks.RunAsync(config);
await FrontlineChecks.RunAsync(config);
await SingleDispatchChecks.RunAsync(config);
using var badReceipt = new RpcSession(config, (bytes, method, attempt, _) =>
{
    var req = Unpack(bytes);
    return Task.FromResult(Packet(req.Response + "/onResult", "null", Obj(("method", method), ("params", Obj(("actionID", "wrong"))), ("return_code", 0), ("server_now", now), ("data", Obj()))));
}, 0);
await Fails(() => badReceipt.CallAsync("user.get", null, ct), "mismatched receipt");

using var demo = new DemoSession("one");
var spec = new TaskSpec();
var wolfSpec = new TaskSpec { Kind = TaskKind.Wolves };
var preview = await FriendTasks.RunAsync(demo, "one", spec, false, _ => {}, ct);
var wolfPreview = await FriendTasks.RunAsync(demo, "one", wolfSpec, false, _ => {}, ct);
Check(preview.Hires == 2 && preview.Wolves == 0 && preview.Silver == 1552 && wolfPreview is { Wolves: 2, Hires: 0 }, "independent previews");
Check(!demo.Calls.Contains("user.catch_slave") && !demo.Calls.Contains("user.visit_friend"), "preview must not write");
var executed = await FriendTasks.RunAsync(demo, "one", spec, true, _ => {}, ct);
Check(executed.Hires == 2 && executed.Wolves == 0 && !demo.Calls.Contains("user.visit_friend"), "worker execute result");
var visited = await FriendTasks.RunAsync(demo, "one", wolfSpec, true, _ => {}, ct);
Check(visited is { Hires: 0, Wolves: 2 }, "wolf execute result");
var again = await FriendTasks.RunAsync(demo, "one", spec, true, _ => {}, ct);
var visitedAgain = await FriendTasks.RunAsync(demo, "one", wolfSpec, true, _ => {}, ct);
Check(again.Hires == 0 && visitedAgain.Wolves == 0, "already processed");
Check(TaskRegistry.Default.All.Select(h => h.Kind).SequenceEqual(Enum.GetValues<TaskKind>()), "each task kind is registered");
await Fails(() => FriendTasks.RunAsync(demo,"one",new TaskSpec { Kind = (TaskKind)0 },true,_ => {},ct), "legacy type cannot execute");
foreach (var reverse in new[] { false, true })
{
    var profile = new AccountProfile { ExpectedUid = "queue" };
    Check(profile.Tasks.Select(t => t.Kind).SequenceEqual([TaskKind.Workers,TaskKind.Wolves]), "default queue order");
    if (reverse) profile.Tasks.Reverse();
    using var ordered = new AccountSessions();
    var game = new DemoSession(profile.ExpectedUid);
    ordered.Attach(profile,game,profile.ExpectedUid);
    var steps = new List<QueueProgress>();
    await new QueueRunner(ordered).RunAsync([profile],true,_ => {},ct,steps.Add);
    var writes = game.Calls.Where(c => c is "user.catch_slave" or "user.visit_friend");
    string[] expected = ["user.catch_slave","user.catch_slave","user.visit_friend","user.visit_friend"];
    Check(writes.SequenceEqual(reverse ? expected.Reverse() : expected), "queue order controls all writes");
    Check(steps.Where(x => x.Phase == QueuePhase.TaskCompleted).Select(x => x.TaskId).SequenceEqual(profile.Tasks.Select(t => (Guid?)t.Id)) &&
        steps.Last() is { Completed: 2, Total: 2 }, "independent task progress");
}
using var invalid = new DemoSession("wrong");
await Fails(() => FriendTasks.RunAsync(invalid, "one", spec, true, _ => {}, ct), "wrong UID");
Check(invalid.Calls.SequenceEqual(new[] {"user.get"}), "UID mismatch must block writes");
using var noBudget = new DemoSession("budget");
var blocked = await FriendTasks.RunAsync(noBudget, "budget", new TaskSpec { Kind = TaskKind.Workers, Options = new() { Budget = 0 } }, true, _ => {}, ct);
Check(blocked.Hires == 0 && !noBudget.Calls.Contains("user.catch_slave"), "budget");
var a = new AccountProfile { Name = "A", ExpectedUid = "a-user", Tasks = [new() { Kind = TaskKind.Workers }, new() { Kind = TaskKind.Wolves, Enabled = false }] };
var b = new AccountProfile { Name = "B", ExpectedUid = "b-user", Tasks = [new() { Kind = TaskKind.Wolves }] };
using var sessions = new AccountSessions();
var da = new DemoSession(a.ExpectedUid); var db = new DemoSession(b.ExpectedUid);
sessions.Attach(a, da, a.ExpectedUid); sessions.Attach(b, db, b.ExpectedUid);
var logs = new List<string>();
var runner = new QueueRunner(sessions);
await runner.RunAsync([b, a], true, logs.Add, ct);
Check(logs.Any(s => s.StartsWith("[A] 开始任务")) && logs.Any(s => s.StartsWith("[B] 开始任务")) &&
    !da.Calls.Contains("user.visit_friend") && !db.Calls.Contains("user.catch_slave"), "per-account logs and isolated tasks");
var third = new AccountProfile { ExpectedUid = "missing" };
int before = da.Calls.Count;
await Fails(() => runner.RunAsync([a, third], true, _ => {}, ct), "missing account failure is reported");
Check(da.Calls.Count > before, "missing account does not block active account");
before = da.Calls.Count;
using var canceled = new CancellationTokenSource(); canceled.Cancel();
await Fails(() => runner.RunAsync([a, b], true, _ => {}, canceled.Token), "cancel");
Check(da.Calls.Count == before, "cancel must not execute");
var daily = new DailySchedule { Enabled = true, At = new TimeOnly(8, 0) };
Check(!daily.IsDue(new DateTime(2026,12,16,7,59,59)), "schedule before time");
Check(daily.IsDue(new DateTime(2026,12,16,8,0,0)), "schedule exact time");
Check(daily.IsDue(new DateTime(2026,12,16,8,4,59)), "schedule grace");
Check(!daily.IsDue(new DateTime(2026,12,16,8,5,0)), "no missed schedule replay");
Check(!(daily with { Enabled = false }).IsDue(new DateTime(2026,12,16,8,0,0)), "disabled schedule");
var midnight = daily with { At = new TimeOnly(23, 58) };
Check(midnight.DueDay(new DateTime(2026,12,17,0,1,0)) == new DateOnly(2026,12,16), "schedule crossing midnight");
Check(midnight.DueDay(new DateTime(2026,12,17,0,3,0)) == null, "midnight window ended");
using var verifyAll = new AccountSessions();
var good = new DemoSession(a.ExpectedUid); var wrong = new DemoSession("not-b");
verifyAll.Attach(a, good, a.ExpectedUid); verifyAll.Attach(b, wrong, b.ExpectedUid);
await Fails(() => new QueueRunner(verifyAll).RunAsync([a,b], true, _ => {}, ct), "later account UID mismatch");
Check(good.Calls.Contains("user.catch_slave") && !wrong.Calls.Contains("user.visit_friend") && !verifyAll.IsReady(b.Id,b.ExpectedUid),
    "UID mismatch blocks only the mismatched account");
await ParallelAccounts.CheckAsync();
using var customSessions = new AccountSessions();
var custom = new AccountProfile { ExpectedUid = "extension", Tasks = [new() { Kind = (TaskKind)99 }] };
customSessions.Attach(custom, new DemoSession(custom.ExpectedUid), custom.ExpectedUid);
var extension = new ExampleHandler(); var updates = new List<QueueProgress>();
await new QueueRunner(customSessions, new TaskRegistry([extension])).RunAsync([custom], false, _ => {}, ct, updates.Add);
Check(extension.Ran && updates.Last().Completed == 1 && updates.Last().Phase == QueuePhase.TaskCompleted, "extension dispatch and progress");
Check(BrowserCookies.IsAllowedPage(BrowserCookies.Forum) && BrowserCookies.IsAllowedPage(GatewayConfig.Game), "browser origins");
Check(!BrowserCookies.IsAllowedPage(new Uri("http://www.tdsheepvillage.com/")) && !BrowserCookies.IsAllowedPage(new Uri("https://www.tdsheepvillage.com.evil.example/")) && !BrowserCookies.IsAllowedPage(new Uri("https://www.tdsheepvillage.com:444/")), "browser rejects unexpected origin");
var jar = BrowserCookies.Import([
    new System.Net.Cookie("forum","fake","/","www.tdsheepvillage.com") { Secure = true, HttpOnly = true },
    new System.Net.Cookie("shared","fake","/",".tdsheepvillage.com") { Secure = true },
    new System.Net.Cookie("foreign","fake","/","example.org")
]);
Check(jar.GetCookies(BrowserCookies.Forum)["forum"] != null && jar.GetCookies(GatewayConfig.Game)["forum"] == null, "browser cookie host isolation");
Check(jar.GetCookies(GatewayConfig.Game)["shared"] != null && jar.GetCookies(new Uri("https://example.org/")).Count == 0, "browser cookie origin filter");
// Migrate the original forum form checks using a local fake HTTP transport.
await ForumRegression.RunAsync();
await TaskParity.RunAsync();
Console.WriteLine("All offline regression checks passed.");
sealed class ExampleHandler : ITaskHandler
{
    public TaskKind Kind => (TaskKind)99;
    public string Title => "extension";
    public bool Ran { get; private set; }
    public void Validate(TaskSpec spec) { }
    public Task<TaskResult> ExecuteAsync(IGameSession session, string uid, TaskSpec spec, bool execute, Action<string> log, CancellationToken stop)
    { Ran = true; return Task.FromResult(new TaskResult(0,0,0,0)); }
}
