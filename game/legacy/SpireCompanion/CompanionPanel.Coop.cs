using Godot;
using MegaCrit.Sts2.Core.Localization.Fonts;
using SpireCompanion.Core;

namespace SpireCompanion;

internal sealed partial class CompanionPanel
{
    private bool coopPolling;
    private MenuButton coopOptions = null!;
    private string coopOptionsKey = "", lastAutoTurn = "";
    private string[] optionIds = [];
    private long coopSequence = DateTime.UtcNow.Ticks, awaitingOrder, acceptedSequence;
    private bool pauseRequested;

    private void CreateCoopHud(CanvasLayer layer)
    {
        var frame = new PanelContainer { Theme = panel.Theme, Position = new Vector2(575, 76) };
        frame.AddThemeStyleboxOverride("panel", UiStyle.Box(new Color("14293BF0"), new Color("45CBB1"), 15, 9));
        layer.AddChild(frame);
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 10);
        frame.AddChild(row);
        coopStatus = new Label { Text = "等待队友", CustomMinimumSize = new Vector2(335, 0),
            ClipText = true, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis };
        coopStatus.AddThemeColorOverride("font_color", new Color("D6FFF6"));
        coopStatus.AddThemeFontSizeOverride("font_size", 21);
        row.AddChild(coopStatus);
        coopAct = new Button { Text = "到你了", TooltipText = "交给队友行动，只操作队友自己的角色" };
        coopAct.Pressed += () =>
        {
            if (CoopPolicy.DefaultChoice(lastCoop.Snapshot?.Room) is { } item) IssueCoop(CoopCue.Choose, item.Id);
            else IssueCoop(CoopCue.Act);
        };
        coopOptions = new MenuButton { Text = "选项", TooltipText = "选择战术，或指定队友的个人选项" };
        coopOptions.GetPopup().IdPressed += id =>
        {
            if (id < 100) IssueCoop((CoopCue)id);
            else if (id - 100 < optionIds.Length) IssueCoop(CoopCue.Choose, optionIds[id - 100]);
        };
        coopPause = new Button { Text = "暂停" };
        coopPause.Pressed += () => IssueCoop(lastCoop.Paused ? CoopCue.Resume : CoopCue.Pause);
        UiStyle.Primary(coopAct);
        UiStyle.Secondary(coopOptions);
        UiStyle.Secondary(coopPause);
        foreach (var button in new Button[] { coopAct, coopOptions, coopPause })
        {
            UiStyle.Size(button, 44, 95);
            button.AddThemeFontSizeOverride("font_size", 21);
            button.Disabled = true;
            row.AddChild(button);
        }
        panel.Position = new Vector2(16, 140);
#if COOP_QA
        if (CoopLobby.Rehearsal) BindTestInputs();
#endif
    }

    private async Task PollCoopStatusAsync()
    {
        coopPolling = true;
        var status = await coop.GetStatusAsync().ConfigureAwait(false);
        mainQueue.Enqueue(() =>
        {
            coopPolling = false;
            if (status.Online && status.Sequence < Math.Max(lastCoop.Sequence, acceptedSequence)) return;
            if (status.Online && status.Sequence == coopSequence && !coopBusy)
                pauseRequested = status.Paused;
            lastCoop = status;
            var s = status.Snapshot;
            var ready = status.Online && s != null && status.Stamp.Length > 0;
            var canTurn = s?.CanEndTurn == true && !status.Ended && s.Room == null;
            var shared = status.Shared || status.Waiting;
            var options = !shared && s?.Room is { } room ? room.Options : [];
            var canSend = ready && !status.Paused && !status.Busy && !coopBusy && !pauseRequested;
            var choice = !shared ? CoopPolicy.DefaultChoice(s?.Room) : null;
            coopAct.Disabled = !canSend || !(canTurn || choice != null);
            coopAct.Text = choice?.Id == "proceed" ? "继续" : choice == null ? "到你了" :
                s?.Room?.Kind == "Reward" ? "选首张" : "领取";
            coopAct.TooltipText = choice == null ? "只让队友行动" : $"让队友选择「{choice.Name}」";
            coopPause.Disabled = !status.Online;
            coopPause.Text = status.Paused ? "恢复" : pauseRequested ? "重试暂停" : "暂停";
            coopOptions.Disabled = !canSend || !(canTurn || options.Any(x => !x.Locked));
            var hint = !status.Online ? "队友未连接" : s == null ? CoopLobby.Status :
                status.Paused ? "已暂停" : status.Busy ? "行动中" :
                status.Ended ? "已结束回合" : status.Waiting ? "已跟票" : shared ? "等你投票" :
                s.Room?.Title ?? (canTurn ? $"能量 {s.Energy} · 待命" : "等待结算");
            coopStatus.Text = s == null ? hint : $"队友  HP {s.Hp}/{s.MaxHp}  ·  {hint}";
            coopStatus.TooltipText = status.Paused ? "可在队友窗口手动接管。" + status.LastAction :
                status.NextPlay.Length == 0 ? status.LastAction : $"下一步预计{status.NextPlay}\n上次操作：{status.LastAction}";
            SetCoopMenu(canTurn, options);
            if (!status.Busy && status.Online && awaitingOrder > 0 && status.Sequence == awaitingOrder && !coopBusy)
            {
                awaitingOrder = 0;
                chat.SayLocal("队友：" + status.LastAction);
            }
            if (s?.Teammates is not [{ EndedTurn: true }]) return;
            var key = $"{s.Floor}/{s.CombatTurn}";
            if (lastAutoTurn == key || !canTurn) return;
            if (status.Paused || pauseRequested || status.Busy || coopBusy) { lastAutoTurn = key; return; }
            if (canSend)
            {
                lastAutoTurn = key;
                IssueCoop(CoopCue.Act);
            }
        });
    }

    private void SetCoopMenu(bool combat, RoomOptionView[] options)
    {
        var popup = coopOptions.GetPopup();
        var key = combat ? "combat" : string.Join("|", options.Select(x => $"{x.Id}:{x.Name}:{x.Detail}:{x.Locked}"));
        if (coopOptionsKey == key) return;
        if (popup.Visible) popup.Hide();
        coopOptionsKey = key;
        popup.Clear();
        popup.AddThemeFontSizeOverride("font_size", 22);
        popup.AddThemeStyleboxOverride("panel", UiStyle.Box(new Color("14293BF8"), new Color("45CBB1"), 12, 12));
        popup.AddThemeColorOverride("font_color", new Color("D6FFF6"));
        optionIds = options.Select(x => x.Id).ToArray();
        if (FontManager.GetSubstituteFont("zhs", FontType.Regular) is { } font) popup.AddThemeFontOverride("font", font);
        if (combat)
        {
            foreach (var (action, label) in new[] { (CoopCue.Step,"只出一张"), (CoopCue.Left,"集火左边"), (CoopCue.Right,"集火右边"),
                (CoopCue.Defend,"先叠甲"), (CoopCue.Bash,"先挂易伤"), (CoopCue.End,"队友结束回合") })
                popup.AddItem(label, (int)action);
            return;
        }
        for (var i = 0; i < options.Length; ++i)
        {
            var option = options[i];
            popup.AddItem($"{i+1}. {option.Name}", i + 100);
            popup.SetItemDisabled(i, option.Locked);
            popup.SetItemTooltip(i, option.Detail);
        }
    }

    private void IssueCoop(CoopCue cue, string option = "")
    {
        bool pauseOrder = cue is CoopCue.Pause or CoopCue.Hold;
        if (pauseOrder) { pauseRequested = true; awaitingOrder = 0; }
        else if (coopBusy || awaitingOrder > 0)
        { chat.Notify("请等队友这一步结算，或点暂停接手。"); return; }
        if (!pauseOrder && cue != CoopCue.Resume)
        {
            if (pauseRequested || lastCoop.Paused) { chat.Notify("队友已暂停，请先恢复。"); return; }
            if (lastCoop.Busy) { chat.Notify("队友正在行动，可点暂停接手。"); return; }
            if (GameReader.PairPlayer() == null || !lastCoop.Online || lastCoop.Stamp == "")
            { chat.Notify("双人跑局还未就绪。"); return; }
            if (lastCoop.Shared || lastCoop.Waiting) { chat.Notify("请在主窗口投票，队友将跟随你。"); return; }
            if (cue == CoopCue.Act && lastCoop.Snapshot?.Room is { } room)
            {
                if (room.Kind is "Reward" or "Relic" || CoopPolicy.DefaultChoice(room) is not { } pick)
                { chat.Notify("请从顶部选项指定队友要做的事。"); return; }
                cue = CoopCue.Choose;
                option = pick.Id;
            }
        }
        if (cue is CoopCue.Step or CoopCue.Pause or CoopCue.Hold &&
            lastCoop.Snapshot is { Teammates: [{ EndedTurn: true }] } snapshot)
            lastAutoTurn = $"{snapshot.Floor}/{snapshot.CombatTurn}";
        coopBusy = true;
        coopAct.Disabled = coopOptions.Disabled = true;
        var order = new CoopOrder(++coopSequence, lastCoop.Stamp, cue, option);
        GD.Print($"[Coop] submit #{order.Sequence} {cue}");
        _ = SendCoopAsync(order);
    }

    private async Task SendCoopAsync(CoopOrder order)
    {
        var result = await coop.SubmitAsync(order).ConfigureAwait(false);
        mainQueue.Enqueue(() =>
        {
            if (order.Sequence != coopSequence) return;
            coopBusy = false;
            coopPollTimer = 0;
            GD.Print($"[Coop] receipt #{order.Sequence} ok={result.Ok} {result.Message}");
            if (result.Ok) acceptedSequence = order.Sequence;
            if (result.Ok && order.Cue == CoopCue.Resume) pauseRequested = false;
            if (result.Ok && (CoopPolicy.IsTurn(order.Cue) || order.Cue == CoopCue.Choose))
            {
                awaitingOrder = order.Sequence;
                chat.Notify(result.Message);
            }
            else chat.SayLocal("队友：" + result.Message);
        });
    }
}
