using Godot;
using MegaCrit.Sts2.Core.Nodes;
using SpireCompanion.Core;

namespace SpireCompanion;

internal sealed partial class ChatPanel : IDisposable
{
    private readonly ChatClient client = new();
    private readonly ChatConversation conversation;
    private readonly Action<Action> onMain;
    private readonly LocalProfilePanel profiles;
    private string settingsPath => profiles.SettingsPath;
    private readonly LineEdit endpoint = new() { PlaceholderText = "https://api.deepseek.com" };
    private readonly LineEdit model = new() { PlaceholderText = "deepseek-flash" };
    private readonly LineEdit key = new() { PlaceholderText = "API Key（加密保存在本地档案）", Secret = true };
    private readonly CheckButton remember = new() { Text = "记住 API Key（加密保存在当前档案）", ButtonPressed = true };
    private readonly Button forget = new() { Text = "删除已记住的密钥" };
    private string? keyOrigin;
    private readonly OptionButton mode = new();
    private readonly Label info = new() { AutowrapMode = TextServer.AutowrapMode.WordSmart };
    private readonly Label testInfo = new() { AutowrapMode = TextServer.AutowrapMode.WordSmart, Visible = false };
    private readonly ScrollContainer logScroll = new()
    {
        SizeFlagsVertical = Control.SizeFlags.ExpandFill, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        CustomMinimumSize = new Vector2(0, 140)
    };
    private readonly VBoxContainer log = new() { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
    private readonly LineEdit question = new() { PlaceholderText = "问问搭子，或点击分析当前局面", MaxLength = 4000 };
    private readonly Label voicePreview = new() { Visible = false, AutowrapMode = TextServer.AutowrapMode.WordSmart };
    private readonly HBoxContainer voiceTurn = new() { Visible = false };
    private readonly Label voiceTurnStatus = new() { AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
    private readonly Button interruptSpeech = new() { Text = "打断并说话", Visible = false };
    public event Action? InterruptSpeech;
    private readonly Button test = new() { Text = "测试连接" };
    private CancellationTokenSource? probe;
    private readonly Button send = new() { Text = "发送" };
    private readonly Button advice = new() { Text = "分析当前局面" };
    private readonly Button cancel = new() { Text = "取消回复", Disabled = true };
    private readonly Button save = new() { Text = "保存设置" };
    private VBoxContainer welcome = null!;
    private bool busy;
    private string lastScreenKey = "";
    private PanelContainer? typingBubble;
    private bool cancelRequested;
    private bool disposed;
    private int requestNumber;
    private int runningRequestNumber;
    private string runningQuestion = "";
    private bool voiceInterrupted;
    private RoomCommandSession? runningCommand;
    public bool IsSubmittingVoice { get; private set; }
    public bool IsCommandRequest => runningCommand != null;
    private ChatSettings settings = new();

    public ChatPanel(VBoxContainer chat, VBoxContainer settingsBody, Action<Action> onMain)
    {
        this.onMain = onMain;
        conversation = new ChatConversation(client);

        var profileCard = UiStyle.Card(settingsBody, "账户档案");
        profiles = new LocalProfilePanel(profileCard, onMain, OnProfileChanged);

        var modelCard = UiStyle.Card(settingsBody, "模型与连接");
        modelCard.AddChild(new Label { Text = "API 地址（默认 DeepSeek，可修改）" });
        modelCard.AddChild(endpoint);
        modelCard.AddChild(new Label { Text = "模型名称" });
        modelCard.AddChild(model);
        modelCard.AddChild(new Label { Text = "API Key" });
        modelCard.AddChild(key);
        var reveal = new CheckButton { Text = "显示密钥" };
        reveal.Toggled += visible => key.Secret = !visible;
        modelCard.AddChild(reveal);
        modelCard.AddChild(remember);
        var importOld = new Button { Text = "导入此前的系统密钥（可选）" };
        importOld.Pressed += ImportLegacy;
        modelCard.AddChild(importOld);
        modelCard.AddChild(forget);
        modelCard.AddChild(testInfo);
        modelCard.AddChild(UiStyle.Hint("密钥保存在本地加密档案中，系统只保存自动解锁凭据，不进入游戏设置或 Git。"));
        var actions = new HBoxContainer();
        actions.AddThemeConstantOverride("separation", 8);
        save.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        UiStyle.Primary(save); UiStyle.Secondary(test); UiStyle.Danger(forget); UiStyle.Ghost(importOld);
        UiStyle.Size(save, 46); UiStyle.Size(test, 46, 110); UiStyle.Size(forget, 42, 190); UiStyle.Size(importOld, 42);
        actions.AddChild(save); actions.AddChild(test);
        modelCard.AddChild(actions);

        var styleCard = UiStyle.Card(settingsBody, "回复风格");
        mode.AddItem("安静"); mode.AddItem("普通"); mode.AddItem("话多");
        mode.Select(1);
        styleCard.AddChild(mode);
        styleCard.AddChild(UiStyle.Hint("安静只回关键点，普通会解释依据，话多会多聊几句。"));

        welcome = new VBoxContainer();
        welcome.AddThemeConstantOverride("separation", 8);
        welcome.AddChild(UiStyle.Hint("说句话或分析当前局面；QQ 开关语音。"));
        chat.AddChild(welcome);

        var transcriptCard = UiStyle.Card(chat, "对话");
        log.AddThemeConstantOverride("separation", 8);
        logScroll.AddChild(log);
        transcriptCard.AddChild(logScroll);
        voicePreview.AddThemeColorOverride("font_color", UiStyle.Muted);
        chat.AddChild(voicePreview);
        voiceTurnStatus.AddThemeFontSizeOverride("font_size", 14);
        voiceTurn.AddChild(voiceTurnStatus);
        UiStyle.Size(interruptSpeech, 34, 108);
        interruptSpeech.Pressed += () => InterruptSpeech?.Invoke();
        voiceTurn.AddChild(interruptSpeech);
        chat.AddChild(voiceTurn);
        chat.AddChild(question);
        var buttons = new HFlowContainer();
        buttons.AddThemeConstantOverride("separation", 8);
        send.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        UiStyle.Primary(send);
        var clear = new Button { Text = "清空" };
        UiStyle.Secondary(advice); UiStyle.Ghost(cancel); UiStyle.Ghost(clear);
        UiStyle.Size(send, 38, 76); UiStyle.Size(advice, 38, 132); UiStyle.Size(cancel, 38, 76); UiStyle.Size(clear, 38, 52);
        buttons.AddChild(send); buttons.AddChild(advice); buttons.AddChild(cancel); buttons.AddChild(clear);
        cancel.Visible = false;
        chat.AddChild(buttons);
        question.TooltipText = "「帮我点击…」执行一次；问建议不会点击。回复可能产生模型费用。";
        info.AddThemeFontSizeOverride("font_size", 14);
        chat.AddChild(info);

        send.Pressed += () => Begin(question.Text);
        question.TextSubmitted += Begin;
        question.GuiInput += input =>
        {
            if (input is InputEventKey { Keycode: Key.Escape, Pressed: true, Echo: false })
            { question.ReleaseFocus(); question.AcceptEvent(); }
        };
        advice.Pressed += () => Begin("请根据当前局面给出最值得关注的建议，先说结论，再简短解释。如果缺少关键状态请说明。");
        cancel.Pressed += Cancel;
        clear.Pressed += () =>
        {
            if (busy) { info.Text = "请先取消并等待当前回复结束。"; return; }
            conversation.Clear(); ClearLog(); info.Text = "已清空本次会话。";
        };
        save.Pressed += Save;
        test.Pressed += TestConnection;
        forget.Pressed += Forget;
        remember.Toggled += _ => { info.Text = "点击保存设置以应用密钥记忆选项。"; };
        try
        {
            settings = ChatSettings.Load(settingsPath);
            endpoint.Text = settings.Endpoint; model.Text = settings.Model;
            remember.ButtonPressed = settings.RememberApiKey;
            mode.Select(settings.TalkMode switch { "quiet" => 0, "chatty" => 2, _ => 1 });
            mode.ItemSelected += index =>
            {
                // Switching style must take effect on the next request, not only after Save.
                settings = settings with { TalkMode = index switch { 0 => "quiet", 2 => "chatty", _ => "normal" } };
                info.Text = $"回复风格已切换为「{new[] { "安静", "普通", "话多" }[Math.Min(index, 2)]}」，下一条回复生效。";
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { info.Text = "读取配置失败，请重新填写并保存。"; }
        endpoint.Text = string.IsNullOrWhiteSpace(endpoint.Text) ? settings.Endpoint : endpoint.Text;
        model.Text = string.IsNullOrWhiteSpace(model.Text) ? settings.Model : model.Text;
        keyOrigin = Origin(endpoint.Text);
        key.Text = System.Environment.GetEnvironmentVariable("SPIRE_COMPANION_API_KEY") ?? "";
        endpoint.TextChanged += value =>
        {
            var next = Origin(value);
            if (next != null && keyOrigin != null && next != keyOrigin)
            { key.Text = ""; info.Text = "服务地址已更换，请填写对应服务的密钥。"; }
            if (next != null) keyOrigin = next;
        };
    }

    private void OnProfileChanged(EncryptedProfileStore.Session? profile)
    {
        conversation.Clear(); ClearLog(); key.Text = ""; requestNumber++;
        settings = ChatSettings.Load(settingsPath);
        endpoint.Text = settings.Endpoint; model.Text = settings.Model;
        mode.Select(settings.TalkMode switch { "quiet" => 0, "chatty" => 2, _ => 1 });
        remember.ButtonPressed = settings.RememberApiKey;
        keyOrigin = Origin(settings.Endpoint);
        key.Text = profile?.GetApiKey(settings.Endpoint) ?? "";
        info.Text = profile == null ? "档案已锁定，已清除当前密钥和对话。" : $"已切换到 {profile.Profile.Name}，配置与密钥独立。";
    }
    private void ImportLegacy()
    {
        if (busy || profiles.Busy) return;
        try
        {
            if (profiles.Current == null) throw new ProfileVaultException("请先解锁目标本地档案。");
            var old = ModelSecretStore.Load(endpoint.Text.Trim());
            if (string.IsNullOrEmpty(old)) { info.Text = "该服务没有此前保存的系统密钥。"; return; }
            profiles.Current.SaveApiKey(endpoint.Text.Trim(), old); key.Text = old;
            info.Text = "已导入并加密保存，旧系统密钥未自动删除。";
        }
        catch (Exception error) { info.Text = error is ProfileVaultException ? error.Message : "旧密钥导入失败，请手动填写。"; }
    }

    private void TestConnection()
    {
        if (disposed || busy || profiles.Busy) return;
        try
        {
            var config = FromFields(); _ = config.RequestUri();
            probe = new CancellationTokenSource();
            int number = ++requestNumber;
            runningRequestNumber = number;
            SetBusy(true); info.Text = "正在测试 API 连接和模型调用…";
            testInfo.Visible = true; testInfo.Text = "正在测试 API 连接和模型调用…";
            _ = ProbeAsync(number, config, key.Text, probe);
        }
        catch (ArgumentException error) { info.Text = error.Message; }
    }
    private async Task ProbeAsync(int number, ChatSettings config, string apiKey, CancellationTokenSource request)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            _ = await client.TestAsync(config, apiKey, request.Token).ConfigureAwait(false);
            onMain(() => { if (!disposed && number == requestNumber) { info.Text = $"连接及模型调用成功（{elapsed.ElapsedMilliseconds} ms），现在可以发送消息。"; testInfo.Text = info.Text; } });
        }
        catch (OperationCanceledException)
        { onMain(() => { if (!disposed && number == requestNumber) { info.Text = "连接测试已取消。"; testInfo.Text = info.Text; } }); }
        catch (Exception error) when (error is ModelReplyException or ArgumentException)
        { onMain(() => { if (!disposed && number == requestNumber) { info.Text = error.Message; testInfo.Text = error.Message; } }); }
        catch (Exception)
        { onMain(() => { if (!disposed && number == requestNumber) { info.Text = "连接测试失败，请核对配置。"; testInfo.Text = info.Text; } }); }
        finally
        {
            onMain(() =>
            {
                if (!disposed && number == runningRequestNumber) { if (cancelRequested) info.Text = "本次请求已取消。"; SetBusy(false); }
                if (ReferenceEquals(probe, request)) probe = null;
                request.Dispose();
            });
        }
    }

    private static string? Origin(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
        ? uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant() : null;
    private ChatSettings FromFields() => new(endpoint.Text.Trim(), model.Text.Trim(), mode.Selected switch { 0 => "quiet", 2 => "chatty", _ => "normal" }, settings.TimeoutSeconds, remember.ButtonPressed);
    private void Save()
    {
        if (busy || profiles.Busy) return;
        try
        {
            var next = FromFields(); _ = next.RequestUri();
            string detail;
            if (!next.RememberApiKey)
            {
                profiles.Current?.DeleteApiKey(next.Endpoint);
                detail = "设置已保存，密钥仅保留在当前会话。";
            }
            else if (profiles.Current == null)
                detail = "设置已保存；未解锁本地档案，API Key 未落盘，仅在本次会话有效。";
            else if (string.IsNullOrWhiteSpace(key.Text))
                detail = "设置已保存；密钥输入为空，档案中未写入 API Key。";
            else
            {
                profiles.Current.SaveApiKey(next.Endpoint, key.Text);
                detail = "设置已保存，API Key 已加密写入当前本地档案。";
            }
            next.Save(settingsPath); settings = next;
            info.Text = detail;
        }
        catch (Exception error) when (error is ProfileVaultException or System.Security.Cryptography.CryptographicException or ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException or PlatformNotSupportedException or System.Runtime.InteropServices.ExternalException or TypeInitializationException or DllNotFoundException or EntryPointNotFoundException or UriFormatException)
        { info.Text = error is ProfileVaultException ? error.Message : "保存失败，请检查配置、密钥或本地档案权限。"; }
    }
    private void Forget()
    {
        if (busy || profiles.Busy) return;
        try
        {
            var next = FromFields() with { RememberApiKey = false }; _ = next.RequestUri();
            profiles.Current?.DeleteApiKey(next.Endpoint); next.Save(settingsPath); settings = next;
            key.Text = ""; remember.ButtonPressed = false;
            info.Text = "已删除该服务记住的密钥，并关闭自动记忆。";
        }
        catch (Exception error) when (error is ProfileVaultException or System.Security.Cryptography.CryptographicException or ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException or PlatformNotSupportedException or System.Runtime.InteropServices.ExternalException or TypeInitializationException or DllNotFoundException or EntryPointNotFoundException or UriFormatException)
        { info.Text = "删除失败，请检查服务地址和本地档案权限。"; }
    }
    public Action? SingleStep { get; set; }
    public Func<bool>? StepPending { get; set; }
    public Action<CoopCue, string>? CoopCommand { get; set; }
    public Func<CoopBotStatus>? DisplayedCoop { get; set; }
    public Func<Task<CoopBotStatus>>? ReadCoop { get; set; }
    private CancellationTokenSource? coopRead;
    private bool localCommand;

    public void SayLocal(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        SayProactive(text);
        ReplyReady?.Invoke(text);
    }

    /// <summary>Entry point for text that did not come from the input box (voice input will use this).</summary>
    public bool SubmitExternal(string text)
    {
        if (disposed || profiles.Busy) return false;
        if (busy) { info.Text = "上一条还在回复，请稍候或先取消。"; return false; }
        Begin(text);
        return busy || localCommand;
    }

    public bool Busy => busy;

    public void ShowVoiceTurn(bool active, bool speaking, bool listening, bool stopping)
    {
        voiceTurn.Visible = active;
        interruptSpeech.Visible = speaking || stopping;
        interruptSpeech.Disabled = stopping;
        voiceTurnStatus.Text = stopping ? "正在停止播报，请稍候…" : speaking ? "AI 正在播报，暂不收音。" : listening ? "可以说话；QQ 关闭语音。" : "语音未就绪，请查看设置中的状态。";
    }

    public void ShowVoicePreview(string? text)
    {
        voicePreview.Visible = text != null;
        voicePreview.Text = text == null ? "" : text.Length == 0 ? "正在听，你可以继续说…"
            : "正在听：" + (text.Length > 180 ? text[^180..] : text);
    }

    public string InterruptForVoice()
    {
        if (!busy || probe != null || voiceInterrupted || runningQuestion.Length == 0) return "";
        voiceInterrupted = true;
        var previous = runningCommand?.HasSubmitted == true ? "" : runningQuestion;
        requestNumber++; // Includes a completed reply still waiting for the UI thread.
        if (coopRead != null) coopRead.Cancel();
        else conversation.InterruptUnshownReply();
        HideTyping();
        info.Text = runningCommand?.HasSubmitted == true ? "之前的点击已提交，我继续听你的补充。" : "我在听，等你补充完一起回答。";
        Interrupted?.Invoke();
        return previous; // Never resubmit a question whose click already reached the game.
    }

    public bool SubmitVoice(string combinedQuestion, string newText)
    {
        if (disposed || profiles.Busy || busy) return false;
        IsSubmittingVoice = true;
        try { Begin(combinedQuestion, newText); return busy || localCommand; }
        finally { IsSubmittingVoice = false; }
    }

    /// <summary>Tool calls run on a worker thread; marshal the read-only game query to the main thread.</summary>
    private string? ToolOnMain(string name, string argument)
    {
        string? result = null;
        void Run()
        {
            result = name switch
            {
                "lookup_card" => GameReader.LookupCardText(argument),
                "lookup_relic" => GameReader.LookupRelicText(argument),
                "lookup_potion" => GameReader.LookupPotionText(argument),
                "query_state" => GameReader.QueryState(argument),
                _ => null
            };
        }
        if (NGame.IsMainThread()) { Run(); return result; }
        using var done = new ManualResetEventSlim();
        onMain(() => { try { Run(); } finally { done.Set(); } });
        return done.Wait(TimeSpan.FromSeconds(3)) ? result : null;
    }

    public void SetTranscriptHeight(float height) => logScroll.CustomMinimumSize = new Vector2(0, height);

    private void Begin(string text) => Begin(text, null);

    private void Begin(string text, string? displayedText)
    {
        localCommand = false;
        if (disposed || busy || profiles.Busy) return;
        text = text.Trim();
        try
        {
            if (text.Length == 0) { info.Text = "请输入消息。"; return; }
            if (SingleStep != null && AdvisorGuidance.RequestsStep(displayedText ?? text))
            {
                if (displayedText == null) { question.Text = ""; question.ReleaseFocus(); }
                Append("你", displayedText ?? text);
                Interrupted?.Invoke();
                localCommand = true;
                info.Text = "单步只尝试一次，完成后等你的下一条指令。";
                SingleStep();
                return;
            }
            if (StepPending?.Invoke() == true && RoomCommand.IsRequested(text))
            {
                info.Text = "上一步还在结算，本条指令未执行。";
                return;
            }
            if (CoopCommand != null && ReadCoop != null && DisplayedCoop != null &&
                CoopDialogue.Route(displayedText ?? text, DisplayedCoop()) is { } team)
            {
                if (displayedText == null) { question.Text = ""; question.ReleaseFocus(); }
                Append("你", displayedText ?? text);
                Interrupted?.Invoke();
                localCommand = true;
                if (team.Refusal.Length > 0) { info.Text = "未执行队友操作。"; SayLocal(team.Refusal); }
                else if (team.Cue != CoopCue.None)
                {
                    info.Text = "双人指令只发给队友。";
                    CoopCommand(team.Cue, team.Option);
                }
                else
                {
                    coopRead = new CancellationTokenSource();
                    runningRequestNumber = ++requestNumber;
                    runningQuestion = text;
                    voiceInterrupted = false;
                    SetBusy(true);
                    ShowTyping();
                    info.Text = "正在读取队友自己的局面…";
                    _ = ReadTeammateAsync(requestNumber, text, ReadCoop, FromFields(), key.Text, coopRead);
                }
                return;
            }
            // Factual readouts and named actions are local. Validate the endpoint only when sending a request.
            var next = FromFields();
            var snapshot = GameReader.ReadCommandSnapshot();
            var apiKey = key.Text;
            int number = ++requestNumber;
            runningRequestNumber = number;
            runningQuestion = text;
            voiceInterrupted = false;
            SetBusy(true); info.Text = "搭子正在思考…";
            if (displayedText == null) { question.Text = ""; question.ReleaseFocus(); }
            Interrupted?.Invoke();
            runningCommand = RoomCommand.CanOffer(snapshot) && RoomCommand.IsRequested(text) && GameReader.CanExecuteCommand()
                ? new RoomCommandSession(snapshot, (command, record, token) => ExecuteRoomCommandAsync(number, command, record, token)) : null;
            UserSaid?.Invoke(text);
            if ((displayedText ?? text).Length > 0) Append("你", displayedText ?? text);
            ShowTyping();
            var liveState = GameReader.QueryState("all", snapshot);
            GD.Print($"[SpireCompanion] live_state_read kind={snapshot.Room?.Kind} bounded_advice={runningCommand == null && CurrentChoiceAdvice.Applies(snapshot, text)} options={string.Join("|", CurrentChoiceAdvice.Options(snapshot).Select(option => option.Name))}");
            info.Text = "已读取实时状态，正在请求模型…";
            _ = CompleteAsync(number, next, apiKey, text, snapshot, liveState, runningCommand);
        }
        catch (ArgumentException error) { info.Text = error.Message; }
        catch (Exception) { info.Text = "当前状态暂不可读，请稍后再试。"; }
    }
    private async Task ReadTeammateAsync(int number, string text, Func<Task<CoopBotStatus>> read,
        ChatSettings config, string apiKey, CancellationTokenSource request)
    {
        string result;
        try { result = await CoopDialogue.AskAsync(text, read, client, config, apiKey, request.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { result = ""; }
        catch (Exception) { result = "暂时无法读取队友的局面，请稍后再问。"; }
        onMain(() =>
        {
            if (ReferenceEquals(coopRead, request)) coopRead = null;
            request.Dispose();
            if (disposed || number != runningRequestNumber) return;
            HideTyping();
            SetBusy(false);
            runningQuestion = "";
            if (number != requestNumber || result.Length == 0) { info.Text = "已停止读取队友状态。"; return; }
            info.Text = "已读取队友状态，没有执行操作。";
            SayLocal("队友：" + result);
        });
    }

    private async Task CompleteAsync(int number, ChatSettings config, string apiKey, string text, GameSnapshot snapshot, string liveState, RoomCommandSession? actions)
    {
        try
        {
            var screenKey = snapshot.Scene + "|" + (snapshot.Room?.Id ?? "");
            var screenChanged = lastScreenKey.Length > 0 && screenKey != lastScreenKey;
            lastScreenKey = screenKey;
            var reply = await conversation.AskAsync(config, apiKey, text, snapshot, PlanProvider?.Invoke() ?? "", screenChanged,
                ToolOnMain, message => Godot.GD.Print($"[SpireCompanion] chat_tool {message}"), liveState, actions).ConfigureAwait(false);
            onMain(() =>
            {
                if (disposed || number != requestNumber) return;
                bool changed;
                try { changed = !ReplyFreshness.Same(snapshot, GameReader.ReadCommandSnapshot()); }
                catch { changed = true; }
                var grounding = AnswerGrounding.Check(reply.Text, snapshot);
                var blocked = reply.Text.StartsWith("（这条回答被拦截", StringComparison.Ordinal);
                if (changed && actions?.HasSubmitted != true && CurrentChoiceAdvice.Applies(snapshot, text))
                {
                    conversation.InterruptUnshownReply(); // Remove the unseen stale suggestion, never an action receipt.
                    Append("提示", "界面或选项已变化，旧建议已丢弃；请根据当前页面重新提问。");
                    runningQuestion = "";
                    info.Text = "旧建议未显示或播报，请重新分析当前页面。";
                    GD.Print("[SpireCompanion] stale_choice_reply_discarded");
                    return;
                }
                var body = reply.Text;
                if (changed && !blocked && actions?.HasSubmitted != true) body = "（这条回答基于提问时的界面，当前界面已变化）\n" + body;
                if (blocked)
                    GD.Print("[SpireCompanion] answer_blocked");
                else if (grounding.Unknown.Length > 0)
                    body += $"\n\n（提示：以下名称不在当前界面：{string.Join("、", grounding.Unknown)}；可能是模型记忆，请以屏幕为准。）";
                Append("搭子", body);
                runningQuestion = ""; // Already visible; a later supplement starts a new turn with this answer in history.
                if (!blocked && (!changed || actions?.HasSubmitted == true)) ReplyReady?.Invoke(body);
                info.Text = actions?.HasSubmitted == true ? "本条指令已处理，后续操作等待你的新指令。"
                    : changed ? "局面已变化：这条建议基于提问时的状态，可重新分析。" : "建议已返回，由你决定是否采用。";
            });
        }
        catch (OperationCanceledException)
        { onMain(() => { if (!disposed && number == requestNumber) info.Text = "本次回复已取消。"; }); }
        catch (Exception error) when (error is ModelReplyException or ArgumentException or InvalidOperationException)
        { onMain(() => { if (!disposed && number == requestNumber) info.Text = error.Message; }); }
        catch (Exception)
        { onMain(() => { if (!disposed && number == requestNumber) info.Text = "模型请求失败，请检查配置后重试。"; }); }
        finally
        { onMain(() => { if (!disposed && number == runningRequestNumber) { if (cancelRequested) info.Text = actions?.HasSubmitted == true ? "已停止后续操作，已提交的点击不会撤销。" : "本次回复已取消。"; HideTyping(); SetBusy(false); runningQuestion = ""; runningCommand = null; } }); }
    }
    /// <summary>One-shot structured choice for auto mode; never touches the visible conversation.</summary>
    /// <summary>Last question and answer, used as planner context for auto decisions.</summary>
    public string RecentExchange
    {
        get
        {
            var last = conversation.Last;
            if (last == null) return "";
            var text = $"{last.Value.Question} → {last.Value.Answer}";
            return text.Length <= 300 ? text : text[..300];
        }
    }

    /// <summary>Current reply style, used for local lines such as the defeat note.</summary>
    public string TalkMode => settings.TalkMode;

    public Task<string> DecideAsync(GameSnapshot snapshot, RoomOptionView[] options, int required, string directive,
        CancellationToken token, string plan = "", string playerContext = "") =>
        client.DecideAsync(settings, key.Text, snapshot, options, required, directive, token, plan, playerContext);

    /// <summary>Shared run plan supplied by the panel, so chat and decisions see the same goal.</summary>
    public Func<string>? PlanProvider { get; set; }

    /// <summary>Auto-mode note in the conversation; not added to model history.</summary>
    public void Notify(string text) => Append("自动", text);

    /// <summary>Raised when the player starts talking to the companion or cancels a request.</summary>
    public event Action? Interrupted;

    /// <summary>Raised with the player's text, so auto decisions can honour explicit instructions.</summary>
    public event Action<string>? UserSaid;

    /// <summary>Successful visible replies share the same optional TTS output path.</summary>
    public event Action<string>? ReplyReady;

    public (ChatSettings Settings, string ApiKey) RequestContext => (settings, key.Text);

    public Task<string> CommentAsync(ChatSettings config, string apiKey, GameSnapshot snapshot, string occasion, CancellationToken token) =>
        client.CommentAsync(config, apiKey, snapshot, occasion, token);

    public void SayProactive(string text) => Append("搭子", text);

    public void Cancel()
    {
        HideTyping();
        Interrupted?.Invoke();
        if (!busy) return;
        cancelRequested = true;
        requestNumber++; // Suppress a reply already queued for the next game frame as well.
        conversation.Cancel(); probe?.Cancel(); coopRead?.Cancel(); info.Text = runningCommand?.HasSubmitted == true ? "正在停止后续操作，已提交的点击不会撤销。" : "正在取消请求…";
    }
    private void SetBusy(bool value)
    {
        if (value) cancelRequested = false;
        profiles.SetChatBusy(value);
        busy = value; send.Disabled = advice.Disabled = save.Disabled = test.Disabled = value;
        cancel.Disabled = !value; cancel.Visible = value;
        endpoint.Editable = model.Editable = key.Editable = !value; mode.Disabled = value; remember.Disabled = forget.Disabled = value;
    }
    private void Append(string who, string text)
    {
        welcome.Visible = false;
        var assistant = who != "你";
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 8);
        row.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        var bubble = new PanelContainer();
        bubble.AddThemeStyleboxOverride("panel", assistant
            ? UiStyle.Box(UiStyle.CardColor, new Color("EFD3A0"), 14, 10)
            : UiStyle.Box(new Color("FFE9C8"), new Color("E8AE4B"), 14, 10));
        bubble.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        var body = new RichTextLabel
        {
            BbcodeEnabled = true, FitContent = true, ScrollActive = false, SelectionEnabled = true,
            AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        var color = assistant ? "#B45309" : "#C2410C";
        body.AppendText($"[color={color}][b]{who}[/b][/color]  {ChatMarkdown.ToBbcode(text)}");
        bubble.AddChild(body);
        if (assistant && UiStyle.Avatar is { } face)
            row.AddChild(new TextureRect
            {
                Texture = face, CustomMinimumSize = new Vector2(36, 36), SizeFlagsVertical = Control.SizeFlags.ShrinkBegin,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered
            });
        row.AddChild(bubble);
        log.AddChild(row);
        while (log.GetChildCount() > 60) log.GetChild(0).Free();
        // Bounded visible history; model history is independently bounded by conversation pairs.
        ScrollLogToEnd();
    }

    private void ClearLog()
    {
        foreach (var child in log.GetChildren()) child.Free();
        typingBubble = null;
        welcome.Visible = true;
    }

    /// <summary>Visible "typing" bubble so the player can tell the model is still working.</summary>
    private void ShowTyping()
    {
        if (typingBubble != null && GodotObject.IsInstanceValid(typingBubble)) return;
        welcome.Visible = false;
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 8);
        if (UiStyle.Avatar is { } face)
            row.AddChild(new TextureRect
            {
                Texture = face, CustomMinimumSize = new Vector2(36, 36), SizeFlagsVertical = Control.SizeFlags.ShrinkBegin,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered
            });
        var bubble = new PanelContainer();
        bubble.AddThemeStyleboxOverride("panel", UiStyle.Box(UiStyle.CardColor, new Color("EFD3A0"), 14, 10));
        bubble.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        var body = new RichTextLabel
        {
            BbcodeEnabled = true, FitContent = true, ScrollActive = false,
            AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        body.AppendText("[color=#B45309][b]搭子[/b][/color]  正在输入…");
        bubble.AddChild(body);
        row.AddChild(bubble);
        log.AddChild(row);
        typingBubble = bubble;
        ScrollLogToEnd();
    }

    private async void ScrollLogToEnd()
    {
        // Wait one frame so the container has laid out the new bubble before scrolling.
        var tree = (SceneTree)Engine.GetMainLoop();
        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        if (disposed || !GodotObject.IsInstanceValid(logScroll)) return;
        logScroll.ScrollVertical = (int)logScroll.GetVScrollBar().MaxValue;
    }

    private void HideTyping()
    {
        if (typingBubble != null && GodotObject.IsInstanceValid(typingBubble))
            (typingBubble.GetParent() as Godot.Node)?.QueueFree();
        typingBubble = null;
    }

    /// <summary>One-off greeting: mascot on the left, the line in a speech bubble.</summary>
    private static HBoxContainer Speech(string text, int mascot)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 10);
        if (UiStyle.Avatar is { } face)
            row.AddChild(new TextureRect
            {
                Texture = face, CustomMinimumSize = new Vector2(mascot, mascot),
                SizeFlagsVertical = Control.SizeFlags.ShrinkBegin,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered
            });
        var bubble = new PanelContainer();
        bubble.AddThemeStyleboxOverride("panel", UiStyle.Box(UiStyle.CardColor, new Color("EFD3A0"), 16, 14));
        bubble.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        var label = new Label
        {
            Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart,
            VerticalAlignment = VerticalAlignment.Center
        };
        label.AddThemeFontSizeOverride("font_size", 19);
        bubble.AddChild(label);
        row.AddChild(bubble);
        return row;
    }
    public void Dispose()
    {
        disposed = true; requestNumber++; probe?.Cancel(); coopRead?.Cancel(); profiles.Dispose(); conversation.Dispose(); client.Dispose();
    }
}
