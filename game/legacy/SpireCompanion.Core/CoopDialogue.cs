using System.Text.RegularExpressions;

namespace SpireCompanion.Core;

public sealed record CoopRequest(CoopCue Cue = CoopCue.None, string Option = "", string Refusal = "");

/// <summary>Route explicit team commands to the guest only. A question has no dispatcher or host tools.</summary>
public static class CoopDialogue
{
    private static string Compact(string text) => Regex.Replace(text, @"[\s，,。！!]", "");

    public static CoopRequest? Route(string text, CoopBotStatus displayed)
    {
        var (cue, ordinal) = CoopPolicy.Parse(text);
        if (cue is not (CoopCue.None or CoopCue.Choose)) return new(cue);
        var clean = Compact(text);
        var addressed = Regex.Match(clean, @"^(?:请|让|请让)?(?:AI队友|队友|搭子|小棉花)(?:请)?(.+)$", RegexOptions.IgnoreCase);
        var command = addressed.Success ? addressed.Groups[1].Value : "";
        var namedPick = Regex.IsMatch(command, @"^(?:帮我|给我|直接|就)?(?:选|拿|挑|点|跳过)") &&
            RoomCommand.IsRequested(command) && !Regex.IsMatch(command, @"[?？]|吗|呢|好不好|应该|建议|推荐|哪|什么");
        if (cue == CoopCue.Choose || namedPick)
        {
            if (!displayed.Online || displayed.Snapshot?.Room is not { } room || displayed.Stamp.Length == 0)
                return new(Refusal: "队友当前没有可操作的选项。");
            if (displayed.Shared || displayed.Waiting)
                return new(Refusal: "请在主窗口投票，队友会跟随你。");
            if (room.Kind is "Reward" or "Relic")
            {
                var pick = RewardChoice.Resolve(displayed.Snapshot, command);
                return pick?.Option is { } item ? new(CoopCue.Choose, item.Id) :
                    new(Refusal: pick?.Error ?? "请指定队友要拿的完整名称或编号。");
            }
            var options = CurrentChoiceAdvice.Options(displayed.Snapshot);
            if (ordinal > 0 && ordinal <= options.Length && !options[ordinal - 1].Locked &&
                (!command.Contains("张") || room.Kind == "Select"))
                return new(CoopCue.Choose, options[ordinal - 1].Id);
            return new(Refusal: "请按队友当前的可用选项指定编号。");
        }
        if (Regex.IsMatch(clean, @"^(?:请|帮我|请帮我)?(?:看看|看一下|说说|查看|读一下|给|帮|替|分析一下|分析|问问)?(?:AI)?队友",
            RegexOptions.IgnoreCase)) return new();
        return null;
    }

    public static async Task<string> AskAsync(string question, Func<Task<CoopBotStatus>> read,
        ChatClient client, ChatSettings settings, string apiKey, CancellationToken token)
    {
        var status = await read().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!status.Online || status.Snapshot is not { } state || status.Stamp.Length == 0)
            return "当前读不到队友的局面，请等副窗口就绪。";
        var text = Compact(question);
        if (Regex.IsMatch(text, "刚才|上一步|上次|做了什么|打了什么|操作记录")) return status.LastAction;
        if (status.Busy) return "正在行动，请等这一步结算后再问。";
        if (Regex.IsMatch(text, "多少血|多少生命|血量|生命值|能量|格挡|金币|状态|几滴血"))
            return LocalReadout.Stats(state) + (status.Paused ? "已暂停。" : status.Ended ? "已结束回合。" : "");
        if (Regex.IsMatch(text, "手牌|手里|手上|有什么牌|有哪些牌") && !Regex.IsMatch(text, "选|奖励|抓|怎么打"))
            return LocalReadout.Hand(state);
        if (status.Shared || status.Waiting) return status.Waiting ? "已经跟随你的投票。" : "等你在主窗口投票。";
        if (state.Room is { } room && CurrentChoiceAdvice.Options(state).Length > 0)
        {
            if (!Regex.IsMatch(text, "建议|推荐|比较|哪个好|选哪|拿哪|抓哪|怎么选|该选|该拿|分析|怎么挑") ||
                !CurrentChoiceAdvice.Applies(state, "推荐选哪项"))
                return LocalReadout.Choices(state, false, includeAdvisor: false);
            if (room.Required > 1) return $"这里需要选 {room.Required} 张。" + LocalReadout.Choices(state, false, includeAdvisor: false);
            // No host transcript, plan, lookup tools, action session or single-player advisor.
            var guest = state with { Advisor = null, Teammates = null };
            var reply = await client.AskAsync(settings, apiKey, "仅给建议。根据队友自己的牌组和当前选项推荐：" + question,
                guest, [], token).ConfigureAwait(false);
            var after = await read().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return SameView(status, after) ? reply : "队友的局面已经变化，旧建议已丢弃。";
        }
        if (status.Paused) return "已暂停，恢复后可以预览下一步。";
        if (status.Ended) return "已经结束这个回合。";
        if (Regex.IsMatch(text, "怎么打|下一步|下一张|打哪张|想打|准备|先打|打算|该做|出什么|出哪张|计划"))
            return status.NextPlay.Length > 0 ? "按现在的局面，我会" + status.NextPlay : "暂时没有可安全打出的牌。";
        return LocalReadout.Stats(state) + (state.Energy == null ? "" : LocalReadout.Hand(state));
    }

    public static bool SameView(CoopBotStatus before, CoopBotStatus after) =>
        after.Online && !after.Busy && before.Sequence == after.Sequence && before.Paused == after.Paused &&
        after.Stamp.Length > 0 && before.Stamp == after.Stamp && !after.Shared && !after.Waiting &&
        before.Snapshot != null && after.Snapshot != null && ReplyFreshness.Same(before.Snapshot, after.Snapshot);
}
