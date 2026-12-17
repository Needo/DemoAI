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
        var url = _cfg["Hermes:Endpoint"] + "/chat";
        var payload = new { Message = message, UserId = userId };
        var resp = await _http.PostAsJsonAsync(url, payload);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<string>())!;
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