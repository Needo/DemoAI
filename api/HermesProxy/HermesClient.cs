using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Text.Json;

/// <summary>One conversation turn sent to Hermes (role is 'user' or 'assistant').</summary>
public record ChatTurnDto(string Role, string Content);

public class HermesClient
{
    private readonly HttpClient _http;
    private readonly IConfiguration _cfg;
    private readonly ILogger<HermesClient>? _logger;

    // Logger is optional so the client stays directly constructible in unit tests.
    public HermesClient(HttpClient http, IConfiguration cfg, ILogger<HermesClient>? logger = null)
    {
        _http = http;
        _cfg = cfg;
        _logger = logger;
    }
    public static ConcurrentDictionary<string,string> Tokens = new();
    public Task StoreRefreshToken(string userId, string token)
    {
        Tokens.AddOrUpdate(userId, token, (_,_)=>token);
        return Task.CompletedTask;
    }
    public static bool ValidateRefreshToken(string userId, string token) => Tokens.TryGetValue(userId,out var t)&&t==token;
    /// <summary>
    /// Sends a chat turn. When the caller passes <paramref name="sessionId"/>, it is sent as
    /// the X-Hermes-Session-Id header: Hermes then loads that session's stored history itself
    /// and appends this turn, so the request only ever carries the new user message.
    /// (Hermes keeps conversation content in its own state.db - this app does not store it.)
    /// </summary>
    public async Task<string> SendChatAsync(string message, string userId, string? sessionId = null)
    {
        using var resp = await PostChatAsync(message, stream: false, userId, sessionId, cancellationToken: CancellationToken.None);
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        return ExtractAssistantContent(doc.RootElement);
    }

    /// <summary>
    /// POSTs to the OpenAI-compatible chat endpoint. The path is configurable because
    /// not every Hermes deployment exposes /chat/completions.
    /// </summary>
    private async Task<HttpResponseMessage> PostChatAsync(string message, bool stream, string userId, string? hermesSessionId, CancellationToken cancellationToken)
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
        // Continues an existing Hermes conversation server-side; see SendChatAsync.
        if (!string.IsNullOrWhiteSpace(hermesSessionId))
            req.Headers.TryAddWithoutValidation("X-Hermes-Session-Id", hermesSessionId);

        _logger?.LogInformation(
            "Hermes chat request started: {Url} (stream={Stream}, user={UserId}, hermesSession={Session}, promptChars={Chars})",
            url, stream, userId, hermesSessionId ?? "(none)", message?.Length ?? 0);

        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req,
                stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
                cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // The common case when Hermes runs on another machine: unreachable host,
            // refused connection, DNS failure or timeout. Without this the caller only
            // sees a bare exception and the UI shows a generic network error.
            _logger?.LogError(ex,
                "Hermes chat request could not be completed: {Url}. Is the Hermes endpoint reachable from this host?",
                url);
            throw;
        }

        if (!resp.IsSuccessStatusCode)
        {
            var detail = SafeReadBody(resp);
            resp.Dispose();
            _logger?.LogError(
                "Hermes chat request failed: {Url} -> {Status} {Reason}. Response body: {Body}",
                url, (int)resp.StatusCode, resp.ReasonPhrase, detail);
            throw new HttpRequestException(
                $"Hermes chat request to {url} failed with {(int)resp.StatusCode} {resp.ReasonPhrase}. {detail}");
        }

        _logger?.LogInformation("Hermes chat request succeeded: {Url} -> {Status}", url, (int)resp.StatusCode);
        return resp;
    }

    private string ChatPath => _cfg["Hermes:ChatPath"] ?? "/chat/completions";

    /// <summary>
    /// Server root without the /v1 OpenAI-compatibility prefix, because Hermes' native
    /// session endpoints live under /api/sessions/... on the same server.
    /// </summary>
    private string RootUrl
    {
        get
        {
            var ep = (_cfg["Hermes:Endpoint"] ?? string.Empty).TrimEnd('/');
            return ep.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? ep[..^3] : ep;
        }
    }

    /// <summary>
    /// Reads a session's stored conversation from Hermes itself
    /// (GET /api/sessions/{id}/messages). Throws HttpRequestException when Hermes is
    /// unreachable or has no such endpoint, InvalidOperationException when the body shape
    /// is unrecognised - the caller turns both into a user-facing error.
    /// </summary>
    public async Task<IReadOnlyList<ChatTurnDto>> GetSessionMessagesAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var url = RootUrl + "/api/sessions/" + Uri.EscapeDataString(sessionId) + "/messages";
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        var key = _cfg["Hermes:ApiKey"];
        if (!string.IsNullOrWhiteSpace(key))
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);

        _logger?.LogInformation("Hermes session history request started: {Url}", url);
        using var resp = await _http.SendAsync(req, cancellationToken);
        if (!resp.IsSuccessStatusCode)
        {
            var detail = SafeReadBody(resp);
            _logger?.LogError(
                "Hermes session history request failed: {Url} -> {Status} {Reason}. Response body: {Body}",
                url, (int)resp.StatusCode, resp.ReasonPhrase, detail);
            throw new HttpRequestException(
                $"Hermes session history request to {url} failed with {(int)resp.StatusCode} {resp.ReasonPhrase}. {detail}");
        }

        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        return ExtractSessionMessages(doc.RootElement);
    }

    /// <summary>
    /// Asks Hermes to forget a session (DELETE /api/sessions/{id}). A missing session on
    /// the Hermes side counts as success; transport failures propagate to the caller,
    /// which deletes its own index row either way.
    /// </summary>
    public async Task DeleteHermesSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var url = RootUrl + "/api/sessions/" + Uri.EscapeDataString(sessionId);
        var req = new HttpRequestMessage(HttpMethod.Delete, url);
        var key = _cfg["Hermes:ApiKey"];
        if (!string.IsNullOrWhiteSpace(key))
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);

        _logger?.LogInformation("Hermes session delete request started: {Url}", url);
        using var resp = await _http.SendAsync(req, cancellationToken);
        if (!resp.IsSuccessStatusCode && resp.StatusCode != System.Net.HttpStatusCode.NotFound)
        {
            var detail = SafeReadBody(resp);
            _logger?.LogError(
                "Hermes session delete failed: {Url} -> {Status} {Reason}. Response body: {Body}",
                url, (int)resp.StatusCode, resp.ReasonPhrase, detail);
            throw new HttpRequestException(
                $"Hermes session delete to {url} failed with {(int)resp.StatusCode} {resp.ReasonPhrase}. {detail}");
        }
    }

    /// <summary>
    /// Normalises a Hermes session-history body into plain turns. Accepts a bare array or
    /// an object wrapping one under "messages"/"history", and both plain string content and
    /// OpenAI-style content-part arrays. Public so the parsing contract can be unit-tested
    /// directly against recorded Hermes payloads. System and tool turns are skipped - the
    /// chat UI shows the user/assistant conversation.
    /// </summary>
    public static IReadOnlyList<ChatTurnDto> ExtractSessionMessages(JsonElement root)
    {
        JsonElement arr;
        if (root.ValueKind == JsonValueKind.Array) arr = root;
        else if (root.TryGetProperty("messages", out var m) && m.ValueKind == JsonValueKind.Array) arr = m;
        else if (root.TryGetProperty("history", out var h) && h.ValueKind == JsonValueKind.Array) arr = h;
        else throw new InvalidOperationException(
            $"Unrecognised Hermes session-history shape: {Truncate(root.GetRawText(), 400)}");

        var turns = new List<ChatTurnDto>();
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var role = el.TryGetProperty("role", out var r) && r.ValueKind == JsonValueKind.String
                ? r.GetString() ?? "user" : "user";
            if (role is "system" or "tool") continue;

            string? content = null;
            if (el.TryGetProperty("content", out var c))
            {
                if (c.ValueKind == JsonValueKind.String) content = c.GetString();
                else if (c.ValueKind == JsonValueKind.Array)
                    // Content-part arrays: concatenate every text part.
                    content = string.Concat(c.EnumerateArray()
                        .Where(p => p.ValueKind == JsonValueKind.Object
                            && p.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() == "text"
                            && p.TryGetProperty("text", out var tx) && tx.ValueKind == JsonValueKind.String)
                        .Select(p => p.GetProperty("text").GetString()));
            }
            if (!string.IsNullOrWhiteSpace(content)) turns.Add(new ChatTurnDto(role, content!));
        }
        return turns;
    }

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

    public async Task StreamChatAsync(string message, string userId, Func<string, Task> onDelta, CancellationToken cancellationToken, string? sessionId = null)
    {
        using var resp = await PostChatAsync(message, stream: true, userId, sessionId, cancellationToken);
        var deltaCount = 0;
        try
        {
            using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(cancellationToken));
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
                var data = line[6..]; if (data == "[DONE]") break;
                using var doc = JsonDocument.Parse(data);
                if (doc.RootElement.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0 && choices[0].TryGetProperty("delta", out var delta) && delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                {
                    deltaCount++;
                    await onDelta(content.GetString()!);
                }
            }
            _logger?.LogInformation("Hermes stream finished normally after {Deltas} deltas (user={UserId})", deltaCount, userId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The client navigated away or aborted the fetch. Expected, not a fault.
            _logger?.LogInformation("Hermes stream cancelled by client after {Deltas} deltas (user={UserId})", deltaCount, userId);
            throw;
        }
        catch (Exception ex)
        {
            // A dropped connection mid-stream is the likeliest failure when Hermes runs
            // on another machine. Previously this produced no log entry at all and the
            // UI just showed a generic network error with nothing to diagnose.
            _logger?.LogError(ex,
                "Hermes stream failed after {Deltas} deltas (user={UserId}). The connection to Hermes was likely dropped mid-response.",
                deltaCount, userId);
            throw;
        }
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

    public async Task CreateScheduleAsync(ScheduleDto dto, string userId)
    {
        var url = (_cfg["Hermes:Endpoint"] ?? string.Empty).TrimEnd('/') + (_cfg["Hermes:SchedulePath"] ?? "/schedules");
        var payload = new { dto, UserId = userId };
        _logger?.LogInformation("Hermes schedule request started: {Url} (name={Name}, user={UserId})",
            url, dto.Name, userId);
        using var resp = await _http.PostAsJsonAsync(url, payload);
        if (!resp.IsSuccessStatusCode)
        {
            _logger?.LogError("Hermes schedule request failed: {Url} -> {Status} {Reason}. Response body: {Body}",
                url, (int)resp.StatusCode, resp.ReasonPhrase, SafeReadBody(resp));
            throw new HttpRequestException(
                $"Hermes schedule request to {url} failed with {(int)resp.StatusCode} {resp.ReasonPhrase}. {SafeReadBody(resp)}");
        }
        _logger?.LogInformation("Hermes schedule request succeeded: {Url} -> {Status}", url, (int)resp.StatusCode);
    }
}

public record ScheduleDto(string Name, string CronExpression, string ActionUrl);
