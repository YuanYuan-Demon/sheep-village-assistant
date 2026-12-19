namespace SheepAssistant.Core;

// Local wall-clock schedule. A missed window is not replayed.
public sealed record DailySchedule
{
    public bool Enabled { get; init; }
    public TimeOnly At { get; init; } = new(8, 0);
    public bool RestoreSavedAccounts { get; init; }
    public DateOnly? DueDay(DateTime localNow)
    {
        if (!Enabled) return null;
        var due = localNow.Date + At.ToTimeSpan();
        if (localNow < due) due = due.AddDays(-1);
        return localNow < due.AddMinutes(5) ? DateOnly.FromDateTime(due) : null;
    }
    public bool IsDue(DateTime localNow) => DueDay(localNow).HasValue;
}
public static class TaskLabels
{
    public static string Name(TaskKind k) => k switch
    {
        TaskKind.Workers => "抓苦工",
        TaskKind.Wolves => "敲间谍狼",
        TaskKind.VisitRewards => "访问好友奖励",
        TaskKind.MineHelp => "好友矿山加速",
        TaskKind.MineExcavation => "挖掘矿山",
        _ => "未知任务"
    };
    public static string Name(HireOrder order) => order switch
    {
        HireOrder.HighLevel => "高等级", HireOrder.LowLevel => "低等级", HireOrder.HighPower => "高力量", _ => "未知顺序"
    };
    public static string Name(HirePrice price) => price switch
    {
        HirePrice.Discounted => "仅折扣", HirePrice.AllowFull => "接受全价", _ => "未知价格"
    };
}
