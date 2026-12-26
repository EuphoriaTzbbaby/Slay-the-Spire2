using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using SpireCompanion.Core;

namespace SpireCompanion;

internal sealed class CoopClient : IDisposable
{
    private readonly HttpClient http;

    public CoopClient(int port)
    {
        http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(3), BaseAddress = new Uri($"http://127.0.0.1:{port}/")
        };
        if (CoopLobby.IsHost && CoopLobby.Paired)
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CoopLobby.Token);
    }

    public async Task<CoopBotStatus> GetStatusAsync()
    {
        if (http.DefaultRequestHeaders.Authorization == null) return new(false, false, "未启动双人模式");
        try
        {
            var json = await http.GetStringAsync("status").ConfigureAwait(false);
            return System.Text.Json.JsonSerializer.Deserialize<CoopBotStatus>(json) ?? new(false, false, "状态解析失败");
        }
        catch (Exception) { return new(false, false, "队友未连接，请查看副端窗口"); }
    }

    public async Task<CoopExecuteResult> SubmitAsync(CoopOrder order)
    {
        if (http.DefaultRequestHeaders.Authorization == null) return new(false, 0, "请使用双人启动器");
        try
        {
            using var body = new StringContent(System.Text.Json.JsonSerializer.Serialize(order), System.Text.Encoding.UTF8, "application/json");
            using var response = await http.PostAsync("order", body).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<CoopExecuteResult>().ConfigureAwait(false) ??
                new(false, 0, "未收到回执，请查看副端");
        }
        catch (Exception) { return new(false, 0, "未确认指令结果，请查看副端。不会自动重试"); }
    }

    public void Dispose() => http.Dispose();
}
