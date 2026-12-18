using SheepAssistant.Core;
using static SheepAssistant.Core.Amf;
using static SheepAssistant.Core.Data;

static class VisitRewardChecks
{
    static void Check(bool ok, string reason) { if (!ok) throw new Exception(reason); }

    public static async Task RunAsync(GatewayConfig config)
    {
        var spec = new TaskSpec { Kind = TaskKind.VisitRewards };
        var handler = TaskRegistry.Default.Resolve(spec.Kind);
        using var demo = new DemoSession("me");
        var result = await handler.ExecuteAsync(demo,"me",spec,true,_ => {},default);
        Check(result.Visits == 4 && !result.Preview && !demo.Calls.Contains("user.visit_friend"),"demo visits do not hit spies");
        var again = await handler.ExecuteAsync(demo,"me",spec,true,_ => {},default);
        Check(again.Visits == 0 && demo.Calls.Count(c => c == "user.get_umap") == 4, "no repeat rewards");
        using (var sessions = new AccountSessions())
        {
            var profile = new AccountProfile { ExpectedUid = "owner", Tasks = [new() { Kind = TaskKind.Wolves },spec] };
            var mixed = new DemoSession(profile.ExpectedUid);
            sessions.Attach(profile,mixed,profile.ExpectedUid);
            var messages = new List<string>();
            await new QueueRunner(sessions).RunAsync([profile],true,messages.Add,default);
            Check(mixed.Calls.Count(c => c == "user.visit_friend") == 2 && mixed.Calls.Count(c => c == "user.get_umap") == 4 &&
                mixed.Calls.IndexOf("user.get_umap") > mixed.Calls.LastIndexOf("user.visit_friend") &&
                messages.Any(s => s.Contains("本次确认领取 4 份")), "wolf task leaves all map visits to the visit reward task");
        }

        foreach (var mode in new[] { "preview","execute","full","missing","wrong-owner","wrong-friend","wrong-map","unconfirmed","cancel" })
        {
            using var stop = new CancellationTokenSource();
            var claims = new List<object?> { "a" };
            var visits = new List<string>();
            var log = new List<string>();
            int lists = 0, profiles = 0;
            using var game = new RpcSession(config,(bytes,method,attempt,ct) =>
            {
                var request = Unpack(bytes);
                var args = Row(Row(Data.Array(request.Value)[0]).Get("params"));
                var id = Id(args.Get("uid"));
                object data;
                switch (method)
                {
                    case "user.get" when id.Length == 0:
                        data = mode == "missing" ? Obj(("uid","me")) :
                            Obj(("uid",mode == "wrong-owner" ? "other" : "me"),("bonus_fids",claims));
                        break;
                    case "sys.get_config":
                        data = Obj(("system_simple",Obj(("bonus_fids_max_num",mode == "full" ? 1 : 3),
                            ("bonus_fids_factor",new object?[] { 500,250 }))));
                        break;
                    case "user.get_friends":
                        lists++;
                        data = Obj(("friends",new[] { "me","a","b","b","c","d" }.Select(x => (object?)Obj(("uid",x))).ToList()));
                        break;
                    case "user.get":
                        profiles++;
                        data = Obj(("uid",mode == "wrong-friend" ? "other" : id));
                        if (mode == "cancel") stop.Cancel();
                        break;
                    case "user.get_umap":
                        visits.Add(id);
                        if (mode == "wrong-map") args["uid"] = "wrong";
                        if (mode != "unconfirmed") claims.Add(id);
                        data = Obj(("mid","m1"));
                        break;
                    default: throw new Exception("unexpected call " + method);
                }
                return Task.FromResult(Packet(request.Response + "/onResult","null",Obj(("method",method),
                    ("params",args),("data",data),("server_now",DateTimeOffset.UtcNow),("return_code",0))));
            },0);
            try
            {
                var r = await handler.ExecuteAsync(game,"me",spec,mode != "preview",log.Add,stop.Token);
                Check(mode is "execute" or "preview" or "full",mode + " must stop");
                if (mode == "full") Check(r.Visits == 0 && lists == 0,"skip full account");
                else
                {
                    Check(r.Visits == 2 && log.Any(s => s.Contains(1750.ToString("N0"))),"remaining daily allowance and progressive award");
                    Check(r.Preview == (mode == "preview"),"distinguish preview from confirmed rewards");
                }
            }
            catch (OperationCanceledException) when (mode == "cancel") { }
            catch (InvalidDataException) when (mode is "missing" or "wrong-owner" or "wrong-friend") { }
            catch (InvalidOperationException) when (mode is "unconfirmed" or "wrong-map") { }
            string[] expected = mode switch { "execute" => ["b","c"], "unconfirmed" or "wrong-map" => ["b"], _ => [] };
            Check(visits.SequenceEqual(expected),mode + " unexpected map visits");
            if (mode == "preview") Check(profiles == 0,"preview skips friend detail and map calls");
            if (mode == "unconfirmed") Check(!log.Any(s => s.Contains("已确认")),"do not claim success on map load");
        }
    }
}
