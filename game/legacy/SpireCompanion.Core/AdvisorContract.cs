using System.Collections;
using System.Reflection;
using System.Text.Json.Nodes;

namespace SpireCompanion.Core;

public sealed record AdvisorActionView(string Label, double Prob, bool Banned = false);

public sealed record AdvisorRecommendation(double? WinRate, double? Value, double? HpPred, AdvisorActionView[] TopActions)
{
    // Filtering unsupported rows must never promote another row to a clickable first action.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool FirstRowKnown { get; init; } = true;
}

public sealed record AdvisorStatus(bool Available, bool Connected, bool AutoPlay, string Description, AdvisorRecommendation? Current = null);

/// <summary>Reflection contract for SpireAdvisor.Entry so SpireCompanion stays decoupled from its assembly.</summary>
public sealed class AdvisorContract
{
    private const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    private readonly FieldInfo loopField;

    public AdvisorContract(Type entryType)
    {
        loopField = entryType.GetField("Loop", AnyStatic)
            ?? throw new NotSupportedException("SpireAdvisor.Entry.Loop 不存在");
    }

    private object? GetLoop() => loopField.GetValue(null);

    public AdvisorStatus Status()
    {
        var loop = GetLoop();
        if (loop == null)
            return new(true, false, false, "SpireAdvisor 已加载，等待初始化");

        var loopType = loop.GetType();
        var connected = ReadConnected(loop, loopType);
        var autoPlay = ReadAutoPlay(loop, loopType);
        var recommendation = connected ? ReadRecommendation(loop, loopType) : null;

        string description;
        if (!connected)
            description = "SpireAdvisor 已加载（推理服务未连接）";
        else if (autoPlay)
            description = "SpireNet 自动爬塔中";
        else
            description = "SpireNet 就绪";

        return new(true, connected, autoPlay, description, recommendation);
    }

    public bool SetAutoPlay(bool enabled)
    {
        var loop = GetLoop() ?? throw new InvalidOperationException("SpireAdvisor 尚未初始化");
        var auto = loop.GetType().GetField("_autoPlay", AnyInstance)?.GetValue(loop)
            ?? throw new NotSupportedException("SpireAdvisor._autoPlay 不可用");
        var enabledProp = auto.GetType().GetProperty("Enabled", AnyInstance)
            ?? throw new NotSupportedException("SpireAdvisor AutoPlay.Enabled 不可用");
        enabledProp.SetValue(auto, enabled);
        auto.GetType().GetMethod("ResetPending", AnyInstance, Type.EmptyTypes)?.Invoke(auto, null);
        return enabledProp.GetValue(auto) as bool? ?? false;
    }

    public bool AssistTop()
    {
        var loop = GetLoop() ?? throw new InvalidOperationException("SpireAdvisor 尚未初始化");
        var method = loop.GetType().GetMethod("AssistTop", AnyInstance, Type.EmptyTypes)
            ?? throw new NotSupportedException("SpireAdvisor.AssistTop 不可用");
        return method.Invoke(loop, null) as bool? ?? false;
    }

    private static bool ReadConnected(object loop, Type loopType)
    {
        var client = loopType.GetField("_client", AnyInstance)?.GetValue(loop);
        if (client == null) return false;
        var type = client.GetType();
        if (type.GetField("Connected", AnyInstance)?.GetValue(client) is bool fieldVal) return fieldVal;
        if (type.GetProperty("Connected", AnyInstance)?.GetValue(client) is bool propVal) return propVal;
        return false;
    }

    private static bool ReadAutoPlay(object loop, Type loopType)
    {
        var auto = loopType.GetField("_autoPlay", AnyInstance)?.GetValue(loop);
        if (auto == null) return false;
        var type = auto.GetType();
        if (type.GetProperty("Enabled", AnyInstance)?.GetValue(auto) is bool propVal) return propVal;
        if (type.GetField("Enabled", AnyInstance)?.GetValue(auto) is bool fieldVal) return fieldVal;
        return false;
    }

    private static AdvisorRecommendation? ReadRecommendation(object loop, Type loopType)
    {
        var rawReply = loopType.GetProperty("AskReply", AnyInstance)?.GetValue(loop)
            ?? loopType.GetField("_reply", AnyInstance)?.GetValue(loop);
        var reply = rawReply as JsonObject;
        if (reply == null && rawReply != null)
        {
            var json = rawReply.GetType().GetMethod("ToJsonString", AnyInstance, Type.EmptyTypes)?.Invoke(rawReply, null) as string;
            if (!string.IsNullOrEmpty(json)) reply = JsonNode.Parse(json) as JsonObject;
        }
        if (reply == null) return null;
        if (reply["ok"] is JsonValue okVal && okVal.TryGetValue(out bool ok) && !ok) return null;

        var winRate = TryNum(reply["pwin"]);
        if (winRate is < 0 or > 1) winRate = null;
        var value = TryNum(reply["value"]);
        var hpPred = TryNum(reply["hp_pred"]);
        var labels = ReadLabels(loop, loopType);
        var actions = ParseActions(reply["actions"] as JsonArray, labels, out var firstKnown);
        if (winRate == null && value == null && actions.Length == 0) return null;
        return new(winRate, value, hpPred, actions) { FirstRowKnown = firstKnown };
    }

    private static List<string> ReadLabels(object loop, Type loopType)
    {
        var result = new List<string>();
        var raw = loopType.GetField("_shownLabels", AnyInstance)?.GetValue(loop);
        if (raw is IEnumerable enumerable)
        {
            foreach (var item in enumerable)
                result.Add(item?.ToString() ?? "");
        }
        return result;
    }

    private static AdvisorActionView[] ParseActions(JsonArray? acts, List<string> labels, out bool firstKnown)
    {
        firstKnown = false;
        if (acts == null || acts.Count == 0) return [];
        var merged = new List<(string Label, double Prob, bool Banned, int Order)>();
        for (int i = 0; i < acts.Count; i++)
        {
            if (acts[i] is not JsonObject item) continue;
            var row = item["row"] is JsonValue rv && rv.TryGetValue(out int r) ? r : -1;
            if (TryNum(item["prob"]) is not { } prob || prob is <= 0 or > 1) continue;
            var banned = item["banned"] is JsonValue bv && bv.TryGetValue(out bool b) && b;
            var label = row >= 0 && row < labels.Count && !string.IsNullOrWhiteSpace(labels[row])
                ? labels[row]
                : (row >= 0 ? $"#{row}" : "");
            if (banned || string.IsNullOrEmpty(label) || label.StartsWith('#')) continue;

            if (i == 0) firstKnown = true;
            var existing = merged.FindIndex(m => m.Label == label && m.Banned == banned);
            if (existing >= 0)
            {
                var prev = merged[existing];
                merged[existing] = (prev.Label, Math.Min(1, prev.Prob + prob), prev.Banned, prev.Order);
            }
            else
            {
                merged.Add((label, prob, banned, i));
            }
        }
        merged.Sort((a, b) => a.Banned != b.Banned ? a.Banned.CompareTo(b.Banned) : a.Order.CompareTo(b.Order));
        return merged.Take(5).Select(m => new AdvisorActionView(m.Label, m.Prob, m.Banned)).ToArray();
    }

    private static double? TryNum(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue(out double d) && !double.IsNaN(d) && !double.IsInfinity(d)) return d;
        if (value.TryGetValue(out float f) && !float.IsNaN(f) && !float.IsInfinity(f)) return f;
        if (value.TryGetValue(out int i)) return i;
        return null;
    }
}
