using System.Text.RegularExpressions;

namespace SpireCompanion.Core;

/// <summary>A named or numbered pick must resolve to one native item. A failed match cannot fall through to a model.</summary>
public sealed record RewardChoice(RoomOptionView? Option, string Error = "")
{
    public static RewardChoice? Resolve(GameSnapshot snapshot, string question)
    {
        if (snapshot.Room is not { Kind: "Reward" or "Relic", Required: 1 } room || !RoomCommand.IsRequested(question))
            return null;
        var text = Regex.Replace(question, @"[\s，,。！!]", "");
        text = Regex.Replace(text, @"^(?:请|帮我|替我|给我|你|直接|现在|就|先)*", "");
        var options = CurrentChoiceAdvice.Options(snapshot);
        if (Regex.IsMatch(text, @"^(?:点击|点)?跳过(?:这次|这张|这次的)?(?:卡牌奖励|奖励|卡牌|抓牌|遗物)?$"))
        {
            if (text.Contains("遗物") && room.Kind != "Relic" || Regex.IsMatch(text, "卡牌|抓牌") && room.Kind != "Reward")
                return new(null, "当前奖励类型不匹配。");
            return Unique(options.Where(x => x.Id == "skip"));
        }
        var match = Regex.Match(text, @"^(?:选择|选|拿取|拿|挑|点击|点)(.+)$");
        if (!match.Success) return null;
        var target = match.Groups[1].Value.Trim('「', '」', '【', '】', '“', '”', '"');
        var items = options.Where(x => x.Id != "skip").ToArray();
        var ordinal = Regex.Match(target, @"^第([一二三四五六七八九十]|\d+)(个|项|张牌?|个遗物)?$");
        if (ordinal.Success)
        {
            var digits = ordinal.Groups[1].Value;
            var index = int.TryParse(digits, out var value) ? value : "一二三四五六七八九十".IndexOf(digits, StringComparison.Ordinal) + 1;
            if (target.Contains('张') && room.Kind != "Reward" || target.Contains("遗物") && room.Kind != "Relic")
                return new(null, "当前奖励类型不匹配。");
            return index >= 1 && index <= items.Length ? Unique([items[index - 1]]) : new(null, "该编号不在当前奖励中。");
        }
        var named = items.Where(x => Regex.Replace(GameText.Plain(x.Name), @"\s", "") == target).ToArray();
        if (named.Length > 0) return Unique(named);
        // Leave open-ended instructions ("选一张适合当前卡组的牌") to the scoped decision tool.
        if (Regex.IsMatch(target, "^(?:一张|一个|一件|张|个|最|适合|合适|推荐|你觉得|你认为|更好|你建议|牌$|遗物$|返回$|确认$|取消$)"))
            return null;
        return new(null, "没有在当前奖励里找到这个选项，请说完整名称或第几张。");
    }

    private static RewardChoice Unique(IEnumerable<RoomOptionView> candidates) => candidates.Take(2).ToArray() switch
    {
        [{ Locked: false } item] => new(item),
        [{ Locked: true }] => new(null, "该选项当前不可用。"),
        [] => new(null, "当前没有这个选项。"),
        _ => new(null, "有多个同名选项，请指定编号。")
    };
}
