#if COOP_QA
using Godot;
using SpireCompanion.Core;
using System.Text.Json;

namespace SpireCompanion;

// Linked only into -c CoopSmoke. Runs on a fresh rehearsal profile, never in the Release mod.
internal static class LocalProbe
{
    internal static Action<string>? HostAction;
    internal static string LatestTeamReply = "";

    public static void Start(SceneTree tree)
    {
        if (!CoopLobby.Rehearsal ||
            System.Environment.GetEnvironmentVariable("SPIRE_COOP_TEST_DIR") is not { Length: > 0 } root) return;
        var role = CoopLobby.IsBot ? "bot" : "host";
        var path = Path.Combine(root, role);
        Directory.CreateDirectory(path);
        var request = Path.Combine(path, "request");
        var response = Path.Combine(path, "response");
        var recording = File.Exists(Path.Combine(root, "record"));
        if (recording) Directory.CreateDirectory(Path.Combine(path, "frames"));
        ulong nextInput = 0, nextFrame = 0;
        tree.ProcessFrame += () =>
        {
            var now = Time.GetTicksMsec();
            if (recording && now >= nextFrame)
            {
                nextFrame = now + 40;
                try
                {
                    var stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    using var frame = tree.Root.GetTexture().GetImage();
                    if (frame.GetWidth() > 0 && frame.SaveJpg(Path.Combine(path, "frames", $"{stamp}.jpg"), .93f) != Error.Ok)
                        recording = false;
                }
                catch (Exception) { recording = false; }
            }
            if (now < nextInput) return;
            nextInput = now + 80;
            if (!File.Exists(request)) return;
            string reply;
            try
            {
                var command = File.ReadAllText(request).Trim();
                File.Delete(request);
                if (command == "quit") { MegaCrit.Sts2.Core.Nodes.NGame.Instance?.Quit(); return; }
                if (command == "state") reply = JsonSerializer.Serialize(GameReader.ReadChoiceSnapshot());
                else if (!CoopLobby.IsHost || GameReader.PairPlayer() == null || HostAction == null)
                    throw new InvalidOperationException("测试主端未就绪");
                else if (command == "team_reply") reply = JsonSerializer.Serialize(LatestTeamReply);
                else { HostAction(command); reply = "ok"; }
            }
            catch (Exception e) { reply = "error " + e.GetBaseException().Message; }
            File.WriteAllText(response + ".new", reply);
            File.Move(response + ".new", response, true);
        };
    }
}

internal sealed partial class CompanionPanel
{
    private void ConnectTestVoice()
    {
        // Fail closed even if a test accidentally toggles QQ without the replay service.
        if (!CoopLobby.Rehearsal || !CoopLobby.IsHost ||
            System.Environment.GetEnvironmentVariable("SPIRE_COOP_TEST_DIR") is not { Length: > 0 } root)
            throw new InvalidOperationException("演练语音缺少隔离目录");
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "fixture-session.json")));
        var port = doc.RootElement.GetProperty("port").GetInt32();
        var token = doc.RootElement.GetProperty("token").GetString();
        if (port is < 1024 or > 65535 || string.IsNullOrEmpty(token)) throw new InvalidDataException();
        voice.Start(port, token);
        message = "演练中，仅处理预设音频。";
    }

    // Simulate explicit human inputs. All bot commands use the ordinary panel and authenticated client.
    private void BindTestInputs()
    {
        chat.ReplyReady += text => { if (text.StartsWith("队友：")) LocalProbe.LatestTeamReply = text; };
        LocalProbe.HostAction = code =>
        {
            switch (code)
            {
                case "act" when !coopAct.Disabled: coopAct.EmitSignal(Button.SignalName.Pressed); break;
                case "pause" when !coopPause.Disabled: coopPause.EmitSignal(Button.SignalName.Pressed); break;
                case "listen": voiceListen.EmitSignal(Button.SignalName.Pressed); break;
                case "chat": panel.Show(); tabs.CurrentTab = 0; break;
                case "status": panel.Show(); tabs.CurrentTab = 2; break;
                case "hide": panel.Hide(); break;
                case "menu" when !coopOptions.Disabled: coopOptions.ShowPopup(); break;
                case "dismiss": coopOptions.GetPopup().Hide(); break;
                case "step" when GameReader.PairPlayer() is { } me && GameReader.CanPairAct(me):
                    if (GameReader.PlayPairStep(me, CoopCue.Act, 0) == null) GameReader.EndTurn();
                    break;
                default:
                    if (code.StartsWith("text ") &&
                        (code[5..] is "队友手牌有哪些" or "队友下一步怎么打" or "队友奖励有哪些" ||
                         CoopDialogue.Route(code[5..], lastCoop) is { Cue: not CoopCue.None }))
                    {
                        LocalProbe.LatestTeamReply = "";
                        if (chat.SubmitExternal(code[5..])) break;
                    }
                    if (code.StartsWith("room ") && GameReader.ReadChoiceSnapshot().Room is { } room &&
                        room.Options.Any(x => x.Id == code[5..] && !x.Locked) && GameReader.SubmitChoice(room.Kind, code[5..])) break;
                    throw new InvalidOperationException("控件暂不可用或测试指令不受支持");
            }
        };
    }
}
#endif
