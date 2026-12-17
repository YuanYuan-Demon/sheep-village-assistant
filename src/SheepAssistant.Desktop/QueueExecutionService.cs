using SheepAssistant.Core;
namespace SheepAssistant.Desktop;

public sealed class QueueExecutionService(AccountSessions sessions)
{
    readonly QueueRunner runner = new(sessions);
    public async Task RunAsync(AccountProfile[] snapshot, bool execute, bool demo, Action<AccountProfile,string> log,
        Action<QueueProgress> report, CancellationToken ct, Func<AccountProfile,CancellationToken,Task>? prepare = null)
    {
        if (demo)
        {
            using var isolated = new AccountSessions();
            var plan = snapshot.Where(p => p.Enabled).Select(p => p with { ExpectedUid = "demo-" + p.Id.ToString("N") }).ToArray();
            foreach (var p in plan) isolated.Attach(p,new DemoSession(p.ExpectedUid),p.ExpectedUid);
            await new QueueRunner(isolated).RunAsync(plan,true,log,ct,report);
        }
        else
        {
            await runner.RunAsync(snapshot,execute,log,ct,report,prepare);
        }
    }
}
