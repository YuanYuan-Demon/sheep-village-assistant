using static SheepAssistant.Core.Amf;
namespace SheepAssistant.Core;
public sealed class DemoSession(string uid) : IGameSession
{
    readonly DateTimeOffset now = DateTimeOffset.Parse("2026-12-16T00:00:00Z");
    readonly Dictionary<string, object?> slaves = Obj();
    readonly List<object?> spies = ["a", "c"];
    readonly List<object?> claims = [];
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
            "sys.get_config" => Obj(("system_simple", Obj(("slave_full_time", 1000), ("slave_catch_time", 600), ("slave_friend_price", 7), ("slave_friend_free_price", .1),
                ("bonus_fids_max_num", 10), ("bonus_fids_factor", new List<object?> { 500, 250 })))),
            "user.get" => args.TryGetValue("uid", out var f) ? Friend(Data.Id(f)) : Obj(("uid", uid), ("name", "离线角色"), ("gold", gold), ("slave_max", 3), ("visit_fids", spies.ToList()), ("bonus_fids", claims.ToList())),
            "user.get_friends" => Obj(("friends", new[] { "a", "b", "c", "d" }.Select(x => (object?)Friend(x)).ToList())),
            "user.get_slaves" => Obj(("slaves", slaves)),
            "user.get_umap" => EnterMap(Data.Id(args.Get("uid"))),
            "user.catch_slave" => Hire(Data.Id(args.Get("slave_id"))),
            "user.visit_friend" => Visit(Data.Id(args.Get("fid"))),
            _ => throw new InvalidOperationException("未知模拟请求")
        };
        return Task.FromResult(new Reply(data, now));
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
        gold -= cost; slaves.Add(id, Obj(("time", now))); return Obj(("slaves", slaves));
    }
    object Visit(string id) { if (!spies.Remove(id)) throw new InvalidOperationException("模拟目标不存在"); return Obj(("gold", 50)); }
    public void Dispose() { }
}
