using SheepAssistant.Core;
using static SheepAssistant.Core.Amf;
using static SheepAssistant.Core.Data;

static class MineHelpChecks
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

    public static async Task RunAsync(GatewayConfig config)
    {
        var now = DateTimeOffset.Parse("2026-12-17T00:00:00Z");
        var task = new TaskSpec { Kind = TaskKind.MineHelp };
        var handler = TaskRegistry.Default.Resolve(task.Kind);
        using (var demo = new DemoSession("owner"))
        {
            var lines = new List<string>();
            var preview = await handler.ExecuteAsync(demo, "owner", task, false, lines.Add, default);
            Check(lines.All(s => !s.Contains("收获")) && preview.RewardSummary == "", "preview does not award items");
            Check(preview is { MineHelps: 2, Preview: true } && !demo.Calls.Contains("camp.help_create_mine"), "demo mine preview is read-only");
            var executed = await handler.ExecuteAsync(demo, "owner", task, true, lines.Add, default);
            Check(lines.Any(s => s.Contains("矿山加速已确认，收获：红宝石碎片 ×1")) &&
                handler.Summarize(executed).Contains("收获合计：红宝石碎片 ×1、积分 ×2"), "mine drops and combined summary");
            var repeated = await handler.ExecuteAsync(demo, "owner", task, true, _ => { }, default);
            Check(executed.MineHelps == 2 && repeated.MineHelps == 0 && demo.Calls.Count(m => m == "camp.help_create_mine") == 2,
                "demo mine help follows persisted daily records");
        }

        foreach (var mode in new[] { "priority", "only", "empty", "preview", "cached", "stale", "full", "wrong-user", "wrong-camp", "wrong-target", "timeout", "unconfirmed", "cancel" })
        {
            var writes = new List<string>();
            var inspected = new List<string>();
            bool afterPreview = false;
            var helped = new List<object?> { "done" };
            var logs = new List<string>();
            using var stop = new CancellationTokenSource();
            using var session = new RpcSession(config, (bytes, method, _, _) =>
            {
                var request = Unpack(bytes);
                var args = Row(Row(Data.Array(request.Value)[0]).Get("params"));
                var uid = Id(args.Get("uid"));
                object data;
                switch (method)
                {
                    case "user.get":
                        data = Obj(("uid", mode == "wrong-user" ? "wrong" : "owner"), ("level", 50));
                        break;
                    case "sys.get_config":
                        data = Obj(("camp_system_simple", Obj(("create_mine_help_friends_num", mode == "full" ? 1 : 3),
                            ("create_mine_help_max", 2), ("camp_need_user_level", 20))));
                        break;
                    case "user.get_friends":
                        data = Obj(("friends", new[] { "owner", "low", "done", "inactive", "normal", "preferred", "full-mine", "expired", "preferred", "backup" }
                            .Select(friend => Obj(("uid", friend), ("name", friend), ("level", friend == "low" ? 10 : 50))).ToArray()));
                        break;
                    case "user.get_camp" when uid.Length == 0:
                        data = Obj(("records", Obj(("mine_help_friends_list", helped.ToArray()))));
                        break;
                    case "user.get_camp":
                        inspected.Add(uid);
                        if (mode == "wrong-camp") args["uid"] = "wrong";
                        if (mode == "cancel") stop.Cancel();
                        bool expired = uid == "expired" || (mode == "stale" && afterPreview && uid == "normal");
                        data = Obj(("mine", uid == "inactive" ? Obj() : Obj(("done_time", now.AddMinutes(expired ? 0 : 90)),
                            ("help", uid == "full-mine" ? new[] { "helper1", "helper2" } : System.Array.Empty<string>()))));
                        break;
                    case "camp.help_create_mine":
                        var target = Id(args.Get("fid"));
                        writes.Add(target);
                        if (mode == "timeout") throw new ReadFailure("in-flight timeout");
                        if (mode == "wrong-target") args["fid"] = "wrong";
                        if (mode != "unconfirmed") helped.Add(target);
                        data = Obj(("mine", Obj(("done_time", now.AddMinutes(30)), ("gold", 999))),
                            ("aid_reward", mode == "only" ? null : Obj(("gold", 30), ("experience", 6))));
                        break;
                    default:
                        throw new Exception("Unexpected mine RPC " + method);
                }
                return Task.FromResult(Packet(request.Response + "/onResult", "null", Obj(("method", method),
                    ("params", args), ("data", data), ("server_now", now), ("return_code", 0))));
            }, delayMs: 0);
            task.Options.MineWhitelistOnly = mode is "only" or "empty";
            task.Options.MineFriendUids = mode == "empty" ? "" : "missing， full-mine\n expired, inactive、preferred preferred owner";
            if (mode is "cached" or "stale")
            {
                task.Options.MineFriendUids = "preferred";
                await handler.ExecuteAsync(session, "owner", task, false, logs.Add, stop.Token);
                Check(inspected.SequenceEqual(["preferred", "inactive", "normal"]) && writes.Count == 0, "preview locates active mines");
                inspected.Clear();
                afterPreview = true;
            }
            try
            {
                var result = await handler.ExecuteAsync(session, "owner", task, mode != "preview", logs.Add, stop.Token);
                Check(mode is "priority" or "only" or "empty" or "preview" or "cached" or "stale" or "full", mode + " should fail");
                var expected = mode is "priority" or "preview" or "cached" or "stale" ? 2 : mode == "only" ? 1 : 0;
                Check(result.MineHelps == expected && result.Preview == (mode == "preview"), mode + " mine total");
                if (mode == "priority") Check(handler.Summarize(result).Contains("收获合计：经验 ×12、银币 ×60"), "only count aid_reward, not mine state");
                if (mode == "only") Check(logs.Any(s => s.Contains("未获取到奖励明细")), "missing reward does not invalidate confirmed mine help");
            }
            catch (InvalidDataException) when (mode is "wrong-user" or "wrong-camp") { }
            catch (InvalidOperationException) when (mode is "timeout" or "wrong-target" or "unconfirmed") { }
            catch (OperationCanceledException) when (mode == "cancel") { }

            string[] expectedWrites = mode switch
            {
                "priority" or "cached" => ["preferred", "normal"],
                "stale" => ["preferred", "backup"],
                "only" or "timeout" or "wrong-target" or "unconfirmed" => ["preferred"],
                _ => []
            };
            Check(writes.SequenceEqual(expectedWrites), mode + " mine write order");
            if (mode == "priority") Check(inspected.SequenceEqual(["full-mine", "expired", "inactive", "preferred", "normal"]),
                "inspect whitelist in configured order; ignore self, locked camps, duplicate and already-helped friends");
            if (mode == "cached") Check(inspected.SequenceEqual(["preferred", "normal"]), "whitelist before preview hits; skip inactive probes when quota is filled");
            if (mode == "stale") Check(inspected.Contains("normal") && inspected.Contains("backup"), "recheck stale hits and continue searching");
            if (mode == "only") Check(!inspected.Contains("normal"), "only-whitelist does not read other mines");
            if (mode is "wrong-target" or "timeout" or "unconfirmed") Check(!logs.Any(line => line.Contains("加速已确认") || line.Contains("收获")), mode + " cannot claim success or rewards");
        }
    }
}
