using System.Globalization;
using static SheepAssistant.Core.Amf;
using static SheepAssistant.Core.Data;

namespace SheepAssistant.Core;

internal sealed class MineExcavation : ITaskHandler
{
    public TaskKind Kind => TaskKind.MineExcavation;
    public string Title => TaskLabels.Name(Kind);
    public string Summarize(TaskResult result) => result.MineSummary;

    public void Validate(TaskSpec spec)
    {
        if (spec.Kind != Kind) throw new InvalidDataException("任务类型不匹配");
        if (spec.Options.MineHours is not (4 or 8 or 12))
            throw new InvalidDataException("请选择 4、8 或 12 小时的挖掘时间");
    }

    static Dictionary<string, object?> Owned(Reply reply, string owner, bool requireUid = false)
    {
        var row = Row(reply.Data);
        if ((requireUid || row.ContainsKey("uid")) && Id(row.Get("uid")) != owner)
            throw new InvalidDataException("矿山挖掘时角色 UID 不符，已停止");
        return row;
    }

    static DateTimeOffset? DoneTime(Dictionary<string, object?> data) => data.Get("mine") switch
    {
        null or List<object?> { Count: 0 } or Dictionary<string, object?> { Count: 0 } => null,
        Dictionary<string, object?> mine when mine.Get("done_time") is DateTimeOffset done => done,
        _ => throw new InvalidDataException("无法确认矿山完工时间，请核对游戏状态")
    };

    public async Task<TaskResult> ExecuteAsync(IGameSession session, string owner, TaskSpec spec, bool execute, Action<string> log, CancellationToken stop)
    {
        Validate(spec);
        if (Id(owner).Length == 0) throw new InvalidDataException("请先核对游戏角色");
        int hours = spec.Options.MineHours;
        var duration = TimeSpan.FromHours(hours);
        var rate = (hours / 4).ToString(CultureInfo.InvariantCulture);
        bool harvested = false;
        TaskResult Result(string message) => new(0, 0, 0, 0)
        {
            Preview = !execute,
            MineSummary = (execute ? "挖掘矿山" : "挖掘矿山预览") + " · " + (harvested ? "已领取矿山奖励，" : "") + message
        };
        Task<Reply> Call(string method, Dictionary<string, object?>? args = null)
        {
            stop.ThrowIfCancellationRequested();
            return session.CallAsync(method, args, stop);
        }
        async Task<(DateTimeOffset? Done, DateTimeOffset Now, Dictionary<string, object?> Camp)> ReadMine()
        {
            var reply = await Call("user.get_camp");
            var camp = Owned(reply, owner);
            if (!camp.ContainsKey("mine") && !camp.ContainsKey("records") && !camp.ContainsKey("manors") && !camp.ContainsKey("uid"))
                throw new InvalidDataException("营地回执缺少矿山状态");
            return (DoneTime(camp), reply.Now, camp);
        }

        async Task<bool> FinishRound(DateTimeOffset expected, bool allowDrop)
        {
            Owned(await Call("user.get"), owner, requireUid: true);
            var current = await ReadMine();
            if (current.Done != expected) return false;
            if (expected > current.Now)
            {
                if (!allowDrop) return false;
                var dropped = Owned(await Call("camp.drop_mine"), owner);
                if (!dropped.ContainsKey("mine") || DoneTime(dropped) != null || (await ReadMine()).Done != null)
                    throw new InvalidOperationException("未能确认取消挖掘，请核对游戏状态");
                log("已确认取消本轮挖掘，原进度已放弃");
                return true;
            }

            // CenterPanel.open_mine passes the existing loss record, not a target UID.
            var mine = Row(current.Camp.Get("mine"));
            bool taken = mine.Get("steal_fid") != null;
            long count = taken ? Number(mine.Get("steal_num")) : 0;
            if (count is < 0 or > int.MaxValue) throw new InvalidDataException("无法确认矿山已被取走的数量");
            var receipt = Owned(await Call("camp.harvest_mine", Obj(("isSteal", taken), ("stealNum", (int)count))), owner);
            if (!receipt.ContainsKey("mine") || DoneTime(receipt) != null)
                throw new InvalidOperationException("矿山奖励回执异常，未重新开工，请核对游戏状态");
            var after = await ReadMine();
            if (!after.Camp.ContainsKey("mine") || after.Done != null)
                throw new InvalidOperationException("未能确认矿山奖励已领取，未重新开工，请核对游戏状态");
            harvested = true;
            log("已领取矿山奖励：" + new RewardLog().Record(receipt.Get("harvest_properties")));
            return true;
        }

        var self = Owned(await Call("user.get"), owner, requireUid: true);
        var config = Row((await Call("sys.get_config")).Data);
        var campConfig = Row(config.Get("camp_system_simple"));
        var unlockLevel = Number(campConfig.Get("camp_need_user_level"));
        var level = Number(self.Get("level"));
        if (level >= 0 && level < unlockLevel)
            return Result($"营地需要 {unlockLevel} 级，已跳过");

        var initial = await ReadMine();
        var done = initial.Done;
        if (done is { } finish && finish <= initial.Now)
        {
            if (!execute) return Result($"本轮已挖完，执行时将领取矿山奖励，再检查苦工能否开工 {hours} 小时");
            if (!await FinishRound(finish, allowDrop: false)) return Result("矿山状态已变化，已跳过");
            done = null;
        }
        if (!spec.Options.RestartActiveMine && done is { } currentDone)
            return Result($"矿山正在挖掘，剩余 {Frontline.Duration(currentDone - initial.Now)}，保留当前挖掘并跳过");

        var rates = Row(campConfig.Get("mine_rate"));
        if (Number(Row(rates.Get(rate)).Get("need_time")) != hours * 60)
            throw new InvalidDataException($"当前游戏配置的挖掘时长与 {hours} 小时档不符");
        var fullTime = Number(Row(config.Get("system_simple")).Get("slave_full_time"));
        if (fullTime is < 1 or > 525600) throw new InvalidDataException("无法读取苦工工期配置");

        async Task<string[]> EligibleWorkers(bool includeWorking)
        {
            var roster = await Call("user.get_slaves");
            return Frontline.ReadWorkers(Owned(roster, owner), fullTime, roster.Now)
                .Where(w => w.Valid && w.Power > 0 && w.Expires - roster.Now >= duration &&
                    (includeWorking || w.Available(roster.Now)))
                .OrderByDescending(w => w.Power).ThenBy(w => w.Id, StringComparer.Ordinal)
                .Take(3).Select(w => w.Id).ToArray();
        }

        // Current miners may only become available after the cancellation is confirmed.
        var workers = await EligibleWorkers(includeWorking: done != null);
        if (workers.Length == 0) return Result($"没有可工作满 {hours} 小时的{(done == null ? "空闲" : "")}苦工，已跳过");
        if (!execute)
            return Result(done == null ? $"预计用 {workers.Length} 名苦工挖掘 {hours} 小时" :
                $"执行时将取消本轮挖掘，放弃原进度和奖励，再检查苦工能否开工 {hours} 小时");

        if (done is { } activeDone)
        {
            if (!await FinishRound(activeDone, allowDrop: spec.Options.RestartActiveMine))
                return Result("矿山状态已变化，已跳过");
            workers = await EligibleWorkers(includeWorking: false);
            if (workers.Length == 0)
                return Result((harvested ? "" : "本轮已取消，") + $"目前没有可工作满 {hours} 小时的空闲苦工");
        }

        if ((await ReadMine()).Done != null) return Result("矿山已有一轮挖掘，已跳过");
        var created = await Call("camp.create_mine", Obj(("rate", rate), ("slave_ids", workers)));
        var savedDone = DoneTime(Owned(created, owner));
        var confirmed = await ReadMine();
        if (!(savedDone > created.Now) || !(confirmed.Done > confirmed.Now) || confirmed.Done > savedDone)
            throw new InvalidOperationException("未能确认矿山已开工，请核对游戏状态");
        return Result($"已用 {workers.Length} 名苦工开始挖掘 {hours} 小时，剩余 {Frontline.Duration(confirmed.Done.Value - confirmed.Now)}");
    }
}
