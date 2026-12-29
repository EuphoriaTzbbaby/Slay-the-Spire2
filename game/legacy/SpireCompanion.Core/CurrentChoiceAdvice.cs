using System.Text.RegularExpressions;

namespace SpireCompanion.Core;

/// <summary>Model selects an observed id; displayed option names and effects come only from the captured game state.</summary>
public static class CurrentChoiceAdvice
{
    public static bool Applies(GameSnapshot snapshot, string question)
    {
        if (snapshot.Room?.Kind is not ("Event" or "Reward" or "Rest" or "Shop" or "Select" or "Relic" or "Rewards" or "Treasure" or "Map")) return false;
        if (Regex.IsMatch(question.Trim(), "^(?:你好|您好|谢谢|晚安|再见)[！!。，,\\s]*$|翻译|复述|原样|说一句|我爱你|爱我|年龄|几岁|你是谁|介绍自己")) return false;
        // These screens already establish a choice context. ASR omissions and short follow-ups
        // must not be allowed back into free-form card names/effects.
        return snapshot.Room.Kind is "Reward" or "Select" or "Relic" ||
            Regex.IsMatch(question, "选|推荐|建议|比较|哪个好|分析|效果|当前|屏幕|局面|页面|抓|答案|那一个|哪一个");
    }

    public static bool WantsBrief(string question) => Regex.IsMatch(question, "答案|简短|简洁|一句|结论|别解释|只说|直接说");

    public static RoomOptionView[] Options(GameSnapshot snapshot) => snapshot.Room?.Options
        .Where(option => !option.Id.StartsWith("ui:", StringComparison.Ordinal)).ToArray() ?? [];

    // Spoken ordinals count cards/relics only. A skip button never becomes "the fourth card".
    public static IEnumerable<(string Prefix, RoomOptionView Option)> DisplayRows(RoomOptionView[] options)
    {
        int number = 0;
        foreach (var option in options)
            yield return (option.Id == "skip" ? "" : $"{++number}. ", option);
    }

    public static string Render(RoomOptionView[] options, string decision, bool brief = false, AdvisorRecommendation? advisor = null)
    {
        var (id, _, _) = ChoiceParser.ParseWithIds(decision, options.Where(option => !option.Locked).Select(option => option.Id).ToArray());
        var selected = options.FirstOrDefault(option => option.Id == id && !option.Locked);
        var aligned = AdvisorGuidance.ForOptions(advisor, options);
        if (aligned != null && selected != null)
        {
            var name = GameText.Plain(selected.Name);
            var matched = aligned.TopActions.FirstOrDefault(a => a.Label == name);
            var tag = matched != null
                ? $"SpireNet 推荐 {matched.Prob * 100:0.0}%"
                : $"SpireNet {(aligned.FirstRowKnown ? "首选" : "可核对的建议")}「{aligned.TopActions[0].Label}」";
            if (aligned.WinRate is { } wr) tag += $"，本局预计胜率 {wr * 100:0.0}%";
            var detail = GameText.Plain(selected.Detail);
            return $"建议选「{name}」（{tag}）。" +
                (brief || detail.Length == 0 ? "" : $"\n效果：{detail}");
        }
        if (brief && selected != null) return $"建议选「{GameText.Plain(selected.Name)}」。";
        var facts = "当前界面的实际选项：\n" + string.Join("\n", DisplayRows(options).Select(row =>
            $"{row.Prefix}「{GameText.Plain(row.Option.Name)}」：{GameText.Plain(row.Option.Detail)}" + (row.Option.Locked ? "（当前不可选）" : "")));
        // Never display the model's free-text names/effects, even if its id was valid.
        return facts + (selected == null ? "\n本次推荐未通过选项校验，未给出选择，也未执行操作。"
            : $"\n结合本次状态，我建议选「{GameText.Plain(selected.Name)}」。以上效果来自游戏状态；这只是建议，尚未点击。");
    }
}
