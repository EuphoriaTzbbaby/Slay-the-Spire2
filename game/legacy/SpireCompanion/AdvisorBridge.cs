using MegaCrit.Sts2.Core.Runs;
using SpireCompanion.Core;

namespace SpireCompanion;

internal static class AdvisorBridge
{
    private static AdvisorContract? contract;
    private static string? incompatible;
    private static RunState? ownedRun;
    private static RunState? pausedRun;

    public static bool Available => Probe() != null;
    public static bool CanResume => pausedRun != null && ReferenceEquals(pausedRun, GameReader.SoloRun);
    public static void ForgetPause() => pausedRun = null;

    public static void ObserveLifecycle()
    {
        if (ownedRun == null && pausedRun == null) return;
        var current = GameReader.SoloRun;
        if (!ReferenceEquals(pausedRun, current)) pausedRun = null;
        if (ownedRun != null && !ReferenceEquals(ownedRun, current)) StopOwned();
        else if (ownedRun != null && !Status().AutoPlay) ownedRun = null;
    }

    private static AdvisorContract? Probe()
    {
        if (contract != null) return contract;
        if (incompatible != null) return null;
        var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "SpireAdvisor");
        if (assembly == null) return null;
        try
        {
            var type = assembly.GetType("SpireAdvisor.Entry")
                ?? throw new NotSupportedException("SpireAdvisor.Entry 不存在");
            return contract = new AdvisorContract(type);
        }
        catch (NotSupportedException error)
        {
            incompatible = $"SpireAdvisor {assembly.GetName().Version} 不兼容：{error.Message}";
            Godot.GD.PushWarning($"[SpireCompanion] {incompatible}");
            return null;
        }
    }

    public static AdvisorStatus Status() => Probe()?.Status()
        ?? new(false, false, false, incompatible ?? "尚未加载 SpireAdvisor");

    public static AdvisorRecommendation? CurrentRecommendation()
    {
        try
        {
            var status = Probe()?.Status();
            return status is { Connected: true } ? status.Current : null;
        }
        catch
        {
            return null;
        }
    }

    public static void StartAutoPlay()
    {
        if (!GameReader.SoloReady) throw new InvalidOperationException("请先进入单人对局，等待游戏就绪。");
        var advisor = Probe() ?? throw new InvalidOperationException("SpireAdvisor 未加载");
        var status = advisor.Status();
        if (!status.Connected || status.AutoPlay || SolverBridge.Owned ||
            SolverBridge.Status() is { FullAuto: true } or { Deploying: true })
            throw new InvalidOperationException("请先确认推理服务已连接，且没有其他自动操作。");
        if (!advisor.SetAutoPlay(true))
            throw new InvalidOperationException("SpireAdvisor 未能开启自动爬塔");
        pausedRun = null;
        ownedRun = GameReader.SoloRun;
    }

    public static void StopOwned()
    {
        pausedRun = null;
        var advisor = Probe();
        if (advisor != null && (ownedRun != null || advisor.Status().AutoPlay) && advisor.SetAutoPlay(false))
            throw new InvalidOperationException("SpireNet 停止未确认，请检查自动开关。");
        ownedRun = null;
    }

    public static void Pause()
    {
        var run = ownedRun;
        StopOwned();
        // Only resume the same session this panel originally started.
        if (ReferenceEquals(run, GameReader.SoloRun)) pausedRun = run;
    }

    public static bool StepOnce()
    {
        if (!GameReader.SoloReady || !GameReader.CanExecuteCommand()) return false;
        var advisor = Probe() ?? throw new InvalidOperationException("SpireAdvisor 未加载");
        return advisor.AssistTop();
    }
}
