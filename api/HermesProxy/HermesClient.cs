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
    public async Task CreateScheduleAsync(ScheduleDto dto, string userId)
    {
        var url = _cfg["Hermes:Endpoint"] + "/schedules";
        var payload = new { dto, UserId = userId };
        var resp = await _http.PostAsJsonAsync(url, payload);
        resp.EnsureSuccessStatusCode();
    }
}

public record ScheduleDto(string Name, string CronExpression, string ActionUrl);