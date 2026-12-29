using SpireCompanion.Core;

namespace SpireCompanion;

internal static class AdvisorBridge
{
    private static AdvisorContract? contract;
    private static string? incompatible;
    private static bool owned;

    public static bool Available => Probe() != null;
    public static bool Owned => owned && (Probe()?.Status().AutoPlay ?? false);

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
        var advisor = Probe() ?? throw new InvalidOperationException("SpireAdvisor 未加载");
        var status = advisor.Status();
        if (!status.Connected || status.AutoPlay || SolverBridge.Owned ||
            SolverBridge.Status() is { FullAuto: true } or { Deploying: true })
            throw new InvalidOperationException("请先确认推理服务已连接，且没有其他自动操作。");
        owned = true;
        try
        {
            if (!advisor.SetAutoPlay(true))
                throw new InvalidOperationException("SpireAdvisor 未能开启自动爬塔");
        }
        catch
        {
            owned = false;
            throw;
        }
    }

    public static void StopOwned()
    {
        var advisor = Probe();
        if (advisor == null)
        {
            owned = false;
            return;
        }
        if (owned || advisor.Status().AutoPlay)
            advisor.SetAutoPlay(false);
        owned = false;
    }

    public static bool StepOnce()
    {
        var advisor = Probe() ?? throw new InvalidOperationException("SpireAdvisor 未加载");
        return advisor.AssistTop();
    }
}
