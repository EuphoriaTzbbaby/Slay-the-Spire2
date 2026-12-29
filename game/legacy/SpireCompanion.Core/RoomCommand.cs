using System.Text.Json;
using System.Text.RegularExpressions;

namespace SpireCompanion.Core;

/// <summary>A player's current-screen instruction, never a grant for continuous autoplay.</summary>
public sealed record RoomCommand(GameSnapshot Snapshot, string[] Ids)
{
    public static readonly IReadOnlySet<string> Kinds = new HashSet<string>
        { "Ui", "Reward", "Rest", "Shop", "Select", "Event", "Map", "Relic", "Rewards", "Treasure" };

    public static bool CanOffer(GameSnapshot snapshot) => snapshot.Room is { } room &&
        (room.Kind == "Ui" || snapshot.CombatTurn == "无" && snapshot.Enemies.Length == 0 && !snapshot.CanEndTurn) &&
        Kinds.Contains(room.Kind) && room.Options.Any(option => !option.Locked);

    public static RoomCommand Parse(GameSnapshot snapshot, string arguments)
    {
        if (!CanOffer(snapshot)) throw new ArgumentException("当前界面没有可执行的选项。");
        using var json = JsonDocument.Parse(arguments);
        var data = json.RootElement;
        string[] ids = data.TryGetProperty("ids", out var list)
            ? list.EnumerateArray().Select(item => item.GetString() ?? "").ToArray()
            : [data.GetProperty("id").GetString() ?? ""];
        if (data.TryGetProperty("id", out var first) && (ids.Length == 0 || first.GetString() != ids[0]))
            throw new ArgumentException("id 必须与 ids 的第一项一致。");
        if (ids.Length is < 1 or > 10 || ids.Distinct().Count() != ids.Length ||
            ids.Any(id => !snapshot.Room!.Options.Any(option => option.Id == id && !option.Locked)))
            throw new ArgumentException("只能选择当前界面可用且不重复的选项。");
        var room = snapshot.Room!;
        var required = room.Kind == "Select" && !ids.Contains("confirm") && !ids.Any(id => id.StartsWith("ui:")) ? Math.Max(1, room.Required) : 1;
        if (ids.Length != required) throw new ArgumentException($"这次需要选择 {required} 项。");
        return new(snapshot, ids);
    }

    public string? ValidateCurrent(GameSnapshot current, bool available)
    {
        if (!available || !CanOffer(current)) return "当前游戏或目标控件不可操作。";
        var same = Ids.Any(id => id.StartsWith("ui:", StringComparison.Ordinal))
            ? Snapshot.Fingerprint == current.Fingerprint
            : ReplyFreshness.Same(Snapshot, current);
        if (!same) return "界面或选项已变化，这条指令未执行；请根据新界面重新下达指令。";
        return null;
    }

    public static string? NamedUiTarget(GameSnapshot snapshot, string text)
    {
        if (!IsRequested(text)) return null;
        var matches = snapshot.Room?.Options.Where(option => option.Id.StartsWith("ui:") && !option.Locked &&
            option.Name.Length >= 2 && text.Contains(option.Name, StringComparison.Ordinal)).ToArray() ?? [];
        if (matches.Length == 1) return matches[0].Id;
        if (matches.Length > 1) return null;
        if (Regex.IsMatch(text, "确认|对勾|勾号|进行游戏|开始冒险"))
        {
            var confirms = snapshot.Room?.Options.Where(option => option.Id.StartsWith("ui:") && !option.Locked &&
                option.Detail.StartsWith("NConfirmButton ·", StringComparison.Ordinal)).ToArray() ?? [];
            if (confirms.Length == 1) return confirms[0].Id;
        }
        return null;
    }

    /// <summary>Only explicit imperatives expose the action tool. Advice and quoted examples remain read-only.</summary>
    public static bool IsRequested(string text)
    {
        // Only the local single-step handler may interpret a step. Never forward a near miss to a generic click.
        if (Regex.IsMatch(text, "走一步|单步执行|执行一步")) return false;
        const string verbs = "(?:选择|选|挑|拿|买|购买|升级|删|移除|变换|休息|锻造|走|前进|离开|跳过|领取|打开|关闭|确认|点击|点|决定|处理|执行|进入|返回|退出|开始|继续|进行游戏|调高|调低)";
        if (Regex.IsMatch(text, "(?:只|仅).{0,5}(?:分析|建议|解释|回答)|(?:不要|别|先别|不用).{0,4}(?:操作|帮我|替我|" + verbs + ")|(?:帮我|替我)\\s*(?:别|不要|不用)|假如|假设|举例|这句话|翻译|复述|以后|下次")) return false;
        const string questions = "怎么|如何|应该|要不要|值不值得|为什么|选哪|买哪|买什么|选什么|走哪|去哪里|好不好|是否|有没有";
        if (Regex.IsMatch(text, "(?:帮我|替我|你来|我要你|让你|请你).{0,40}" + verbs) &&
            !Regex.IsMatch(text, questions)) return true;
        return Regex.IsMatch(text, "(?:^|[，。；;！!\\n])\\s*(?:(?:这里|这次|现在|直接|先|就|请|给我|你)\\s*)*" + verbs) &&
            !Regex.IsMatch(text, "[？?]|吗|呢|怎么样|哪个好|" + questions);
    }
}

/// <summary>One dispatch per message; keep its receipt even when the model reply is cancelled.</summary>
public sealed class RoomCommandSession(GameSnapshot snapshot,
    Func<RoomCommand, Action<string>, CancellationToken, Task<ActionOutcome>> execute)
{
    private int attempted;
    private string receipt = "";
    private ActionOutcome? outcome;
    public bool HasSubmitted => Volatile.Read(ref receipt).Length > 0;
    public string Receipt => Volatile.Read(ref receipt);
    public ActionOutcome? Outcome => Volatile.Read(ref outcome);

    public async Task<string> ExecuteAsync(string arguments, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        RoomCommand command;
        try { command = RoomCommand.Parse(snapshot, arguments); }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            Volatile.Write(ref outcome, new(false, "选项参数无效，未执行。"));
            return JsonSerializer.Serialize(new { submitted = false, message = "选项参数无效，未执行。" });
        }
        if (Interlocked.Exchange(ref attempted, 1) != 0)
            return JsonSerializer.Serialize(new { submitted = false, message = "本条指令已处理，不重复点击，也不继续操作后续界面。", receipt = Receipt });
        var result = await execute(command, value => Volatile.Write(ref receipt, value), token).ConfigureAwait(false);
        Volatile.Write(ref outcome, result);
        if (result.Submitted) Volatile.Write(ref receipt, result.Message);
        return JsonSerializer.Serialize(new { submitted = result.Submitted, message = result.Message });
    }
}
