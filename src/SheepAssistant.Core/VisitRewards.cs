using static SheepAssistant.Core.Amf;
using static SheepAssistant.Core.Data;

namespace SheepAssistant.Core;

internal static class VisitRewards
{
    // Flash InitLoad and FriendEveryBaseUI use bonus_fids. visit_fids is the spy list.
    static HashSet<string> ReadClaims(Reply reply, string owner)
    {
        var self = Row(reply.Data);
        if (Id(self.Get("uid")) != owner) throw new InvalidDataException("访问好友时角色 UID 不符，已停止");
        if (!self.TryGetValue("bonus_fids",out var raw))
            throw new InvalidDataException("未返回好友奖励记录，无法确认领取状态");
        var claims = new HashSet<string>();
        if (raw == null) return claims;
        foreach (var item in Data.Array(raw))
        {
            var id = Id(item);
            if (id.Length == 0 || id == owner || !claims.Add(id)) throw new InvalidDataException("好友奖励记录异常，已停止");
        }
        return claims;
    }

    public static async Task<TaskResult> RunAsync(IGameSession session, string owner, bool execute,
        Action<string> log, CancellationToken stop)
    {
        Task<Reply> Call(string method, Dictionary<string,object?>? args = null)
        {
            stop.ThrowIfCancellationRequested();
            return session.CallAsync(method,args,stop);
        }
        TaskResult Result(int count) => new(0,0,0,0) { Visits = count, Preview = !execute };

        var claims = ReadClaims(await Call("user.get"),owner);
        var config = Row(Row((await Call("sys.get_config")).Data).Get("system_simple"));
        var limit = Number(config.Get("bonus_fids_max_num"));
        if (limit is < 0 or > int.MaxValue) throw new InvalidDataException("无法确认好友奖励每日上限");
        if (claims.Count >= limit)
        {
            log($"今日访问好友奖励已达上限（{claims.Count}/{limit}）");
            return Result(0);
        }
        var friends = FriendTasks.ParseFriends((await Call("user.get_friends",Obj(("uid",owner)))).Data,owner);
        var targets = friends.Keys.Where(id => !claims.Contains(id)).Take((int)limit - claims.Count).ToArray();
        var estimate = "";
        if (config.Get("bonus_fids_factor") is List<object?> { Count: >= 2 } factors)
        {
            // The client displays a formula, not a receipt for the actual silver credited.
            var start = Number(factors[0]);
            var step = Number(factors[1]);
            if (start >= 0 && step >= 0)
            {
                decimal total = targets.Length * ((decimal)start + step * (2m * claims.Count + targets.Length - 1) / 2);
                estimate = $"，预计 {total:N0} 银币";
            }
        }
        log($"今日已领取 {claims.Count}/{limit} 份，本次可访问 {targets.Length} 位好友{estimate}");
        if (!execute) return Result(targets.Length);

        int confirmed = 0;
        foreach (var id in targets)
        {
            if (claims.Count >= limit) break;
            if (claims.Contains(id)) continue;
            var name = SafeName(friends[id].Get("name"));
            if (name.Length == 0) name = "好友 " + id;
            log($"正在访问 {name}（{confirmed + 1}/{targets.Length}）");
            var friend = Row((await Call("user.get",Obj(("uid",id)))).Data);
            if (Id(friend.Get("uid")) != id) throw new InvalidDataException("好友资料与访问目标不符，已停止");

            // FriendUIListFun checks the reward after entering the map. Never call send_hit_spy here.
            await Call("user.get_umap",Obj(("uid",id)));
            var updated = ReadClaims(await Call("user.get"),owner);
            if (!updated.IsSupersetOf(claims) || !updated.Contains(id))
                throw new InvalidOperationException($"{name} 的访问奖励未确认，已停止。请核对游戏内领取记录。");
            claims = updated;
            confirmed++;
            log($"{name} 的访问奖励已确认，今日已领取 {claims.Count}/{limit} 份");
        }
        return Result(confirmed);
    }
}
