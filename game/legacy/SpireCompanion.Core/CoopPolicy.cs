using System.Text.RegularExpressions;

namespace SpireCompanion.Core;

/// <summary>Only these closed, explicit imperatives can reach the second instance.</summary>
public enum CoopCue
{
    None = 0, Act = 1, Defend = 2, Left = 3, Right = 4, Bash = 5, Hold = 6,
    End = 7, Pause = 8, Resume = 9, Choose = 10, Step = 11
}

public sealed record CoopOrder(long Sequence, string Stamp, CoopCue Cue, string Option = "");
public sealed record CoopTarget(int Index, int Life, float X);
public sealed record CoopPlayable(int Index, string Id, int Cost, int Damage, int Block, int[] Targets);
public sealed record CoopMove(int CardIndex, int TargetIndex);

public static class CoopPolicy
{
    public const int MaxPlays = 12;

    public static (CoopCue Cue, int Ordinal) Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 64) return default;
        var clean = Regex.Replace(text, @"[\s，,。！!]", "").Trim();
        var command = Regex.Replace(clean, "^(?:请|让)?(?:AI队友|队友|搭子|小棉花)?(?:请)?", "", RegexOptions.IgnoreCase);
        var number = Regex.Match(command, @"^选(?:择)?第([一二三四五六七八九十]|[1-9][0-9]?)(?:个|张|项)?$");
        if (number.Success && (clean.Contains("队友") || clean.Contains("搭子")))
        {
            var value = number.Groups[1].Value;
            return (CoopCue.Choose, int.TryParse(value, out var i) ? i : "一二三四五六七八九十".IndexOf(value, StringComparison.Ordinal) + 1);
        }
        return (command switch
        {
            "到你了" or "轮到你了" or "你来打" or "你先打" or "你来" or "你出牌" or "帮我打" or "行动" => CoopCue.Act,
            "走一步" or "只出一张" or "先出一张" or "只打一张" or "出一张牌" or "只出一张牌" or "单步出牌" => CoopCue.Step,
            "先叠甲" or "先防御" or "叠甲" or "先防守" => CoopCue.Defend,
            "集火左边" or "集火左侧" or "打左边" => CoopCue.Left,
            "集火右边" or "集火右侧" or "打右边" => CoopCue.Right,
            "先挂易伤" or "先痛击" => CoopCue.Bash,
            "别结束回合" or "不要结束回合" or "留给我" => CoopCue.Hold,
            "结束回合" when clean.Contains("队友") || clean.Contains("搭子") => CoopCue.End,
            "暂停" or "暂停队友" or "停" or "等一下" or "停手" => CoopCue.Pause,
            "恢复" or "继续操作" or "恢复队友" => CoopCue.Resume,
            _ => CoopCue.None
        }, 0);
    }

    public static bool IsTurn(CoopCue cue) => cue is CoopCue.Act or CoopCue.Left or CoopCue.Right or
        CoopCue.Defend or CoopCue.Bash or CoopCue.End or CoopCue.Step;

    public static bool Matches(CoopOrder order, CoopBotStatus status) =>
        status.Online && !status.Busy && !status.Paused && status.Stamp.Length > 0 && status.Stamp == order.Stamp;

    // A new legal set is built for each step. Never reuse an index from an earlier hand.
    public static CoopMove? Next(CoopCue cue, int energy, int block, int incoming,
        IReadOnlyList<CoopPlayable> cards, IReadOnlyList<CoopTarget> enemies, int plays)
    {
        if (!IsTurn(cue) || cue == CoopCue.End || plays >= MaxPlays || cue == CoopCue.Step && plays > 0) return null;
        if (cue == CoopCue.Step) cue = CoopCue.Act;
        var alive = enemies.Where(x => x.Life > 0).ToArray();
        if (alive.Length == 0) return null;
        var usable = cards.Where(x => x.Cost >= 0 && x.Cost <= energy).ToArray();
        // Respect an explicit side. Otherwise prefer a target that this hand can actually reach.
        var target = cue switch
        {
            CoopCue.Left => alive.MinBy(x => x.X)!,
            CoopCue.Right => alive.MaxBy(x => x.X)!,
            _ => alive.OrderByDescending(x => usable.Any(c => c.Damage > 0 && c.Targets.Contains(x.Index)))
                .ThenBy(x => x.Life).First()
        };
        var attacks = usable.Where(x => x.Damage > 0 && x.Targets.Contains(target.Index)).ToArray();
        var shield = usable.Where(x => x.Block > 0 && x.Targets.Length == 0)
            .OrderByDescending(x => x.Block / (double)Math.Max(1, x.Cost)).ThenBy(x => x.Index).FirstOrDefault();
        var bash = attacks.FirstOrDefault(x => x.Id == "BASH");
        var lethal = attacks.Where(x => x.Damage >= target.Life).OrderBy(x => x.Cost).FirstOrDefault();
        if (cue == CoopCue.Bash && plays == 0 && bash != null) return new(bash.Index, target.Index);
        if (cue == CoopCue.Defend && shield != null && (plays == 0 || block < incoming)) return new(shield.Index, -1);
        if (lethal != null) return new(lethal.Index, target.Index);
        // Don't spend the last needed energy on block when the remaining enemy can be finished this turn.
        if (alive.Length == 1 && Finish(energy, target.Life, attacks, MaxPlays - plays) is { } first)
            return new(first, target.Index);
        if (shield != null && block < incoming && (attacks.Length == 0 ||
            (cue == CoopCue.Act && block == 0 && incoming >= shield.Block && energy > shield.Cost)))
            return new(shield.Index, -1);
        var attack = bash != null && (energy > bash.Cost || attacks.Length == 1) ? bash :
            attacks.OrderByDescending(x => x.Damage / (double)Math.Max(1, x.Cost)).ThenBy(x => x.Index).FirstOrDefault();
        if (attack != null) return new(attack.Index, target.Index);
        return shield != null && block < incoming ? new(shield.Index, -1) : null;
    }

    // One card per DP step, including zero-cost cards. Only return the first move and re-read after it settles.
    private static int? Finish(int energy, int life, CoopPlayable[] cards, int remaining)
    {
        if (cards.Length < 2 || remaining < 2) return null;
        var best = new Dictionary<(int Spent, int Count), (long Damage, int First)> { [(0, 0)] = (0, -1) };
        foreach (var card in cards)
        {
            foreach (var (used, plan) in best.ToArray())
            {
                if (used.Count >= remaining || card.Cost > energy - used.Spent || plan.Damage >= life) continue;
                var key = (used.Spent + card.Cost, used.Count + 1);
                var damage = plan.Damage + card.Damage;
                if (!best.TryGetValue(key, out var old) || old.Damage < damage)
                    best[key] = (damage, used.Count == 0 ? card.Index : plan.First);
            }
        }
        return best.Where(p => p.Value.Damage >= life).OrderBy(p => p.Key.Spent).ThenBy(p => p.Key.Count)
            .Select(p => (int?)p.Value.First).FirstOrDefault();
    }

    // No implicit purchase, map vote, shared decision, discard, or reward skip.
    public static RoomOptionView? DefaultChoice(RoomView? room)
    {
        if (room == null) return null;
        var open = room.Options.Where(x => !x.Locked).ToArray();
        return room.Kind switch
        {
            "Rewards" => open.FirstOrDefault(x => x.Id != "proceed" && !x.Detail.Contains("替换"))
                         ?? (open.Length == 1 && open[0].Id == "proceed" ? open[0] : null),
            "Reward" => open.FirstOrDefault(x => x.Id != "skip"),
            "Rest" => open.FirstOrDefault(x => x.Id.Equals("HEAL", StringComparison.OrdinalIgnoreCase)),
            "Treasure" => open.FirstOrDefault(x => x.Id == "open"),
            _ => null
        };
    }
}
