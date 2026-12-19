using System.Globalization;
using static SheepAssistant.Core.Data;

namespace SheepAssistant.Core;

public sealed record WorkerState(string Id, string Name, long Power, DateTimeOffset? FreeAt, DateTimeOffset? Expires, bool Valid)
{
    public int MaxRise { get; init; } = 1;
    public bool Available(DateTimeOffset now) => Valid && Power > 0 && Expires > now && !(FreeAt > now);

    public string Describe(DateTimeOffset now)
    {
        var status = !Valid ? "状态未知" : Expires <= now ? "工期已到，无法派工" :
            FreeAt > now ? "工作中，剩余 " + Frontline.Duration(FreeAt.Value - now) : "空闲";
        var remaining = Expires > now ? "，可用时长 " + Frontline.Duration(Expires.Value - now) : "";
        return $"{Name}　力量 {(Power < 0 ? "未知" : Power)}　{status}{remaining}";
    }
}

internal readonly record struct BuildCurve(double A, double B, double C)
{
    public double At(long level)
    {
        var value = A + B * level + C * level * level;
        return A >= 0 && B >= 0 && C >= 0 && value is > 0 and <= int.MaxValue ? value : 0;
    }
}

public sealed record TowerState(string Place, string Bid, string Name, long Level, long Rise, DateTimeOffset? Done,
    long MaxLevel, long NextCost, double NextWork, bool Valid)
{
    internal BuildCurve Cost { get; init; }
    internal BuildCurve Work { get; init; }
    public bool Busy(DateTimeOffset now) => Done > now || Rise > 0;
    public bool CanSelect => Valid && Level >= 0 && Level + Rise < MaxLevel && NextCost > 0 && NextWork > 0;
    public string Describe(DateTimeOffset now)
    {
        string status = !Valid ? "状态未知" : Done > now ?
            $"{(Level == 0 ? "建造中" : "升级中")} → {Level + Rise} 级，剩余 {Frontline.Duration(Done.Value - now)}" :
            Rise > 0 ? "等待服务器结算" : Level == MaxLevel ? "已满级" : "已建成";
        var cost = CanSelect && !Busy(now) ? $"，下一级约 {NextCost} 银币" : "";
        return $"[{Place}] {Name}　{(Level < 0 ? "?" : Level)} 级　{status}{cost}";
    }
}

public sealed record FrontlineSnapshot(string Owner, string MapId, string MapKey, DateTimeOffset Now, long Gold, long Power,
    bool CanDispatch, string Wolves, WorkerState[] Workers, TowerState[] Towers)
{
    // Game timestamps can share a clock offset. Only their differences are reliable.
    public DateTimeOffset ReceivedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset EstimateLocal(DateTimeOffset gameTime) => (ReceivedAt + (gameTime - Now)).ToLocalTime();
}

public static class Frontline
{
    public static string Duration(TimeSpan time)
    {
        var seconds = (long)Math.Ceiling(Math.Max(0, time.TotalSeconds));
        return $"{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}";
    }

    static double Coefficient(object? raw) => raw switch
    {
        int or long or double => Convert.ToDouble(raw, CultureInfo.InvariantCulture),
        string text when double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) => value,
        _ => double.NaN
    };

    // GameInfoSelfPanelFun.getCurrWolfGroupNum counts waves, not the number of wolves in a wave.
    static string Wolves(Dictionary<string, object?> map, DateTimeOffset now)
    {
        var cap = Number(map.Get("wolf_max"));
        double cycle = Coefficient(map.Get("wolf_cycle")) * 60;
        var lure = map.Get("lured_wolf") as Dictionary<string, object?>;
        var hasLure = lure?.Get("data") != null;
        var wave = hasLure ? lure : map.Get("wolfs") as Dictionary<string, object?>;
        if (map.Get("wolf_time") is not DateTimeOffset start || !(cycle is >= 1 and <= 8640000) || cap < 1)
            return "前线狼群：未取得完整波次数据";
        var elapsed = (now - start).TotalSeconds;
        var count = Math.Clamp((long)Math.Floor(elapsed / cycle), 0, cap);
        var wait = count == cap ? "已满" : "下一波 " + Duration(TimeSpan.FromSeconds((count + 1) * cycle - elapsed));
        var size = (count > 0 || hasLure) && wave?.Get("data") is List<object?> list ? $"，当前波 {list.Count} 只" : "";
        return $"前线狼群：{count}/{cap} 波{(hasLure ? "，另有引诱狼 1 波" : "")}{size}，{wait}";
    }

    static Dictionary<string, object?> Entries(Dictionary<string, object?> row, string key)
    {
        if (!row.TryGetValue(key, out var value)) throw new InvalidDataException($"状态查询缺少 {key}");
        return value is null or List<object?> { Count: 0 } ? [] : Row(value);
    }

    static string Name(object? raw, string fallback)
    {
        var name = SafeName(raw);
        if (name.Contains('^')) name = name[(name.IndexOf('^') + 1)..];
        return name.Length == 0 ? fallback : name;
    }

    static WorkerState Worker(string id, Dictionary<string, object?> row, long minutes, Dictionary<string, object?>? limits, DateTimeOffset now)
    {
        var work = row.Get("work_time");
        var level = Number(row.Get("lev"));
        var a = Number(limits?.Get("a")); var b = Number(limits?.Get("b"));
        // BuildTowerUIListFun.checkEverySlaveBuildTime applies this cap to every member, not the team total.
        int cap = level is >= 0 and <= 10000 && a > 0 && b is >= 0 and <= 10000 ? (int)(1 + level / a * b) : 1;
        DateTimeOffset? expires = row.Get("catch_time") is DateTimeOffset hired && hired <= now && minutes is > 0 and <= 525600
            ? hired.AddMinutes(minutes) : null;
        var valid = expires != null && (work is null or DateTimeOffset) && Id(id).Length > 0 &&
            (!row.ContainsKey("slave_id") || Id(row.Get("slave_id")) == id);
        return new(id, Name(row.Get("slave_name") ?? row.Get("name"), "苦工 " + SafeName(id)), Number(row.Get("power")),
            work as DateTimeOffset?, expires, valid) { MaxRise = cap };
    }

    internal static WorkerState[] ReadWorkers(Dictionary<string, object?> roster, long minutes, DateTimeOffset now,
        Dictionary<string, object?>? limits = null) =>
        Entries(roster, "slaves").Select(x => Worker(x.Key, Row(x.Value), minutes, limits, now)).ToArray();

    static BuildCurve Curve(object? raw) => raw is Dictionary<string, object?> values
        ? new(Coefficient(values.Get("a")), Coefficient(values.Get("b")), Coefficient(values.Get("c"))) : default;

    static TowerState Tower(string place, Dictionary<string, object?> row, Dictionary<string, object?>? types, DateTimeOffset now)
    {
        var bid = Id(row.Get("bid"));
        var type = types?.Get(bid) as Dictionary<string, object?>;
        var level = Number(row.Get("lev"));
        var rise = row.Get("rise_lev") == null ? 0 : Number(row.Get("rise_lev"));
        var done = row.Get("done_time") as DateTimeOffset?;
        var max = Number(type?.Get("lev_max"));
        var valid = Id(place).Length > 0 && bid.Length > 0 && level >= 0 && rise >= 0 && (row.Get("done_time") is null or DateTimeOffset) &&
            (rise == 0 || done != null) && (!(done > now) || rise > 0) && level + rise > 0;
        var next = level + rise + 1;
        var cost = type?.Get("price") is List<object?> currency && currency is ["gold", ..] ? Curve(type.Get("build_cost")) : default;
        var work = Curve(type?.Get("build_val"));
        return new(place, bid, Name(type?.Get("name"), SafeName(bid)), level, rise, done, max,
            (long)Math.Floor(cost.At(next) + .5), work.At(next), valid) { Cost = cost, Work = work };
    }

    internal static Dictionary<string, object?> Owned(Reply reply, string owner, bool requireUid = false)
    {
        var row = Row(reply.Data);
        if ((requireUid || row.ContainsKey("uid")) && Id(row.Get("uid")) != owner)
            throw new InvalidDataException("角色 UID 不符，已停止前线查询与派工");
        return row;
    }

    public static async Task<FrontlineSnapshot> ReadAsync(IGameSession session, string owner, CancellationToken stop)
    {
        if (string.IsNullOrWhiteSpace(owner)) throw new InvalidDataException("请先核对游戏角色");
        Task<Reply> Read(string method)
        {
            stop.ThrowIfCancellationRequested();
            return session.CallAsync(method, null, stop);
        }
        var self = Owned(await Read("user.get"), owner, true);
        var config = Row((await Read("sys.get_config")).Data);
        var system = config.Get("system_simple") as Dictionary<string, object?>;
        var minutes = Number(system?.Get("slave_full_time"));
        var limits = system?.Get("slave_build_max") as Dictionary<string, object?>;
        var types = (config.Get("building") as Dictionary<string, object?>)?.Get("tower") as Dictionary<string, object?>;
        var roster = Owned(await Read("user.get_slaves"), owner);
        // The Flash client uses no uid or mid to read the current player's active frontline.
        var reply = await Read("user.get_umap");
        var receivedAt = DateTimeOffset.UtcNow;
        var map = Owned(reply, owner);
        var mid = Id(self.Get("mid"));
        var key = Id(map.Get("umid"));
        var linked = mid.Length > 0 && (key == owner + "_" + mid || key == "_" + mid) &&
            (!map.ContainsKey("mid") || Id(map.Get("mid")) == mid);
        var workers = ReadWorkers(roster, minutes, reply.Now, limits);
        var towers = Entries(map, "buildings").Where(x => Equals(Row(x.Value).Get("btype"), "tower"))
            .Select(x => Tower(x.Key, Row(x.Value), types, reply.Now)).OrderByDescending(t => t.Busy(reply.Now))
            .ThenBy(t => t.Level).ThenBy(t => t.Place, StringComparer.Ordinal).ToArray();
        return new(owner, mid, key, reply.Now, Number(self.Get("gold")), Number(self.Get("power")),
            linked && Number(map.Get("status")) == 0 && Number(self.Get("power")) > 0 && Number(self.Get("gold")) >= 0,
            Wolves(map, reply.Now), workers, towers) { ReceivedAt = receivedAt };
    }
}
