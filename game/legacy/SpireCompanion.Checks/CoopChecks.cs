using SpireCompanion.Core;

internal static class CoopChecks
{
    public static int Run()
    {
        int passed = 0;
        void Check(string name, bool ok)
        {
            if (!ok) throw new Exception($"Co-op failed: {name}");
            Console.WriteLine($"PASS Co-op: {name}");
            ++passed;
        }

        Check("exact voice handoff", CoopPolicy.Parse("到 你 了！").Cue == CoopCue.Act);
        Check("explicit teammate tactic", CoopPolicy.Parse("队友，先叠甲。").Cue == CoopCue.Defend);
        Check("advice does not execute", new[] { "到你了吗？", "集火右边好不好", "为什么先叠甲", "暂停吗", "你觉得呢" }
            .All(x => CoopPolicy.Parse(x).Cue == CoopCue.None));
        Check("negative, quoted and composite orders are inert", new[] { "不要集火左边", "他说你来打", "先叠甲再买牌", "别暂停", "结束回合" }
            .All(x => CoopPolicy.Parse(x).Cue == CoopCue.None));
        Check("hold means no new moves", CoopPolicy.Parse("别结束回合").Cue == CoopCue.Hold && !CoopPolicy.IsTurn(CoopCue.Hold));
        Check("explicit bot end only", CoopPolicy.Parse("队友结束回合").Cue == CoopCue.End);
        Check("room ordinal is scoped", CoopPolicy.Parse("队友选第二张") == (CoopCue.Choose, 2) &&
            CoopPolicy.Parse("选第二张").Cue == CoopCue.None && CoopPolicy.Parse("队友选第0张").Cue == CoopCue.None);
        Check("pause and resume", CoopPolicy.Parse("等一下").Cue == CoopCue.Pause && CoopPolicy.Parse("恢复").Cue == CoopCue.Resume);

        CoopPlayable hit = new(0, "STRIKE_IRONCLAD", 1, 6, 0, [1, 3]);
        CoopPlayable defend = new(4, "DEFEND_IRONCLAD", 1, 0, 5, []);
        CoopPlayable bash = new(1, "BASH", 2, 8, 0, [1, 3]);
        CoopTarget[] targets = [new(1, 22, 810), new(3, 30, 330)];
        CoopMove? Next(CoopCue cue, CoopPlayable[] cards, int energy = 3, int incoming = 0, int block = 0, int count = 0) =>
            CoopPolicy.Next(cue, energy, block, incoming, cards, targets, count);
        Check("left is visual, not list order", Next(CoopCue.Left, [hit]) == new CoopMove(0, 3));
        Check("right is visual", Next(CoopCue.Right, [hit]) == new CoopMove(0, 1));
        Check("do not redirect a forbidden target", Next(CoopCue.Left, [hit with { Targets = [1] }]) == null);
        Check("respect energy", Next(CoopCue.Bash, [bash, hit], 1) == new CoopMove(0, 1));
        Check("non-targeted defense", Next(CoopCue.Defend, [hit, defend]) == new CoopMove(4, -1));
        Check("open with vulnerable", Next(CoopCue.Bash, [hit, bash]) == new CoopMove(1, 1));
        Check("first block against incoming attack", Next(CoopCue.Act, [hit, defend], incoming: 12) == new CoopMove(4, -1));
        Check("already shielded", Next(CoopCue.Act, [defend, hit], incoming: 5, block: 5) == new CoopMove(0, 1));
        Check("no free action after budget", Next(CoopCue.Act, [hit with { Cost = 0 }], count: CoopPolicy.MaxPlays) == null);
        Check("no plays after pause", Next(CoopCue.Pause, [hit]) == null);
        Check("no enemy or energy", CoopPolicy.Next(CoopCue.Act, 3, 0, 0, [hit], [], 0) == null &&
            Next(CoopCue.Act, [hit], 0) == null);
        Check("hand reindexed after bash", Next(CoopCue.Act, [defend with { Index = 3 }], 1, 12, count: 1) == new CoopMove(3, -1));
        Check("finish low hp first", CoopPolicy.Next(CoopCue.Act, 3, 0, 0, [bash, hit], [new(1, 65, 0), new(3, 6, 1)], 0)
            == new CoopMove(0, 3));

        Check("one step shares the normal planner, then stops", Next(CoopCue.Step, [hit, defend], incoming: 9) ==
            Next(CoopCue.Act, [hit, defend], incoming: 9) && Next(CoopCue.Step, [hit], count: 1) == null);
        Check("automatic handoff finds a legal target without overriding side orders",
            Next(CoopCue.Act, [hit with { Targets = [3] }]) == new CoopMove(0, 3));
        CoopMove? Finish(CoopPlayable[] cards, int hp = 12) =>
            CoopPolicy.Next(CoopCue.Act, 2, 0, 10, cards, [new(1, hp, 0)], 0);
        Check("spend energy on a two-card finish over redundant block",
            Finish([hit, hit with { Index = 2 }, defend]) == new CoopMove(0, 1));
        Check("do not reuse one zero-cost attack in a combination",
            Finish([hit with { Cost = 0 }, defend, hit with { Damage = 1, Index = 2 }]) == new CoopMove(4, -1));

        var status = new CoopBotStatus(true, false, "", Stamp: "current");
        var order = new CoopOrder(1, "current", CoopCue.Act);
        Check("only matching state", CoopPolicy.Matches(order, status) && !CoopPolicy.Matches(order, status with { Stamp = "old" }));
        Check("busy, paused or disconnected", !CoopPolicy.Matches(order, status with { Busy = true }) &&
            !CoopPolicy.Matches(order, status with { Paused = true }) && !CoopPolicy.Matches(order, status with { Online = false }));
        var room = new RoomView("Reward", "", "", [new("skip", "跳过", "", false), new("0", "锁定", "", true), new("1", "打击", "", false)]);
        Check("only unlocked personal choice", CoopPolicy.DefaultChoice(room)?.Id == "1");
        Check("no blind voting or buying", new[] { "Map", "Event", "Shop", "Select" }.All(x => CoopPolicy.DefaultChoice(room with { Kind = x }) == null));
        Check("do not discard potions or loot", CoopPolicy.DefaultChoice(new("Rewards", "", "",
            [new("0", "药水", "将替换最右侧药水", false), new("proceed", "放弃", "", false)])) == null);
        return passed;
    }
}
