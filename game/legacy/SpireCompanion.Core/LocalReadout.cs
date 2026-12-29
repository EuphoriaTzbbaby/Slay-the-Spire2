using System.Text.RegularExpressions;

namespace SpireCompanion.Core;

/// <summary>Short, read-only answers shared by the active player and the paired teammate.</summary>
public static class LocalReadout
{
    public static string? Answer(GameSnapshot snapshot, string question)
    {
        var text = Regex.Replace(question.Trim(), @"[\s，。？！,.?!]", "");
        if (text.Length is 0 or > 60) return null;
        if (Regex.IsMatch(text, @"^(?:我|我们|你)?(?:现在|这回合|当前)?(?:下一步怎么打|下一步打什么|下一张打什么|该出哪张牌?|先出哪张牌?|先打哪张牌?|怎么出牌)$"))
            return AdvisorGuidance.Preview(snapshot);
        if (Regex.IsMatch(text, @"^(?:请|帮我)?(?:看看|看下|告诉我|说说|读一下)?(?:现在|当前)?(?:这几张牌|这三张牌|这[一二三四五六七八九十\d]张牌?|候选牌|奖励|选项|卡牌奖励)(?:分别)?(?:有哪[几些]张牌?|有哪些|是什么|叫什么|都有啥|是什么牌|列表|有哪些牌)$|^(?:现在|当前)?(?:有|能选|可以选)(?:哪几张牌|哪些牌|哪些选项|哪些奖励)$"))
            return Choices(snapshot, false, includeAdvisor: false);
        if (Regex.IsMatch(text, @"^(?:我)?(?:现在|当前)?(?:在|到)?第几层(?:了)?$"))
            return snapshot.Floor > 0 ? $"现在是第 {snapshot.Floor} 层。" : "当前没有读到楼层。";
        if (Regex.IsMatch(text, @"^(?:我|我的)?(?:现在|当前)?(?:还剩|还有|有)?(?:几|多少)张手牌$"))
            return snapshot.Energy != null || snapshot.Hand.Length > 0 || snapshot.Cards.Length > 0
                ? $"当前有 {Math.Max(snapshot.Cards.Length, snapshot.Hand.Length)} 张手牌。" : "当前没有可见手牌。";
        if (Regex.IsMatch(text, @"^(?:我|我的)?(?:现在|当前)?(?:的)?(?:手牌|手里|手上)(?:有哪些牌?|有什么牌?|有啥牌?|是哪几张|是什么|有哪些|还剩什么牌)$"))
            return Hand(snapshot);
        if (Regex.IsMatch(text, @"^(?:我|我的)?(?:现在|当前)?(?:还剩|还有|剩下|有)?多少(?:点)?(?:血|生命|能量|格挡|金币)$|^(?:我|我的)?(?:当前|现在)?(?:血量|生命值|金币|能量|格挡)(?:还剩|还有|是|有)?多少$"))
            return Stats(snapshot);
        if (Regex.IsMatch(text, @"^(?:看看|查看|问问)?(?:SpireNet|SpireAdvisor)(?:现在|当前)?(?:推荐什么|推荐哪张|怎么选|怎么说|建议|推荐|的建议|建议怎么打|怎么打)$|^(?:这局|当前|现在)?(?:的)?(?:预计|预测)?胜率(?:是|有)?多少$", RegexOptions.IgnoreCase))
        {
            var current = AdvisorGuidance.ForSnapshot(snapshot);
            if (current == null) return "当前没有能和画面核对的 SpireNet 推荐。";
            if (text.Contains("胜率"))
                return current.WinRate is { } rate ? $"SpireNet 预计本局胜率 {rate * 100:0.0}%。" : "这次没有返回胜率估计。";
            return AdvisorGuidance.Summary(current);
        }
        return null;
    }

    public static string Stats(GameSnapshot s) => s.MaxHp <= 0 ? "当前没有可读取的角色状态。"
        : $"生命 {s.Hp}/{s.MaxHp}，金币 {s.Gold}" +
          (s.Energy is { } energy ? $"，能量 {energy}，格挡 {s.Block}" : "") + "。";

    public static string Hand(GameSnapshot s)
    {
        if (s.Cards.Length > 0)
            return "手牌：" + string.Join("、", s.Cards.Select(card =>
                GameText.Plain(card.Name) + (card.Cost.Length == 0 ? "" : $"（{card.Cost}费）"))) + "。";
        return s.Hand.Length > 0 ? $"手牌：{string.Join("、", s.Hand.Select(GameText.Plain))}。" : "当前没有可见手牌。";
    }

    public static string Choices(GameSnapshot s, bool brief, bool includeAdvisor = true)
    {
        var options = CurrentChoiceAdvice.Options(s);
        if (options.Length == 0) return "当前没有读到可选项。";
        if (includeAdvisor && AdvisorGuidance.ForSnapshot(s) is { } rec)
        {
            var pick = options.First(o => GameText.Plain(o.Name) == rec.TopActions[0].Label);
            return CurrentChoiceAdvice.Render(options, System.Text.Json.JsonSerializer.Serialize(new { id = pick.Id }), brief, rec);
        }
        return $"当前{GameText.Plain(s.Room!.Title)}：" + string.Join("、", CurrentChoiceAdvice.DisplayRows(options).Select(row =>
            $"{row.Prefix}{GameText.Plain(row.Option.Name)}{(row.Option.Locked ? "（不可选）" : "")}")) + "。";
    }
}
