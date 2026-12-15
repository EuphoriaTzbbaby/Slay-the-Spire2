using System.Text;
using System.Text.RegularExpressions;

namespace SpireCompanion.Core;

/// <summary>Human-readable "what is on screen right now", placed before the JSON so the model cannot miss it.</summary>
public static class SnapshotBrief
{
    public static string Describe(GameSnapshot snapshot)
    {
        var text = new StringBuilder();
        text.Append($"场景：{snapshot.Scene}；角色：{snapshot.Character}；A{snapshot.Ascension} 第 {snapshot.Floor} 层；HP {snapshot.Hp}/{snapshot.MaxHp}；金币 {snapshot.Gold}。");
        if (snapshot.Room is { } room)
        {
            text.Append($"当前界面：{room.Kind}「{room.Title}」");
            if (room.Options.Length > 0)
            {
                text.Append("；选项：");
                foreach (var option in room.Options.Take(8))
                    text.Append($"「{option.Name}」({Trim(option.Detail, 40)})").Append(option.Locked ? "[不可用]" : "").Append(' ');
            }
        }
        if (snapshot.Hand.Length > 0) text.Append($"；手牌：{string.Join("、", snapshot.Hand)}");
        if (snapshot.Cards.Length > 0)
            text.Append($";手牌效果：{string.Join(" | ", snapshot.Cards.Take(8).Select(card => $"{card.Name}：{Trim(card.Text, 60)}"))}");
        if (snapshot.Enemies.Length > 0)
        {
            text.Append($"；敌人：{string.Join("、", snapshot.Enemies.Select(enemy => $"{enemy.Name} {enemy.Hp}/{enemy.MaxHp}" + (enemy.Intent.Length > 0 ? $"[意图:{enemy.Intent}]" : "")))}");
            var incoming = EstimateIncomingDamage(snapshot.Enemies);
            if (incoming > 0)
            {
                var gap = Math.Max(0, incoming - snapshot.Block);
                text.Append($"（预计总来伤约 {incoming}，当前格挡 {snapshot.Block}，防线缺口 {gap}）");
            }
        }
        if (snapshot.Teammates is { Length: > 0 } mates)
        {
            text.Append("；队友：");
            text.Append(string.Join(" | ", mates.Select(m =>
                $"{m.Character} HP {m.Hp}/{m.MaxHp} 格挡 {m.Block}" +
                (m.Energy is { } e ? $" 能量 {e}" : "") +
                (m.EndedTurn ? "[已结束回合]" : "[行动中]") +
                (m.Hand.Length > 0 ? $" 手牌({string.Join("、", m.Hand.Take(8))})" : ""))));
        }
        if (snapshot.Deck.Length > 0)
            text.Append($"；牌组 {snapshot.Deck.Length} 张（{string.Join("、", snapshot.Deck.Take(12).Select(card => card.Name))}）");
        if (snapshot.Advisor is { } advisor)
        {
            text.Append("；SpireNet 策略参考：");
            if (advisor.WinRate is { } wr) text.Append($"胜率 {wr * 100:0.0}% ");
            if (advisor.Value is { } val) text.Append($"估值 {val:+0.00;-0.00;0.00} ");
            if (advisor.TopActions.Length > 0)
            {
                text.Append("推荐 ");
                text.Append(string.Join("、", advisor.TopActions.Take(3)
                    .Select((a, i) => $"{i + 1}.{a.Label}({a.Prob * 100:0.0}%){(a.Banned ? "[UXGuard禁]" : "")}")));
            }
        }
        return text.ToString();
    }

    private static int EstimateIncomingDamage(EnemyView[] enemies)
    {
        int total = 0;
        foreach (var enemy in enemies)
        {
            if (string.IsNullOrWhiteSpace(enemy.Intent)) continue;
            foreach (Match m in Regex.Matches(enemy.Intent, @"(\d+)\s*[x×*]\s*(\d+)"))
            {
                if (int.TryParse(m.Groups[1].Value, out var dmg) && int.TryParse(m.Groups[2].Value, out var hits))
                    total += dmg * hits;
            }
            if (!Regex.IsMatch(enemy.Intent, @"\d+\s*[x×*]\s*\d+") &&
                Regex.IsMatch(enemy.Intent, @"攻击|Attack|伤害", RegexOptions.IgnoreCase))
            {
                var single = Regex.Match(enemy.Intent, @"\d+");
                if (single.Success && int.TryParse(single.Value, out var dmg)) total += dmg;
            }
        }
        return total;
    }

    private static string Trim(string value, int limit) => value.Length <= limit ? value : value[..limit] + "…";
}
