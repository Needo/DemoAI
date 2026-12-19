using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using Microsoft.Extensions.Configuration;
using System.Collections.Concurrent;
using System.Text.Json;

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
        var resp = await PostChatAsync(message, stream: false, cancellationToken: CancellationToken.None);
        using var doc = await System.Text.Json.JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        return ExtractAssistantContent(doc.RootElement);
    }

    /// <summary>
    /// POSTs to the OpenAI-compatible chat endpoint. The path is configurable because
    /// not every Hermes deployment exposes /chat/completions.
    /// </summary>
    private async Task<HttpResponseMessage> PostChatAsync(string message, bool stream, CancellationToken cancellationToken)
    {
        var url = (_cfg["Hermes:Endpoint"] ?? string.Empty).TrimEnd('/') + ChatPath;
        var payload = new
        {
            model = _cfg["Hermes:Model"] ?? "hermes-agent",
            messages = new[] { new { role = "user", content = message } },
            stream
        };
        var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(payload) };
        var key = _cfg["Hermes:ApiKey"];
        if (!string.IsNullOrWhiteSpace(key))
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);

        var resp = await _http.SendAsync(req,
            stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
            cancellationToken);
        if (!resp.IsSuccessStatusCode)
        {
            var detail = SafeReadBody(resp);
            resp.Dispose();
            throw new HttpRequestException(
                $"Hermes chat request to {url} failed with {(int)resp.StatusCode} {resp.ReasonPhrase}. {detail}");
        }
        return resp;
    }

    private string ChatPath => _cfg["Hermes:ChatPath"] ?? "/chat/completions";

    /// <summary>
    /// Pulls the assistant reply out of a chat-completion response, tolerating both the
    /// standard object shape and a bare JSON string body. Public so the parsing contract
    /// can be unit-tested directly against recorded Hermes payloads.
    /// </summary>
    public static string ExtractAssistantContent(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.String)
            return root.GetString() ?? string.Empty;

        if (root.TryGetProperty("choices", out var choices)
            && choices.ValueKind == JsonValueKind.Array
            && choices.GetArrayLength() > 0)
        {
            var choice = choices[0];
            if (choice.TryGetProperty("message", out var msg)
                && msg.TryGetProperty("content", out var content)
                && content.ValueKind == JsonValueKind.String)
                return content.GetString() ?? string.Empty;

            // Some completions put the reply directly on the choice.
            if (choice.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                return text.GetString() ?? string.Empty;
        }

        // Fall back to common non-OpenAI shapes before giving up.
        foreach (var name in new[] { "content", "reply", "response", "message", "output" })
            if (root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString() ?? string.Empty;

        throw new InvalidOperationException(
            $"Unrecognised Hermes chat response shape: {Truncate(root.GetRawText(), 400)}");
    }

    private static string SafeReadBody(HttpResponseMessage resp)
    {
        try
        {
            var body = resp.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
            return Truncate(body, 500);
        }
        catch
        {
            return "(response body unavailable)";
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";
    public async Task StreamChatAsync(string message, string userId, Func<string, Task> onDelta, CancellationToken cancellationToken)
    {
        using var resp = await PostChatAsync(message, stream: true, cancellationToken);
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
        var url = (_cfg["Hermes:Endpoint"] ?? string.Empty).TrimEnd('/') + (_cfg["Hermes:SchedulePath"] ?? "/schedules");
        var payload = new { dto, UserId = userId };
        using var resp = await _http.PostAsJsonAsync(url, payload);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Hermes schedule request to {url} failed with {(int)resp.StatusCode} {resp.ReasonPhrase}. {SafeReadBody(resp)}");
    }
}

public record ScheduleDto(string Name, string CronExpression, string ActionUrl);
