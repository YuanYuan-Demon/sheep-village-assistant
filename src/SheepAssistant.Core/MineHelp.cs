using System.Runtime.CompilerServices;
using static SheepAssistant.Core.Amf;
using static SheepAssistant.Core.Data;

namespace SheepAssistant.Core;

internal static class MineHelp
{
    // Reuse only the search order, never a cached permission to help. Dropped with the login session.
    sealed record PreviewHints(string Owner, HashSet<string> Uids);
    static readonly ConditionalWeakTable<IGameSession, PreviewHints> previews = new();

    static HashSet<string> HelpedFriends(Reply reply, string owner)
    {
        var camp = ReadCamp(reply, owner);
        var records = camp.Get("records");
        if (records is null or List<object?> { Count: 0 }) return [];
        var raw = Row(records).Get("mine_help_friends_list");
        var helped = new HashSet<string>(StringComparer.Ordinal);
        if (raw == null) return helped;
        foreach (var entry in Data.Array(raw))
        {
            var uid = Id(entry);
            if (uid.Length == 0 || uid == owner || !helped.Add(uid))
                throw new InvalidDataException("矿山帮助记录异常");
        }
        return helped;
    }

    static Dictionary<string, object?> ReadCamp(Reply reply, string target)
    {
        var camp = Row(reply.Data);
        if (camp.TryGetValue("uid", out var uid) && Id(uid) != target)
            throw new InvalidDataException("营地资料与目标 UID 不符");
        return camp;
    }

    static bool CanHelp(Reply reply, string friend, long helpLimit)
    {
        var raw = ReadCamp(reply, friend).Get("mine");
        if (raw is null or List<object?> { Count: 0 } or Dictionary<string, object?> { Count: 0 }) return false;
        var mine = Row(raw);
        if (mine.Get("done_time") is not DateTimeOffset done)
            throw new InvalidDataException("好友矿山缺少完工时间");
        var helpers = mine.Get("help");
        return done > reply.Now && (helpers == null || Data.Array(helpers).Count < helpLimit);
    }

    public static async Task<TaskResult> RunAsync(IGameSession session, string owner, TaskOptions options, bool execute,
        Action<string> log, CancellationToken stop)
    {
        var whitelist = options.MineWhitelist();
        var rewards = new RewardLog();
        TaskResult Result(int count) => new(0, 0, 0, 0) { MineHelps = count, Preview = !execute, RewardSummary = rewards.Summary };
        Task<Reply> Call(string method, Dictionary<string, object?>? args = null)
        {
            stop.ThrowIfCancellationRequested();
            return session.CallAsync(method, args, stop);
        }
        if (options.MineWhitelistOnly && whitelist.Length == 0)
        {
            log("矿山好友白名单为空，本次跳过");
            return Result(0);
        }
        var self = Row((await Call("user.get")).Data);
        if (Id(self.Get("uid")) != owner)
            throw new InvalidDataException("矿山加速时角色 UID 不符，已停止");
        var config = Row(Row((await Call("sys.get_config")).Data).Get("camp_system_simple"));
        var dailyLimit = Number(config.Get("create_mine_help_friends_num"));
        var helpLimit = Number(config.Get("create_mine_help_max"));
        if (dailyLimit is < 0 or > int.MaxValue || helpLimit is < 0 or > int.MaxValue)
            throw new InvalidDataException("无法读取矿山帮助次数上限");
        var campLevel = Number(config.Get("camp_need_user_level"));
        bool CampLocked(Dictionary<string, object?> player)
        {
            var level = Number(player.Get("level"));
            return level >= 0 && level < campLevel;
        }
        if (CampLocked(self))
        {
            log($"营地需要 {campLevel} 级才能开启，本次跳过");
            return Result(0);
        }
        var helped = HelpedFriends(await Call("user.get_camp"), owner);
        log($"今日已帮助 {helped.Count}/{dailyLimit} 位好友");
        if (helped.Count >= dailyLimit || helpLimit == 0) return Result(0);

        var friends = FriendTasks.ParseFriends((await Call("user.get_friends", Obj(("uid", owner)))).Data, owner);
        var prioritized = whitelist.Where(friends.ContainsKey).ToArray();
        if (prioritized.Length != whitelist.Length)
            log($"白名单有 {whitelist.Length - prioritized.Length} 个 UID 不在当前好友列表，已跳过");
        var preferred = prioritized.ToHashSet(StringComparer.Ordinal);
        var others = friends.Keys.Where(uid => !preferred.Contains(uid));
        if (!options.MineWhitelistOnly && previews.TryGetValue(session, out var hints) && hints.Owner == owner)
            others = others.OrderByDescending(hints.Uids.Contains);
        var ordered = options.MineWhitelistOnly ? prioritized : prioritized.Concat(others);
        var targets = ordered.Where(uid => !helped.Contains(uid) && !CampLocked(friends[uid])).ToArray();
        log($"准备检查 {targets.Length} 位好友的矿山");
        var available = dailyLimit - helped.Count;
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        int count = 0;
        for (int index = 0; index < targets.Length; index++)
        {
            if (execute ? helped.Count >= dailyLimit : count >= available) break;
            var uid = targets[index];
            if (helped.Contains(uid)) continue;
            if (index > 0 && index % 20 == 0) log($"正在检查第 {index + 1}/{targets.Length} 位好友的矿山");
            var camp = await Call("user.get_camp", Obj(("uid", uid)));
            if (!CanHelp(camp, uid, helpLimit)) continue;
            var name = SafeName(friends[uid].Get("name"));
            if (name.Length == 0) name = "好友 " + uid;
            if (execute)
            {
                var receipt = Row((await Call("camp.help_create_mine", Obj(("fid", uid)))).Data);
                if (receipt.Get("mine") is not Dictionary<string, object?> { Count: > 0 })
                    throw new InvalidDataException($"{name} 的矿山加速回执异常，请核对游戏状态");
                var updated = HelpedFriends(await Call("user.get_camp"), owner);
                if (!updated.IsSupersetOf(helped) || !updated.Contains(uid))
                    throw new InvalidOperationException($"{name} 的矿山加速未确认，请核对游戏内帮助记录");
                helped = updated;
                log($"{name} 的矿山加速已确认，收获：{rewards.Record(receipt.Get("aid_reward"))}");
            }
            else
            {
                candidates.Add(uid);
                log(name + " 的矿山预计可加速");
            }
            count++;
        }
        if (!execute) previews.AddOrUpdate(session, new(owner, candidates));
        return Result(count);
    }
}
