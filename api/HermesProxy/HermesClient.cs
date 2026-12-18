using System;
using System.Net.Http;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using System.Collections.Concurrent;

public class HermesClient
{
    private readonly HttpClient _http;
    private readonly IConfiguration _cfg;
    public HermesClient(HttpClient http, IConfiguration cfg) { _http = http; _cfg = cfg; }
    public static ConcurrentDictionary<string,string> Tokens = new();
    public Task StoreRefreshToken(string userId, string token)
    {
        Tokens.AddOrUpdate(userId, token, (_,_)=>token);
        return Task.CompletedTask;
    }
    public static bool ValidateRefreshToken(string userId, string token) => Tokens.TryGetValue(userId,out var t)&&t==token;
    public async Task<string> SendChatAsync(string message, string userId)
    {
        var url = (_cfg["Hermes:Endpoint"] ?? string.Empty).TrimEnd('/') + "/chat/completions";
        var payload = new
        {
            model = _cfg["Hermes:Model"] ?? "hermes-agent",
            messages = new[] { new { role = "user", content = message } }
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(payload) };
        var key = _cfg["Hermes:ApiKey"];
        if (!string.IsNullOrWhiteSpace(key))
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        var resp = await _http.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        using var doc = await System.Text.Json.JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        return doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? string.Empty;
    }
    public async Task StreamChatAsync(string message, string userId, Func<string, Task> onDelta, CancellationToken cancellationToken)
    {
        var url = (_cfg["Hermes:Endpoint"] ?? string.Empty).TrimEnd('/') + "/chat/completions";
        var payload = new { model = _cfg["Hermes:Model"] ?? "hermes-agent", messages = new[] { new { role = "user", content = message } }, stream = true };
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(payload) };
        var key = _cfg["Hermes:ApiKey"];
        if (!string.IsNullOrWhiteSpace(key)) req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        resp.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(cancellationToken));
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
            var data = line[6..]; if (data == "[DONE]") break;
            using var doc = System.Text.Json.JsonDocument.Parse(data);
            if (doc.RootElement.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0 && choices[0].TryGetProperty("delta", out var delta) && delta.TryGetProperty("content", out var content) && content.ValueKind == System.Text.Json.JsonValueKind.String)
                await onDelta(content.GetString()!);
        }
    }
    public async Task CreateScheduleAsync(ScheduleDto dto, string userId)
    {
        var url = _cfg["Hermes:Endpoint"] + "/schedules";
        var payload = new { dto, UserId = userId };
        var resp = await _http.PostAsJsonAsync(url, payload);
        resp.EnsureSuccessStatusCode();
    }
}

public record ScheduleDto(string Name, string CronExpression, string ActionUrl);
