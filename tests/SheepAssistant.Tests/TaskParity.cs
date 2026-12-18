using SheepAssistant.Core;
using static SheepAssistant.Core.Amf;
using static SheepAssistant.Core.Data;
static class TaskParity
{
    static void Check(bool ok,string label) { if (!ok) throw new Exception(label); }
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-16T00:00:00Z");
    public static async Task RunAsync()
    {
        var cfg = new FriendTasks.Rules(1000,600,7,.1);
        var opts = new TaskOptions { Strategy = Strategy.HighLevel };
        FriendTasks.Offer? Quote(int mins,string owner="other",int cold=0,bool allowed=true) =>
            FriendTasks.Quote(Obj(("level",60),("power",100),("can_catch",allowed),("catch_by",Obj(("uid",owner),("time",Now.AddMinutes(-mins)),("cold_time",Now.AddMilliseconds(cold))))),"me",Now,cfg,opts);
        Check(Quote(599)==null && Quote(600)?.Cost==6700 && Quote(999,"me")==null && Quote(999,allowed:false)==null,"protection and takeover");
        Check(Quote(1000)?.Cost==670 && Quote(1000,"me",1)==null && Quote(1000,"me",0)?.Cost==670,"expiry and cooldown");
        foreach (var (strategy,expected) in new[] { (Strategy.HighLevel,new[]{"b","a","d"}),(Strategy.LowLevel,new[]{"c","a","d"}),(Strategy.DiscountOnly,new[]{"a","d","c"}) })
        {
            using var scenario = new Scenario();
            scenario.Friends["c"]["power"] = 140; scenario.Friends["d"]["level"] = 70;
            await scenario.Run(new() { Strategy = strategy, Budget=20000,MinPower=0 },TaskKind.Workers);
            Check(scenario.Hired.SequenceEqual(expected),"strategy order "+strategy);
        }
        using (var scenario = new Scenario { Slots = 8, Hired = ["existing1", "existing2"] })
        {
            var fill = new TaskOptions { FillToTarget = true, MaxHires = 3, Order = HireOrder.LowLevel };
            var preview = await scenario.Run(fill, execute:false);
            Check(preview.Hires == 1 && scenario.Hired.Count == 2, "preview fills only the gap");
            Check((await scenario.Run(fill)).Hires == 1 && scenario.Hired.Last() == "d", "low level first without full price");
            scenario.AfterList = () => throw new Exception("no friend list when at or above target");
            Check((await scenario.Run(fill)).Hires == 0 && (await scenario.Run(fill with { MaxHires = 2 })).Hires == 0,
                "repeated fill skips at or above target without releasing anyone");
            scenario.AfterList = null;
            var add = await scenario.Run(fill with { FillToTarget = false, MinPower = 0, Price = HirePrice.AllowFull });
            Check(add.Hires == 3 && add.Silver > 6000 && scenario.Hired.Count == 6, "incremental count and blank budget");
        }
        using (var scenario = new Scenario { Slots = 2, Rate = .75 })
        {
            scenario.Friends["d"]["power"] = 115;
            var fill = new TaskOptions { FillToTarget = true, MaxHires = 3, Order = HireOrder.HighPower, Price = HirePrice.Discounted };
            Check((await scenario.Run(fill)).Hires == 2 && scenario.Hired.SequenceEqual(["d", "a"]),
                "power first, any discount, no full price takeover, capped by game capacity");
            scenario.Hired.Clear();
            scenario.Rate = 1;
            Check((await scenario.Run(fill)).Hires == 0, "discounts exclude ordinary full price too");
        }
        using (var scenario = new Scenario { Slots = 8 })
        {
            scenario.OnMap = _ => scenario.Hired.Add("concurrent");
            Check((await scenario.Run(new() { FillToTarget = true, MaxHires = 2 })).Hires == 1 && scenario.Hired.Count == 2,
                "stop at target if the receipt includes another new worker");
        }
        using (var scenario = new Scenario())
        {
            var waiting = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
            scenario.PendingRead = waiting.Task;
            scenario.ListRow = f => Obj(("uid",f["uid"]),("level",f["level"]),("power",f["power"]));
            var lines = new List<string>();
            var run = scenario.Run(new() { MaxHires = 1 }, TaskKind.Workers, execute:false, log:line =>
            {
                lines.Add(line);
                if (lines.Count(x => x.Contains("正在核对")) == 2)
                    waiting.TrySetResult(new Reply(scenario.Friends["b"],Now));
            });
            var result = await run.WaitAsync(TimeSpan.FromSeconds(12));
            Check(scenario.FriendReads == 2 && result.Hires == 1 && scenario.Hired.Count == 0, "slow read progress must not repeat requests or mutate");
            Check(lines.Any(x => x.Contains("1/4")) && lines.All(x => !x.Contains("间谍狼")) &&
                !TaskRegistry.Default.Resolve(TaskKind.Workers).Summarize(result).Contains("敲狼"),"worker-only progress");
        }
        using (var scenario = new Scenario())
        {
            scenario.Spy.AddRange(["a","me","stranger"]);
            var r = await scenario.Run(new());
            Check(r.Hires==2 && r.Wolves==0 && scenario.Visits.Count==0 && scenario.Hired.SequenceEqual(new[]{"a","d"}),"dedup worker task");
            var visits = await scenario.Run(new(),TaskKind.Wolves);
            Check(visits.Wolves==2 && visits.Hires==0 && scenario.Visits.SequenceEqual(["a","c"]),"dedup wolf task");
        }
        using (var scenario = new Scenario())
        {
            for (int i = 0; i < 100; i++)
                scenario.Friends["busy" + i] = Obj(("uid", "busy" + i), ("level", 90), ("power", 120),
                    ("catch_by", Obj(("uid", "other"), ("time", Now.AddMinutes(-10)))));
            scenario.Friends["d"]["can_catch"] = false;
            var preview = await scenario.Run(new(), execute:false);
            Check(preview.Hires == 1 && scenario.FriendReads == 0 && scenario.Maps.Count == 0, "complete roster previews without scanning profiles");
            var result = await scenario.Run(new() { SkipFriendMap = true });
            Check(result.Hires == 1 && scenario.Hired.Single() == "a" && scenario.FriendReads == 1 && scenario.Maps.Count == 0,
                "fast worker only rechecks the eligible target; no map or busy friend reads");
        }
        using (var scenario = new Scenario())
        {
            scenario.ListRow = f => { var copy = new Dictionary<string,object?>(f); copy.Remove("can_catch"); return copy; };
            var result = await scenario.Run(new() { Strategy = Strategy.HighLevel, Budget = 20000, MaxHires = 1 }, execute:false);
            Check(result.Hires == 1 && result.Silver == 10875 && scenario.FriendReads == 1, "incomplete takeover eligibility falls back to profile");
        }
        using (var scenario = new Scenario())
        {
            scenario.AfterList = () => { scenario.Friends["a"]["power"] = 120; scenario.Friends["d"]["can_catch"] = false; };
            var result = await scenario.Run(new() { SkipFriendMap = true });
            Check(result.Hires == 0 && scenario.FriendReads == 2 && scenario.Hired.Count == 0, "fast mode rejects price increases and unavailable workers");
        }
        using (var scenario = new Scenario())
        {
            scenario.Spy.AddRange(["a", "me", "stranger"]);
            scenario.AfterList = () => scenario.Spy.Remove("c");
            var result = await scenario.Run(new() { SkipFriendMap = true }, TaskKind.Wolves);
            Check(result.Wolves == 1 && scenario.Visits.Single() == "a" && scenario.Maps.Count == 0 && scenario.FriendReads == 0,
                "fast wolf rechecks self list but never loads a friend or map");
        }
        using (var scenario = new Scenario())
        {
            var lines = new List<string>();
            var preview = await scenario.Run(new(), execute:false, log:lines.Add);
            Check(lines.Any(s => s.Contains("预计雇佣，力量 112，1折，估价 862 银币")) &&
                TaskRegistry.Default.Resolve(TaskKind.Workers).Summarize(preview).Contains("预览"), "show discounted worker quote in preview");
            scenario.Rate = .75;
            lines.Clear();
            await scenario.Run(new() { Strategy = Strategy.HighLevel, Budget = 20000, MaxHires = 2 }, log:lines.Add);
            Check(lines.Any(s => s.Contains("已确认雇佣，力量 125，全价抢雇，估价 10875 银币")) &&
                lines.Any(s => s.Contains("已确认雇佣，力量 112，7.5折，估价 6468 银币")), "confirmed price tiers come from the actual offers");
        }
        foreach (bool fast in new[] { false, true })
        {
            using var scenario = new Scenario();
            var lines = new List<string>();
            var options = new TaskOptions { SkipFriendMap = fast };
            var handler = TaskRegistry.Default.Resolve(TaskKind.Wolves);
            var preview = await scenario.Run(options, TaskKind.Wolves, false, lines.Add);
            Check(lines.All(s => !s.Contains("收获")) && handler.Summarize(preview).Contains("预览"), "no speculative wolf rewards");
            scenario.VisitReward = id => Obj(("invite_score", id == "a" ? (object)2 : "3"), ("gold", 0), ("uid", 12345),
                ("properties", Obj(("card", Obj(("sl2", 1), ("new_item", 2))), ("snarp", Obj(("dicicao2", 1))))));
            var result = await scenario.Run(options, TaskKind.Wolves, true, lines.Add);
            Check(lines.Count(s => s.Contains("已确认敲狼，收获：积分") && s.Contains("初级沙漏 ×1")) == 2, "individual wolf rewards");
            var summary = handler.Summarize(result);
            Check(summary.Contains("收获合计：积分 ×5、初级沙漏 ×2、道具 card/new_item ×4、初级地刺草 ×2") &&
                !summary.Contains("银币") && !summary.Contains("12345"), "sum repeated drops without leaking receipt metadata");
        }
        using (var scenario = new Scenario { Slots=0 })
        {
            var r = await scenario.Run(new(),execute:false);
            var visits = await scenario.Run(new(),TaskKind.Wolves,execute:false);
            Check(r.Hires==0 && visits.Wolves==2 && scenario.Maps.Count==0 && scenario.Visits.Count==0,"full preview read only");
        }
        foreach(var opt in new[]{new TaskOptions{Budget=700},new TaskOptions{Reserve=19300}})
        {
            using var scenario = new Scenario();
            scenario.ListRow = f => Obj(("uid",f["uid"]),("level",f["level"]),("power",f["power"]));
            var r=await scenario.Run(opt);
            Check(r.Hires==1 && r.Silver==690 && r.Wolves==0 && scenario.Hired.Single()=="d","budget and reserve");
            Check(scenario.FriendReads == 2, "even without catch_by, skip profiles above budget at the cheapest rate");
        }
        using (var scenario = new Scenario { Slots = 5 })
        {
            scenario.Hired.AddRange(["existing1", "existing2"]);
            scenario.AfterList = () => scenario.Hired.Add("arrived-during-scan");
            var r = await scenario.Run(new() { FillToTarget = true, MaxHires = 3, SkipFriendMap = true });
            Check(r.Hires == 0 && scenario.Hired.Count == 3, "recheck stock before hiring if roster changed during scan");
        }
        using (var scenario = new Scenario { Rate=.2 })
        {
            var r=await scenario.Run(new()); Check(r.Hires==0 && r.Wolves==0,"discount rate changed");
        }
        using (var scenario = new Scenario())
        {
            scenario.OnMap = id => { if(id=="a") scenario.Friends["a"]["catch_by"]=scenario.Friends["b"]["catch_by"]; };
            var r=await scenario.Run(new(){MinPower=0,Budget=20000});
            Check(!scenario.Hired.Contains("a") && r.Wolves==0,"price changed after map");
        }
        using (var scenario = new Scenario())
        {
            scenario.Friends["b"]["level"]=20;
            await scenario.Run(new(){Strategy=Strategy.LowLevel,MinPower=0,MaxHires=1});
            await scenario.Run(new(){MaxWolves=1},TaskKind.Wolves);
            Check(scenario.Hired.Single()=="b" && scenario.Visits.Single()=="a","wolf ranking independent");
        }
        using (var scenario = new Scenario())
        {
            scenario.OnMap=id=> { if(id=="a") throw new ReadFailure("mock read failure"); };
            var r=await scenario.Run(new(),TaskKind.Wolves);
            Check(r.Wolves==1 && r.Skipped==1 && scenario.Visits.Single()=="c","read failure skips target");
        }
    }
    sealed class Scenario : IGameSession
    {
        public long Slots=3;
        public double Rate=.1;
        public List<object?> Spy=["a","c"];
        public List<string> Hired=[],Maps=[],Visits=[];
        public Action<string>? OnMap;
        public Func<Dictionary<string,object?>,Dictionary<string,object?>> ListRow = f => new(f);
        public Action? AfterList;
        public Func<string,object> VisitReward = _ => Obj();
        public Task<Reply>? PendingRead;
        public int FriendReads;
        public Dictionary<string,Dictionary<string,object?>> Friends = new()
        {
            ["a"]=Friend("a",70,112),["b"]=Friend("b",80,125),["c"]=Friend("c",55,95),["d"]=Friend("d",60,103)
        };
        static Dictionary<string,object?> Friend(string id,int lvl,int power) => Obj(("uid",id),("level",lvl),("power",power),("can_catch",true),("catch_by",id=="b"?Obj(("uid","other"),("time",Now.AddMinutes(-630))):Obj()));
        Dictionary<string,object?> Roster()=>Obj(("slaves",Hired.ToDictionary(x=>x,x=>(object?)Obj())));
        public Task<TaskResult> Run(TaskOptions opts,TaskKind kind=TaskKind.Workers,bool execute=true,Action<string>? log=null) => FriendTasks.RunAsync(this,"me",new TaskSpec{Kind=kind,Options=opts},execute,log ?? (_=>{}),default);
        public Task<Reply> CallAsync(string method,Dictionary<string,object?>? args,CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested(); args??=Obj(); string id=Id(args.Get("uid"));
            object data;
            switch(method)
            {
                case "sys.get_config": data=Obj(("system_simple",Obj(("slave_full_time",1000),("slave_catch_time",600),("slave_friend_price",7),("slave_friend_free_price",Rate))));break;
                case "user.get":
                    if (id.Length > 0 && ++FriendReads == 1 && PendingRead != null) return PendingRead;
                    data=id.Length>0?Friends[id]:Obj(("uid","me"),("gold",20000),("slave_max",Slots),("visit_fids",Spy.ToList()));break;
                case "user.get_friends":
                    data=Friends.Values.Append(Friends["a"]).Select(ListRow).Cast<object?>().ToList();
                    AfterList?.Invoke();
                    break;
                case "user.get_slaves": data=Roster();break;
                case "user.get_umap": Maps.Add(id); OnMap?.Invoke(id); data=Obj();break;
                case "user.catch_slave": Hired.Add(Id(args.Get("slave_id")));data=Roster();break;
                case "user.visit_friend": var fid=Id(args.Get("fid"));Visits.Add(fid);Spy.RemoveAll(x=>Equals(x,fid));data=VisitReward(fid);break;
                default:throw new InvalidOperationException(method);
            }
            return Task.FromResult(new Reply(data,Now));
        }
        public void Dispose(){}
    }
}
