using SheepAssistant.Core;
using static SheepAssistant.Core.Amf;
using static SheepAssistant.Core.Data;

static class MineExcavationChecks
{
    static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    public static async Task RunAsync(GatewayConfig config)
    {
        var old = System.Text.Json.JsonSerializer.Deserialize<TaskOptions>("""{"AskToRestartMine":true,"MineHours":12}""");
        Check(old is { RestartActiveMine: false, MineHours: 12 }, "old prompt preference does not authorize automatic restart");
        foreach (var mode in new[] { "idle", "preview-idle", "keep", "preview-active",
            "restart", "completed", "finished-before-drop", "changed-before-drop", "no-workers", "no-workers-after-drop",
            "preview-completed", "harvest-partial", "harvest-no-workers", "harvest-timeout", "harvest-not-confirmed",
            "harvest-wrong-echo", "harvest-changed", "harvest-wrong-owner", "harvest-no-details", "harvest-bad-receipt",
            "drop-not-confirmed", "drop-timeout", "wrong-user" })
        {
            var started = DateTimeOffset.Parse("2026-12-16T00:00:00Z");
            var now = started;
            DateTimeOffset? done = mode is "idle" or "preview-idle" ? null :
                mode is "completed" or "preview-completed" || mode.StartsWith("harvest-", StringComparison.Ordinal) ? now : now.AddHours(3);
            var initialDone = done;
            bool dropped = false;
            int identityReads = 0;
            var writes = new List<string>();
            var logs = new List<string>();
            var task = new TaskSpec { Kind = TaskKind.MineExcavation, Options = new()
            {
                MineHours = 8,
                RestartActiveMine = mode is not ("keep" or "completed" or "harvest-no-workers")
            }};

            Dictionary<string, object?> Mine()
            {
                if (done == null) return Obj();
                var mine = Obj(("done_time", done));
                if (mode == "harvest-partial" && identityReads == 2 && done <= now)
                {
                    mine["steal_fid"] = "lord";
                    mine["steal_num"] = "2";
                }
                return mine;
            }
            Dictionary<string, object?> Worker(int power, int minutesAgo, DateTimeOffset work) =>
                Obj(("power", power), ("catch_time", started.AddMinutes(-minutesAgo)), ("work_time", work));
            using var session = new RpcSession(config, (bytes, method, _, _) =>
            {
                var packet = Unpack(bytes);
                var args = Row(Row(Data.Array(packet.Value)[0]).Get("params"));
                if (method == "user.get" && ++identityReads == 2)
                {
                    if (mode == "finished-before-drop") now = done!.Value;
                    if (mode == "changed-before-drop") done = done!.Value.AddMinutes(-20);
                    if (mode == "harvest-changed") done = now.AddHours(2);
                }
                object data = method switch
                {
                    "user.get" => Obj(("uid", mode == "wrong-user" || (mode == "harvest-wrong-owner" && identityReads == 2) ? "wrong" : "owner"), ("name", "角色"), ("level", 50)),
                    "sys.get_config" => Obj(("system_simple", Obj(("slave_full_time", 1000))),
                        ("camp_system_simple", Obj(("camp_need_user_level", 5), ("mine_rate", Obj(("2", Obj(("need_time", 480)))))))),
                    "user.get_camp" => Obj(("mine", Mine())),
                    "user.get_slaves" => Obj(("slaves", mode is "no-workers" or "harvest-no-workers" || (mode == "no-workers-after-drop" && dropped)
                        ? Obj() : Obj(("miner", Worker(200, 60, dropped ? now : initialDone ?? now)),
                            ("busy", Worker(300, 60, now.AddHours(5))),
                            ("expiring", Worker(400, 600, now))))),
                    "camp.harvest_mine" => Harvest(args),
                    "camp.drop_mine" => Drop(),
                    "camp.create_mine" => Create(args),
                    _ => throw new Exception("Unexpected mine call " + method)
                };
                return Task.FromResult(Packet(packet.Response + "/onResult", "null", Obj(("method", method), ("params", args),
                    ("data", data), ("server_now", now), ("return_code", 0))));
            }, delayMs: 0);

            object Harvest(Dictionary<string, object?> args)
            {
                writes.Add("harvest");
                bool taken = mode == "harvest-partial";
                Check(identityReads == 2 && done <= now && args.Count == 5 && Equals(args.Get("isSteal"), taken) &&
                    Number(args.Get("stealNum")) == (taken ? 2 : 0), "harvest uses verified own mine and latest loss record");
                if (mode == "harvest-timeout") throw new ReadFailure("lost receipt");
                if (mode == "harvest-wrong-echo") args["stealNum"] = 99;
                if (mode == "harvest-bad-receipt") return Obj(("mine", Mine()));
                if (mode != "harvest-not-confirmed") done = null;
                if (mode == "harvest-no-details") return Obj(("mine", Obj()));
                var rewards = Obj(("properties", Obj(("gem", Obj(("lan1", 1), ("huang1", 2))))));
                return Obj(("mine", Obj()), ("harvest_properties", rewards));
            }
            object Drop()
            {
                writes.Add("drop");
                if (mode == "drop-timeout") throw new ReadFailure("in-flight timeout");
                dropped = true;
                if (mode != "drop-not-confirmed") done = null;
                return Obj(("mine", Obj()));
            }
            object Create(Dictionary<string, object?> args)
            {
                writes.Add("create");
                Check(done == null && Equals(args.Get("rate"), "2") &&
                    Data.Array(args.Get("slave_ids")).SequenceEqual(new object?[] { "miner" }), "mine create payload and worker filter");
                done = now.AddHours(8);
                return Obj(("mine", Mine()));
            }

            var handler = TaskRegistry.Default.Resolve(task.Kind);
            var preview = mode.StartsWith("preview", StringComparison.Ordinal);
            var shouldFail = mode is "drop-not-confirmed" or "drop-timeout" or "wrong-user" or "harvest-wrong-owner"
                or "harvest-timeout" or "harvest-wrong-echo" or "harvest-not-confirmed" or "harvest-bad-receipt";
            try
            {
                var result = await handler.ExecuteAsync(session, "owner", task, !preview, logs.Add, default);
                Check(!shouldFail && result.Preview == preview && result.MineSummary.Length > 0, mode + " mine outcome");
                if (mode == "keep") Check(result.MineSummary.Contains("保留当前挖掘并跳过"), "unchecked mine skips an active excavation");
                if (mode == "preview-active") Check(result.MineSummary.Contains("执行时将取消本轮挖掘"), "active mine preview shows automatic restart");
                if (mode == "preview-completed") Check(result.MineSummary.Contains("将领取矿山奖励"), "preview reports available reward");
                if (mode is "completed" or "harvest-partial" or "finished-before-drop" or "harvest-no-workers")
                    Check(result.MineSummary.Contains("已领取矿山奖励") && logs.Any(line => line.Contains("蓝宝石碎片 ×1") &&
                        line.Contains("黄宝石碎片 ×2")), mode + " reports confirmed mine contents");
                if (mode == "harvest-no-details") Check(logs.Any(line => line.Contains("未获取到奖励明细")), "missing details do not cause a retry");
                if (mode == "no-workers-after-drop") Check(result.MineSummary.Contains("本轮已取消"), "partial restart outcome");
            }
            catch (Exception ex) when (shouldFail && ex is InvalidOperationException or InvalidDataException) { }

            string[] expectedWrites = mode switch
            {
                "idle" => ["create"],
                "restart" => ["drop", "create"],
                "completed" or "harvest-partial" or "finished-before-drop" or "harvest-no-details" => ["harvest", "create"],
                "harvest-no-workers" or "harvest-timeout" or "harvest-wrong-echo" or "harvest-not-confirmed" or "harvest-bad-receipt" => ["harvest"],
                "no-workers-after-drop" or "drop-not-confirmed" or "drop-timeout" => ["drop"],
                _ => []
            };
            Check(writes.SequenceEqual(expectedWrites), mode + " mine write sequence");
            if (shouldFail || preview) Check(!logs.Any(line => line.Contains("已领取矿山奖励")), mode + " no false confirmation");
            if (mode == "restart") Check(logs.Any(line => line.Contains("原进度已放弃")) && done == now.AddHours(8), "restart uses new duration");
        }

        using var demo = new DemoSession("owner");
        await demo.CallAsync("user.catch_slave", Obj(("slave_id", "a")), default);
        var repeat = new TaskSpec { Kind = TaskKind.MineExcavation, Options = new() { RestartActiveMine = true } };
        var repeatedHandler = TaskRegistry.Default.Resolve(repeat.Kind);
        foreach (var hours in new[] { 4, 8, 12 })
        {
            repeat.Options.MineHours = hours;
            var result = await repeatedHandler.ExecuteAsync(demo, "owner", repeat, true, _ => { }, default);
            Check(result.MineSummary.Contains($"开始挖掘 {hours} 小时"), "enabled mine restarts on each execution");
        }
        Check(demo.Calls.Where(m => m is "camp.drop_mine" or "camp.create_mine")
            .SequenceEqual(["camp.create_mine", "camp.drop_mine", "camp.create_mine", "camp.drop_mine", "camp.create_mine"]),
            "repeated mine execution writes once per step");
    }
}
