using System.Text.RegularExpressions;

namespace SpireCompanion.Core;

/// <summary>Preference hints apply to one exact, unambiguous native option. Questions never pin a future click.</summary>
public static partial class UserDirective
{
    public static bool IsQuestion(string text) => QuestionPattern().IsMatch(text);
    public static bool IsNegative(string text) => NegativePattern().IsMatch(text);

    public static string PinTarget(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || IsQuestion(text) || IsNegative(text)) return "";
        var match = Pattern().Match(text);
        return match.Success ? match.Groups[1].Value : "";
    }

    public static RoomOptionView? UniqueOption(RoomView room, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var options = room.Options.Where(o => !o.Id.StartsWith("ui:", StringComparison.Ordinal)
            && GameText.Plain(o.Name) == name).Take(2).ToArray();
        return options is [{ Locked: false } match] ? match : null;
    }

    public static string NamedPreference(RoomView? room, string text)
    {
        if (room == null || IsNegative(text) || IsQuestion(text)) return "";
        var name = Regex.Replace(text.Trim(), @"^(?:我想要|我想|我要|就要|就|一定要)\s*", "")
            .Trim('「', '」', '“', '”', '"', '。', '！');
        return name.Length >= 2 && UniqueOption(room, name) != null ? name : "";
    }

    [GeneratedRegex(@"(?:一定|必须|就要|就|请|帮我)?\s*(?:选择|选|拿|购买|买|升级|删)\s*[「“""]?([\p{IsCJKUnifiedIdeographs}A-Za-z0-9·+]{1,20})")]
    private static partial Regex Pattern();

    [GeneratedRegex(@"别|不要|不用|不能|不想|不选|不拿|不买|不升级|不删|禁止|放弃|取消")]
    private static partial Regex NegativePattern();

    [GeneratedRegex(@"[?？]|吗|呢|多少|第几|几张|几层|哪|怎么|什么|为什么|如何|是否|要不要|好不好|值不值|有没有|能不能|建议|推荐|分析|比较|假设|举例|复述|翻译")]
    private static partial Regex QuestionPattern();
}
