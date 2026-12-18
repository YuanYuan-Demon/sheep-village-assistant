using static SheepAssistant.Core.Data;

namespace SheepAssistant.Core;

// PanelAwardFun.formatAward: scalar rewards plus properties[type][itemId] = quantity.
// Only consume confirmed receipts. Missing display data must never cause a write to be retried.
internal sealed class RewardLog
{
    readonly Dictionary<string, decimal> totals = new();
    int missing;

    public string Record(object? reward)
    {
        var items = new List<string>();
        void Add(string name, object? raw)
        {
            var count = Number(raw);
            if (count <= 0) return;
            items.Add($"{name} ×{count}");
            totals[name] = totals.GetValueOrDefault(name) + count;
        }

        if (reward is Dictionary<string, object?> data)
        {
            Add("经验", data.Get("experience"));
            Add("银币", data.Get("gold"));
            Add("羊币", data.Get("coin"));
            Add("积分", data.Get("invite_score"));
            Add("狼经验", data.Get("wolf_pk_experience"));
            Add("塔经验", data.Get("tower_pk_experience"));
            if (data.Get("properties") is Dictionary<string, object?> properties)
            {
                foreach (var (type, group) in properties)
                {
                    if (group is not Dictionary<string, object?> entries || !ValidKey(type)) continue;
                    foreach (var (id, quantity) in entries)
                        if (ValidKey(id)) Add(ItemName(type, id), quantity);
                }
            }
        }
        if (items.Count > 0) return string.Join("、", items);
        missing++;
        return "未获取到奖励明细";
    }

    public string Summary
    {
        get
        {
            var items = totals.Select(x => $"{x.Key} ×{x.Value}").ToList();
            if (missing > 0) items.Add($"{missing} 次未获取到奖励明细");
            return items.Count == 0 ? "" : "，收获合计：" + string.Join("、", items);
        }
    }

    static bool ValidKey(string key) => key.Length is > 0 and <= 48 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    // Local names for kill_spy_wolf_gift and help_create_mine_gift; no extra configuration request.
    static string ItemName(string type, string id) => (type, id) switch
    {
        ("card", "sl1") => "菜鸟沙漏",
        ("card", "sl2") => "初级沙漏",
        ("card", "sl3") => "中级沙漏",
        ("card", "sl4") => "高级沙漏",
        ("card", "rmbbt") => "入梦棒棒糖",
        ("card", "za_beizi_drop") => "杯子",
        ("card", "za_baozhen_drop") => "抱枕",
        ("card", "za_gangbi_drop") => "钢笔",
        ("card", "za_bitong_drop") => "笔筒",
        ("gem", "hong1") => "红宝石碎片",
        ("gem", "lv1") => "绿宝石碎片",
        ("gem", "lan1") => "蓝宝石碎片",
        ("gem", "zi1") => "紫宝石碎片",
        ("gem", "huang1") => "黄宝石碎片",
        ("snarp", "baozhatong1") => "菜鸟单兵雷",
        ("snarp", "baozhatong2") => "初级单兵雷",
        ("snarp", "baozhatong3") => "中级单兵雷",
        ("snarp", "bushoujia1") => "菜鸟捕兽夹",
        ("snarp", "bushoujia2") => "初级捕兽夹",
        ("snarp", "bushoujia3") => "中级捕兽夹",
        ("snarp", "dicicao1") => "菜鸟地刺草",
        ("snarp", "dicicao2") => "初级地刺草",
        ("snarp", "dicicao3") => "中级地刺草",
        _ => $"道具 {type}/{id}"
    };
}
