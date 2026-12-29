using System.Text.RegularExpressions;

namespace SpireCompanion.Core;

/// <summary>SpireAdvisor replies arrive asynchronously. Never treat their labels as game objects or action ids.</summary>
public static class AdvisorGuidance
{
    private static bool Valid(AdvisorActionView a) =>
        !a.Banned && a.Prob is > 0 and <= 1 && !string.IsNullOrWhiteSpace(a.Label) && !a.Label.StartsWith('#');

    public static bool RequestsStep(string text) => Regex.IsMatch(text.Trim(),
        @"^(?:(?:小棉花|搭子|SpireNet)[，,\s]*)?(?:请|帮我|请帮我)?(?:按推荐)?(?:走一步|执行一步|单步执行)[。！!]*$",
        RegexOptions.IgnoreCase);

    // AssistTop executes the advisor's first row. Never promote the first surviving suggestion to a click.
    public static bool CanStep(AdvisorStatus status, GameSnapshot snapshot) => PrepareStep(status, snapshot) != null;

    public static AdvisorStep? PrepareStep(AdvisorStatus status, GameSnapshot snapshot)
    {
        if (!status.Available || !status.Connected || status.AutoPlay ||
            status.Current is not { FirstRowKnown: true, TopActions.Length: > 0 } rec ||
            snapshot.Room == null && !snapshot.CanEndTurn || snapshot.Room?.Kind == "Ui") return null;
        var top = ForSnapshot(snapshot with { Advisor = rec with { TopActions = [rec.TopActions[0]] } });
        if (top == null) return null;
        var label = GameText.Plain(top.TopActions[0].Label);
        if (snapshot.Room == null)
            return new(snapshot, label, label == "结束回合" ? "" : Play(label)[0], null);
        var option = UserDirective.UniqueOption(snapshot.Room, label);
        return option == null ? null : new(snapshot, label, "", new(snapshot, option));
    }

    private static string[] Play(string label)
    {
        var parts = Regex.Split(GameText.Plain(label), @"\s*(?:→|->|=>|对准|目标[:：])\s*");
        parts[0] = Regex.Replace(parts[0], @"^(?:打出|出牌|使用卡牌)\s*[:：]?\s*", "").Trim('「', '」', '【', '】');
        return parts;
    }

    // A short spoken preview follows the same first-row rule as the button, without issuing an action.
    public static string? Preview(GameSnapshot snapshot)
    {
        if (!snapshot.CanEndTurn || snapshot.Room is not (null or { Kind: "Ui" }) ||
            ForSnapshot(snapshot) is not { FirstRowKnown: true, TopActions.Length: > 0 } advice) return null;
        var label = GameText.Plain(advice.TopActions[0].Label);
        if (label == "结束回合") return "SpireNet 建议结束本回合。";
        var parts = Play(label);
        var costs = snapshot.Cards.Where(card => GameText.Plain(card.Name) == parts[0])
            .Select(card => card.Cost).Distinct().Take(2).ToArray();
        var energy = costs is [var cost] && int.TryParse(cost, out var n) && n >= 0 ? $"，消耗 {n} 点能量" : "";
        var target = parts.Length == 2 ? $"，目标是「{parts[1]}」" : "";
        return $"SpireNet 建议先出「{parts[0]}」{energy}{target}。";
    }

    public static AdvisorRecommendation? ForSnapshot(GameSnapshot snapshot)
    {
        if (snapshot.Advisor is not { } raw || snapshot.Teammates is { Length: > 0 }) return null;
        var options = CurrentChoiceAdvice.Options(snapshot);
        if (options.Length > 0) return ForOptions(raw, options, snapshot.Room?.Kind);
        if (snapshot.Room is not (null or { Kind: "Ui" }) || !snapshot.CanEndTurn)
            return null;
        var current = raw.TopActions.Where(Valid).Where(action =>
        {
            var label = GameText.Plain(action.Label);
            if (label == "结束回合") return snapshot.CanEndTurn;
            var parts = Play(label);
            return snapshot.Hand.Any(card => GameText.Plain(card) == parts[0])
                && (parts.Length == 1 || parts.Length == 2 &&
                    snapshot.Enemies.Any(enemy => enemy.Hp > 0 && enemy.Name == parts[1]));
        }).ToArray();
        return Validated(raw, current, current.Length > 0 && current[0] == raw.TopActions[0]);
    }

    public static AdvisorRecommendation? ForOptions(AdvisorRecommendation? raw, IReadOnlyList<RoomOptionView> options, string? kind = null)
    {
        if (raw == null) return null;
        var matches = new List<AdvisorActionView>();
        var firstMatched = false;
        var native = options.Where(o => !o.Id.StartsWith("ui:", StringComparison.Ordinal)).ToArray();
        foreach (var action in raw.TopActions.Where(Valid))
        {
            var label = GameText.Plain(action.Label);
            var name = Regex.Replace(label, @"^(?:选牌|选择卡牌|选择遗物|选择|拿取|购买|领取|抓牌|选项)\s*[:：]?\s*", "")
                .Trim('「', '」', '【', '】', '"');
            if (kind == "Rewards")
            {
                name = Regex.Replace(name, @"^(\d+)\s*金币$", "金币 $1");
                if (label == "继续 (放弃剩余奖励)") name = "离开奖励（继续）";
            }
            if (kind == "Map" && native.Length == 1 &&
                Regex.Match(label, @"^路线\s*唯一\s*·\s*(普通怪|精英|商店|休息点|宝箱|Boss|远古)（第(\d+)行）$") is { Success: true } route &&
                native[0].Detail.StartsWith($"第 {route.Groups[2].Value} 行", StringComparison.Ordinal))
                name = route.Groups[1].Value == "普通怪" ? "小怪" : route.Groups[1].Value;
            var candidates = native.Where(o => GameText.Plain(o.Name) == label || GameText.Plain(o.Name) == name ||
                o.Id == "skip" && label is "跳过" or "跳过卡牌奖励" or "跳过这张奖励").Take(2).ToArray();
            if (candidates is not [{ Locked: false } match]) continue;
            if (action == raw.TopActions[0]) firstMatched = true;
            matches.Add(action with { Label = GameText.Plain(match.Name) });
        }
        return Validated(raw, matches.ToArray(), firstMatched);
    }

    private static AdvisorRecommendation? Validated(AdvisorRecommendation raw, AdvisorActionView[] actions, bool firstMatched) =>
        actions.Length == 0 ? null : raw with
        {
            TopActions = actions,
            FirstRowKnown = raw.FirstRowKnown && firstMatched,
            WinRate = raw.WinRate is >= 0 and <= 1 ? raw.WinRate : null
        };

    public static string Summary(AdvisorRecommendation? suggestion)
    {
        if (suggestion is not { TopActions.Length: > 0 }) return "";
        var recommendations = string.Join("、", suggestion.TopActions.Take(3)
            .Select((a, i) => $"{i + 1}.{GameText.Plain(a.Label)}({a.Prob * 100:0.0}%)"));
        var winRate = suggestion.WinRate is { } wr ? $"预计胜率 {wr * 100:0.0}%。" : "";
        return $"SpireNet 策略参考：{winRate}推荐 {recommendations}";
    }
}

/// <summary>Observe only. Rechecking a pending step never calls the advisor again.</summary>
public sealed record AdvisorStep(GameSnapshot Before, string Label, string Card, ChoiceReceipt? Choice)
{
    public string? Observe(GameSnapshot after)
    {
        if (Before.Character != after.Character || after.MaxHp <= 0 || after.Teammates is { Length: > 0 }) return null;
        if (Choice != null) return Choice.Observe(after);
        if (Before.Floor != after.Floor || after.Room != null || after.CombatTurn == "无") return null;
        if (Card.Length == 0)
            return after.CombatTurn != Before.CombatTurn ? "已观察到回合阶段变化，单步结束。" : null;
        int Count(GameSnapshot s) => s.Hand.Count(c => GameText.Plain(c) == Card);
        if (after.CombatTurn != Before.CombatTurn || Count(after) >= Count(Before)) return null;
        var energy = after.Energy is { } value ? $"剩余 {value} 点能量。" : "";
        return $"「{Card}」已离开手牌。{energy}单步结束。";
    }
}
