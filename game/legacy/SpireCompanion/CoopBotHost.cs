using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Godot;
using SpireCompanion.Core;

namespace SpireCompanion;

/// <summary>Lightweight loopback control server (127.0.0.1:17870) activated only when SPIRE_COMPANION_ROLE=bot.</summary>
internal sealed class CoopBotHost
{
    private readonly SceneTree tree;
    private readonly int port;
    private readonly ConcurrentQueue<Action> mainQueue = new();
    private readonly HttpListener listener = new();
    private readonly Label badge;
    private CancellationTokenSource? execCts;
    private volatile bool busy;
    private volatile string lastAction = "就绪，等待玩家指令";
    private volatile bool disposed;

    public CoopBotHost(SceneTree tree, int port)
    {
        this.tree = tree;
        this.port = port;

        var layer = new CanvasLayer { Layer = 88, Name = "SpireCompanionCoopBot" };
        var box = new PanelContainer { Position = new Vector2(16, 16) };
        badge = new Label { Text = $"AI 队友待命 :{port}" };
        box.AddChild(badge);
        layer.AddChild(box);
        tree.Root.AddChild(layer);

        tree.ProcessFrame += () =>
        {
            while (mainQueue.TryDequeue(out var action)) action();
            badge.Text = busy ? $"AI 队友行动中 :{port}" : $"AI 队友待命 :{port} · {lastAction}";
        };
        tree.Root.TreeExiting += Dispose;

        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        _ = Task.Run(ServeLoopAsync);
        GD.Print($"[SpireCompanion] CoopBot 监听已就绪 http://127.0.0.1:{port}/");
    }

    private Task<T> RunOnMainAsync<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        mainQueue.Enqueue(() =>
        {
            try { tcs.SetResult(func()); }
            catch (Exception error) { tcs.SetException(error); }
        });
        return tcs.Task;
    }

    private async Task ServeLoopAsync()
    {
        while (!disposed && listener.IsListening)
        {
            HttpListenerContext? context = null;
            try { context = await listener.GetContextAsync().ConfigureAwait(false); }
            catch { if (disposed) break; continue; }
            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        try
        {
            var path = context.Request.Url?.AbsolutePath ?? "/";
            var method = context.Request.HttpMethod.ToUpperInvariant();
            if (method == "GET" && path == "/status")
            {
                var snap = await RunOnMainAsync(GameReader.Read).ConfigureAwait(false);
                await WriteJsonAsync(context.Response, 200, new CoopBotStatus(true, busy, lastAction, snap)).ConfigureAwait(false);
                return;
            }
            if (method == "POST" && path == "/pause")
            {
                execCts?.Cancel();
                busy = false;
                lastAction = "已按玩家要求暂停";
                await WriteJsonAsync(context.Response, 200, new CoopExecuteResult(true, 0, lastAction)).ConfigureAwait(false);
                return;
            }
            if (method == "POST" && path == "/combat/execute")
            {
                var body = await ReadBodyAsync(context.Request).ConfigureAwait(false);
                var plan = JsonSerializer.Deserialize<CoopTurnPlan>(body);
                if (plan == null || plan.Actions.Length == 0)
                {
                    await WriteJsonAsync(context.Response, 400, new CoopExecuteResult(false, 0, "空的出牌计划")).ConfigureAwait(false);
                    return;
                }
                var result = await ExecuteCombatPlanAsync(plan).ConfigureAwait(false);
                await WriteJsonAsync(context.Response, result.Ok ? 200 : 409, result).ConfigureAwait(false);
                return;
            }
            if (method == "POST" && path == "/room/choose")
            {
                var body = await ReadBodyAsync(context.Request).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                var id = doc.RootElement.TryGetProperty("id", out var v) ? v.GetString() ?? "" : "";
                var ok = await RunOnMainAsync(() => ExecuteRoomOption(id)).ConfigureAwait(false);
                lastAction = ok ? $"已执行局外选项 {id}" : $"局外选项 {id} 不可用";
                await WriteJsonAsync(context.Response, ok ? 200 : 409, new CoopExecuteResult(ok, ok ? 1 : 0, lastAction)).ConfigureAwait(false);
                return;
            }
            await WriteJsonAsync(context.Response, 404, new CoopExecuteResult(false, 0, "未知路径")).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            try { await WriteJsonAsync(context.Response, 500, new CoopExecuteResult(false, 0, error.Message)).ConfigureAwait(false); }
            catch { }
        }
    }

    private async Task<CoopExecuteResult> ExecuteCombatPlanAsync(CoopTurnPlan plan)
    {
        if (busy) return new(false, 0, "AI 队友正在出牌中");
        busy = true;
        execCts?.Cancel();
        execCts?.Dispose();
        execCts = new CancellationTokenSource();
        var cancel = execCts.Token;
        int executed = 0;
        var log = new List<string>();
        try
        {
            foreach (var step in plan.Actions)
            {
                if (cancel.IsCancellationRequested) break;
                if (step.Type == "end_turn")
                {
                    var ended = await RunOnMainAsync(() =>
                    {
                        try { GameReader.EndTurn(); return true; }
                        catch { return false; }
                    }).ConfigureAwait(false);
                    if (ended) { executed++; log.Add("结束回合"); lastAction = "已结束本回合"; }
                    break;
                }
                if (step.Type == "play")
                {
                    var played = await RunOnMainAsync(() => GameReader.PlayHandCard(step.CardIndex, step.TargetIndex)).ConfigureAwait(false);
                    if (played != null)
                    {
                        executed++;
                        log.Add(played);
                        lastAction = $"打出「{played}」";
                        await Task.Delay(750, cancel).ConfigureAwait(false);
                    }
                }
            }
            var msg = executed > 0 ? $"AI 队友已执行：{string.Join(" → ", log)}" : "当前未能打出计划中的牌";
            return new(executed > 0, executed, msg);
        }
        catch (OperationCanceledException)
        {
            return new(true, executed, "已按要求暂停出牌");
        }
        finally
        {
            busy = false;
        }
    }

    private static bool ExecuteRoomOption(string optionId)
    {
        var snap = GameReader.Read();
        if (snap.Room is not { } room) return false;
        try
        {
            switch (room.Kind)
            {
                case "Reward": if (optionId == "skip") GameReader.SkipReward(); else GameReader.SelectReward(int.Parse(optionId)); return true;
                case "Rewards": GameReader.ClaimReward(int.Parse(optionId)); return true;
                case "Rest": GameReader.SelectRestOption(optionId); return true;
                case "Shop": if (optionId == "open") GameReader.OpenShop(); else GameReader.Purchase(optionId); return true;
                case "Event": GameReader.SelectEventOption(int.Parse(optionId)); return true;
                case "Map": GameReader.ChooseMapNode(int.Parse(optionId)); return true;
                case "Relic": if (optionId == "skip") GameReader.SkipRelic(); else GameReader.SelectRelic(int.Parse(optionId)); return true;
                case "Treasure": if (optionId == "open") GameReader.OpenTreasure(); else GameReader.ClaimTreasureRelic(int.Parse(optionId)); return true;
                case "Select": GameReader.SelectGridCard(int.Parse(optionId)); return true;
                default: return false;
            }
        }
        catch (Exception error)
        {
            GD.PushWarning($"[SpireCompanion] coop_room_choose: {error.Message}");
            return false;
        }
    }

    private static async Task<string> ReadBodyAsync(HttpListenerRequest request)
    {
        using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
        return await reader.ReadToEndAsync().ConfigureAwait(false);
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, int status, object payload)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        response.StatusCode = status;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        response.Close();
    }

    public void Dispose()
    {
        disposed = true;
        execCts?.Cancel();
        try { listener.Stop(); listener.Close(); } catch { }
    }
}
