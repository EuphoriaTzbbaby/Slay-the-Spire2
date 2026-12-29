using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using SpireCompanion.Core;

namespace SpireCompanion;

/// <summary>Single writer. Tick, Status and Submit run on the bot's Godot thread only.</summary>
internal sealed class CoopRunner
{
    private readonly List<string> observed = [];
    private CardModel? pending;
    private bool ending, paused;
    private CoopCue cue;
    private string last = "等待双人开局", turn = "", voted = "";
    private long sequence, received;
    private CoopChoiceReceipt? choice;
    private string stepStamp = "";
    private ulong next, deadline;
    private bool Busy => cue != CoopCue.None;
    public string Label => paused ? "已暂停 · 可手动接管" : last;

    public CoopBotStatus Status()
    {
        var me = GameReader.PairPlayer();
        if (me == null) return new(true, false, CoopLobby.Status, Paused: paused, Sequence: sequence);
        var s = GameReader.ReadChoiceSnapshot();
        var vote = GameReader.PairVote(me, s.Room);
        var ready = !GameReader.PairBlocked && me.Creature.IsAlive;
        return new(true, Busy, last, s, ready ? s.Fingerprint : "", paused, GameReader.HasEnded(me),
            vote.Shared, vote.Voted, sequence,
            ready && !Busy && !paused && s.Room == null ? GameReader.PreviewPairStep(me, s) : "");
    }

    public CoopExecuteResult Submit(CoopOrder order)
    {
        if (order.Sequence <= received) return new(false, 0, "过期或重复的指令");
        // A rejected order cannot steal the receipt of the active one.
        received = order.Sequence;
        if (order.Cue is CoopCue.Pause or CoopCue.Hold)
        {
            sequence = order.Sequence;
            paused = true;
            return Stop("已暂停，可手动接管。已提交的动作仍会结算");
        }
        if (order.Cue == CoopCue.Resume)
        {
            if (Busy) return new(false, 0, "队友正在行动");
            sequence = order.Sequence;
            paused = false;
            return Stop("已恢复待命，等待新的交接");
        }
        if (Busy || paused) return new(false, 0, paused ? "请先恢复队友" : "队友正在行动");
        var me = GameReader.PairPlayer();
        var status = Status();
        if (me == null || status.Snapshot is not { } snapshot || !CoopPolicy.Matches(order, status)) return new(false, 0, "局面已变或连接未就绪，请重新确认");
        if (order.Cue == CoopCue.Choose)
        {
            if (status.Shared || status.Waiting || CombatManager.Instance.IsInProgress ||
                snapshot.Room is not { } room ||
                room.Options.SingleOrDefault(o => o.Id == order.Option) is not { Locked: false } option)
                return new(false, 0, "请由玩家决定路线和共享事件，或重新选择可用项");
            if (!GameReader.SubmitChoice(room.Kind, option.Id))
                return new(false, 0, "当前选项不支持执行");
            sequence = order.Sequence;
            cue = CoopCue.Choose;
            choice = new(snapshot, option);
            next = Time.GetTicksMsec() + 100;
            deadline = next + 6000;
            last = $"已提交「{option.Name}」，等待游戏结算";
            return new(true, 0, last);
        }
        if (!CoopPolicy.IsTurn(order.Cue) || !GameReader.CanPairAct(me))
            return new(false, 0, "请在队友可出牌时交接");
        sequence = order.Sequence;
        stepStamp = order.Cue == CoopCue.Step ? order.Stamp : "";
        cue = order.Cue;
        turn = TurnKey(me);
        observed.Clear();
        next = Time.GetTicksMsec() + 180;
        deadline = next + 5000;
        last = "已接到交接，正在检查手牌";
        GD.Print($"[Coop] accepted #{sequence} {cue} turn={snapshot.CombatTurn}");
        return new(true, 0, last);
    }

    public void Tick()
    {
        var now = Time.GetTicksMsec();
        if (paused || now < next) return;
        next = now + (Busy ? 70UL : 320UL);
        try
        {
            var me = GameReader.PairPlayer();
            if (me == null)
            {
                if (Busy) Fail("连接或角色已改变");
                return;
            }
            if (!Busy) { FollowPlayer(me); return; }
            if (now > deadline) { Fail("未等到结算，请检查队友窗口"); return; }
            if (choice != null)
            {
                if (!GameReader.PairBlocked && choice.Observe(GameReader.ReadChoiceSnapshot()) is { } result)
                    Stop(result);
                return;
            }
            if (ending && (GameReader.HasEnded(me) || TurnKey(me) != turn))
            {
                Stop("已结束本回合");
                return;
            }
            if (ending) return;
            if (pending != null && me.PlayerCombatState?.Hand.Cards.Contains(pending) == false)
            {
                observed.Add(pending.Title.ToString());
                last = "已出牌 · " + observed[^1];
                GD.Print($"[Coop] observed card={pending.Id.Entry} energy={me.PlayerCombatState.Energy}");
                pending = null;
                if (cue == CoopCue.Step)
                {
                    Stop("只出这一张，已停下。");
                    return;
                }
                next = now + 430;
                deadline = now + 5000;
                return;
            }
            if (TurnKey(me) != turn || GameReader.HasEnded(me))
            {
                Stop("本回合已结束，不再提交动作");
                return;
            }
            if (pending != null || !GameReader.CanPairAct(me)) return;
            if (observed.Count >= CoopPolicy.MaxPlays) { Fail("达到单次交接上限"); return; }
            if (cue == CoopCue.Step && GameReader.ReadChoiceSnapshot().Fingerprint != stepStamp)
            {
                Stop("手牌或局面已变化，这一步未出牌。");
                return;
            }
            if (cue != CoopCue.End) pending = GameReader.PlayPairStep(me, cue, observed.Count);
            if (pending == null)
            {
                if (cue == CoopCue.Step)
                {
                    Stop("没有可安全打出的牌，已保留回合。");
                    return;
                }
                ending = true;
                GameReader.EndTurn();
                last = "已提交结束回合";
            }
            else last = "正在打出 · " + pending.Title;
            deadline = now + 5000;
        }
        catch (Exception e) { Fail(e.GetBaseException().Message); }
    }

    private static string TurnKey(Player player)
    {
        var combat = CombatManager.Instance;
        return combat.IsInProgress && combat.DebugOnlyGetState() is { } state
            ? $"{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(state)}:{state.RoundNumber}:{state.CurrentSide}:{player.NetId}"
            : "";
    }

    private void FollowPlayer(Player me)
    {
        if (GameReader.PairBlocked || CombatManager.Instance.IsInProgress) return;
        var snapshot = GameReader.Read();
        if (snapshot.Room is not { Kind: "Map" or "Event" } room) return;
        var vote = GameReader.PairVote(me, room);
        if (vote.Follow is not { } id || room.Options.FirstOrDefault(x => x.Id == id) is not { Locked: false } option)
            return;
        var key = $"{snapshot.Floor}/{room.Id}/{room.Title}/{id}/{option.Name}/{option.Detail}";
        if (key == voted) return;
        voted = key;
        if (GameReader.SubmitChoice(room.Kind, id))
        {
            last = $"已跟随玩家投票 · {option.Name}";
            GD.Print($"[Coop] follow {room.Kind} option={id} floor={snapshot.Floor}");
        }
    }

    private CoopExecuteResult Stop(string message)
    {
        var count = observed.Count;
        last = (count == 0 ? "" : string.Join(" → ", observed) + "。") + message;
        cue = CoopCue.None;
        observed.Clear();
        pending = null;
        choice = null;
        stepStamp = "";
        ending = false;
        GD.Print($"[Coop] result #{sequence} {last}");
        return new(true, count, last);
    }

    private void Fail(string reason)
    {
        paused = true;
        Stop(reason + "，已暂停，请手动接管");
    }
}
