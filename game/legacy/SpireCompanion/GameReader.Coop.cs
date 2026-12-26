using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;
using SpireCompanion.Core;

namespace SpireCompanion;

internal static partial class GameReader
{
    // All live references stay on the Godot thread. The offline ENet host always owns id 1.
    public static Player? PairPlayer()
    {
        var manager = RunManager.Instance;
        if (!CoopLobby.Paired || !manager.IsInProgress || manager.IsGameOver ||
            manager.NetService is not { IsConnected: true } net ||
            net.Type != (CoopLobby.IsBot ? NetGameType.Client : NetGameType.Host) ||
            net.NetId != (CoopLobby.IsBot ? CoopLobby.Guest : 1UL) ||
            manager.DebugOnlyGetState() is not { Players.Count: 2 } run ||
            manager.RunLobby is not { } lobby || !lobby.PlayerIds.ToHashSet().SetEquals([1UL, CoopLobby.Guest]) ||
            !run.Players.Select(x => x.NetId).ToHashSet().SetEquals([1UL, CoopLobby.Guest])) return null;
        var player = LocalContext.GetMe(run);
        return player?.NetId == net.NetId ? player : null;
    }

    public static bool PairBlocked => RunManager.Instance.NetService?.IsGameLoading != false ||
        RunManager.Instance.IsChangingRooms || RunManager.Instance.IsPaused;

    public static bool HasEnded(Player player) => CombatManager.Instance.IsInProgress &&
        CombatManager.Instance.IsPlayerReadyToEndTurn(player);

    public static (bool Shared, bool Voted, string? Follow) PairVote(Player me, RoomView? room)
    {
        if (room?.Kind is not ("Map" or "Event")) return default;
        var manager = RunManager.Instance;
        var fellow = manager.DebugOnlyGetState()!.Players.Single(x => x != me);
        if (room.Kind == "Map")
        {
            var votes = manager.MapSelectionSynchronizer;
            if (votes.GetVote(me) is { } ours && ours.mapGenerationCount == votes.MapGenerationCount)
                return (true, true, null);
            if (NMapScreen.Instance is { IsOpen: true } map &&
                votes.GetVote(fellow) is { } other && other.mapGenerationCount == votes.MapGenerationCount)
            {
                int index = TravelableNodes(map).FindIndex(x => x.Point!.coord.Equals(other.coord));
                if (index >= 0) return (true, false, index.ToString());
            }
            return (true, false, null);
        }
        if (manager.EventSynchronizer is not { IsShared: true } events) return default;
        if (events.GetPlayerVote(me) != null) return (true, true, null);
        return (true, false, events.GetPlayerVote(fellow)?.ToString());
    }

    public static bool CanPairAct(Player player) => !PairBlocked && player.Creature.IsAlive && !HasEnded(player) &&
        NMapScreen.Instance?.IsOpen != true && NOverlayStack.Instance?.Peek() == null && Read().CanEndTurn;

    /// <summary>Choose from this frame's legal attacks and blocks and submit at most one card.</summary>
    public static CardModel? PlayPairStep(Player me, CoopCue cue, int played)
    {
#if !COOP_QA
        if (!CoopLobby.IsBot) throw new InvalidOperationException("主窗口由玩家控制");
#endif
        if (PairPlayer() != me || !CanPairAct(me) || me.PlayerCombatState is not { } player ||
            CombatManager.Instance.DebugOnlyGetState() is not { } combat)
            throw new InvalidOperationException("当前回合不可操作");
        var enemies = combat.HittableEnemies.Where(x => x.IsAlive && x.CombatId != null).ToArray();
        if (enemies.Length == 0) throw new InvalidOperationException("没有可选目标");
        var targets = enemies.Select((x, i) => new CoopTarget(i, x.CurrentHp + x.Block,
            NCombatRoom.Instance?.GetCreatureNode(x)?.GlobalPosition.X ?? i)).ToArray();
        int incoming = 0;
        foreach (var enemy in enemies)
            if (enemy.Monster?.NextMove is { } move)
                foreach (var intent in move.Intents.OfType<AttackIntent>())
                    incoming += intent.GetTotalDamage([me.Creature], enemy);
        var cards = player.Hand.Cards;
        var legal = new List<CoopPlayable>();
        for (int i = 0; i < cards.Count; ++i)
        {
            var card = cards[i];
            if (!card.CanPlay() || card.EnergyCost.CostsX || card.DynamicVars.TryGetValue("HpLoss", out _)) continue;
            var cost = card.EnergyCost.GetAmountToSpend();
            if (card.TargetType == TargetType.AnyEnemy && card.Type == CardType.Attack &&
                card.DynamicVars.TryGetValue("Damage", out var damage))
            {
                var ids = targets.Where(t => card.CanPlayTargeting(enemies[t.Index])).Select(t => t.Index).ToArray();
                legal.Add(new(i, card.Id.Entry, cost, damage.IntValue, 0, ids));
            }
            else if (card.TargetType is TargetType.Self or TargetType.None && card.Type == CardType.Skill &&
                card.DynamicVars.TryGetValue("Block", out var block))
                legal.Add(new(i, card.Id.Entry, cost, 0, block.IntValue, []));
        }
        var moveToPlay = CoopPolicy.Next(cue, player.Energy, me.Creature.Block, incoming, legal, targets, played);
        if (moveToPlay == null) return null;
        var chosen = cards[moveToPlay.CardIndex];
        var target = moveToPlay.TargetIndex < 0 ? null : enemies[moveToPlay.TargetIndex];
        if (target != null && (!target.IsAlive || !chosen.CanPlayTargeting(target)) ||
            !chosen.CanPlay() || !chosen.TryManualPlay(target))
            throw new InvalidOperationException("游戏拒绝了当前出牌，已停止");
        return chosen;
    }
}
