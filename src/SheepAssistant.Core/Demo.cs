using static SheepAssistant.Core.Amf;
namespace SheepAssistant.Core;
public sealed class DemoSession(string uid, bool loginRewardAvailable = false) : IGameSession
{
    readonly DateTimeOffset now = DateTimeOffset.Parse("2026-12-16T00:00:00Z");
    readonly Dictionary<string, object?> slaves = Obj();
    readonly List<object?> spies = ["a", "c"];
    readonly List<object?> claims = [];
    readonly List<object?> mineHelped = [];
    string[] miningWorkers = [];
    DateTimeOffset? mineDone;
    long gold = 20000;
    public List<string> Calls { get; } = [];
    Dictionary<string, object?> Friend(string id) => id switch
    {
        "a" => Obj(("uid", "a"), ("level", 70), ("power", 112), ("name", "好友 A"), ("catch_by", Obj())),
        "b" => Obj(("uid", "b"), ("level", 80), ("power", 125), ("name", "好友 B"), ("catch_by", Obj(("uid", "another"), ("time", now.AddMinutes(-630)))), ("can_catch", true)),
        "c" => Obj(("uid", "c"), ("level", 55), ("power", 95), ("name", "好友 C"), ("catch_by", Obj())),
        "d" => Obj(("uid", "d"), ("level", 60), ("power", 103), ("name", "好友 D"), ("catch_by", Obj())),
        _ => throw new InvalidDataException("模拟好友不存在")
    };
    public Task<Reply> CallAsync(string method, Dictionary<string, object?>? args, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested(); Calls.Add(method); args ??= Obj();
        object? data = method switch
        {
            "sys.get_config" => Obj(("system_simple", Obj(("slave_full_time", 1000), ("slave_build_max", Obj(("a", 4), ("b", 1))), ("slave_catch_time", 600), ("slave_friend_price", 7), ("slave_friend_free_price", .1),
                ("bonus_fids_max_num", 10), ("bonus_fids_factor", new List<object?> { 500, 250 }))),
                ("building", Obj(("tower", Obj(("shaota", Obj(("name", "哨塔"), ("lev_max", 100), ("price", new List<object?> { "gold", 100 }),
                    ("build_cost", Obj(("a", 20), ("b", 2.543), ("c", .015))), ("build_val", Obj(("a", 75), ("b", 18), ("c", 10.343))))))))),
                ("camp_system_simple", Obj(("create_mine_help_friends_num", 2), ("create_mine_help_max", 3), ("camp_need_user_level", 5),
                    ("mine_rate", Obj(("1", Obj(("need_time", 240))), ("2", Obj(("need_time", 480))), ("3", Obj(("need_time", 720)))))))),
            "user.get" => args.TryGetValue("uid", out var f) ? Friend(Data.Id(f)) : Obj(("uid", uid), ("name", "离线角色"), ("level", 50), ("mid", "m2"), ("power", 50), ("gold", gold), ("slave_max", 3), ("visit_fids", spies.ToList()), ("bonus_fids", claims.ToList()),
                ("everyday_gift_list", loginRewardAvailable ? Obj(("hit_gift", new List<object?> { Obj(("gold", 100)) })) : null)),
            "user.everyday_gift" when loginRewardAvailable => ClaimLoginReward(),
            "user.get_friends" => Obj(("friends", new[] { "a", "b", "c", "d" }.Select(x => (object?)Friend(x)).ToList())),
            "user.get_slaves" => Obj(("slaves", slaves)),
            "user.get_camp" => args.TryGetValue("uid", out var campUid)
                ? Obj(("uid", Data.Id(campUid)), ("mine", DemoMine(Data.Id(campUid))))
                : Obj(("uid", uid), ("mine", OwnMine()), ("records", Obj(("mine_help_friends_list", mineHelped.ToList())))),
            "user.get_umap" when args.Count == 0 => Obj(("umid", uid + "_m2"), ("status", 0), ("wolf_time", now.AddMinutes(-50)),
                ("wolf_cycle", 24), ("wolf_max", 20), ("buildings", Obj(("1_2", Obj(("btype", "tower"), ("bid", "shaota"), ("lev", 3)))))),
            "user.get_umap" => EnterMap(Data.Id(args.Get("uid"))),
            "user.catch_slave" => Hire(Data.Id(args.Get("slave_id"))),
            "user.visit_friend" => Visit(Data.Id(args.Get("fid"))),
            "camp.help_create_mine" => HelpMine(Data.Id(args.Get("fid"))),
            "camp.create_mine" => CreateMine(args),
            "camp.drop_mine" => DropMine(),
            _ => throw new InvalidOperationException("未知模拟请求")
        };
        return Task.FromResult(new Reply(data, now));
    }

    bool ClaimLoginReward()
    {
        loginRewardAvailable = false;
        gold += 100;
        return true;
    }

    Dictionary<string, object?> OwnMine() => mineDone is { } done ? Obj(("done_time", done)) : Obj();

    object CreateMine(Dictionary<string, object?> args)
    {
        var rate = Data.Number(args.Get("rate"));
        if (mineDone != null || rate is < 1 or > 3 || args.Get("slave_ids") is not string[] workers ||
            workers.Length is < 1 or > 3 || workers.Any(id => !slaves.ContainsKey(id)))
            throw new InvalidOperationException("模拟矿山无法开工");
        mineDone = now.AddHours(rate * 4);
        miningWorkers = workers;
        foreach (var id in miningWorkers) Data.Row(slaves[id])["work_time"] = mineDone;
        return Obj(("mine", OwnMine()), ("slaves", slaves));
    }

    object DropMine()
    {
        if (!(mineDone > now)) throw new InvalidOperationException("模拟矿山正在等待开工或领取");
        foreach (var id in miningWorkers) Data.Row(slaves[id])["work_time"] = now;
        mineDone = null;
        miningWorkers = [];
        return Obj(("mine", OwnMine()), ("slaves", slaves));
    }
    Dictionary<string, object?> DemoMine(string friend)
    {
        Friend(friend);
        if (friend == "d") return Obj();
        return Obj(("done_time", now.AddMinutes(friend == "c" ? -10 : mineHelped.Contains(friend) ? 30 : 90)),
            ("help", mineHelped.Contains(friend) ? new List<object?> { uid } : new List<object?>()));
    }
    object HelpMine(string friend)
    {
        if (friend == uid || friend is not ("a" or "b") || mineHelped.Count >= 2 || mineHelped.Contains(friend))
            throw new InvalidOperationException("模拟矿山无法加速");
        mineHelped.Add(friend);
        var reward = friend == "a" ? Obj(("properties", Obj(("gem", Obj(("hong1", 1)))))) : Obj(("invite_score", 2));
        return Obj(("mine", DemoMine(friend)), ("aid_reward", reward));
    }
    object EnterMap(string id)
    {
        Friend(id);
        if (id != uid && claims.Count < 10 && !claims.Contains(id))
        {
            gold += 500 + 250 * claims.Count;
            claims.Add(id);
        }
        return Obj(("mid", 1));
    }
    object Hire(string id)
    {
        if (slaves.Count >= 3 || slaves.ContainsKey(id)) throw new InvalidOperationException("模拟雇佣失败");
        var f = Friend(id); var cost = (long)Math.Floor((7 + Data.Number(f.Get("level"))) * Data.Number(f.Get("power")) * (id == "b" ? 1 : .1) + .5);
        if (cost > gold) throw new InvalidOperationException("模拟银币不足");
        gold -= cost; slaves.Add(id, Obj(("catch_time", now), ("work_time", now), ("slave_name", f.Get("name")), ("power", f.Get("power")))); return Obj(("slaves", slaves));
    }
    object Visit(string id)
    {
        if (!spies.Remove(id)) throw new InvalidOperationException("模拟目标不存在");
        return id == "a" ? Obj(("properties", Obj(("card", Obj(("sl2", 1)))))) : Obj(("invite_score", 2));
    }
    public void Dispose() { }
}
