using SheepAssistant.Core;
using static SheepAssistant.Core.Amf;
using static SheepAssistant.Core.Data;

static class LoginRewardChecks
{
    static void Check(bool ok, string reason) { if (!ok) throw new Exception(reason); }

    public static async Task RunAsync(GatewayConfig config)
    {
        var profile = new AccountProfile { ExpectedUid = "owner", Tasks = [new() { Kind = TaskKind.VisitRewards }] };
        var offer = Obj(("hit_gift", new object[] { Obj(("gold", 25)), Obj(("gold", 10)) }),
            ("miss_gift", new object[] { Obj(("coin", 999)) }));
        object? gift = offer;
        var now = DateTimeOffset.Parse("2026-12-16T15:59:59Z");
        var calls = new List<string>();
        var logs = new List<string>();
        var mode = "ok";
        using var sessions = new AccountSessions();
        using var stop = new CancellationTokenSource();
        var game = new RpcSession(config, (packet, method, attempt, token) =>
        {
            calls.Add(method);
            var req = Unpack(packet);
            var args = Row(Row(Data.Array(req.Value)[0]).Get("params"));
            object data;
            switch (method)
            {
                case "user.get":
                    data = Obj(("uid", profile.ExpectedUid), ("everyday_gift_list", gift), ("bonus_fids", null));
                    break;
                case "sys.get_config":
                    data = Obj(("system_simple", Obj(("bonus_fids_max_num", 0))));
                    break;
                case "user.everyday_gift":
                    Check(attempt == 1 && !token.CanBeCanceled && args.Count == 3 && args.ContainsKey("actionID") &&
                        args.ContainsKey("pf") && args.ContainsKey("xc_publish"), "daily claim has no business parameters and waits for receipt");
                    if (mode == "lost") throw new ReadFailure("lost receipt");
                    data = mode == "zero" ? 0 : true;
                    break;
                default: throw new Exception("unexpected method " + method);
            }
            return Task.FromResult(Packet(req.Response + "/onResult", "null", Obj(("method", method), ("params", args),
                ("data", data), ("server_now", now), ("return_code", 0))));
        }, delayMs: 0);
        sessions.Attach(profile, game, profile.ExpectedUid);
        var queue = new QueueRunner(sessions);
        Task Run(bool execute) => queue.RunAsync([profile], execute, logs.Add, stop.Token);
        int Claims() => calls.Count(m => m == "user.everyday_gift");

        await Run(false);
        foreach (var unavailable in new object?[] { null, Obj(), Obj(("hit_gift", new object[0])), Obj(("hit_gift", "bad")) })
        {
            gift = unavailable;
            await Run(true);
        }
        Check(Claims() == 0, "preview and absent or malformed offers must not claim");
        gift = offer;
        var identity = await sessions.IdentifyAsync(game, default);
        await sessions.ClaimLoginRewardAsync(profile, identity, logs.Add, new CancellationToken(true));
        Check(Claims() == 0, "canceled login must not claim");
        calls.Clear();
        await Run(true);
        Check(calls.SequenceEqual(["user.get", "user.everyday_gift", "user.get", "sys.get_config"]) &&
            logs.Any(s => s.Contains("已领取每日登录奖励") && s.Contains("银币 ×35") && !s.Contains("羊币")),
            "claim after identity verification before tasks, reporting only hit_gift");
        await Run(true);
        Check(Claims() == 1, "same-day stale offer not replayed");
        now = now.AddSeconds(1);
        await Run(true);
        Check(Claims() == 2, "next server day on the same session");

        foreach (var failure in new[] { "lost", "zero" })
        {
            mode = failure;
            logs.Clear(); calls.Clear(); now = now.AddDays(1);
            await Run(true);
            await Run(true);
            Check(Claims() == 1 && logs.Count(s => s.Contains("领取结果未确认")) == 1 && !logs.Any(s => s.Contains("已领取每日登录奖励")),
                "unconfirmed login reward does not retry, report success or block tasks: " + failure);
        }
        var wrong = new DemoSession("other", loginRewardAvailable: true);
        sessions.Attach(profile, wrong, profile.ExpectedUid);
        try { await sessions.SwitchAsync(profile, default, claimLoginReward: true); throw new Exception("expected UID mismatch"); }
        catch (SessionIdentityMismatch) { }
        Check(wrong.Calls.SequenceEqual(["user.get"]), "wrong account must not receive a claim");
    }
}
