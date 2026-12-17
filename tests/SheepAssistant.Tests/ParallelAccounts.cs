using SheepAssistant.Core;

static class ParallelAccounts
{
    static void Check(bool ok, string reason) { if (!ok) throw new Exception(reason); }
    static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    public static async Task CheckAsync()
    {
        await CheckInvalidAccounts();
        foreach (var mode in new[] { "success", "failure", "cancel", "restore" })
        {
            using var sessions = new AccountSessions();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var slow = new AccountProfile { Name = "same", ExpectedUid = "slow" };
            var fast = new AccountProfile { Name = "same", ExpectedUid = "fast", Tasks = [new() { Kind = TaskKind.Wolves }] };
            var slowGame = new PausedGame(mode);
            var fastGame = new DemoSession(fast.ExpectedUid);
            sessions.Attach(slow,slowGame,slow.ExpectedUid);
            sessions.Attach(fast,fastGame,fast.ExpectedUid);
            var runner = new QueueRunner(sessions);
            var finished = Signal();
            var events = new List<QueueProgress>();
            var logs = new List<(Guid Id,string Line)>();
            var run = runner.RunAsync([slow,fast],true,(p,line) => logs.Add((p.Id,line)),stop.Token,
                progress =>
                {
                    events.Add(progress);
                    if (progress.AccountId == fast.Id && progress.Phase == QueuePhase.TaskCompleted) finished.TrySetResult();
                }, async (profile,ct) =>
                {
                    if (mode == "restore" && profile.Id == slow.Id) await slowGame.Pause(ct);
                    if (profile.Id == fast.Id) await slowGame.Paused.Task.WaitAsync(ct);
                });
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check(!run.IsCompleted && fastGame.Calls.Contains("user.visit_friend"),"fast must finish while peer is paused");
            Check(!slowGame.Game.Calls.Contains("user.visit_friend"),"tasks on the same account must wait");
            try { await runner.RunAsync([fast],true,_ => {},stop.Token); throw new Exception("queue was started twice"); }
            catch (InvalidOperationException e) when (e.Message.Contains("已有任务队列")) { }
            if (mode == "cancel") stop.Cancel();
            else slowGame.Release.TrySetResult();
            try
            {
                await run;
                Check(mode is "success" or "restore","failure or cancellation must be reported");
            }
            catch (OperationCanceledException) when (mode == "cancel") { }
            catch (InvalidOperationException e) when (mode == "failure" && e.Message.Contains("失败 1 个")) { }
            var expected = mode switch { "failure" => QueuePhase.Failed, "cancel" => QueuePhase.Stopped, _ => QueuePhase.TaskCompleted };
            var last = events.Last(p => p.AccountId == slow.Id);
            Check(last.Phase == expected && last.Total == 2 && last.Completed == (expected == QueuePhase.TaskCompleted ? 2 : 0),"independent progress");
            Check(events.Last(p => p.AccountId == fast.Id) is { Completed: 1, Total: 1, Phase: QueuePhase.TaskCompleted } &&
                sessions.IsReady(fast.Id,fast.ExpectedUid),"healthy peer remains available");
            Check(logs.Any(x => x.Id == fast.Id && x.Line.Contains("敲狼完成")) &&
                logs.All(x => x.Id != fast.Id || !x.Line.Contains("雇佣")),"account logs are keyed by id");
        }
    }

    static async Task CheckInvalidAccounts()
    {
        using var sessions = new AccountSessions();
        var plan = new[] { "duplicate", "duplicate", "invalid", "healthy" }
            .Select(uid => new AccountProfile { ExpectedUid = uid }).ToArray();
        plan[2].Tasks[1].Options.MaxWolves = -1;
        var games = plan.Select(p => new DemoSession(p.ExpectedUid)).ToArray();
        for (var i = 0; i < plan.Length; i++) sessions.Attach(plan[i],games[i],plan[i].ExpectedUid);
        try
        {
            await new QueueRunner(sessions).RunAsync(plan,true,_ => {},default);
            throw new Exception("invalid accounts must be reported");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("失败 3 个")) { }
        Check(games.Take(3).All(game => game.Calls.Count == 0) && games[3].Calls.Contains("user.visit_friend"),
            "duplicate UID and invalid task parameters only block affected accounts");
    }

    sealed class PausedGame(string mode) : IGameSession
    {
        public readonly DemoSession Game = new("slow");
        public readonly TaskCompletionSource Paused = Signal(), Release = Signal();
        public async Task Pause(CancellationToken ct)
        {
            Paused.TrySetResult();
            await Release.Task.WaitAsync(ct);
        }
        public async Task<Reply> CallAsync(string method, Dictionary<string,object?>? args, CancellationToken stop)
        {
            if (method == "sys.get_config" && mode != "restore")
            {
                await Pause(stop);
                if (mode == "failure") throw new InvalidDataException("simulated failure");
            }
            return await Game.CallAsync(method,args,stop);
        }
        public void Dispose() => Game.Dispose();
    }
}
