using System.Net;
using System.Text.Json;
using SpireCompanion.Core;

internal static class AdvisorGuidanceChecks
{
    private static readonly ChatSettings Settings = new("https://model.example/v1", "test-model");

    public static async Task<int> RunAsync()
    {
        int passed = 0;
        void Pass(string name) { passed++; Console.WriteLine("PASS " + name); }
        var options = new RoomOptionView[] {
            new("0", "灰烬打击", "造成伤害", false), new("1", "血墙", "失去2点生命，获得16点格挡", false),
            new("2", "杂耍", "复制攻击牌", true), new("skip", "跳过卡牌奖励", "不拿牌", false),
            new("ui:8", "血墙", "动画控件", false)
        };
        var rec = new AdvisorRecommendation(.81, null, null, [
            new("选牌 打击", .26), new("血墙", .37), new("杂耍", .12), new("灰烬打击", .05, true),
            new("灰烬打击", double.NaN), new("#2", .10), new("跳过", .1)]);
        var reward = new GameSnapshot("Reward", "铁甲战士", 65, 80, 94, [], "无", false, "")
        { Floor = 4, Room = new("Reward", "卡牌奖励", "", options) { Id = "r1" }, Advisor = rec };
        var aligned = AdvisorGuidance.ForSnapshot(reward);
        Check(aligned is { TopActions: [{ Label: "血墙" }, { Label: "跳过卡牌奖励" }] });
        Check(AdvisorGuidance.ForOptions(rec, [options[1], options[1] with { Id = "3" }]) == null);
        Check(AdvisorGuidance.ForSnapshot(reward with { Teammates = [new("队友", 60, 70, 0, null, [], false)] }) == null);
        Check(AdvisorGuidance.ForOptions(rec with { WinRate = 1.2 }, options)?.WinRate == null);
        Pass("SpireNet filters stale, partial, duplicate, disabled, UI and invalid labels and never leaks into co-op");

        var status = new AdvisorStatus(true, true, false, "", rec);
        Check(!AdvisorGuidance.CanStep(status, reward));
        Check(!AdvisorGuidance.CanStep(status with { Current = aligned }, reward));
        Check(AdvisorGuidance.CanStep(status with { Current = rec with { TopActions = [rec.TopActions[1]] } }, reward));
        Check(!AdvisorGuidance.CanStep(status with { Current = aligned! with { FirstRowKnown = false } }, reward));
        Check(!AdvisorGuidance.CanStep(status with { Current = aligned, AutoPlay = true }, reward));
        Check(!AdvisorGuidance.CanStep(status with { Current = aligned, Connected = false }, reward));
        var combat = reward with { Room = null, Hand = ["打击"], CombatTurn = "2:Player", CanEndTurn = true,
            Energy = 2, Cards = [new(0, "strike", "打击", "1", false)], Enemies = [new(0, "cult", "邪教徒", 5, 10, 0)] };
        var attack = status with { Current = rec with { TopActions = [new("打出 打击 → 邪教徒", .7)] } };
        Check(AdvisorGuidance.CanStep(attack, combat));
        Check(AdvisorGuidance.ForSnapshot(combat with { CanEndTurn = false, Advisor = attack.Current }) == null);
        Check(!AdvisorGuidance.CanStep(attack, combat with { Enemies = [] }));
        Check(!AdvisorGuidance.CanStep(attack, combat with { Hand = ["灰烬打击"] }));
        FakeAdvisorEntry.Reset();
        FakeAdvisorEntry.Loop!.Disconnect();
        Check(new AdvisorContract(typeof(FakeAdvisorEntry)).Status() is { Connected: false, Current: null });
        Pass("AssistTop must match the first native row, a live target and a connected idle advisor");

        Check(ReplyFreshness.Same(reward, reward with { Advisor = rec with { WinRate = .6 } }));
        Check(reward.Fingerprint == (reward with { Advisor = null }).Fingerprint);
        var shop = reward with { Room = reward.Room with { Kind = "Shop" } };
        Check(!ReplyFreshness.Same(shop, shop with { Gold = 3 }));
        Check(!ReplyFreshness.Same(shop, shop with { Room = shop.Room with { Options = [options[0] with { Name = "打击" }] } }));
        Check(!ReplyFreshness.Same(reward, reward with { Room = reward.Room with { Id = "r2" } }));
        Pass("Async probability changes neither invalidate a reply nor acknowledge a click; new items or visits do");

        Check(new[] { "走一步", "帮我走一步", "小棉花，走一步！", "SpireNet 走一步", "请按推荐执行一步" }.All(AdvisorGuidance.RequestsStep));
        foreach (var text in new[] { "走一步？", "帮我走一步好吗", "不要走一步", "走一步再结束", "你觉得走一步怎么样" })
            Check(!AdvisorGuidance.RequestsStep(text) && !RoomCommand.IsRequested(text));
        var step = AdvisorGuidance.PrepareStep(attack, combat)!;
        Check(step.Observe(combat with { Energy = 1 }) == null);
        Check(step.Observe(combat with { Hand = [], CombatTurn = "3:Enemy" }) == null);
        Check(step.Observe(combat with { Hand = [], Energy = 1 })!.Contains("「打击」"));
        var end = AdvisorGuidance.PrepareStep(attack with { Current = rec with { TopActions = [new("结束回合", .9)] } },
            combat with { Hand = [], Cards = [] })!;
        Check(end.Observe(combat) == null && end.Observe(combat with { CombatTurn = "2:Enemy" }) != null);
        Pass("One-step commands are exact, verify a specific card or a turn transition, and never trigger generic clicks");

        var loot = reward with { Room = new("Rewards", "奖励", "", [
            new("0", "金币 18", "", false), new("1", "卡牌奖励", "", false),
            new("proceed", "离开奖励（继续）", "剩余奖励将放弃", false)]),
            Advisor = rec with { TopActions = [new("领取 卡牌奖励", .6), new("领取 18 金币", .3),
                new("领取 180 金币", .08), new("继续 (放弃剩余奖励)", .02)] } };
        Check(AdvisorGuidance.ForSnapshot(loot)?.TopActions.Select(a => a.Label)
            .SequenceEqual(["卡牌奖励", "金币 18", "离开奖励（继续）"]) == true);
        var node = new RoomOptionView("0", "小怪", "第 1 行，第 4 列", false);
        var route = reward with { Room = new("Map", "地图", "", [node]),
            Advisor = rec with { TopActions = [new("路线 唯一 · 普通怪（第1行）", 1)] } };
        Check(AdvisorGuidance.ForSnapshot(route)?.TopActions.Single().Label == "小怪");
        Check(AdvisorGuidance.ForSnapshot(route with { Room = route.Room with { Options = [node, node with { Id = "1" }] } }) == null);
        Check(AdvisorGuidance.ForSnapshot(route with { Room = route.Room with { Options = [node with { Detail = "第 11 行" }] } }) == null);
        Pass("Captured SpireNet map, loot and proceed rows match real game names, amounts and coordinates");

        var movedUi = reward with { Room = reward.Room with { Options = [.. options[..^1], options[^1] with { Id = "ui:9" }] } };
        Check(new RoomCommand(reward, ["1"]).ValidateCurrent(movedUi, true) == null);
        Check(new RoomCommand(reward, ["ui:8"]).ValidateCurrent(movedUi, true) != null);
        Check(new RoomCommand(reward, ["1"]).ValidateCurrent(movedUi with { Gold = 0 }, true) != null);
        var receipt = new ChoiceReceipt(reward, options[1]);
        Check(receipt.Observe(movedUi) == null && receipt.Observe(reward with { Room = null }) == null);
        Check(receipt.Observe(reward with { Room = null, Deck = [new(0, "wall", "血墙", "2", false)] }) == "「血墙」已加入牌组。");
        Check(new ChoiceReceipt(loot, loot.Room.Options[0]).Observe(loot with { Gold = 112 })!.Contains("112"));
        Check(new ChoiceReceipt(loot, loot.Room.Options[1]).Observe(loot with { Gold = 112 }) == null);
        Check(new ChoiceReceipt(reward, options[3]).Observe(movedUi) == null);
        Pass("Native reward clicks ignore disposable UI changes but receipts require the named item on the player's side");

        var plan = new RunPlan();
        Check(!plan.UpdateFrom("这局胜率多少") && !plan.UpdateFrom("本局需要防守吗？") && plan.Describe() == "");
        Check(plan.UpdateFrom("这局走力量流，优先拿血墙"));
        Check(UserDirective.PinTarget("以后帮我选择血墙") == "血墙");
        Check(UserDirective.NamedPreference(reward.Room, "我想要血墙") == "血墙");
        foreach (var text in new[] { "这局要选血墙吗", "别选血墙", "不要选血墙", "帮我分析怎样选血墙", "我不想买血墙" })
            Check(UserDirective.PinTarget(text) == "" && UserDirective.NamedPreference(reward.Room, text) == "");
        Check(UserDirective.UniqueOption(reward.Room, "打击") == null);
        Check(UserDirective.UniqueOption(reward.Room, "杂耍") == null);
        Check(UserDirective.UniqueOption(reward.Room with { Options = [options[1], options[1] with { Id = "3" }] }, "血墙") == null);
        Pass("Questions, negations, locked or similarly named cards cannot become a future click");

        using var offline = new ChatClient(new RejectNetwork());
        Task<string> Ask(GameSnapshot s, string q) => offline.AskAsync(Settings, "", q, s, [], default);
        Check((await Ask(combat, "我现在有几张手牌？")).Contains("1 张"));
        Check((await Ask(combat, "我的手牌有什么牌")).Contains("打击（1费）"));
        Check((await Ask(reward, "当前第几层")).Contains("4"));
        Check((await Ask(reward, "这局胜率多少")).Contains("81.0%"));
        Check((await Ask(reward, "SpireNet推荐哪张")).Contains("血墙(37.0%)"));
        var list = await Ask(reward, "现在能选哪些牌？");
        Check(list.Contains("灰烬打击") && list.Contains("跳过卡牌奖励") && !list.Contains("4. "));
        Check(LocalReadout.Answer(reward, "我的手牌怎么打") == null);
        Pass("Short factual questions use native values without requesting a network model");

        var live = combat with { Advisor = attack.Current,
            Room = new("Ui", "NCombatRoom", "", [new("ui:4", "结束回合", "", false)]) };
        Check(await Ask(live, "下一步怎么打？") == "SpireNet 建议先出「打击」，消耗 1 点能量，目标是「邪教徒」。");
        Check((await Ask(live, "我现在先出哪张牌")).Contains("「打击」"));
        Check(AdvisorGuidance.Preview(live with { CanEndTurn = false }) == null);
        Check(AdvisorGuidance.Preview(live with { Enemies = [] }) == null);
        Check(AdvisorGuidance.Preview(live with { Advisor = attack.Current! with { FirstRowKnown = false } }) == null);
        Check(AdvisorGuidance.Preview(live with { Cards = [.. combat.Cards, combat.Cards[0] with { Cost = "0" }] })!
            .Contains("消耗") == false);
        Check(AdvisorGuidance.Preview(live with { Advisor = rec with { TopActions = [new("结束回合", 1)] } })!.Contains("结束本回合"));
        Pass("Natural next-action questions preview one checked live play without a chat model or a click");

        using (var chat = new ChatConversation(offline))
        {
            var answer = await chat.AskAsync(Settings, "", "下一步怎么打", live);
            Check(answer.Text.Contains("先出「打击」") && answer.Text.Contains("目标是「邪教徒」"));
            Check(chat.Last?.Answer == answer.Text);
        }
        Check(AnswerGrounding.Check("先出「邪教徒」。", live).Unknown.SequenceEqual(["邪教徒"]));
        Check(AnswerGrounding.Check("先出「打击」，目标是「邪教徒」。",
            live with { Enemies = [live.Enemies[0] with { Hp = 0 }] }).Unknown.SequenceEqual(["邪教徒"]));
        Check(AnswerGrounding.Check("目标是「小啃兽」。", live).Unknown.SequenceEqual(["小啃兽"]));
        Check(AnswerGrounding.Check("先出「灰烬打击」。", live).Unknown.SequenceEqual(["灰烬打击"]));
        Pass("The complete conversation accepts living attack targets without turning enemies or partial names into cards");

        var clicks = new List<string>();
        Task<string> Pick(string text, GameSnapshot s) => offline.AskAsync(Settings, "", text, s, [], default,
            actions: new RoomCommandSession(s, (command, record, _) => {
                clicks.Add(command.Ids.Single());
                return Task.FromResult(new ActionOutcome(true, "已提交"));
            }));
        foreach (var q in new[] { "帮我选第二张", "选血墙", "跳过奖励" }) Check(await Pick(q, reward) == "已提交");
        foreach (var q in new[] { "选第四张", "选第三张", "选择打击", "选第五张", "选第0张", "选第二个遗物" })
            Check((await Pick(q, reward)).Contains("未执行"));
        var duplicate = reward with { Room = reward.Room with { Options = [options[1], options[1] with { Id = "2" }] } };
        Check((await Pick("选血墙", duplicate)).Contains("同名"));
        Check(clicks.SequenceEqual(["1", "1", "skip"]));
        Check(RewardChoice.Resolve(reward, "选哪个比较好？") == null && RewardChoice.Resolve(reward, "不要选血墙") == null);
        Check(RewardChoice.Resolve(reward, "帮我选一张适合当前卡组的牌") == null);
        Pass("Direct reward names and ordinals dispatch once; ambiguous, missing and locked items never fall back to a guess");

        using var failing = new ChatClient(new Unavailable());
        var fallback = await failing.AskAsync(Settings, "", "该拿哪张？", reward, [], default);
        Check(fallback.Contains("血墙") && fallback.Contains("16点格挡") && fallback.Contains("37.0%") && fallback.Contains("81.0%"));
        Check(!fallback.Contains("90%"));
        Pass("An unavailable model falls back to verified game effects with separate action probability and win estimate");
        return passed;
    }

    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? context = null)
    {
        if (!condition) throw new Exception("Advisor check failed: " + context);
    }

    private sealed class RejectNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            throw new Exception("Local operation must not call a model");
    }

    private sealed class Unavailable : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var messages = payload.RootElement.GetProperty("messages");
            Check(!messages[0].GetProperty("content").GetString()!.Contains("90%"));
            using var prompt = JsonDocument.Parse(messages[1].GetProperty("content").GetString()!);
            var hint = prompt.RootElement.GetProperty("spirenet_advice").GetString()!;
            Check(hint.Contains("血墙") && !hint.Contains("选牌 打击"));
            return new(HttpStatusCode.ServiceUnavailable);
        }
    }
}
