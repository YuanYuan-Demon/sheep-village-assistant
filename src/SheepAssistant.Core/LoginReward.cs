using static SheepAssistant.Core.Data;

namespace SheepAssistant.Core;

// Keep the offer tied to the exact self lookup that verified this session, never a friend's user.get.
public sealed class LoginIdentity
{
    public string Uid { get; }
    public string Name { get; }
    internal IGameSession Session { get; }
    internal DateTimeOffset Now { get; }
    internal List<object?>? Rewards { get; }

    internal LoginIdentity(IGameSession session, Reply reply)
    {
        var self = Row(reply.Data);
        Uid = Id(self.Get("uid"));
        if (Uid.Length == 0) throw new InvalidDataException("无法核对游戏 UID");
        Name = SafeName(self.Get("name"));
        Session = session;
        Now = reply.Now;
        if (self.Get("everyday_gift_list") is Dictionary<string, object?> gift)
            Rewards = gift.Get("hit_gift") as List<object?>;
    }

    public void Deconstruct(out string uid, out string name) => (uid, name) = (Uid, Name);
}

public sealed partial class AccountSessions
{
    readonly Dictionary<string, DateOnly> loginRewardAttempts = new();

    public async Task ClaimLoginRewardAsync(AccountProfile profile, LoginIdentity login, Action<string>? log, CancellationToken stop)
    {
        // LoginEveryDayAwardRandomFun: hit_gift is already selected; miss_gift is for display only.
        if (login.Rewards is not { Count: > 0 } rewards || rewards.Any(x => x is not Dictionary<string, object?>)) return;
        var day = DateOnly.FromDateTime(login.Now.ToOffset(TimeSpan.FromHours(8)).DateTime);
        lock (attachLock)
        {
            if (stop.IsCancellationRequested || profile.ExpectedUid != login.Uid || !IsCurrent(profile.Id, login.Uid, login.Session)) return;
            if (loginRewardAttempts.TryGetValue(login.Uid, out var last) && last >= day) return;
            loginRewardAttempts[login.Uid] = day;
        }

        try
        {
            var receipt = await login.Session.CallAsync("user.everyday_gift", null, stop);
            if (receipt.Data is not (true or Dictionary<string, object?> or List<object?>) && Number(receipt.Data) <= 0)
                throw new InvalidDataException("登录奖励回执无效");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // RpcSession only honors cancellation before dispatching a write.
            lock (attachLock)
                if (loginRewardAttempts.GetValueOrDefault(login.Uid) == day) loginRewardAttempts.Remove(login.Uid);
            return;
        }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException or ReadFailure)
        {
            log?.Invoke("每日登录奖励领取结果未确认，请核对游戏状态，未自动重试。");
            return;
        }
        var details = new RewardLog();
        foreach (var item in rewards) details.Record(item);
        log?.Invoke("已领取每日登录奖励" + details.Summary);
    }
}
