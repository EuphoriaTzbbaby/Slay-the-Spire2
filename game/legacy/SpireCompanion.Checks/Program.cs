using SpireCompanion.Core;

if (args.Length > 0 && args[0] is "--voice-host-fixture" or "--voice-host-wait-fixture" or "--voice-host-denied-fixture")
{
    await VoiceServiceHostChecks.FixtureAsync(args);
    return;
}

if (args is ["--voice-client-check", var voicePort, var voiceToken])
{
    await VoiceChecks.WireAsync(int.Parse(voicePort), voiceToken);
    return;
}

if (args is ["--inspect-mod", var modPath])
{
    ModDependencyCheck.Run(modPath);
    return;
}

if (args is ["--credential-store-check"])
{
    var profile = Guid.NewGuid();
    var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
    try
    {
        SpireCompanion.ModelSecretStore.SaveUnlockKey(profile, key);
        var restored = SpireCompanion.ModelSecretStore.LoadUnlockKey(profile);
        try
        {
            if (restored == null || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(restored, key))
                throw new Exception("Auto-unlock key round trip failed");
        }
        finally { if (restored != null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(restored); }
        SpireCompanion.ModelSecretStore.DeleteUnlockKey(profile);
        if (SpireCompanion.ModelSecretStore.LoadUnlockKey(profile) != null) throw new Exception("Auto-unlock deletion failed");
        Console.WriteLine("PASS OS automatic-unlock credential save/read/delete; no API Key used.");
    }
    finally
    {
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
        SpireCompanion.ModelSecretStore.DeleteUnlockKey(profile);
    }
    return;
}

int passed = 0;
void Check(string name, Action test) { test(); Console.WriteLine($"PASS {name}"); passed++; }
void Require(bool condition) { if (!condition) throw new Exception("Assertion failed"); }
Check("Default pause blocks dispatch", () => { var g = new ActionGate(); int n=0; Require(!g.Execute(g.Capture("s"),"s",true,()=>n++).Submitted && n==0); });
Check("Pause and resume invalidate in-flight work", () => { var g=new ActionGate();g.Resume();var t=g.Capture("s");g.Pause();g.Resume();Require(!g.Execute(t,"s",true,()=>throw new Exception()).Submitted); });
Check("Changed snapshot blocks stale request", () => {var g=new ActionGate();g.Resume();Require(!g.Execute(g.Capture("old"),"new",true,()=>throw new Exception()).Submitted);});
Check("Duplicate and reentrant submissions execute once", () => {var g=new ActionGate();g.Resume();var t=g.Capture("s");int n=0;Require(g.Execute(t,"s",true,()=>{n++;Require(!g.Execute(t,"s",true,()=>n++).Submitted);}).Submitted);Require(!g.Execute(t,"s",true,()=>n++).Submitted && n==1);});
Check("Illegal action never dispatches", () => {var g=new ActionGate();g.Resume();Require(!g.Execute(g.Capture("s"),"s",false,()=>throw new Exception()).Submitted);});
Check("Uncertain dispatch pauses and cannot retry same state", () => {var g=new ActionGate();g.Resume();int n=0;try{g.Execute(g.Capture("s"),"s",true,()=>{n++;throw new InvalidOperationException();});}catch(InvalidOperationException){}Require(g.Paused);g.Resume();Require(!g.Execute(g.Capture("s"),"s",true,()=>n++).Submitted && n==1);});
Check("Solver contract rejects missing cancellation capability", () => {
    bool rejected=false;try{_ = new SolverContract(typeof(UnsupportedSolver));}catch(NotSupportedException){rejected=true;}Require(rejected);
});
Check("Solver takeover must be confirmed", () => {
    FakeSolver.Reset(); var adapter=new SolverContract(typeof(FakeSolver));
    FakeSolver.Reject=true;bool rejected=false;
    try{adapter.Start(new object(),new object());}catch(InvalidOperationException){rejected=true;}
    Require(rejected);FakeSolver.Reject=false;adapter.Start(new object(),new object());Require(adapter.Status().FullAuto);
});
Check("Solver pause cancels work without persisting user settings", () => {
    FakeSolver.Reset();var adapter=new SolverContract(typeof(FakeSolver));adapter.Start(new object(),new object());adapter.Stop();
    var status=adapter.Status();Require(status.Disabled && !status.FullAuto && !status.Searching && !FakeSolver.Persisted);
    adapter.SetEnabled(true);Require(!adapter.Status().Disabled);
});
Check("Solver stop cannot claim success while deployment is still active", () => {
    FakeSolver.Reset();var adapter=new SolverContract(typeof(FakeSolver));adapter.Start(new object(),new object());FakeSolver.KeepDeploying=true;
    bool rejected=false;try{adapter.Stop();}catch(InvalidOperationException){rejected=true;}
    Require(rejected && adapter.Status().Deploying && adapter.Status().Description.Contains("正在停止"));
    FakeSolver.KeepDeploying=false;adapter.Stop();Require(!adapter.Status().Deploying);
});
Check("Window state persists the auto flag and survives a broken file", () => {
    var path = Path.Combine(Path.GetTempPath(), "spire-window-" + Guid.NewGuid() + ".json");
    try
    {
        Require(!WindowState.Load(path).AutoEnabled);
        new WindowState(true, true).Save(path);
        var saved = WindowState.Load(path);
        Require(saved.AutoEnabled && saved.SolverAuto);
        File.WriteAllText(path, "{broken");
        Require(!WindowState.Load(path).AutoEnabled);
    }
    finally { if (File.Exists(path)) File.Delete(path); }
});
Check("Old window state without the solver flag still loads", () => {
    var path = Path.Combine(Path.GetTempPath(), "spire-window-old-" + Guid.NewGuid() + ".json");
    try
    {
        File.WriteAllText(path, "{\"AutoEnabled\":true}");
        var saved = WindowState.Load(path);
        Require(saved.AutoEnabled && !saved.SolverAuto);
    }
    finally { if (File.Exists(path)) File.Delete(path); }
});
Check("Room options are part of the snapshot fingerprint", () => {
    var room = new RoomView("Event", "金色神像", "一座神像。", [new RoomOptionView("0", "祈祷", "获得最大生命", false)]);
    var a = new GameSnapshot("EventRoom", "铁甲战士", 60, 80, 99, [], "无", false, "") { Room = room };
    var b = a with { Room = room with { Options = [new RoomOptionView("0", "祈祷", "失去最大生命", false)] } };
    Require(a.Fingerprint != b.Fingerprint);
    Require(a.Fingerprint == (a with { }).Fingerprint);
});
Check("Snapshot fingerprint excludes itself and detects combat changes", () => {
    var state=new GameSnapshot("combat","铁甲战士",70,80,100,["打击"],"1:Player",true,"")
        { Energy=3, Cards=[new CardView(0,"STRIKE","打击","1",false)] };
    var json=System.Text.Json.JsonSerializer.Serialize(state);
    Require(!json.Contains("Fingerprint"));
    var restored=System.Text.Json.JsonSerializer.Deserialize<GameSnapshot>(json)!;
    Require(state.Fingerprint==restored.Fingerprint);
    Require(state.Fingerprint!=(state with {Energy=2}).Fingerprint);
    Require(state.Fingerprint!=(state with {Enemies=[new EnemyView(0,"enemy","敌人",10,20,0)]}).Fingerprint);
});
Check("AdvisorContract reads SpireNet recommendations, toggles AutoPlay, and steps once", () => {
    FakeAdvisorEntry.Reset();
    var contract = new AdvisorContract(typeof(FakeAdvisorEntry));
    var initial = contract.Status();
    Require(initial.Available && initial.Connected && !initial.AutoPlay);
    Require(initial.Current is { WinRate: > 0.85, TopActions.Length: 2 });
    var rec = initial.Current!;
    Require(rec.TopActions[0].Label == "打出 打击" && Math.Abs(rec.TopActions[0].Prob - 0.70) < 1e-6);
    Require(rec.TopActions[1].Label == "防御" && !rec.TopActions[1].Banned);
    var loop = FakeAdvisorEntry.Loop!;
    Require(contract.SetAutoPlay(true) && contract.Status().AutoPlay && loop.ResetCalls == 1);
    Require(contract.AssistTop() && loop.AssistCalls == 1);
    Require(!contract.SetAutoPlay(false) && !contract.Status().AutoPlay && loop.ResetCalls == 2);
    var snap = new GameSnapshot("CombatRoom", "铁甲战士", 70, 80, 100, ["打击"], "1:Player", true, "") { Advisor = rec };
    var brief = SnapshotBrief.Describe(snap);
    Require(brief.Contains("SpireNet 策略参考") && brief.Contains("胜率 87.6%") && brief.Contains("1.打出 打击(70.0%)"));
    var rewardOpts = new[] { new RoomOptionView("0", "污秽攻击", "造成4点伤害3次", false), new RoomOptionView("2", "眼部攻击", "造成3点伤害，给予1层虚弱", false) };
    var rewardAdvisor = new AdvisorRecommendation(0.921, 1.08, null, [new AdvisorActionView("选牌 眼部攻击", 1.0)]);
    var rendered = CurrentChoiceAdvice.Render(rewardOpts, """{"id":"2","reason":"0费伤害还能挂虚弱，前期过渡极稳"}""", false, rewardAdvisor);
    Require(rendered.Contains("眼部攻击") && rendered.Contains("SpireNet 推荐 100.0%") && rendered.Contains("预计胜率 92.1%") && rendered.Contains("造成3点伤害，给予1层虚弱") && !rendered.Contains("0费伤害"));
});
Check("CoopTurnPlanner parses valid plays, filters out-of-range indices, and describes teammates", () => {
    var host = new GameSnapshot("CombatRoom", "铁甲战士", 68, 80, 99, ["打击"], "1:Player", true, "")
    {
        Energy = 3, Block = 5,
        Enemies = [new EnemyView(0, "cultist", "邪教徒", 40, 48, 0, "攻击 12"), new EnemyView(1, "louse", "虱虫", 14, 14, 0, "攻击 6x2")],
        Teammates = [new TeammateView("静默猎手", 60, 70, 8, 3, ["中立化", "打击"], false)]
    };
    var brief = SnapshotBrief.Describe(host);
    Require(brief.Contains("队友：静默猎手 HP 60/70 格挡 8 能量 3[行动中]") && brief.Contains("预计总来伤约 24") && brief.Contains("防线缺口 19"));
    var (sys, usr) = CoopTurnPlanner.BuildPrompt(host, host, "集火左边");
    Require(sys.Contains("player_directive") && usr.Contains("集火左边"));
    var plan = CoopTurnPlanner.ParsePlan("""{"actions":[{"type":"play","card_index":0,"target_index":0},{"type":"play","card_index":99,"target_index":0},{"type":"end_turn"}],"summary":"先打左边，结束回合！"}""", 1, 2);
    Require(plan.Actions.Length == 2 && plan.Actions[0].Type == "play" && plan.Actions[0].CardIndex == 0 && plan.Actions[1].Type == "end_turn" && plan.Summary.Contains("先打左边"));
    Require(CoopTurnPlanner.IsCoopCombatCommand("集火左边") && CoopTurnPlanner.IsCoopCombatCommand("到你了"));
});
passed += CoopChecks.Run();
passed += await TeamDialogueChecks.RunAsync();
passed += ChatChecks.RunAsync().GetAwaiter().GetResult();
passed += await ConversationFocusChecks.RunAsync();
passed += await CommandChecks.RunAsync();
passed += await EventAdviceChecks.RunAsync();
passed += await AdvisorGuidanceChecks.RunAsync();
passed += VaultChecks.Run();
passed += VoiceChecks.Preferences();
passed += VoiceChecks.PendingInputs();
passed += await VoiceServiceHostChecks.RunAsync();
passed += await VoiceTurnChecks.RunAsync();
passed += ShortcutChecks.Run();
Console.WriteLine($"{passed} checks passed. No game process or saves accessed.");

public static class UnsupportedSolver { }
public static class FakeSolver
{
    public static bool FullAutoEnabled {get;private set;}
    public static bool SolverDisabled {get;private set;}
    public static bool IsSearching {get;private set;}
    public static bool IsDeploying {get;private set;}
    public static bool KeepDeploying {get;set;}
    public static bool Reject {get;set;}
    public static bool Persisted {get;private set;}
    public static void Reset(){FullAutoEnabled=false;SolverDisabled=false;IsSearching=false;Reject=false;Persisted=false;IsDeploying=false;KeepDeploying=false;}
    public static void SetFullAuto(object host,object state,bool enabled){if(!Reject){FullAutoEnabled=enabled;IsSearching=enabled;IsDeploying=enabled;}}
    public static void SetSolverDisabled(bool disabled,bool persist){SolverDisabled=disabled;Persisted=persist;if(disabled){FullAutoEnabled=false;IsSearching=false;if(!KeepDeploying)IsDeploying=false;}}
}
public static class FakeAdvisorEntry
{
    public static FakeAdvisorLoop? Loop;
    public static void Reset() { Loop = new FakeAdvisorLoop(); }
}
public sealed class FakeAdvisorLoop
{
    private readonly FakeAdvisorClient _client = new();
    private readonly FakeAdvisorAutoPlay _autoPlay = new();
    private readonly List<string> _shownLabels = ["打出 打击", "打出 打击", "防御"];
    public int ResetCalls => _autoPlay.ResetCalls;
    public void Disconnect() => _client.Connected = false;
    public int AssistCalls { get; private set; }
    public System.Text.Json.Nodes.JsonObject? AskReply => System.Text.Json.Nodes.JsonNode.Parse(
        """{"ok":true,"pwin":0.876,"value":0.74,"hp_pred":66.5,"actions":[{"row":0,"prob":0.45,"banned":false},{"row":1,"prob":0.25,"banned":false},{"row":2,"prob":0.30,"banned":false}]}"""
    )?.AsObject();
    public bool AssistTop() { AssistCalls++; return true; }
    private sealed class FakeAdvisorClient { public volatile bool Connected = true; }
    private sealed class FakeAdvisorAutoPlay
    {
        public bool Enabled { get; set; }
        public int ResetCalls { get; private set; }
        public void ResetPending() { ResetCalls++; }
    }
}
