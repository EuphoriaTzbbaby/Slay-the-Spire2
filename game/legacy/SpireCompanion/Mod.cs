using Godot;
using MegaCrit.Sts2.Core.Modding;
using System.Runtime.CompilerServices;

namespace SpireCompanion;

[ModInitializer(nameof(Initialize))]
public static class Mod
{
    public static void Initialize()
    {
        StartPanel();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StartPanel()
    {
        var tree = (SceneTree)Engine.GetMainLoop();
        CoopLobby.Start(tree);
#if COOP_QA
        LocalProbe.Start(tree);
#endif
        var role = System.Environment.GetEnvironmentVariable("SPIRE_COMPANION_ROLE");
        if (string.Equals(role, "bot", StringComparison.OrdinalIgnoreCase))
        {
            if (!CoopLobby.Paired) { GD.PushWarning("[Coop] 会话信息缺失，副端保持手动。"); return; }
            var portText = System.Environment.GetEnvironmentVariable("SPIRE_COMPANION_COOP_PORT");
            var port = int.TryParse(portText, out var parsed) && parsed is > 0 and <= 65535 ? parsed : 17870;
            Callable.From(() =>
            {
                try { _ = new CoopBotHost(tree, port); }
                catch (Exception error) { GD.PushError("[Coop] 启动失败，请手动接管：" + error.Message); }
            }).CallDeferred();
            GD.Print($"[SpireCompanion] CoopBot 模式初始化：监听 127.0.0.1:{port}。");
            return;
        }
        // A Func<> return value would be marshalled to Variant and throw: the panel is a Node, not a Variant.
        Callable.From(() => { _ = new CompanionPanel(tree); }).CallDeferred();
        GD.Print("[SpireCompanion] 初始化完成，F9 显示或隐藏窗口，双击 Q 开关语音。");
    }
}
