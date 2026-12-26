using Environment = System.Environment;
using Godot;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Runs;

namespace SpireCompanion;

/// <summary>Opt-in local ENet bootstrap. Only the launcher creates this one-use rendezvous.</summary>
internal sealed class CoopLobby
{
    private readonly SceneTree tree;
    private readonly bool bot;
    private readonly string signal;
    private readonly ulong guest;
    private readonly ulong started = Time.GetTicksMsec();
    private ulong next;
    private bool opened, selected, ready, firstGameAcknowledged;
    private string previous = "";
    private bool joined, profileReady;
    private NMultiplayerSubmenu? multiplayer;

    public static bool IsBot => Environment.GetEnvironmentVariable("SPIRE_COMPANION_ROLE") == "bot";
    public static bool IsHost => Environment.GetEnvironmentVariable("SPIRE_COMPANION_ROLE") == "host";
    public static string Token => Environment.GetEnvironmentVariable("SPIRE_COMPANION_SESSION") ?? "";
    public static ulong Guest => ulong.TryParse(Environment.GetEnvironmentVariable("SPIRE_COMPANION_GUEST"), out var id) ? id : 0;
    public static bool Paired => (IsHost || IsBot) && Token.Length >= 32 && Guest > 1;
    public static bool Rehearsal => Paired && Environment.GetEnvironmentVariable("SPIRE_COMPANION_REHEARSAL") == "1";
    public static string DataDirectory
    {
        get
        {
#if COOP_QA
            if (Rehearsal && Environment.GetEnvironmentVariable("SPIRE_COOP_TEST_DIR") is { Length: > 0 } root)
                return Path.Combine(root, "mod");
#endif
            return ProjectSettings.GlobalizePath(Rehearsal
                ? "user://spire-companion-rehearsal" : "user://spire-companion");
        }
    }
    public static string Status { get; private set; } = "等待联机";

    public static void Start(SceneTree tree)
    {
        if (Paired && Environment.GetEnvironmentVariable("SPIRE_COMPANION_LOBBY") is { Length: > 0 } path &&
            ulong.TryParse(Environment.GetEnvironmentVariable("SPIRE_COMPANION_GUEST"), out var id))
            _ = new CoopLobby(tree, path, id);
    }

    private CoopLobby(SceneTree tree, string signal, ulong guest)
    {
        this.tree = tree;
        this.signal = signal;
        this.guest = guest;
        bot = IsBot;
        tree.ProcessFrame += Tick;
    }

    private void Finish(string status)
    {
        tree.ProcessFrame -= Tick;
        Status = status;
        GD.Print($"[Coop] {status}");
    }

    private void Tick()
    {
        var now = Time.GetTicksMsec();
        if (now < next) return;
        next = now + 250;
        try
        {
            if (RunManager.Instance.IsInProgress) { Finish("已进入跑局"); return; }
            if (now - started > 120000) { Finish("组队等待超时，请在大厅手动确认"); return; }
            var screen = ActiveScreenContext.Instance?.GetCurrentScreen();
            var name = screen?.GetType().Name ?? "-";
            if (name != previous)
            {
                GD.Print($"[Coop] screen={name}");
                previous = name;
                next = now + 900;
                return;
            }
            if (!profileReady && screen is NMainMenu or NCharacterSelectScreen)
            {
                // Do not let a new offline profile open solo tutorials over a synchronized map/combat.
                SaveManager.Instance.Progress.EnableFtues = false;
                profileReady = true;
            }
            if (screen is NMainMenu menu && !opened && now - started > 2500)
            {
                if (bot && !File.Exists(signal)) return;
                opened = true;
                if (bot)
                {
                    Status = "正在加入本机房间";
                    multiplayer = menu.OpenMultiplayerSubmenu();
                }
                else
                {
                    Status = "正在开房";
                    menu.OpenMultiplayerSubmenu().FastHost(GameMode.Standard, false);
                }
                next = now + 1500;
                return;
            }
            // The fresh offline bot has no solo history. Only acknowledge its first-game tutorial.
            if (bot && multiplayer != null && !firstGameAcknowledged && screen is NMultiplayerWarningPopup warning)
            {
                var dialog = warning.FindChildren("*", "Control", true, false).OfType<NVerticalPopup>().FirstOrDefault();
                if (dialog?.NoButton is not { IsEnabled: true } proceed) return;
                firstGameAcknowledged = true;
                proceed.ForceClick();
                next = now + 850;
                return;
            }
            if (bot && multiplayer != null && !joined && screen is NMultiplayerSubmenu)
            {
                // With Steam disabled the game's own join screen starts a localhost connection.
                joined = true;
                multiplayer.OnJoinFriendsPressed();
                next = now + 1500;
                return;
            }
            if (screen is not NCharacterSelectScreen { Lobby: { } lobby } select) return;
            if (lobby.NetService.Type != (bot ? NetGameType.Client : NetGameType.Host)) return;
            if (!bot && !File.Exists(signal)) File.WriteAllText(signal, "ready");
            if (lobby.Players.Count != 2 || !lobby.Players.Any(p => p.id == guest)) { Status = "等待队友加入"; return; }
            if ((lobby.LocalPlayer.id == guest) != bot) { Finish("联机身份不符，已停止"); return; }
            if (!bot && !Rehearsal)
            {
                Finish("队友已加入，请选角并确认出发");
                return;
            }
            if (!selected)
            {
                var ironclad = select.FindChildren("*", "Control", true, false).OfType<NCharacterSelectButton>()
                    .FirstOrDefault(b => b.IsVisibleInTree() && !b.IsLocked && b.Character?.Id.Entry == "IRONCLAD");
                if (ironclad == null) { Status = "等待铁甲战士可选"; return; }
                select.SelectCharacter(ironclad);
                selected = true;
                next = now + 1000;
                GD.Print("[Coop] 选定铁甲战士");
                return;
            }
            if (!ready && !lobby.LocalPlayer.isReady && lobby.LocalPlayer.character?.Id.Entry == "IRONCLAD")
            {
                ready = true;
                Status = "已准备，等待队友";
                lobby.SetReady(true);
                GD.Print("[Coop] 已发送准备");
            }
        }
        catch (Exception e) { Finish("自动组队中止：" + e.GetBaseException().Message); }
    }
}
