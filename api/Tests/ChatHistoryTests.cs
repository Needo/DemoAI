using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

/// <summary>
/// The chat-history feature: sessions per user, persisted turns, ownership checks and the
/// transcript replayed to Hermes. Drives the real pipeline through the streaming endpoint
/// against the recording Hermes stub (RecordingHandler.ResponseSse).
/// </summary>
public class ChatHistoryTests : IClassFixture<HermesStubFactory>, IDisposable
{
    private static readonly JsonSerializerOptions CaseInsensitive = new() { PropertyNameCaseInsensitive = true };

    // Two deltas plus the terminator - enough to prove the controller reassembles streamed
    // content rather than storing one chunk.
    private const string StubSse =
        "data: {\"choices\":[{\"delta\":{\"content\":\"part1 \"}}]}\n\n" +
        "data: {\"choices\":[{\"delta\":{\"content\":\"part2\"}}]}\n\n" +
        "data: [DONE]\n\n";

    private readonly HermesStubFactory _factory;
    private readonly HttpClient _client;

    public ChatHistoryTests(HermesStubFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    public void Dispose() => _factory.Handler.ResponseSse = null;

    private async Task AuthenticateAsync(string username)
    {
        await _client.PostAsJsonAsync("/api/users",
            new { Username = username, Email = username + "@e.com", Password = "Pass123!" });
        var loginRes = await _client.PostAsJsonAsync("/api/users/login",
            new { Username = username, Password = "Pass123!" });
        loginRes.EnsureSuccessStatusCode();
        var login = await loginRes.Content.ReadFromJsonAsync<TokenBody>(CaseInsensitive);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.Token);
    }

    private static Guid SessionIdFromStream(string sseBody)
    {
        var m = Regex.Match(sseBody, "event: session\ndata: \"([0-9a-fA-F-]+)\"");
        Assert.True(m.Success, $"stream did not announce a session. body={sseBody}");
        return Guid.Parse(m.Groups[1].Value);
    }

    private async Task<Guid> StreamTurnAsync(string message, Guid? sessionId)
    {
        _factory.Handler.ResponseSse = StubSse;
        var res = await _client.PostAsJsonAsync("/api/chat/stream", new { Message = message, SessionId = sessionId });
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadAsStringAsync();
        Assert.Contains("part1 ", body); // deltas were forwarded to the client
        Assert.Contains("event: stage\ndata: complete", body);
        return SessionIdFromStream(body);
    }

    [Fact]
    public async Task Stream_WithoutSession_CreatesSession_PersistsBothTurns()
    {
        await AuthenticateAsync("histcreate");
        var sessionId = await StreamTurnAsync("what libraries does this demo use?", null);

        var sessions = await _client.GetFromJsonAsync<ChatSessionView[]>("/api/chat/sessions", CaseInsensitive);
        var session = Assert.Single(sessions!);
        Assert.Equal(sessionId, session.Id);
        // Title comes from the first message so the panel is recognisable.
        Assert.StartsWith("what libraries", session.Title);

        var detail = await _client.GetFromJsonAsync<SessionDetail>(
            $"/api/chat/sessions/{sessionId}/messages", CaseInsensitive);
        Assert.Equal(2, detail!.Messages.Length);
        Assert.Equal("user", detail.Messages[0].Role);
        Assert.Equal("what libraries does this demo use?", detail.Messages[0].Content);
        Assert.Equal("assistant", detail.Messages[1].Role);
        // The reassembled stream, not a single chunk, is what got stored.
        Assert.Equal("part1 part2", detail.Messages[1].Content);
    }

    [Fact]
    public async Task Stream_ContinuingSession_ReplaysTranscriptToHermes()
    {
        await AuthenticateAsync("histctx");
        var sessionId = await StreamTurnAsync("first question", null);
        await StreamTurnAsync("second question", sessionId);

        // The stub has seen both chat calls; the second must carry the stored history:
        // user#1, assistant#1, user#2 (oldest first, current message last).
        var lastBody = _factory.Handler.Requests.Last().Body;
        var payload = JsonSerializer.Deserialize<ChatPayload>(lastBody, CaseInsensitive)!;
        Assert.Equal(
            new[] { "first question", "part1 part2", "second question" },
            payload.Messages.Select(m => m.Content));
        Assert.Equal(new[] { "user", "assistant", "user" }, payload.Messages.Select(m => m.Role));
    }

    [Fact]
    public async Task Send_NonStream_AlsoPersistsAndReturnsSessionId()
    {
        await AuthenticateAsync("histsend");
        _factory.Handler.ResponseSse = null; // default JSON reply
        var res = await _client.PostAsJsonAsync("/api/chat", new { Message = "plain send" });
        res.EnsureSuccessStatusCode();
        var reply = await res.Content.ReadFromJsonAsync<ReplyBody>(CaseInsensitive);
        Assert.Equal("stub-reply", reply!.Reply);

        var detail = await _client.GetFromJsonAsync<SessionDetail>(
            $"/api/chat/sessions/{reply.SessionId}/messages", CaseInsensitive);
        Assert.Equal(2, detail!.Messages.Length);
        Assert.Equal("stub-reply", detail.Messages[1].Content);
    }

    [Fact]
    public async Task Sessions_AreScopedToTheirOwner()
    {
        await AuthenticateAsync("histowna");
        var sessionId = await StreamTurnAsync("private conversation", null);

        // Second user, second client.
        var clientB = _factory.CreateClient();
        await clientB.PostAsJsonAsync("/api/users",
            new { Username = "histownb", Email = "histownb@e.com", Password = "Pass123!" });
        var loginRes = await clientB.PostAsJsonAsync("/api/users/login",
            new { Username = "histownb", Password = "Pass123!" });
        var login = await loginRes.Content.ReadFromJsonAsync<TokenBody>(CaseInsensitive);
        clientB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.Token);

        var emptyList = await clientB.GetFromJsonAsync<ChatSessionView[]>("/api/chat/sessions", CaseInsensitive);
        Assert.Empty(emptyList!);

        // Foreign session reads as 404 for both verbs and is not deleted by the attempt.
        Assert.Equal(HttpStatusCode.NotFound,
            (await clientB.GetAsync($"/api/chat/sessions/{sessionId}/messages")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await clientB.DeleteAsync($"/api/chat/sessions/{sessionId}")).StatusCode);
        Assert.True((await _client.GetAsync($"/api/chat/sessions/{sessionId}/messages")).IsSuccessStatusCode);
    }

    [Fact]
    public async Task DeleteSession_RemovesSessionAndItsMessages()
    {
        await AuthenticateAsync("histdel");
        var sessionId = await StreamTurnAsync("to be removed", null);

        (await _client.DeleteAsync($"/api/chat/sessions/{sessionId}")).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.NotFound,
            (await _client.GetAsync($"/api/chat/sessions/{sessionId}/messages")).StatusCode);
        var sessions = await _client.GetFromJsonAsync<ChatSessionView[]>("/api/chat/sessions", CaseInsensitive);
        Assert.DoesNotContain(sessions!, s => s.Id == sessionId);
    }

    [Fact]
    public async Task Stream_WithForeignSessionId_IsRejectedBeforeStreaming()
    {
        await AuthenticateAsync("histforeign-a");
        var sessionId = await StreamTurnAsync("owner turn", null);

        var clientB = _factory.CreateClient();
        await clientB.PostAsJsonAsync("/api/users",
            new { Username = "histforeign-b", Email = "histforeign-b@e.com", Password = "Pass123!" });
        var loginRes = await clientB.PostAsJsonAsync("/api/users/login",
            new { Username = "histforeign-b", Password = "Pass123!" });
        var login = await loginRes.Content.ReadFromJsonAsync<TokenBody>(CaseInsensitive);
        clientB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.Token);

        var res = await clientB.PostAsJsonAsync("/api/chat/stream",
            new { Message = "hijack attempt", SessionId = sessionId });
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);

        // The owner's transcript is untouched: still exactly the two turns from turn 1.
        var detail = await _client.GetFromJsonAsync<SessionDetail>(
            $"/api/chat/sessions/{sessionId}/messages", CaseInsensitive);
        Assert.Equal(2, detail!.Messages.Length);
    }

    private record TokenBody(string Token);
    private record ReplyBody(string Reply, Guid SessionId);
    private record ChatSessionView(Guid Id, string Title, DateTime CreatedUtc, DateTime UpdatedUtc);
    private record SessionDetail(ChatSessionView Session, MessageView[] Messages);
    private record MessageView(long Id, string Role, string Content, DateTime CreatedUtc);
    private record ChatPayload(string Model, ChatMessageDto[] Messages);
    private record ChatMessageDto(string Role, string Content);
}
