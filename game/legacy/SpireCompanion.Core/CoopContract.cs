using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SpireCompanion.Core;

public sealed record CoopAction(string Type, int CardIndex = -1, int TargetIndex = -1);

public sealed record CoopTurnPlan(CoopAction[] Actions, string Summary);

public sealed record CoopBotStatus(bool Online, bool Busy, string LastAction, GameSnapshot? Snapshot = null,
    string Stamp = "", bool Paused = false, bool Ended = false, bool Shared = false, bool Waiting = false,
    long Sequence = 0, string NextPlay = "");

public sealed record CoopExecuteResult(bool Ok, int Executed, string Message);

public static class CoopTurnPlanner
{
    public static (string SystemPrompt, string UserPayload) BuildPrompt(
        GameSnapshot hostSnapshot, GameSnapshot botSnapshot, string directive)
    {
        var system = "你是《杀戮尖塔 2》双人联机中的 AI 队友（奶龙性格，靠谱且听指挥）。现在轮到你出牌，请一次性规划你本回合的出牌序列。" +
            "只输出 JSON：{\"actions\":[{\"type\":\"play\",\"card_index\":0,\"target_index\":0},{\"type\":\"end_turn\"}],\"summary\":\"不超过40字的奶龙口吻口播，告诉队友你打了什么、留了什么给队友\"}。" +
            "不要 Markdown、不要额外文字。规则：" +
            "1. card_index 必须是 bot_hand 中的有效索引（从 0 开始），注意打出后手牌会变化，优先按从高费/关键牌到低费、或同类牌从高索引到低索引减少错位，但服务端会按牌名/索引校验；" +
            "2. 对单体敌人打出的牌必须给 target_index（bot_enemies 的有效索引，从 0 开始）；非指向牌 target_index 填 -1；" +
            "3. 出牌顺序铁律：先打 0 费/抽牌/易伤/力量/增益 → 再打高伤/集火残血或可斩杀目标 → 根据预计来伤缺口补足格挡 → 最后若无牌可打加 {\"type\":\"end_turn\"}；" +
            "4. 必须严格服从 player_directive（如集火左边=target 0、集火右边=最后一个敌人、先叠甲、留残血等）；" +
            "5. 总费用不能超过 bot_energy（0 费牌不耗能）。";

        var user = JsonSerializer.Serialize(new
        {
            player_directive = string.IsNullOrWhiteSpace(directive) ? "正常发挥，配合队友尽量减少团队战损" : directive,
            teammate_player = SnapshotBrief.Describe(hostSnapshot),
            bot_brief = SnapshotBrief.Describe(botSnapshot),
            bot_hp = $"{botSnapshot.Hp}/{botSnapshot.MaxHp}",
            bot_block = botSnapshot.Block,
            bot_energy = botSnapshot.Energy ?? 0,
            bot_hand = botSnapshot.Cards.Select(c => new { index = c.Index, name = c.Name, cost = c.Cost, text = c.Text }).ToArray(),
            bot_enemies = botSnapshot.Enemies.Select(e => new { index = e.Index, name = e.Name, hp = e.Hp, max_hp = e.MaxHp, block = e.Block, intent = e.Intent }).ToArray(),
        }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        return (system, user);
    }

    public static CoopTurnPlan ParsePlan(string raw, int handCount, int enemyCount)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new([], "");
        var start = raw.IndexOf('{');
        var end = raw.LastIndexOf('}');
        if (start < 0 || end <= start) return new([], "");
        try
        {
            using var doc = JsonDocument.Parse(raw[start..(end + 1)]);
            var root = doc.RootElement;
            var summary = root.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.String
                ? s.GetString()?.Trim() ?? ""
                : "";
            var actions = new List<CoopAction>();
            if (root.TryGetProperty("actions", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (actions.Count >= 12) break;
                    var type = item.TryGetProperty("type", out var t) ? (t.GetString() ?? "").Trim().ToLowerInvariant() : "";
                    if (type == "end_turn")
                    {
                        actions.Add(new("end_turn"));
                        break;
                    }
                    if (type != "play") continue;
                    var cardIdx = item.TryGetProperty("card_index", out var ci) && ci.TryGetInt32(out var c) ? c : -1;
                    var targetIdx = item.TryGetProperty("target_index", out var ti) && ti.TryGetInt32(out var tgt) ? tgt : -1;
                    if (cardIdx < 0 || cardIdx >= handCount) continue;
                    if (targetIdx < -1 || targetIdx >= enemyCount) targetIdx = enemyCount > 0 ? 0 : -1;
                    actions.Add(new("play", cardIdx, targetIdx));
                }
            }
            return new(actions.ToArray(), summary);
        }
        catch (JsonException)
        {
            return new([], "");
        }
    }

    public static bool IsCoopCombatCommand(string text) =>
        !string.IsNullOrWhiteSpace(text) &&
        Regex.IsMatch(text, "到你了|你来打|你先打|你出牌|帮我打|集火|先叠甲|先挂易伤|留给我|别结束回合|结束回合");
}
