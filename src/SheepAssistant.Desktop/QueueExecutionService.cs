using SheepAssistant.Core;
namespace SheepAssistant.Desktop;

public sealed class QueueExecutionService(AccountSessions sessions)
{
    readonly QueueRunner runner = new(sessions);
    public async Task RunAsync(AccountProfile[] snapshot, bool execute, bool demo, Action<string> log, Action<QueueProgress> report, CancellationToken ct)
    {
        if (demo)
        {
            using var isolated = new AccountSessions();
            var plan = snapshot.Where(p => p.Enabled).Select(p => p with { ExpectedUid = "demo-" + p.Id.ToString("N") }).ToArray();
            foreach (var p in plan) isolated.Attach(p,new DemoSession(p.ExpectedUid),p.ExpectedUid);
            log("离线模拟（不连接服务器，状态每轮重置）");
            await new QueueRunner(isolated).RunAsync(plan,true,log,ct,report);
        }
        else
        {
            log(execute ? "联网执行" : "联网预览（不发送写请求）");
            await runner.RunAsync(snapshot,execute,log,ct,report);
        }
    }
}
