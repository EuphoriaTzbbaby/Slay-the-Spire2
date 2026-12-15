using System.Net.Http;
using System.Text;
using System.Text.Json;
using SpireCompanion.Core;

namespace SpireCompanion;

/// <summary>Host-side loopback HTTP client talking to the AI teammate instance (CoopBotHost on 127.0.0.1:17870).</summary>
internal sealed class CoopClient : IDisposable
{
    private readonly HttpClient http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(15) };
    private readonly string baseUrl;

    public CoopClient(int port = 17870)
    {
        baseUrl = $"http://127.0.0.1:{port}";
    }

    public async Task<CoopBotStatus> GetStatusAsync(CancellationToken cancellation = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(800));
        try
        {
            var json = await http.GetStringAsync($"{baseUrl}/status", timeout.Token).ConfigureAwait(false);
            return JsonSerializer.Deserialize<CoopBotStatus>(json) ?? new(false, false, "状态解析失败");
        }
        catch
        {
            return new(false, false, "未检测到 AI 队友实例（运行 scripts/coop_launch.py 启动）");
        }
    }

    public async Task<CoopExecuteResult> ExecuteCombatPlanAsync(CoopTurnPlan plan, CancellationToken cancellation = default)
    {
        using var content = new StringContent(JsonSerializer.Serialize(plan), Encoding.UTF8, "application/json");
        using var response = await http.PostAsync($"{baseUrl}/combat/execute", content, cancellation).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
        return JsonSerializer.Deserialize<CoopExecuteResult>(json) ?? new(response.IsSuccessStatusCode, 0, json);
    }

    public async Task<CoopExecuteResult> PauseAsync(CancellationToken cancellation = default)
    {
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await http.PostAsync($"{baseUrl}/pause", content, cancellation).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
        return JsonSerializer.Deserialize<CoopExecuteResult>(json) ?? new(response.IsSuccessStatusCode, 0, "已暂停");
    }

    public async Task<CoopExecuteResult> ChooseRoomOptionAsync(string optionId, CancellationToken cancellation = default)
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { id = optionId }), Encoding.UTF8, "application/json");
        using var response = await http.PostAsync($"{baseUrl}/room/choose", content, cancellation).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
        return JsonSerializer.Deserialize<CoopExecuteResult>(json) ?? new(response.IsSuccessStatusCode, 0, json);
    }

    public void Dispose() => http.Dispose();
}
