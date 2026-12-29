using System.Net;
using System.Text;
using System.Text.Json;
using SpireCompanion.Core;

internal static class TeamDialogueChecks
{
    public static async Task<int> RunAsync()
    {
        int passed = 0;
        void Check(string name, bool ok)
        {
            if (!ok) throw new Exception("Team dialogue failed: " + name);
            Console.WriteLine("PASS Team: " + name);
            ++passed;
        }

        var guest = new GameSnapshot("Reward", "铁甲战士", 68, 80, 100, [], "无", false, "")
        {
            Deck = [new(0, "strike", "打击", "1", false)],
            Room = new("Reward", "卡牌奖励", "", [new("a", "血墙", "失去2点生命，获得16点格挡", false),
                new("b", "杂耍", "复制攻击牌", false), new("skip", "跳过", "", false)]) { Id = "guest-1" },
            Teammates = [new("主端", 70, 80, 7, 1, ["主端私有牌"], true)],
            Advisor = new(.97, null, null, [new("血墙", .88)])
        };
        var status = new CoopBotStatus(true, false, "已恢复待命", guest, guest.Fingerprint, Sequence: 5);
        CoopRequest? Route(string text) => CoopDialogue.Route(text, status);
        Check("only exact one-step orders execute", new[] { "队友只出一张", "队友，走一步！", "小棉花先出一张" }
            .All(q => Route(q)?.Cue == CoopCue.Step) && new[] { "你觉得队友只出一张好吗", "队友走一步吗？", "队友先出一张再结束", "不要只出一张" }
            .All(q => Route(q)?.Cue is null or CoopCue.None));
        Check("host picks are never routed to the guest", Route("选第二张") == null && Route("选血墙") == null);
        Check("resolve the guest's actual option and exclude skip from card ordinals",
            Route("队友选第二张") is { Cue: CoopCue.Choose, Option: "b" } &&
            Route("让队友选血墙") is { Cue: CoopCue.Choose, Option: "a" } &&
            Route("队友跳过奖励") is { Cue: CoopCue.Choose, Option: "skip" } &&
            Route("队友选第三张") is { Cue: CoopCue.None, Refusal.Length: > 0 });
        Check("no named choice when stale or when a shared vote is pending",
            new[] { status with { Shared = true }, status with { Stamp = "" }, status with { Online = false } }
                .All(s => CoopDialogue.Route("队友选血墙", s) is { Cue: CoopCue.None, Refusal.Length: > 0 }));
        Check("advice cannot submit a choice", new[] { "队友选哪张？", "给队友推荐一下", "队友要不要选血墙", "队友别选血墙" }
            .All(q => Route(q)?.Cue == CoopCue.None));

        using var client = new ChatClient(new GuestModel());
        var settings = new ChatSettings("https://model.example/v1", "test-model");
        Task<string> Ask(string q, CoopBotStatus current) => CoopDialogue.AskAsync(q, () => Task.FromResult(current), client, settings, "", default);
        var suggested = await Ask("队友应该拿哪张", status);
        Check("isolated advice renders only verified guest facts", suggested.Contains("血墙") && suggested.Contains("16点格挡")
            && !suggested.Contains("主端私有牌") && !suggested.Contains("虚构") && !suggested.Contains("SpireNet"));
        int reads = 0;
        var stale = await CoopDialogue.AskAsync("队友该拿哪张", () => Task.FromResult(++reads == 1 ? status :
            status with { Snapshot = guest with { Room = null }, Stamp = "next" }), client, settings, "", default);
        Check("discard late recommendations after a new screen or action", reads == 2 && stale.Contains("丢弃") &&
            !stale.Contains("血墙") && !CoopDialogue.SameView(status, status with { Sequence = 6 }));
        var fighting = status with { Snapshot = guest with { Room = null, Energy = 2, Hand = ["防御"] }, NextPlay = "先出「防御」。" };
        Check("read-only preview and own hand work without a model", (await Ask("队友手牌有哪些", fighting)).Contains("防御")
            && (await Ask("队友下一步怎么打", fighting)).Contains("先出") &&
            (await Ask("队友下一步怎么打", fighting with { Paused = true })).Contains("暂停"));
        Check("offline does not substitute the host", (await Ask("队友奖励有哪些", status with { Online = false })).Contains("读不到"));
        var receipt = new CoopChoiceReceipt(guest, guest.Room.Options[0]);
        Check("a specific card must enter the correct deck",
            receipt.Observe(guest with { Gold = 120, Teammates = [] }) == null &&
            receipt.Observe(guest with { Room = null, Deck = [.. guest.Deck, new(1, "other", "杂耍", "1", false)] }) == null &&
            receipt.Observe(guest with { Room = null, Deck = [.. guest.Deck, new(1, "wall", "血墙", "2", false)] })!.Contains("已加入"));
        return passed;
    }

    private sealed class GuestModel : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var data = payload.RootElement;
            using var context = JsonDocument.Parse(data.GetProperty("messages")[1].GetProperty("content").GetString()!);
            var snap = context.RootElement.GetProperty("snapshot");
            if (data.TryGetProperty("tools", out _) || snap.TryGetProperty("Advisor", out _) ||
                snap.TryGetProperty("Teammates", out _) || snap.GetProperty("Room").GetProperty("Id").GetString() != "guest-1")
                throw new Exception("Unexpected host data or tool in teammate request");
            var body = new { choices = new[] { new { message = new { content = """{"id":"a","reason":"虚构效果"}""" } } } };
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        }
    }
}
