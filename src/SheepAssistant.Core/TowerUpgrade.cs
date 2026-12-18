using static SheepAssistant.Core.Amf;
using static SheepAssistant.Core.Data;

namespace SheepAssistant.Core;

// One game order, shared by manual multi-level orders and the automatic one-level scheduler.
public sealed class TowerUpgrade
{
    internal TowerUpgrade(TowerState tower, WorkerState[] team, int levels, long cost, long seconds) =>
        (Tower, Team, Levels, Cost, Seconds) = (tower, team, levels, cost, seconds);

    public TowerState Tower { get; }
    internal WorkerState[] Team { get; }
    public int Levels { get; }
    public long Cost { get; }
    public long Seconds { get; }
    public string Description => $"{Tower.Name} [{Tower.Place}] {Tower.Level} → {Tower.Level + Levels} 级，派出 {string.Join("、", Team.Select(w => w.Name))}，消耗 {Cost} 银币";

    public static TowerUpgrade Estimate(FrontlineSnapshot state, string place, int levels, IEnumerable<string> workerIds)
    {
        var tower = state.Towers.SingleOrDefault(t => t.Place == place);
        if (!state.CanDispatch || state.Power <= 0 || tower == null || !tower.CanSelect || tower.Level < 1 || tower.Busy(state.Now))
            throw new InvalidDataException($"[{place}] 只能单次指派已建成且空闲的塔");
        if (levels is < 1 or > 10000 || tower.Level + levels > tower.MaxLevel)
            throw new InvalidDataException($"[{place}] 请输入 1 至 {tower.MaxLevel - tower.Level} 之间的升级级数");
        var ids = workerIds.ToArray();
        if (ids.Length is < 1 or > 3 || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
            throw new InvalidDataException($"[{place}] 请选择 1–3 名不同的空闲苦工");
        var team = ids.Select(id => state.Workers.SingleOrDefault(w => w.Id == id && w.Available(state.Now))
            ?? throw new InvalidDataException($"[{place}] 指定的苦工不在或已不空闲")).ToArray();
        var weakest = team.MinBy(w => w.MaxRise)!;
        if (levels > weakest.MaxRise)
            throw new InvalidDataException($"[{place}] {weakest.Name} 一次最多升 {weakest.MaxRise} 级");

        // Tower.getBuildCost/getBuildTime: round only once, after summing all levels.
        double cost = 0, work = 0;
        for (int step = 1; step <= levels; step++)
        {
            var price = tower.Cost.At(tower.Level + step);
            var value = tower.Work.At(tower.Level + step);
            if (price <= 0 || value <= 0) throw new InvalidDataException($"[{place}] 升级配置不完整");
            cost += price;
            work += value;
        }
        var seconds = (long)Math.Floor(work / (state.Power + team.Sum(w => w.Power)) + .5);
        if (cost is < .5 or > int.MaxValue || seconds > int.MaxValue) throw new InvalidDataException("升级费用或工时异常");
        foreach (var worker in team)
            if ((worker.Expires - state.Now)?.TotalSeconds <= seconds + 30)
                throw new InvalidDataException($"[{place}] {worker.Name} 剩余工期不足（需预留 30 秒），请减少级数或调整人选");
        return new(tower, team, levels, (long)Math.Floor(cost + .5), seconds);
    }

    internal void Verify(FrontlineSnapshot state)
    {
        var fresh = Estimate(state, Tower.Place, Levels, Team.Select(w => w.Id));
        if (fresh.Tower.Bid != Tower.Bid || fresh.Tower.Level != Tower.Level || fresh.Tower.MaxLevel != Tower.MaxLevel ||
            fresh.Cost != Cost || fresh.Seconds != Seconds || !Team.SequenceEqual(fresh.Team))
            throw new InvalidDataException($"[{Tower.Place}] 塔、苦工或报价已变化，请重新查询");
    }

    internal async Task<(TimeSpan Duration, DateTimeOffset LocalFinish)> SubmitAsync(IGameSession session, FrontlineSnapshot state, long reserve, CancellationToken stop)
    {
        async Task<(long Gold, DateTimeOffset Now)> Balance()
        {
            stop.ThrowIfCancellationRequested();
            var reply = await session.CallAsync("user.get", null, stop);
            var self = Frontline.Owned(reply, state.Owner, true);
            if (Id(self.Get("mid")) != state.MapId) throw new InvalidDataException("前线地图已变更");
            return (Number(self.Get("gold")), reply.Now);
        }
        var (before, now) = await Balance();
        if (Team.Any(w => !w.Available(now) || (w.Expires - now)?.TotalSeconds <= Seconds + 10))
            throw new InvalidDataException("苦工剩余工期不足，停止派工");
        if (before < 0 || before - reserve < Cost) throw new InvalidDataException("可用银币不足，停止派工");
        stop.ThrowIfCancellationRequested();
        var args = Obj(("place", Tower.Place), ("slave_ids", Team.Select(w => w.Id).ToArray()), ("rise_lev", Levels));
        var receipt = await session.CallAsync("umap.upgrade_building", args, stop);
        var receivedAt = DateTimeOffset.UtcNow;
        if (Frontline.Owned(receipt, state.Owner).Get("done_time") is not DateTimeOffset done)
            throw new InvalidDataException("升级回执缺少完工时间，请核对游戏状态");
        var (after, _) = await Balance();
        stop.ThrowIfCancellationRequested();
        var map = Frontline.Owned(await session.CallAsync("user.get_umap", null, stop), state.Owner);
        if (Id(map.Get("umid")) != state.MapKey || Row(map.Get("buildings")).Get(Tower.Place) is not Dictionary<string, object?> updated ||
            Id(updated.Get("bid")) != Tower.Bid || !Equals(updated.Get("btype"), "tower"))
            throw new InvalidDataException("升级后未找到原塔，请核对游戏状态");
        var level = Number(updated.Get("lev"));
        var rise = updated.Get("rise_lev") == null ? 0 : Number(updated.Get("rise_lev"));
        if (!(level == Tower.Level + Levels && rise == 0 || level == Tower.Level && rise == Levels && Equals(updated.Get("done_time"), done)))
            throw new InvalidDataException("升级进度未确认，请核对游戏状态");
        if (after < 0 || before - after != Cost || after < reserve)
            throw new InvalidDataException("升级已提交，但银币变动与估价不符，已停止，请核对余额");
        var duration = done - receipt.Now;
        return (duration, (receivedAt + duration).ToLocalTime());
    }
}

// A confirmation is consumed once, even if the session goes away or a receipt is lost.
public sealed class SingleDispatch
{
    readonly FrontlineSnapshot origin;
    readonly TowerUpgrade[] jobs;
    readonly long reserve;
    int used;
    public long Total { get; }
    public int Count => jobs.Length;
    public string Summary => string.Join("\n", jobs.Select(job => job.Description));

    public SingleDispatch(FrontlineSnapshot state, IEnumerable<TowerUpgrade> orders, long keepSilver)
    {
        origin = state;
        reserve = keepSilver;
        jobs = orders.ToArray();
        if (jobs.Length == 0 || jobs.Select(j => j.Tower.Place).Distinct().Count() != Count)
            throw new InvalidDataException("请选择要指派的塔，每座塔只能安排一次");
        var people = new HashSet<string>(StringComparer.Ordinal);
        foreach (var job in jobs)
        {
            job.Verify(state);
            foreach (var worker in job.Team)
                if (!people.Add(worker.Id)) throw new InvalidDataException($"{worker.Name} 不能同时指派给多座塔");
        }
        Total = jobs.Sum(j => j.Cost);
        if (reserve < 0 || state.Gold < 0 || state.Gold - reserve < Total)
            throw new InvalidDataException($"合计 {Total} 银币，扣除预留后可用银币不足");
    }

    public async Task ExecuteAsync(IGameSession session, Action<string> confirmed, CancellationToken stop)
    {
        if (Interlocked.Exchange(ref used, 1) != 0) throw new InvalidOperationException("本次指派已使用，不能再次提交");
        var remaining = Total;
        for (int i = 0; i < jobs.Length; i++)
        {
            var state = await Frontline.ReadAsync(session, origin.Owner, stop);
            if (!state.CanDispatch || state.MapKey != origin.MapKey || state.MapId != origin.MapId || state.Power != origin.Power ||
                state.Gold < 0 || state.Gold - reserve < remaining)
                throw new InvalidDataException("前线、力量或可用银币已变化，请重新查询");
            // Check the entire batch before the first write, then re-check each outstanding order.
            for (int j = i; j < jobs.Length; j++) jobs[j].Verify(state);
            var job = jobs[i];
            var result = await job.SubmitAsync(session, state, reserve + (remaining - job.Cost), stop);
            remaining -= job.Cost;
            confirmed(job.Description + (result.Duration <= TimeSpan.Zero ? "，已到完工时间" : $"，预计 {result.LocalFinish:MM-dd HH:mm:ss} 完工"));
        }
    }
}
