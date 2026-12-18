using System.Globalization;
using static SheepAssistant.Core.Amf;
using static SheepAssistant.Core.Data;
namespace SheepAssistant.Core;

// Value 0 is reserved for importing old profiles.
public enum TaskKind { Workers = 1, Wolves = 2, VisitRewards = 3, MineHelp = 4 }
public enum Strategy { HighLevel = 1, LowLevel = 2, DiscountOnly = 3 }
public enum HireOrder { HighLevel, LowLevel, HighPower }
public enum HirePrice { OneTenthOnly, Discounted, AllowFull }
public sealed record TaskOptions
{
    // Read old profiles without writing the combined strategy back on save.
    public Strategy Strategy
    {
        init => (Order, Price) = value switch
        {
            Strategy.HighLevel => (HireOrder.HighLevel, HirePrice.AllowFull),
            Strategy.LowLevel => (HireOrder.LowLevel, HirePrice.AllowFull),
            Strategy.DiscountOnly => (HireOrder.HighLevel, HirePrice.OneTenthOnly),
            _ => throw new InvalidDataException("未知雇佣策略")
        };
    }
    public HireOrder Order { get; set; } = HireOrder.HighLevel;
    public HirePrice Price { get; set; } = HirePrice.OneTenthOnly;
    public bool FillToTarget { get; set; }
    public long? Budget { get; set; }
    public long Reserve { get; set; }
    public long MinPower { get; set; } = 100;
    public int MaxHires { get; set; } = 3;
    public int MaxWolves { get; set; } = 60;
    public bool SkipFriendMap { get; set; }
    public bool MineWhitelistOnly { get; set; }
    public string MineFriendUids { get; set; } = "";

    public string[] MineWhitelist()
    {
        var entries = (MineFriendUids ?? "").Replace(',', ' ').Replace('，', ' ').Replace('、', ' ')
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (entries.Any(uid => Id(uid).Length == 0 || uid.Any(char.IsControl)))
            throw new InvalidDataException("矿山好友白名单包含无效 UID");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return entries.Where(seen.Add).ToArray();
    }
    public void Validate()
    {
        if (!Enum.IsDefined(Order) || !Enum.IsDefined(Price) || Budget < 0 || Reserve < 0 || MinPower < 0 || MaxHires < 0 || MaxWolves < 0)
            throw new InvalidDataException("任务参数必须为有效的非负数");
    }
}
public sealed record TaskSpec
{
    public Guid Id { get; init; } = Guid.NewGuid();
    // WPF keeps selected items in a hash table while the row is being edited.
    public override int GetHashCode() => Id.GetHashCode();
    public bool Enabled { get; set; } = true;
    public string Name { get; set; } = "";
    public string DisplayName() => string.IsNullOrWhiteSpace(Name) ? TaskLabels.Name(Kind) : Name;
    public string RunTitle(string title) => string.IsNullOrWhiteSpace(Name) ? title : $"{Name}（{title}）";
    public TaskKind Kind { get; set; } = TaskKind.Workers;
    public TaskOptions Options { get; set; } = new();
}
public sealed record AccountProfile
{
    public Guid Id { get; init; } = Guid.NewGuid();
    // Binding a UID or editing a name must not change the selection key.
    public override int GetHashCode() => Id.GetHashCode();
    public string Name { get; set; } = "新账号";
    public string Username { get; set; } = "";
    public bool RememberLogin { get; set; } = true;
    LoginMethod? method;
    public LoginMethod Method { get => method ?? LoginFields.Infer(Username); set => method = value; }
    public string AlternateLogin { get; set; } = "";
    public string LoginFor(LoginMethod mode) => mode == Method ? Username : AlternateLogin;
    public string ExpectedUid { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public List<TaskSpec> Tasks { get; set; } = [new() { Kind = TaskKind.Workers }, new() { Kind = TaskKind.Wolves }];
}
public sealed record TaskResult(int Hires, long Silver, int Wolves, int Skipped)
{
    public int Visits { get; init; }
    public int MineHelps { get; init; }
    public string RewardSummary { get; init; } = "";
    public bool Preview { get; init; }
}
public sealed record FriendIdentity(string Uid, string Name);

public static class FriendTasks
{
    public record Rules(long Full, long Grab, long Base, double Rate);
    public record Offer(long Level, long Power, bool Takeover, double Rate, long Cost)
    {
        public string PriceTier => Takeover ? "全价抢雇" : Rate == 1 ? "全价" : $"{Rate * 10:0.##}折";
    }
    public static Rules ParseRules(object? data)
    {
        var sys = Row(Row(data).Get("system_simple")); var full = Number(sys.Get("slave_full_time")); var grab = Number(sys.Get("slave_catch_time")); var cost = Number(sys.Get("slave_friend_price"));
        var raw = sys.Get("slave_friend_free_price");
        double rate = raw is double or int or long ? Convert.ToDouble(raw, CultureInfo.InvariantCulture) :
            raw is string s && double.TryParse(s, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) ? n : double.NaN;
        if (full <= 0 || grab < 0 || grab > full || cost < 0 || !(rate > 0 && rate <= 1)) throw new InvalidDataException("雇佣价格或时长配置异常");
        return new(full, grab, cost, rate);
    }
    public static Offer? Quote(Dictionary<string, object?> friend, string owner, DateTimeOffset now, Rules config, TaskOptions opt)
        => Assess(friend, owner, now, config, opt).Offer;

    // A partial friend-list row is not evidence of ineligibility. Only a profile can resolve unknowns.
    static (bool Known, Offer? Offer) Assess(Dictionary<string, object?> friend, string owner, DateTimeOffset now, Rules config, TaskOptions opt, long available = long.MaxValue)
    {
        var level = Number(friend.Get("level")); var power = Number(friend.Get("power"));
        if (power >= 0 && power < opt.MinPower) return (true, null);
        // Even a sparse roster may rule out a hire at the cheapest possible (free friend) rate.
        double price = ((double)config.Base + level) * power;
        if (level > 0 && power > 0 && Math.Floor(price * config.Rate + 0.5) > available) return (true, null);
        var raw = friend.Get("can_catch"); bool allowed = raw is true || Number(raw) == 1;
        if (raw != null && !allowed) return (raw is false || Number(raw) == 0, null);
        var state = friend.Get("catch_by") is List<object?> { Count: 0 } ? Obj() : friend.Get("catch_by") as Dictionary<string, object?>;
        if (state is null) return (false, null);
        bool takeover = false;
        if (state.Get("uid") is not null)
        {
            var master = Id(state.Get("uid"));
            if (master.Length == 0 || state.Get("time") is not DateTimeOffset time) return (false, null);
            var minutes = (now - time).TotalMinutes;
            if (minutes < config.Grab) return (true, null);
            if (minutes < config.Full)
            {
                if (opt.Price != HirePrice.AllowFull || master == owner) return (true, null);
                if (!allowed) return (false, null);
                takeover = true;
            }
            else if (master == owner && state.Get("cold_time") is not null)
            {
                if (state.Get("cold_time") is not DateTimeOffset cold) return (false, null);
                if (cold > now) return (true, null);
            }
        }
        if (!AcceptsRate(opt.Price, config.Rate)) return (true, null);
        if (level < 1 || power < 1 || !double.IsFinite(price) || price > 9007199254740991d) return (false, null);
        var rate = takeover ? 1 : config.Rate;
        return (true, new(level, power, takeover, rate, (long)Math.Floor(price * rate + 0.5)));
    }
    static bool AcceptsRate(HirePrice price, double rate) => price switch
    {
        HirePrice.OneTenthOnly => rate == 0.1,
        HirePrice.Discounted => rate < 1,
        HirePrice.AllowFull => true,
        _ => false
    };
    static HashSet<string> Owned(object? data)
    {
        var row = Row(data); if (!row.ContainsKey("slaves")) throw new InvalidDataException("缺少苦工名单");
        var v = row.Get("slaves");
        return v is null or List<object?> { Count: 0 } ? [] : Row(v).Keys.ToHashSet(StringComparer.Ordinal);
    }
    internal static Dictionary<string, Dictionary<string, object?>> ParseFriends(object? payload, string owner)
    {
        var list = Data.Array(payload is Dictionary<string, object?> d ? d.Get("friends") : payload);
        var friends = new Dictionary<string, Dictionary<string, object?>>();
        foreach (var item in list.OfType<Dictionary<string, object?>>())
        {
            var uid = Id(item.Get("uid"));
            if (uid.Length > 0 && uid != owner) friends.TryAdd(uid, item);
        }
        if (list.Count > 0 && friends.Count == 0 && !list.All(x => x is Dictionary<string, object?> f && Id(f.Get("uid")) == owner))
            throw new InvalidDataException("无法读取好友 UID");
        return friends;
    }
    public static async Task<FriendIdentity[]> ReadRosterAsync(IGameSession session, string verifiedUid, CancellationToken stop)
    {
        var reply = await session.CallAsync("user.get_friends", Obj(("uid", verifiedUid)), stop);
        return ParseFriends(reply.Data, verifiedUid)
            .Select(friend => new FriendIdentity(friend.Key, SafeName(friend.Value.Get("name")))).ToArray();
    }
    public static async Task<TaskResult> RunAsync(IGameSession session, string expectedUid, TaskSpec spec, bool execute, Action<string> log, CancellationToken stop)
    {
        spec.Options.Validate(); if (!Enum.IsDefined(spec.Kind) || string.IsNullOrWhiteSpace(expectedUid)) throw new InvalidDataException("任务或账号无效");
        if (spec.Kind == TaskKind.VisitRewards) return await VisitRewards.RunAsync(session,expectedUid,execute,log,stop);
        if (spec.Kind == TaskKind.MineHelp) return await MineHelp.RunAsync(session, expectedUid, spec.Options, execute, log, stop);
        var opt = spec.Options; int hires = 0, wolves = 0, skipped = 0; long silver = 0;
        var rewards = new RewardLog();
        TaskResult Result() => new(hires, silver, wolves, skipped) { Preview = !execute, RewardSummary = rewards.Summary };
        async Task<Reply> Call(string method, Dictionary<string, object?>? args = null)
        {
            stop.ThrowIfCancellationRequested(); return await session.CallAsync(method, args, stop);
        }
        // Identity must be checked before any mutation, including after switching profiles.
        var self = Row((await Call("user.get")).Data); var owner = Id(self.Get("uid"));
        if (owner != expectedUid) throw new InvalidDataException("当前会话与配置 UID 不符，停止");
        bool worker = spec.Kind == TaskKind.Workers;
        Rules? config = null;
        HashSet<string> spies = [];
        long funds = 0, slots = 0, limit = 0; HashSet<string> roster = [];
        if (worker)
        {
            var gold = Number(self.Get("gold")); limit = Number(self.Get("slave_max"));
            if (gold < 0 || limit < 0) throw new InvalidDataException("无法确定银币或苦工上限");
            roster = Owned((await Call("user.get_slaves")).Data);
            if (opt.FillToTarget && roster.Count >= opt.MaxHires)
            {
                log($"已有苦工 {roster.Count} 人，已达到目标 {opt.MaxHires} 人，跳过抓取");
                return Result();
            }
            if (opt.FillToTarget) limit = Math.Min(limit, opt.MaxHires);
            slots = Math.Min(opt.MaxHires, Math.Max(0, limit - roster.Count));
            funds = Math.Max(0, gold - opt.Reserve);
            if (opt.Budget is long budget) funds = Math.Min(funds, budget);
            log($"已有苦工 {roster.Count} 人，本轮最多雇佣 {slots} 人，可用银币 {funds}");
            if (slots == 0 || funds == 0) return Result();
            config = ParseRules((await Call("sys.get_config")).Data);
            if (!AcceptsRate(opt.Price, config.Rate))
            {
                log("当前雇佣价格不符合设置，跳过抓取");
                return Result();
            }
        }
        else
        {
            spies = Data.Array(self.Get("visit_fids")).Select(Id).Where(x => x.Length > 0 && x != owner).ToHashSet();
            if (spies.Count == 0 || opt.MaxWolves == 0) return Result();
        }
        var listArgs = Obj(("uid", owner));
        if (worker) listArgs["force_update"] = true; // FriendPanelFun's explicit refresh.
        var list = await Call("user.get_friends", listArgs);
        var friends = ParseFriends(list.Data, owner);
        var ranked = worker
            ? opt.Order == HireOrder.HighPower
                ? friends.OrderByDescending(x => Number(x.Value.Get("power"))).ThenByDescending(x => Number(x.Value.Get("level"))).ToArray()
                : friends.OrderBy(x => Number(x.Value.Get("level")) < 1)
                    .ThenBy(x => opt.Order == HireOrder.LowLevel ? Number(x.Value.Get("level")) : -Number(x.Value.Get("level")))
                    .ThenByDescending(x => Number(x.Value.Get("power"))).ToArray()
            : friends.Where(x => spies.Contains(x.Key)).OrderByDescending(x => Number(x.Value.Get("power")))
                .ThenByDescending(x => Number(x.Value.Get("level"))).Take(opt.MaxWolves).ToArray();
        log(worker
            ? $"好友 {ranked.Length} 人，正在按雇佣条件筛选"
            : $"好友 {friends.Count} 人，目标间谍狼 {ranked.Length} 只");
        if (execute && opt.SkipFriendMap) log("快速模式：不进入好友地图，仍在提交前核对目标");
        int failures = 0, checkedFriends = 0, filtered = 0;
        using var progress = new PeriodicTimer(TimeSpan.FromSeconds(5));
        var tick = progress.WaitForNextTickAsync().AsTask();
        for (int index = 0; index < ranked.Length; index++)
        {
            stop.ThrowIfCancellationRequested();
            var (uid, summary) = ranked[index];
            Offer? offer = null;
            if (worker)
            {
                if (hires >= slots || silver >= funds) break;
                if (roster.Contains(uid)) continue;
                var estimate = Assess(summary, owner, list.Now, config!, opt, funds - silver);
                offer = estimate.Offer;
                if (estimate.Known && (offer == null || offer.Cost > funds - silver)) { filtered++; continue; }
            }
            var label = SafeName(summary.Get("name")); if (label.Length == 0) label = "好友 " + uid;
            try
            {
                // Preview can use a complete list quote. Never hire on a list quote alone.
                bool needProfile = worker ? (execute || offer == null) : (execute && !opt.SkipFriendMap);
                if (needProfile)
                {
                    void ReportProgress() => log($"正在核对第 {index + 1}/{ranked.Length} 位好友，已读取 {checkedFriends} 人" +
                        (slots == 0 ? "" : $"，{(execute ? "已" : "预计")}雇佣 {hires}/{slots} 人"));
                    if (checkedFriends == 0 || tick.IsCompleted)
                    {
                        ReportProgress();
                        if (tick.IsCompleted) tick = progress.WaitForNextTickAsync().AsTask();
                    }
                    // Show progress during slow reads without retrying or cancelling the in-flight RPC.
                    var read = Call("user.get", Obj(("uid", uid)));
                    while (!read.IsCompleted && await Task.WhenAny(read, tick) == tick)
                    {
                        ReportProgress();
                        tick = progress.WaitForNextTickAsync().AsTask();
                    }
                    var profile = await read; var friend = Row(profile.Data);
                    if (Id(friend.Get("uid")) != uid) throw new InvalidDataException("好友资料与目标不符");
                    checkedFriends++;
                    if (worker)
                    {
                        var fresh = Quote(friend, owner, profile.Now, config!, opt);
                        if (offer != null && fresh != null && (fresh.Cost > offer.Cost || fresh.Rate > offer.Rate))
                        {
                            log(label + " 报价高于好友列表，跳过雇佣");
                            fresh = null;
                        }
                        offer = fresh;
                    }
                    var name = SafeName(friend.Get("name")); if (name.Length > 0) label = name;
                }
                if (offer != null && offer.Cost > funds - silver) offer = null;
                if (worker && offer == null) { failures = 0; continue; }
                if (execute)
                {
                    if (!opt.SkipFriendMap) await Call("user.get_umap", Obj(("uid", uid)));
                    if (!opt.SkipFriendMap && offer != null && config != null)
                    {
                        var latest = await Call("user.get", Obj(("uid", uid))); var current = Row(latest.Data);
                        if (Id(current.Get("uid")) != uid) throw new InvalidDataException("好友资料与目标不符");
                        var check = Quote(current, owner, latest.Now, config, opt);
                        if (check == null || check.Cost > offer.Cost || check.Rate > offer.Rate) { log(label + " 价格或状态变化，跳过雇佣"); offer = null; }
                        else offer = check;
                    }
                    else if (!worker)
                    {
                        var current = Row((await Call("user.get")).Data);
                        if (Id(current.Get("uid")) != owner) throw new InvalidDataException("账号身份变化");
                        if (!Data.Array(current.Get("visit_fids")).Select(Id).Contains(uid)) { failures = 0; continue; }
                    }
                }
            }
            catch (ReadFailure)
            {
                skipped++; log(label + " 读取重试失败，跳过");
                if (++failures >= 3) throw new InvalidOperationException("连续三名好友读取失败，已停止。" +
                    (worker ? $"已雇佣 {hires} 人" : $"已敲狼 {wolves} 只"));
                continue;
            }
            failures = 0;
            if (execute && offer != null)
            {
                // The roster can change while the friend list is being scanned.
                if (opt.FillToTarget)
                {
                    roster = Owned((await Call("user.get_slaves")).Data);
                    if (roster.Count >= limit) { log($"已有苦工 {roster.Count} 人，无需继续补充"); break; }
                    if (roster.Contains(uid)) continue;
                }
                roster = Owned((await Call("user.catch_slave", Obj(("slave_type", "friend"), ("slave_id", uid)))).Data);
                if (!roster.Contains(uid)) throw new InvalidDataException("雇佣回执未包含目标，请核对游戏状态");
                if (roster.Count >= limit) slots = hires + 1;
            }
            if (offer != null)
            {
                hires++; silver += offer.Cost;
                log($"{label} {(execute ? "已确认" : "预计")}雇佣，力量 {offer.Power}，{offer.PriceTier}，估价 {offer.Cost} 银币");
            }
            else if (!worker)
            {
                if (execute)
                {
                    var receipt = await Call("user.visit_friend", Obj(("fid", uid)));
                    log($"{label} 已确认敲狼，收获：{rewards.Record(receipt.Data)}");
                }
                else log(label + " 预计敲狼");
                wolves++;
            }
        }
        if (worker) log($"好友列表直接排除 {filtered} 人，逐人核对 {checkedFriends} 人");
        return Result();
    }
}

public sealed class SessionVerificationFailure(string message) : InvalidOperationException(message);
public sealed class SessionIdentityMismatch(string message) : InvalidOperationException(message);
public sealed class AccountSessions : IDisposable
{
    readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (IGameSession Session, string Uid)> sessions = new();
    readonly object attachLock = new();
    public bool IsReady(Guid id, string uid) => sessions.TryGetValue(id, out var s) && s.Uid == uid && uid.Length > 0;
    public bool IsCurrent(Guid id, string uid, IGameSession session) => sessions.TryGetValue(id, out var s) && s.Uid == uid && ReferenceEquals(s.Session, session);
    public async Task<(string Uid, string Name)> IdentifyAsync(IGameSession session, CancellationToken stop)
    {
        var row = Row((await session.CallAsync("user.get", null, stop)).Data); var uid = Id(row.Get("uid"));
        if (uid.Length == 0) throw new InvalidDataException("无法核对游戏 UID");
        return (uid, SafeName(row.Get("name")));
    }
    // Only attach a session to the profile matching its verified game UID.
    public void Attach(AccountProfile profile, IGameSession session, string verifiedUid)
    {
        if (verifiedUid.Length == 0 || profile.ExpectedUid != verifiedUid) throw new InvalidDataException("账号 UID 不符");
        lock (attachLock)
        {
            if (sessions.Values.Any(x => ReferenceEquals(x.Session, session))) throw new InvalidOperationException("不能共享账号会话");
            Detach(profile.Id); sessions[profile.Id] = (session, verifiedUid);
        }
    }
    public async Task<IGameSession> SwitchAsync(AccountProfile profile, CancellationToken stop)
    {
        if (!sessions.TryGetValue(profile.Id, out var s) || s.Uid != profile.ExpectedUid) throw new InvalidOperationException("账号尚未登录：" + profile.Name);
        (string Uid, string Name) actual;
        try { actual = await IdentifyAsync(s.Session, stop); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
        catch { Detach(profile.Id); throw new SessionVerificationFailure("账号会话未通过验证，请重新登录：" + profile.Name); }
        if (actual.Uid != profile.ExpectedUid)
        {
            Detach(profile.Id);
            throw new SessionIdentityMismatch("账号 UID 不一致，停止：" + profile.Name);
        }
        return s.Session;
    }
    public void Detach(Guid id) { if (sessions.TryRemove(id, out var s)) s.Session.Dispose(); }
    public void Dispose() { foreach (var s in sessions.Values) s.Session.Dispose(); sessions.Clear(); }
}
public sealed class QueueRunner(AccountSessions sessions, TaskRegistry? registry = null)
{
    readonly TaskRegistry handlers = registry ?? TaskRegistry.Default;
    readonly SemaphoreSlim gate = new(1, 1);
    public Task RunAsync(IEnumerable<AccountProfile> profiles, bool execute, Action<string> log, CancellationToken stop, Action<QueueProgress>? progress = null)
        => RunAsync(profiles, execute, (p, line) => log($"[{p.Name}] {line}"), stop, progress);

    public async Task RunAsync(IEnumerable<AccountProfile> profiles, bool execute, Action<AccountProfile,string> log,
        CancellationToken stop, Action<QueueProgress>? progress = null, Func<AccountProfile,CancellationToken,Task>? prepare = null)
    {
        if (!await gate.WaitAsync(0, stop)) throw new InvalidOperationException("已有任务队列运行");
        try
        {
            var plan = profiles.Where(p => p.Enabled).Select(p => p with { Tasks = p.Tasks.Where(t => t.Enabled).Select(t => t with { Options = t.Options with { } }).ToList() }).Where(p => p.Tasks.Count > 0).ToArray();
            if (plan.Length == 0) throw new InvalidOperationException("没有勾选的任务");
            if (plan.Select(p => p.Id).Distinct().Count() != plan.Length) throw new InvalidDataException("账号配置 ID 重复");
            var duplicates = plan.Where(p => p.ExpectedUid.Length > 0).GroupBy(p => p.ExpectedUid)
                .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
            var notifications = new object();
            async Task<bool> RunAccount(AccountProfile p)
            {
                int done = 0;
                void Write(string line) { lock (notifications) log(p,line); }
                void Report(QueuePhase phase, Guid? id = null, string name = "")
                {
                    lock (notifications) progress?.Invoke(new(phase, p.Id, p.Name, id, name, done, p.Tasks.Count));
                }
                try
                {
                    Report(QueuePhase.Verifying);
                    await Task.Yield();
                    stop.ThrowIfCancellationRequested();
                    if (duplicates.Contains(p.ExpectedUid)) throw new InvalidDataException("角色 UID 重复，未执行");
                    foreach (var task in p.Tasks) handlers.Resolve(task.Kind).Validate(task);
                    if (prepare != null) await prepare(p,stop);
                    stop.ThrowIfCancellationRequested();
                    var session = await sessions.SwitchAsync(p,stop);
                    foreach (var t in p.Tasks)
                    {
                        stop.ThrowIfCancellationRequested();
                        var handler = handlers.Resolve(t.Kind);
                        var title = t.RunTitle(handler.Title);
                        Write("开始任务：" + title);
                        Report(QueuePhase.RunningTask,t.Id,title);
                        TaskResult result;
                        try { result = await handler.ExecuteAsync(session,p.ExpectedUid,t,execute,Write,stop); }
                        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
                        catch { sessions.Detach(p.Id); throw; }
                        Write(handler.Summarize(result));
                        done++;
                        Report(QueuePhase.TaskCompleted,t.Id,title);
                    }
                    return true;
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    Report(QueuePhase.Stopped);
                    Write("已停止，请核对在途请求的游戏状态。");
                    throw;
                }
                catch (Exception ex)
                {
                    var reason = ex is InvalidDataException or InvalidOperationException or ReadFailure ? ex.Message : "请检查网络或账号配置";
                    Write("执行失败：" + reason);
                    Report(QueuePhase.Failed);
                    return false;
                }
            }
            var results = await Task.WhenAll(plan.Select(RunAccount));
            var failed = results.Count(ok => !ok);
            if (failed > 0) throw new InvalidOperationException($"本轮 {plan.Length} 个账号，成功 {plan.Length-failed} 个，失败 {failed} 个。");
        }
        finally { gate.Release(); }
    }
}
