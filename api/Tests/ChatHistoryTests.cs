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
/// The chat-history feature with history stored by HERMES, not this database: sessions are
/// tracked only as a per-user index, turns carry X-Hermes-Session-Id so Hermes keeps the
/// conversation itself, and the message list is read back from Hermes' /api/sessions
/// endpoints through the proxy. Drives the real pipeline against the recording Hermes stub.
/// </summary>
public class ChatHistoryTests : IClassFixture<HermesStubFactory>, IDisposable
{
    private static readonly JsonSerializerOptions CaseInsensitive = new() { PropertyNameCaseInsensitive = true };

    // Two deltas plus the terminator - enough to prove the controller forwards a streamed
    // reply chunk by chunk.
    private const string StubSse =
        "data: {\"choices\":[{\"delta\":{\"content\":\"part1 \"}}]}\n\n" +
        "data: {\"choices\":[{\"delta\":{\"content\":\"part2\"}}]}\n\n" +
        "data: [DONE]\n\n";

    // What Hermes' GET /api/sessions/{id}/messages is answered with. The content deliberately
    // differs from anything the test sent, proving the list comes from Hermes and not a
    // second local copy.
    private const string StubHistory =
        "{\"messages\":[" +
        "{\"role\":\"user\",\"content\":\"question kept by hermes\"}," +
        "{\"role\":\"assistant\",\"content\":\"answer kept by hermes\"}]}";

    // RecordingHandler's out-of-the-box JSON, restored on dispose.
    private const string DefaultStubJson =
        "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"stub-reply\"}}]}";

    private readonly HermesStubFactory _factory;
    private readonly HttpClient _client;

    public ChatHistoryTests(HermesStubFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    public void Dispose()
    {
        _factory.Handler.ResponseSse = null;
        _factory.Handler.ResponseJson = DefaultStubJson;
        _factory.Handler.Status = HttpStatusCode.OK;
    }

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
    public async Task Stream_WithoutSession_CreatesIndexRow_AndCarriesSessionHeader()
    {
        await AuthenticateAsync("histcreate");
        var sessionId = await StreamTurnAsync("what libraries does this demo use?", null);

        // The index row: the panel can list and title the session.
        var sessions = await _client.GetFromJsonAsync<ChatSessionView[]>("/api/chat/sessions", CaseInsensitive);
        var session = Assert.Single(sessions!);
        Assert.Equal(sessionId, session.Id);
        Assert.StartsWith("what libraries", session.Title);

        // And the Hermes contract: the chat POST carried exactly one message (the new turn)
        // plus the session header Hermes uses to load its own history.
        var chatPost = _factory.Handler.Requests.Last(r => r.Method == HttpMethod.Post);
        Assert.Equal(sessionId.ToString(), chatPost.Headers["X-Hermes-Session-Id"]);
        var payload = JsonSerializer.Deserialize<ChatPayload>(chatPost.Body, CaseInsensitive)!;
        Assert.Single(payload.Messages);
        Assert.Equal("what libraries does this demo use?", payload.Messages[0].Content);
    }

    [Fact]
    public async Task Messages_AreReadFromHermes_NotFromLocalTables()
    {
        await AuthenticateAsync("histread");
        var sessionId = await StreamTurnAsync("ask something", null);

        // Back to JSON replies: the history GET must not receive the streaming body.
        _factory.Handler.ResponseSse = null;
        _factory.Handler.ResponseJson = StubHistory;
        var detail = await _client.GetFromJsonAsync<SessionDetail>(
            $"/api/chat/sessions/{sessionId}/messages", CaseInsensitive);

        Assert.Equal(sessionId, detail!.Session.Id);
        Assert.Equal(new[] { "user", "assistant" }, detail.Messages.Select(m => m.Role));
        // Content straight from the Hermes stub, not from anything this app stored.
        Assert.Equal("question kept by hermes", detail.Messages[0].Content);
        Assert.Equal("answer kept by hermes", detail.Messages[1].Content);

        // The proxy hit Hermes' native sessions route (no /v1 prefix) for this session.
        Assert.Contains(_factory.Handler.Requests,
            r => r.Method == HttpMethod.Get && r.Uri.AbsolutePath.Contains($"/api/sessions/{sessionId}/messages"));
    }

    [Fact]
    public async Task Messages_WhenHermesCannotAnswer_Returns502()
    {
        await AuthenticateAsync("histfail");
        var sessionId = await StreamTurnAsync("ask something", null);

        // Back to JSON replies: the history GET must not receive the streaming body.
        _factory.Handler.ResponseSse = null;
        _factory.Handler.ResponseJson = StubHistory;
        _factory.Handler.Status = HttpStatusCode.NotFound; // e.g. older Hermes without the endpoint
        var res = await _client.GetAsync($"/api/chat/sessions/{sessionId}/messages");
        Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode);
    }

    [Fact]
    public async Task Send_NonStream_ReturnsSessionId_AndIndexRowAppears()
    {
        await AuthenticateAsync("histsend");
        var res = await _client.PostAsJsonAsync("/api/chat", new { Message = "plain send" });
        res.EnsureSuccessStatusCode();
        var reply = await res.Content.ReadFromJsonAsync<ReplyBody>(CaseInsensitive);
        Assert.Equal("stub-reply", reply!.Reply);
        Assert.NotEqual(Guid.Empty, reply.SessionId);

        var sessions = await _client.GetFromJsonAsync<ChatSessionView[]>("/api/chat/sessions", CaseInsensitive);
        Assert.Contains(sessions!, s => s.Id == reply.SessionId && s.Title == "plain send");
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

        // Ownership was checked BEFORE Hermes was consulted, so a foreign request never
        // leaks the session id to the Hermes side.
        Assert.DoesNotContain(_factory.Handler.Requests,
            r => (r.Method == HttpMethod.Get || r.Method == HttpMethod.Delete) && r.Uri.AbsolutePath.Contains(sessionId.ToString()));
    }

    [Fact]
    public async Task DeleteSession_DeletesInHermesAndInTheIndex()
    {
        await AuthenticateAsync("histdel");
        var sessionId = await StreamTurnAsync("to be removed", null);

        (await _client.DeleteAsync($"/api/chat/sessions/{sessionId}")).EnsureSuccessStatusCode();

        // The Hermes session itself went too - otherwise its history would linger orphaned.
        Assert.Contains(_factory.Handler.Requests,
            r => r.Method == HttpMethod.Delete && r.Uri.AbsolutePath.Contains($"/api/sessions/{sessionId}"));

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

        // The attempt never reached Hermes: the owner's session id and transcript stay put.
        Assert.DoesNotContain(_factory.Handler.Requests, r => r.Body.Contains("hijack attempt"));
        var sessions = await _client.GetFromJsonAsync<ChatSessionView[]>("/api/chat/sessions", CaseInsensitive);
        Assert.Contains(sessions!, s => s.Id == sessionId);
    }

    private record TokenBody(string Token);
    private record ReplyBody(string Reply, Guid SessionId);
    private record ChatSessionView(Guid Id, string Title, DateTime CreatedUtc, DateTime UpdatedUtc);
    private record SessionDetail(ChatSessionView Session, MessageView[] Messages);
    private record MessageView(string Role, string Content);
    private record ChatPayload(string Model, ChatMessageDto[] Messages);
    private record ChatMessageDto(string Role, string Content);
}
