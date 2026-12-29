using System.Text.RegularExpressions;

namespace SpireCompanion.Core;

/// <summary>SpireAdvisor replies arrive asynchronously. Never treat their labels as game objects or action ids.</summary>
public static class AdvisorGuidance
{
    private static bool Valid(AdvisorActionView a) =>
        !a.Banned && a.Prob is > 0 and <= 1 && !string.IsNullOrWhiteSpace(a.Label) && !a.Label.StartsWith('#');

    // AssistTop executes the advisor's first action, not the first action left after filtering.
    public static bool CanStep(AdvisorStatus status, GameSnapshot snapshot)
    {
        if (!status.Connected || status.AutoPlay || status.Current is not { FirstRowKnown: true, TopActions.Length: > 0 } rec ||
            snapshot.Room == null && !snapshot.CanEndTurn) return false;
        return ForSnapshot(snapshot with { Advisor = rec with { TopActions = [rec.TopActions[0]] } }) != null;
    }

    public static AdvisorRecommendation? ForSnapshot(GameSnapshot snapshot)
    {
        if (snapshot.Advisor is not { } raw || snapshot.Teammates is { Length: > 0 }) return null;
        var options = CurrentChoiceAdvice.Options(snapshot);
        if (options.Length > 0) return ForOptions(raw, options);
        if (snapshot.Room is not (null or { Kind: "Ui" }) || snapshot.Hand.Length == 0 || (!snapshot.CanEndTurn && snapshot.Enemies.Length == 0))
            return null;
        var current = raw.TopActions.Where(Valid).Where(action =>
        {
            var label = GameText.Plain(action.Label);
            if (label == "结束回合") return snapshot.CanEndTurn;
            var parts = Regex.Split(label, @"\s*(?:→|->|=>|对准|目标[:：])\s*");
            var name = Regex.Replace(parts[0], @"^(?:打出|出牌|使用卡牌)\s*[:：]?\s*", "").Trim('「', '」', '【', '】');
            return snapshot.Hand.Any(card => GameText.Plain(card) == name)
                && (parts.Length == 1 || parts.Length == 2 &&
                    snapshot.Enemies.Any(enemy => enemy.Hp > 0 && enemy.Name == parts[1]));
        }).ToArray();
        return Validated(raw, current);
    }

    public static AdvisorRecommendation? ForOptions(AdvisorRecommendation? raw, IReadOnlyList<RoomOptionView> options)
    {
        if (raw == null) return null;
        var matches = new List<AdvisorActionView>();
        foreach (var action in raw.TopActions.Where(Valid))
        {
            var label = GameText.Plain(action.Label);
            var name = Regex.Replace(label, @"^(?:选牌|选择卡牌|选择遗物|选择|拿取|购买|领取|抓牌|选项)\s*[:：]?\s*", "")
                .Trim('「', '」', '【', '】', '"');
            var candidates = options.Where(o => !o.Id.StartsWith("ui:", StringComparison.Ordinal) &&
                (GameText.Plain(o.Name) == label || GameText.Plain(o.Name) == name ||
                 o.Id == "skip" && label is "跳过" or "跳过卡牌奖励" or "跳过这张奖励")).Take(2).ToArray();
            if (candidates is not [{ Locked: false } match]) continue;
            matches.Add(action with { Label = GameText.Plain(match.Name) });
        }
        return Validated(raw, matches.ToArray());
    }

    private static AdvisorRecommendation? Validated(AdvisorRecommendation raw, AdvisorActionView[] actions) =>
        actions.Length == 0 ? null : raw with
        {
            TopActions = actions,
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
