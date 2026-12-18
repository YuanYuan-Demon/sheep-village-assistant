using SheepAssistant.Core;
using static SheepAssistant.Core.Data;
using static SheepAssistant.Core.Amf;

static class FrontlineChecks
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-16T00:00:00Z");

    public static async Task RunAsync(GatewayConfig config)
    {
        foreach (var mode in new[] { "continue", "unlimited", "budget", "reserve", "expired", "no-power", "busy", "wrong-map", "wrong-owner",
            "wrong-tower", "wrong-place", "wrong-team", "wrong-cost", "missing-time", "lost", "unconfirmed", "cancel", "cancel-after" })
        {
            var now = Start;
            var gold = 1000;
            var level = 1;
            var writes = 0;
            var active = false;
            var completed = false;
            using var stop = new CancellationTokenSource();
            using var session = new RpcSession(config, (packet, method, attempt, token) =>
            {
                var req = Unpack(packet);
                var args = Row(Row(Data.Array(req.Value).Single()).Get("params"));
                Check(!args.ContainsKey("uid") && !args.ContainsKey("mid"), "own frontline must not request another map");
                object data;
                switch (method)
                {
                    case "user.get":
                        data = Obj(("uid", active && mode == "wrong-owner" ? "other" : "me"), ("mid", "m2"), ("gold", gold), ("power", 50));
                        break;
                    case "sys.get_config":
                        var type = Obj(("lev_max", 3), ("name", "tower_1^哨塔"), ("price", new object?[] { "gold", 100 }),
                            ("build_cost", Obj(("a", 20), ("b", 2.5), ("c", .1))), ("build_val", Obj(("a", 36000), ("b", 0), ("c", 0))));
                        data = Obj(("system_simple", Obj(("slave_full_time", 1000))), ("building", Obj(("tower", Obj(("shaota", type))))));
                        break;
                    case "user.get_slaves":
                        var worker = Obj(("catch_time", Start.AddMinutes(active && mode == "expired" ? -999 : -100)),
                            ("work_time", Start.AddMinutes(2)), ("slave_name", "工人甲"), ("power", active && mode == "no-power" ? 0 : 120));
                        data = Obj(("slaves", Obj(("one", worker),
                            ("short", Obj(("catch_time", Start.AddMinutes(-999)), ("power", 300), ("work_time", Start))),
                            ("bad", Obj(("power", 999), ("work_time", "invalid"))),
                            ("gone", Obj(("power", 1000), ("catch_time", Start.AddMinutes(-1000)))))));
                        break;
                    case "user.get_umap":
                        var inProgress = writes > 0 && !completed && mode != "unconfirmed";
                        var tower = Obj(("btype", "tower"), ("bid", active && mode == "wrong-tower" ? "paota" : "shaota"), ("lev", level),
                            ("rise_lev", inProgress ? 1 : 0), ("done_time", inProgress ? Start.AddMinutes(7) : null));
                        data = Obj(("umid", active && mode == "wrong-map" ? "me_m3" : "me_m2"), ("status", active && mode == "busy" ? 1 : 0),
                            ("wolf_time", Start.AddMinutes(-50)), ("wolf_cycle", 24), ("wolf_max", 3),
                            ("wolfs", Obj(("data", new[] { "w1", "w2" }))), ("buildings", Obj(("1_2", tower),
                                ("2_3", Obj(("btype", "wall"))), ("3_4", Obj(("btype", "tower"), ("bid", "shaota"), ("lev", 0),
                                    ("rise_lev", 1), ("done_time", Start.AddHours(1)))))));
                        if (active && mode == "cancel") stop.Cancel();
                        break;
                    case "umap.upgrade_building":
                        writes++;
                        Check(active && attempt == 1 && !token.CanBeCanceled && Id(args.Get("place")) == "1_2" &&
                            Number(args.Get("rise_lev")) == 1 && Data.Array(args.Get("slave_ids")).SequenceEqual(["one"]), "one selected tower and eligible workers only");
                        if (mode == "lost") throw new ReadFailure("simulated lost response");
                        if (mode == "wrong-place") args["place"] = "3_4";
                        if (mode == "wrong-team") args["slave_ids"] = new[] { "wrong" };
                        if (mode == "cancel-after") stop.Cancel();
                        gold -= mode == "wrong-cost" ? 26 : level == 1 ? 25 : 28;
                        data = mode == "missing-time" ? Obj() : Obj(("done_time", Start.AddMinutes(7)));
                        if (completed) level++;
                        break;
                    default: throw new Exception("unexpected method: " + method);
                }
                return Task.FromResult(Packet(req.Response + "/onResult", "null", Obj(("params", args), ("method", method),
                    ("return_code", 0), ("server_now", now), ("data", data))));
            }, delayMs: 0);
            var state = await Frontline.ReadAsync(session, "me", default);
            Check(state.CanDispatch && state.Wolves.Contains("2/3 波，当前波 2 只，下一波 00:22:00") &&
                state.Workers.Single(w => w.Id == "one").Describe(now).Contains("工作中，剩余 00:02:00") &&
                state.Towers.Length == 2 && state.Towers[0].Describe(now).Contains("建造中") && state.Towers[1].NextCost == 25 && writes == 0, "frontline query");
            var local = DateTimeOffset.Parse("2026-12-18T10:52:32+08:00");
            var shifted = state with { ReceivedAt = local.ToUniversalTime(), Now = local.AddHours(8) };
            var finish = shifted.EstimateLocal(shifted.Now.AddSeconds(523));
            Check(finish.ToOffset(local.Offset).ToString("HH:mm:ss") == "11:01:15" && finish - local == TimeSpan.FromSeconds(523),
                "game clock offset must not add eight hours to local completion times");
            long? budget = mode switch { "unlimited" or "reserve" => null, "budget" => 24, _ => 53 };
            var plan = new TowerDispatch(state, ["1_2"], 3, budget, mode == "reserve" ? 980 : 0, 3);
            active = true;
            if (mode == "continue")
            {
                var wait = await plan.StepAsync(session, default);
                Check(wait.CheckAfter == TimeSpan.FromSeconds(123) && writes == 0, "wait for working slave without spending");
            }
            now = Start.AddMinutes(3);
            try
            {
                var result = await plan.StepAsync(session, stop.Token);
                if (mode is "continue" or "unlimited")
                {
                    Check(result.CheckAfter != null && writes == 1 && plan.Remaining == budget - 25, "first confirmed upgrade deducts budget");
                    Check(result.Message.Contains("无上限") == (budget == null), "explicit unlimited budget status");
                    Check((await plan.StepAsync(session, default)).CheckAfter != null && writes == 1, "don't place a duplicate upgrade while busy");
                    now = Start.AddMinutes(30); completed = true; level++;
                    Check((await Frontline.ReadAsync(session, "me", default)).Wolves.Contains("3/3 波，当前波 2 只，已满"), "wolf cap");
                    Check((await plan.StepAsync(session, default)).CheckAfter == null && writes == 2 && plan.Remaining == budget - 53 && level == 3, "continue on completion and stop at cap");
                }
                else Check(mode is "budget" or "reserve" or "expired" or "no-power" or "busy" or "wrong-map" or "wrong-tower", "must fail: " + mode);
            }
            catch (InvalidDataException) when (mode is "wrong-owner" or "unconfirmed" or "wrong-cost" or "missing-time") { }
            catch (InvalidOperationException) when (mode is "lost" or "wrong-place" or "wrong-team") { }
            catch (OperationCanceledException) when (mode is "cancel" or "cancel-after") { }
            Check(plan.Stopped, mode + " must stop");
            try { await plan.StepAsync(session, default); throw new Exception("plan unexpectedly restarted"); }
            catch (InvalidOperationException) { }
            var expected = mode switch
            {
                "continue" or "unlimited" => 2,
                "wrong-place" or "wrong-team" or "lost" or "unconfirmed" or "wrong-cost" or "missing-time" or "cancel-after" => 1,
                _ => 0
            };
            Check(writes == expected, mode + " mutation count");
        }
    }
}
