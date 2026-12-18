using SheepAssistant.Core;
using static SheepAssistant.Core.Amf;
using static SheepAssistant.Core.Data;

static class SingleDispatchChecks
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    static void Reject(Action action, string message)
    {
        try { action(); } catch (InvalidDataException) { return; }
        throw new Exception(message);
    }

    public static async Task RunAsync(GatewayConfig config)
    {
        foreach (var mode in new[] { "ok", "cancel", "busy-second", "changed-price", "wrong-map", "wrong-owner", "lost", "wrong-rise", "wrong-team", "wrong-balance", "wrong-progress", "second-changed", "instant" })
        {
            var now = DateTimeOffset.Parse("2026-12-18T10:52:32Z");
            var gold = 1000;
            bool active = false;
            var writes = new List<string>();
            var receipts = new List<string>();
            using var stop = new CancellationTokenSource();
            object Worker(int level, int power, bool busy = false) => Obj(("lev", level), ("power", power), ("catch_time", now.AddMinutes(-10)),
                ("work_time", busy ? now.AddMinutes(2) : null));
            object Tower(string place, int level, int count)
            {
                bool sent = writes.Contains(place);
                if (sent && mode == "instant") level += count;
                return Obj(("btype", "tower"), ("bid", "shaota"), ("lev", level),
                    ("rise_lev", sent && mode != "instant" ? mode == "wrong-progress" ? 1 : count : 0),
                    ("done_time", sent && mode != "instant" ? now.AddSeconds(42) : null));
            }
            using var session = new RpcSession(config, (packet, method, attempt, token) =>
            {
                var req = Unpack(packet);
                var args = Row(Row(Data.Array(req.Value).Single()).Get("params"));
                Check(!args.ContainsKey("uid") && !args.ContainsKey("mid"), "single dispatch only uses own active map");
                object data;
                switch (method)
                {
                    case "user.get":
                        data = Obj(("uid", active && mode == "wrong-owner" ? "other" : "me"), ("mid", "m2"), ("gold", gold), ("power", 50));
                        break;
                    case "sys.get_config":
                        var type = Obj(("name", "哨塔"), ("price", new object?[] { "gold", 20 }), ("lev_max", 6),
                            ("build_cost", Obj(("a", active && mode == "changed-price" ? 15 : 10.4), ("b", 0), ("c", 0))),
                            ("build_val", Obj(("a", 2090), ("b", 0), ("c", 0))));
                        data = Obj(("system_simple", Obj(("slave_full_time", 1000), ("slave_build_max", Obj(("a", 4), ("b", 1))))),
                            ("building", Obj(("tower", Obj(("shaota", type))))));
                        break;
                    case "user.get_slaves":
                        var busy = active && mode == "busy-second" || writes.Count > 0 && mode == "second-changed";
                        data = Obj(("slaves", Obj(("a", Worker(4, 50)), ("b", Worker(12, 100)), ("c", Worker(8, 100, busy)),
                            ("d", Worker(100, 999)), ("e", Worker(2, 30, true)), ("f", Obj(("power", 80), ("catch_time", now))))));
                        break;
                    case "user.get_umap":
                        data = Obj(("umid", active && mode == "wrong-map" ? "me_m3" : "me_m2"), ("status", 0),
                            ("buildings", Obj(("1_2", Tower("1_2", 1, 2)), ("2_5", Tower("2_5", 2, 3)))));
                        break;
                    case "umap.upgrade_building":
                        var first = writes.Count == 0;
                        var place = Id(args.Get("place"));
                        writes.Add(place);
                        Check(active && attempt == 1 && !token.CanBeCanceled && place == (first ? "1_2" : "2_5") &&
                            Number(args.Get("rise_lev")) == (first ? 2 : 3) && Data.Array(args.Get("slave_ids")).Select(Id)
                            .SequenceEqual(first ? new[] { "b", "a" } : new[] { "c" }), "exact user-selected tower, team and multi-level increment");
                        if (mode == "lost") throw new ReadFailure("lost");
                        if (mode == "wrong-rise") args["rise_lev"] = 1;
                        if (mode == "wrong-team") args["slave_ids"] = new[] { "d" };
                        gold -= mode == "wrong-balance" ? 22 : first ? 21 : 31;
                        data = Obj(("done_time", now.AddSeconds(42)));
                        break;
                    default: throw new Exception(method);
                }
                return Task.FromResult(Packet(req.Response + "/onResult", "null", Obj(("method", method), ("params", args),
                    ("return_code", 0), ("server_now", now), ("data", data))));
            }, delayMs: 0);
            var state = await Frontline.ReadAsync(session, "me", default);
            var first = TowerUpgrade.Estimate(state, "1_2", 2, ["b", "a"]);
            var second = TowerUpgrade.Estimate(state, "2_5", 3, ["c"]);
            Check(first.Cost == 21 && first.Seconds == 21 && second.Cost == 31 && second.Seconds == 42, "round multi-level totals once");
            if (mode == "ok")
            {
                Reject(() => TowerUpgrade.Estimate(state, "1_2", 3, ["a", "b"]), "weakest worker limits rise");
                Reject(() => TowerUpgrade.Estimate(state, "1_2", 2, ["f"]), "missing level only allows one");
                Reject(() => TowerUpgrade.Estimate(state, "1_2", 6, ["d"]), "tower cap");
                Reject(() => TowerUpgrade.Estimate(state, "1_2", 0, ["d"]), "non-positive rise");
                Reject(() => TowerUpgrade.Estimate(state, "1_2", 1, ["e"]), "busy worker");
                Reject(() => TowerUpgrade.Estimate(state, "1_2", 1, ["b", "b"]), "duplicate worker");
                Reject(() => TowerUpgrade.Estimate(state, "1_2", 1, ["a", "b", "c", "d"]), "more than three workers");
                Reject(() => TowerUpgrade.Estimate(state with { Workers = state.Workers.Select(w => w with { Expires = now.AddSeconds(35) }).ToArray() }, "1_2", 2, ["a"]), "insufficient time");
                Reject(() => TowerUpgrade.Estimate(state with { Towers = [first.Tower with { Rise = 1, Done = now.AddHours(1) }] }, "1_2", 1, ["a"]), "busy tower");
                Reject(() => new SingleDispatch(state, [first, first], 0), "duplicate tower");
                Reject(() => new SingleDispatch(state, [first, TowerUpgrade.Estimate(state, "2_5", 1, ["a"])], 0), "worker reused");
                Reject(() => new SingleDispatch(state, [first, second], 949), "combined reserve");
            }
            var plan = new SingleDispatch(state, [first, second], 948);
            Check(writes.Count == 0 && plan.Total == 52, "preview never submits");
            active = true;
            if (mode == "cancel") stop.Cancel();
            try
            {
                await plan.ExecuteAsync(session, receipts.Add, stop.Token);
                Check(mode is "ok" or "instant" && gold == 948, "unexpected success " + mode);
            }
            catch (OperationCanceledException) when (mode == "cancel") { }
            catch (InvalidDataException) when (mode is "wrong-progress" or "wrong-balance" or "wrong-map" or "wrong-owner" or "changed-price" or "busy-second" or "second-changed") { }
            catch (InvalidOperationException) when (mode is "wrong-team" or "wrong-rise" or "lost") { }
            try { await plan.ExecuteAsync(session, receipts.Add, default); throw new Exception("confirmation reused"); }
            catch (InvalidOperationException) { }
            int expected = mode switch { "ok" or "instant" => 2, "busy-second" or "changed-price" or "wrong-map" or "wrong-owner" or "cancel" => 0, _ => 1 };
            Check(writes.Count == expected && receipts.Count == (mode == "second-changed" ? 1 : expected == 2 ? 2 : 0), "no stale writes or replays: " + mode);
        }
    }
}
