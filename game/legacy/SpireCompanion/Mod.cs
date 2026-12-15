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
        var role = System.Environment.GetEnvironmentVariable("SPIRE_COMPANION_ROLE");
        if (string.Equals(role, "bot", StringComparison.OrdinalIgnoreCase))
        {
            var portText = System.Environment.GetEnvironmentVariable("SPIRE_COMPANION_COOP_PORT");
            var port = int.TryParse(portText, out var parsed) && parsed is > 0 and <= 65535 ? parsed : 17870;
            Callable.From(() => { _ = new CoopBotHost(tree, port); }).CallDeferred();
            GD.Print($"[SpireCompanion] CoopBot 模式初始化：监听 127.0.0.1:{port}。");
            return;
        }
        // A Func<> return value would be marshalled to Variant and throw: the panel is a Node, not a Variant.
        Callable.From(() => { _ = new CompanionPanel(tree); }).CallDeferred();
        GD.Print("[SpireCompanion] 初始化：只读建议模式，F9 显示/隐藏窗口。");
    }
}
