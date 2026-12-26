using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Localization.Fonts;
using SpireCompanion.Core;

namespace SpireCompanion;

/// <summary>Authenticated loopback transport. No game calls on HTTP threads.</summary>
internal sealed class CoopBotHost
{
    private readonly HttpListener listener = new();
    private readonly ConcurrentQueue<Action> mainQueue = new();
    private readonly CoopRunner runner = new();
    private readonly string authorization = "Bearer " + CoopLobby.Token;
    private readonly Label badge;
    private bool fontReady;

    public CoopBotHost(SceneTree tree, int port)
    {
        if (!CoopLobby.Paired || !CoopLobby.IsBot) throw new InvalidOperationException("缺少双人会话");
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var layer = new CanvasLayer { Layer = 88, Name = "SpireCompanionCoopBot" };
        var box = new PanelContainer { Position = new Vector2(18, 78), MouseFilter = Control.MouseFilterEnum.Ignore };
        box.AddThemeStyleboxOverride("panel", UiStyle.Box(new Color("14293BE8"), new Color("45CBB1"), 14, 12));
        badge = new Label { Text = "AI", MouseFilter = Control.MouseFilterEnum.Ignore };
        badge.AddThemeFontSizeOverride("font_size", 22);
        badge.AddThemeColorOverride("font_color", new Color("D6FFF6"));
        box.AddChild(badge);
        layer.AddChild(box);
        tree.Root.AddChild(layer);
        tree.ProcessFrame += Tick;
        tree.Root.TreeExiting += () => { tree.ProcessFrame -= Tick; listener.Close(); };
        _ = Task.Run(ServeAsync);
        GD.Print($"[Coop] 副端服务就绪 127.0.0.1:{port}");
    }

    private void Tick()
    {
        while (mainQueue.TryDequeue(out var action)) action();
        runner.Tick();
        if (!fontReady && FontManager.GetSubstituteFont("zhs", FontType.Regular) is { } font)
        {
            badge.AddThemeFontOverride("font", font);
            fontReady = true;
        }
        badge.Text = "AI 队友  ·  " + runner.Label;
    }

    private async Task ServeAsync()
    {
        while (listener.IsListening)
        {
            try
            {
                var context = await listener.GetContextAsync().ConfigureAwait(false);
                _ = HandleAsync(context);
            }
            catch (Exception error) when (error is HttpListenerException or ObjectDisposedException) { break; }
        }
    }

    private Task<object> Dispatch(CoopOrder? order)
    {
        var result = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var expires = System.Environment.TickCount64 + 1500;
        mainQueue.Enqueue(() =>
        {
            try
            {
                if (order?.Cue is not (CoopCue.Pause or CoopCue.Hold) && System.Environment.TickCount64 > expires)
                    result.TrySetException(new TimeoutException());
                else result.TrySetResult(order == null ? runner.Status() : runner.Submit(order));
            }
            catch (Exception e) { result.TrySetException(e); }
        });
        return result.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var request = context.Request;
        using var response = context.Response;
        try
        {
            if (!string.Equals(request.Headers["Authorization"], authorization, StringComparison.Ordinal))
            { response.StatusCode = 401; return; }
            var path = request.Url?.AbsolutePath;
            CoopOrder? order = null;
            if (request.HttpMethod == "POST" && path == "/order")
            {
                if (request.ContentLength64 is < 1 or > 2048) { response.StatusCode = 413; return; }
                using var timeout = new CancellationTokenSource(2000);
                order = await JsonSerializer.DeserializeAsync<CoopOrder>(request.InputStream,
                    cancellationToken: timeout.Token).ConfigureAwait(false);
                if (order == null || !Enum.IsDefined(order.Cue) || order.Cue == CoopCue.None)
                { response.StatusCode = 400; return; }
            }
            else if (request.HttpMethod != "GET" || path != "/status")
            { response.StatusCode = 404; return; }
            var result = await Dispatch(order).ConfigureAwait(false);
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(result));
            response.ContentType = "application/json; charset=utf-8";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            try { response.StatusCode = error is JsonException ? 400 : 503; }
            catch (Exception) { /* client has already disconnected */ }
        }
    }
}
