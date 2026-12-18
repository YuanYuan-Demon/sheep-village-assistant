using static SheepAssistant.Core.Amf;
using static SheepAssistant.Core.Data;

namespace SheepAssistant.Core;

public sealed record DispatchResult(string Message, TimeSpan? CheckAfter);

// A single authorization is bound to the selected map, tower positions and total budget.
// No automatic rearm after a cancellation, ambiguous write, or failed verification.
public sealed class TowerDispatch
{
    readonly string owner, mapKey, mid;
    readonly Dictionary<string, TowerState> selected;
    readonly long target, reserve;
    readonly int teamSize;
    public long Remaining { get; private set; }
    public bool Stopped { get; private set; }
    int running;

    public TowerDispatch(FrontlineSnapshot snapshot, IEnumerable<string> places, long targetLevel, long budget, long keepSilver, int workers)
    {
        owner = snapshot.Owner; mapKey = snapshot.MapKey; mid = snapshot.MapId;
        target = targetLevel; Remaining = budget; reserve = keepSilver; teamSize = workers;
        if (!snapshot.CanDispatch || snapshot.Power <= 0 || snapshot.Gold < 0) throw new InvalidDataException("当前地图或角色数据不支持自动派工");
        if (target is < 1 or > 10000 || budget <= 0 || reserve < 0 || workers is < 1 or > 3)
            throw new InvalidDataException("请填写目标等级、正数预算、非负预留和 1–3 名苦工");
        var ids = places.ToHashSet(StringComparer.Ordinal);
        selected = snapshot.Towers.Where(t => ids.Contains(t.Place) && t.CanSelect && t.Level + t.Rise < target)
            .ToDictionary(t => t.Place, StringComparer.Ordinal);
        if (ids.Count == 0 || selected.Count != ids.Count) throw new InvalidDataException("请勾选尚未达到目标等级、可以继续升级的前线塔");
    }

    public async Task<DispatchResult> StepAsync(IGameSession session, CancellationToken stop)
    {
        if (Interlocked.Exchange(ref running, 1) != 0) throw new InvalidOperationException("派工正在进行");
        try
        {
            if (Stopped) throw new InvalidOperationException("本次派工已停止，请重新确认");
            var result = await RunAsync(session, stop);
            Stopped = result.CheckAfter == null;
            return result;
        }
        catch { Stopped = true; throw; }
        finally { Volatile.Write(ref running, 0); }
    }

    async Task<DispatchResult> RunAsync(IGameSession session, CancellationToken stop)
    {
        var state = await Frontline.ReadAsync(session, owner, stop);
        if (!state.CanDispatch || state.MapKey != mapKey || state.MapId != mid || state.Power <= 0 || state.Gold < 0)
            return new("前线已变化或状态异常，停止派工", null);
        var targets = state.Towers.Where(t => selected.ContainsKey(t.Place)).ToArray();
        if (targets.Length != selected.Count || targets.Any(t => !t.Valid || t.Bid != selected[t.Place].Bid ||
            t.Level + t.Rise != selected[t.Place].Level + selected[t.Place].Rise || t.MaxLevel != selected[t.Place].MaxLevel))
            return new("选中的塔已变化，停止派工", null);
        var pending = targets.Where(t => t.Level + t.Rise < Math.Min(target, t.MaxLevel)).ToArray();
        if (pending.Length == 0) return new("选中的塔均已达到目标或已安排最后一级，停止派工", null);
        if (pending.Any(t => !t.CanSelect)) return new("缺少可靠的升级费用或工时，停止派工", null);
        var affordable = pending.Where(t => t.NextCost <= Remaining && t.NextCost <= state.Gold - reserve).ToArray();
        if (affordable.Length == 0) return new("剩余预算或可用银币不足，停止派工", null);
        var available = state.Workers.Where(w => w.Available(state.Now)).OrderByDescending(w => w.Power).ToArray();
        foreach (var tower in affordable.Where(t => !t.Busy(state.Now)).OrderBy(t => t.Level))
        {
            // Strongest first; exclude workers whose remaining contract cannot cover the whole job.
            var pool = available.ToList();
            while (pool.Count > 0)
            {
                var team = pool.Take(teamSize).ToArray();
                var power = state.Power + team.Sum(w => w.Power);
                var seconds = Math.Max(1, (long)Math.Floor(tower.NextWork / power + .5));
                if (pool.RemoveAll(w => w.Expires <= state.Now.AddSeconds(seconds + 30)) > 0) continue;
                return await SubmitAsync(session, tower, team, seconds, stop);
            }
        }
        var waits = affordable.Select(t => t.Done).Concat(state.Workers.Where(w => w.Valid && w.Expires > w.FreeAt).Select(w => w.FreeAt))
            .Where(x => x > state.Now).Select(x => (x!.Value - state.Now).TotalSeconds).ToArray();
        if (waits.Length == 0) return new("没有可用苦工或剩余工期不足，停止派工", null);
        return new("等待苦工空闲或塔完工", TimeSpan.FromSeconds(Math.Clamp(waits.Min() + 3, 30, 1800)));
    }

    async Task<DispatchResult> SubmitAsync(IGameSession session, TowerState tower, WorkerState[] team, long seconds, CancellationToken stop)
    {
        async Task<(long Gold, DateTimeOffset Now)> Balance()
        {
            stop.ThrowIfCancellationRequested();
            var reply = await session.CallAsync("user.get", null, stop);
            var self = Frontline.Owned(reply, owner, true);
            if (Id(self.Get("mid")) != mid) throw new InvalidDataException("前线地图已变更");
            return (Number(self.Get("gold")), reply.Now);
        }
        var (before, now) = await Balance();
        if (team.Any(w => !w.Available(now) || w.Expires <= now.AddSeconds(seconds + 10)))
            return new("苦工剩余工期不足，停止派工", null);
        if (before < 0 || before - reserve < tower.NextCost) return new("可用银币已变化，停止派工", null);
        stop.ThrowIfCancellationRequested();
        var args = Obj(("place", tower.Place), ("slave_ids", team.Select(w => w.Id).ToArray()), ("rise_lev", 1));
        var receipt = await session.CallAsync("umap.upgrade_building", args, stop);
        if (Frontline.Owned(receipt, owner).Get("done_time") is not DateTimeOffset done)
            throw new InvalidDataException("升级回执缺少完工时间，请核对游戏状态");
        var (after, _) = await Balance();
        stop.ThrowIfCancellationRequested();
        var map = Frontline.Owned(await session.CallAsync("user.get_umap", null, stop), owner);
        if (Id(map.Get("umid")) != mapKey || Row(map.Get("buildings")).Get(tower.Place) is not Dictionary<string, object?> updated ||
            Id(updated.Get("bid")) != tower.Bid || !Equals(updated.Get("btype"), "tower"))
            throw new InvalidDataException("升级后未找到原塔，请核对游戏状态");
        var level = Number(updated.Get("lev"));
        var rise = updated.Get("rise_lev") == null ? 0 : Number(updated.Get("rise_lev"));
        if (!(level == tower.Level + 1 && rise == 0 || level == tower.Level && rise == 1 && Equals(updated.Get("done_time"), done)))
            throw new InvalidDataException("升级进度未确认，请核对游戏状态");
        if (after < 0 || before - after != tower.NextCost || after < reserve)
            throw new InvalidDataException("升级已提交，但银币变动与估价不符，已停止，请核对余额");
        Remaining -= tower.NextCost;
        selected[tower.Place] = tower with { Level = tower.Level + 1, Rise = 0 };
        var message = $"{tower.Name} [{tower.Place}] {tower.Level} → {tower.Level + 1} 级，派出 {string.Join("、", team.Select(w => w.Name))}，消耗 {tower.NextCost} 银币，预算剩余 {Remaining}";
        if (selected.Values.All(t => t.Level + t.Rise >= Math.Min(target, t.MaxLevel)))
            return new(message + "，已安排最后一级", null);
        if (Remaining == 0) return new(message + "，总预算已用完，停止派工", null);
        var wait = selected.Count > 1 ? 30 : Math.Clamp((done - receipt.Now).TotalSeconds + 3, 30, 1800);
        return new(message, TimeSpan.FromSeconds(wait));
    }
}
