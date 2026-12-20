using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// Boots the real UserService API with the shared in-memory DbContext setup.
/// </summary>
public class InMemoryFactory : InMemoryApiFactory
{
    public InMemoryFactory() : base("TestDb") { }
}

public class UsersControllerTests : IClassFixture<InMemoryFactory>
{
    private static readonly JsonSerializerOptions CaseInsensitive = new() { PropertyNameCaseInsensitive = true };

    private readonly HttpClient _client;
    private readonly InMemoryFactory _factory;

    public UsersControllerTests(InMemoryFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task CreateUser_ThenFetch_ThenEdit_ThenDelete()
    {
        // Create
        var createRes = await _client.PostAsJsonAsync("/api/users",
            new { Username = "cruduser", Email = "crud@e.com", Password = "Pass123!" });
        Assert.True(createRes.IsSuccessStatusCode, $"create failed: {createRes.StatusCode}");

        // Resolve the id from the same in-memory store the API uses
        var userId = await FindUserIdAsync("cruduser");
        Assert.False(string.IsNullOrEmpty(userId));

        // Read/Update/Delete are [Authorize]: authenticate first, which is what the Users
        // page does through the interceptor. Create stays anonymous by design - it is how an
        // account comes into existence.
        var authRes = await _client.PostAsJsonAsync("/api/users/login",
            new { Username = "cruduser", Password = "Pass123!" });
        Assert.True(authRes.IsSuccessStatusCode, $"login failed: {authRes.StatusCode}");
        var authBody = await authRes.Content.ReadFromJsonAsync<JsonElement>(CaseInsensitive);
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", authBody.GetProperty("token").GetString());

        // Read
        var getRes = await _client.GetAsync($"/api/users/{userId}");
        getRes.EnsureSuccessStatusCode();
        var fetched = await getRes.Content.ReadFromJsonAsync<UserView>(CaseInsensitive);
        Assert.Equal("cruduser", fetched!.UserName);
        Assert.Equal("crud@e.com", fetched.Email);

        // Update
        var putRes = await _client.PutAsJsonAsync($"/api/users/{userId}",
            new { Username = "cruduser-renamed", Email = "renamed@e.com" });
        Assert.True(putRes.IsSuccessStatusCode, $"edit failed: {putRes.StatusCode}");

        // The renamed user can log in with the same password
        var loginRes = await _client.PostAsJsonAsync("/api/users/login",
            new { Username = "cruduser-renamed", Password = "Pass123!" });
        Assert.True(loginRes.IsSuccessStatusCode, $"login after edit failed: {loginRes.StatusCode}");

        // Delete
        var delRes = await _client.DeleteAsync($"/api/users/{userId}");
        Assert.True(delRes.IsSuccessStatusCode, $"delete failed: {delRes.StatusCode}");

        // Gone
        var missingRes = await _client.GetAsync($"/api/users/{userId}");
        Assert.Equal(HttpStatusCode.NotFound, missingRes.StatusCode);
    }

    [Fact]
    public async Task Login_WithBadPassword_ReturnsUnauthorized()
    {
        var reg = new { Username = "otheruser", Email = "o@e.com", Password = "Pass123!" };
        await _client.PostAsJsonAsync("/api/users", reg);

        var loginRes = await _client.PostAsJsonAsync("/api/users/login",
            new { Username = "otheruser", Password = "wrong-password" });
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, loginRes.StatusCode);
    }

    [Fact]
    public async Task Diagnostic_DirectUserManager()
    {
        using var scope = ((InMemoryFactory)_factory).Services.CreateScope();
        var mgr = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<IdentityUser>>();
        var result = await mgr.CreateAsync(new IdentityUser { UserName = "diaguser" }, "Pass123!");
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));

        var found = await mgr.FindByNameAsync("diaguser");
        Assert.NotNull(found);

        var check = await mgr.CheckPasswordAsync(found!, "Pass123!");
        Assert.True(check);
    }

    [Fact]
    public async Task Diagnostic_HttpRoundTrip()
    {
        var reg = new { Username = "httpuser", Email = "h@e.com", Password = "Pass123!" };
        var createRes = await _client.PostAsJsonAsync("/api/users", reg);
        Assert.True(createRes.IsSuccessStatusCode, $"create failed: {createRes.StatusCode}");

        // The user created via HTTP must be visible in the same store.
        using var scope = _factory.Services.CreateScope();
        var mgr = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var found = await mgr.FindByNameAsync("httpuser");
        Assert.NotNull(found);

        // And the HTTP login endpoint must accept it.
        var loginRes = await _client.PostAsJsonAsync("/api/users/login",
            new { Username = "httpuser", Password = "Pass123!" });
        Assert.True(loginRes.IsSuccessStatusCode, $"login failed: {loginRes.StatusCode}");
    }

    [Fact]
    public async Task List_WithoutToken_ReturnsUnauthorized()
    {
        // The account store is not public: an unauthenticated caller must not be able to
        // enumerate usernames and ids, which is the first step of a targeted attack.
        var res = await _client.GetAsync("/api/users");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task List_ReturnsCreatedUsers()
    {
        await _client.PostAsJsonAsync("/api/users",
            new { Username = "listuser1", Email = "l1@e.com", Password = "Pass123!" });
        await _client.PostAsJsonAsync("/api/users",
            new { Username = "listuser2", Email = "l2@e.com", Password = "Pass123!" });

        var loginRes = await _client.PostAsJsonAsync("/api/users/login",
            new { Username = "listuser1", Password = "Pass123!" });
        loginRes.EnsureSuccessStatusCode();
        var login = await loginRes.Content.ReadFromJsonAsync<JsonElement>(CaseInsensitive);
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", login.GetProperty("token").GetString());

        var res = await _client.GetAsync("/api/users");
        res.EnsureSuccessStatusCode();
        var users = await res.Content.ReadFromJsonAsync<System.Collections.Generic.List<UserView>>(CaseInsensitive);
        Assert.NotNull(users);
        Assert.Contains(users!, u => u.UserName == "listuser1");
        Assert.Contains(users!, u => u.UserName == "listuser2");
    }

    [Fact]
    public async Task Chat_WithoutToken_ReturnsUnauthorized()
    {
        var res = await _client.PostAsJsonAsync("/api/chat", new { Message = "hello" });
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Schedules_WithoutToken_ReturnsUnauthorized()
    {
        var res = await _client.PostAsJsonAsync("/api/schedules",
            new { Name = "daily", CronExpression = "0 9 * * *", ActionUrl = "https://example.com/hook" });
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    private async Task<string?> FindUserIdAsync(string username)
    {
        using var scope = _factory.Services.CreateScope();
        var mgr = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var user = await mgr.FindByNameAsync(username);
        return user?.Id;
    }

    private record TokenResponse(string Token);
    private record UserView(string Id, string UserName, string Email);
}

/// <summary>
/// Boots the API with the Hermes typed client pointed at a recording stub, so the
/// chat/schedule proxy pipeline (auth, routing, HermesClient) can be exercised
/// end-to-end without a real Hermes service.
/// </summary>
public class HermesStubFactory : InMemoryApiFactory
{
    public RecordingHandler Handler { get; } = new();

    public HermesStubFactory() : base("HermesTestDb") { }

    protected override void ConfigureTestOverrides(IServiceCollection services)
    {
        // Replace the typed client's outgoing handler with our recording stub.
        services.AddHttpClient<HermesClient>()
                .ConfigurePrimaryHttpMessageHandler(() => Handler);
    }
}

public class ChatProxyTests : IClassFixture<HermesStubFactory>
{
    private static readonly JsonSerializerOptions CaseInsensitive = new() { PropertyNameCaseInsensitive = true };

    private readonly HttpClient _client;
    private readonly HermesStubFactory _factory;

    public ChatProxyTests(HermesStubFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task Chat_WithToken_ForwardsToHermes_AndReturnsReply()
    {
        // Register + log in to obtain a JWT.
        await _client.PostAsJsonAsync("/api/users",
            new { Username = "chatusser", Email = "chat@e.com", Password = "Pass123!" });
        var loginRes = await _client.PostAsJsonAsync("/api/users/login",
            new { Username = "chatusser", Password = "Pass123!" });
        loginRes.EnsureSuccessStatusCode();
        var login = await loginRes.Content.ReadFromJsonAsync<TokenBody>(CaseInsensitive);
        Assert.False(string.IsNullOrEmpty(login!.Token));

        _factory.Handler.Requests.Clear();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);

        var res = await _client.PostAsJsonAsync("/api/chat", new { Message = "hello hermes" });
        res.EnsureSuccessStatusCode();
        var reply = await res.Content.ReadFromJsonAsync<ReplyBody>(CaseInsensitive);
        Assert.Equal("stub-reply", reply!.Reply);

        // The stub must have received exactly one POST to the Hermes chat-completions endpoint.
        var req = Assert.Single(_factory.Handler.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("https://mock.hermees.ai/v1/chat/completions", req.Uri.ToString());

        var payload = JsonSerializer.Deserialize<ChatPayload>(req.Body, CaseInsensitive);
        Assert.Equal("user", payload!.Messages[0].Role);
        Assert.Equal("hello hermes", payload.Messages[0].Content);
    }

    [Fact]
    public async Task Schedule_WithToken_ForwardsToHermes()
    {
        await _client.PostAsJsonAsync("/api/users",
            new { Username = "scheduser", Email = "sched@e.com", Password = "Pass123!" });
        var loginRes = await _client.PostAsJsonAsync("/api/users/login",
            new { Username = "scheduser", Password = "Pass123!" });
        loginRes.EnsureSuccessStatusCode();
        var login = await loginRes.Content.ReadFromJsonAsync<TokenBody>(CaseInsensitive);

        _factory.Handler.Requests.Clear();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.Token);

        var res = await _client.PostAsJsonAsync("/api/schedules",
            new { Name = "daily", CronExpression = "0 9 * * *", ActionUrl = "https://example.com/hook" });
        res.EnsureSuccessStatusCode();

        var req = Assert.Single(_factory.Handler.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("https://mock.hermees.ai/v1/schedules", req.Uri.ToString());

        var payload = JsonSerializer.Deserialize<SchedulePayload>(req.Body, CaseInsensitive);
        Assert.Equal("daily", payload!.Dto.Name);
        Assert.Equal("0 9 * * *", payload.Dto.CronExpression);
        Assert.Equal("https://example.com/hook", payload.Dto.ActionUrl);
        Assert.False(string.IsNullOrEmpty(payload.UserId));
    }

    private record TokenBody(string Token);
    private record ReplyBody(string Reply);
    // The proxy sends an OpenAI-compatible completion request: message text lives inside
    // messages[], not in a flat Message field, and the user id is carried by the bearer
    // token rather than the body.
    private record ChatPayload(string Model, ChatMessage[] Messages);
    private record ChatMessage(string Role, string Content);
    private record SchedulePayload(ScheduleDto Dto, string UserId);
}

/// <summary>
/// Unit tests for HermesClient itself, with a stubbed transport.
/// </summary>
public class HermesClientTests
{
    private static IConfiguration Config(string endpoint, string? chatPath = null) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?>
            {
                ["Hermes:Endpoint"] = endpoint,
                ["Hermes:ChatPath"] = chatPath
            })
            .Build();

    private static string OpenAiReply(string content) =>
        JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { role = "assistant", content } } }
        });

    [Fact]
    public async Task SendChatAsync_PostsToChatCompletions_AndReturnsReply()
    {
        var handler = new RecordingHandler { ResponseJson = OpenAiReply("hello-from-hermes") };
        var client = new HermesClient(new HttpClient(handler), Config("https://hermes.test/v1"));

        var reply = await client.SendChatAsync("hi there", "user-42");

        Assert.Equal("hello-from-hermes", reply);
        var req = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("https://hermes.test/v1/chat/completions", req.Uri.ToString());

        var payload = JsonSerializer.Deserialize<ChatPayload>(req.Body,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.Equal("user", payload!.Messages[0].Role);
        Assert.Equal("hi there", payload.Messages[0].Content);
    }

    [Fact]
    public async Task SendChatAsync_HonoursConfigurableChatPath()
    {
        var handler = new RecordingHandler { ResponseJson = OpenAiReply("ok") };
        var client = new HermesClient(new HttpClient(handler), Config("https://hermes.test/v1", chatPath: "/chat"));

        await client.SendChatAsync("hi", "user-1");

        var req = Assert.Single(handler.Requests);
        Assert.Equal("https://hermes.test/v1/chat", req.Uri.ToString());
    }

    [Fact]
    public async Task SendChatAsync_ThrowsOnNonSuccessStatus()
    {
        var handler = new RecordingHandler { Status = System.Net.HttpStatusCode.InternalServerError };
        var client = new HermesClient(new HttpClient(handler), Config("https://hermes.test/v1"));

        await Assert.ThrowsAsync<HttpRequestException>(() => client.SendChatAsync("hi", "user-1"));
    }

    [Fact]
    public async Task SendChatAsync_ThrowsOnUnrecognisedShape()
    {
        var handler = new RecordingHandler { ResponseJson = "{\"something\":\"else\"}" };
        var client = new HermesClient(new HttpClient(handler), Config("https://hermes.test/v1"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SendChatAsync("hi", "user-1"));
    }

    [Theory]
    [InlineData("{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"hi\"}}]}", "hi")]
    [InlineData("\"bare-string\"", "bare-string")]
    [InlineData("{\"choices\":[{\"text\":\"from-text\"}]}", "from-text")]
    [InlineData("{\"content\":\"flat-content\"}", "flat-content")]
    public void ExtractAssistantContent_HandlesKnownShapes(string json, string expected)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(expected, HermesClient.ExtractAssistantContent(doc.RootElement));
    }

    [Fact]
    public async Task CreateScheduleAsync_PostsToEndpointSchedules()
    {
        var handler = new RecordingHandler();
        var client = new HermesClient(new HttpClient(handler), Config("https://hermes.test/v1"));

        await client.CreateScheduleAsync(new ScheduleDto("daily", "0 9 * * *", "https://example.com/hook"), "user-7");

        var req = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("https://hermes.test/v1/schedules", req.Uri.ToString());

        var payload = JsonSerializer.Deserialize<SchedulePayload>(req.Body,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.Equal("daily", payload!.Dto.Name);
        Assert.Equal("0 9 * * *", payload.Dto.CronExpression);
        Assert.Equal("https://example.com/hook", payload.Dto.ActionUrl);
        Assert.Equal("user-7", payload.UserId);
    }

    [Fact]
    public async Task RefreshTokenStore_RoundTripsAndOverwrites()
    {
        var userId = "rt-user-" + Guid.NewGuid();
        Assert.False(HermesClient.ValidateRefreshToken(userId, "token-a"));

        var client = new HermesClient(new HttpClient(), Config("https://hermes.test/v1"));
        await client.StoreRefreshToken(userId, "token-a");
        Assert.True(HermesClient.ValidateRefreshToken(userId, "token-a"));
        Assert.False(HermesClient.ValidateRefreshToken(userId, "token-b"));

        await client.StoreRefreshToken(userId, "token-c");
        Assert.True(HermesClient.ValidateRefreshToken(userId, "token-c"));
        Assert.False(HermesClient.ValidateRefreshToken(userId, "token-a"));
    }

    // ---- session continuity: the conversation lives on the Hermes side -------------------

    [Fact]
    public async Task SendChatAsync_WithSessionId_SendsHeader_AndOnlyTheCurrentMessage()
    {
        var handler = new RecordingHandler { ResponseJson = OpenAiReply("ok") };
        var client = new HermesClient(new HttpClient(handler), Config("https://hermes.test/v1"));

        await client.SendChatAsync("second question", "user-42", "2026-12-20-session-1");

        var req = Assert.Single(handler.Requests);
        Assert.Equal("2026-12-20-session-1", req.Headers["X-Hermes-Session-Id"]);
        var payload = JsonSerializer.Deserialize<ChatPayload>(req.Body,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        // Hermes loads the stored history itself - the request only carries the new turn.
        Assert.Single(payload!.Messages);
        Assert.Equal("second question", payload.Messages[0].Content);
    }

    [Fact]
    public async Task SendChatAsync_WithoutSessionId_SendsNoSessionHeader()
    {
        var handler = new RecordingHandler { ResponseJson = OpenAiReply("ok") };
        var client = new HermesClient(new HttpClient(handler), Config("https://hermes.test/v1"));

        await client.SendChatAsync("one-off", "user-42");

        var req = Assert.Single(handler.Requests);
        Assert.False(req.Headers.ContainsKey("X-Hermes-Session-Id"));
    }

    [Fact]
    public async Task GetSessionMessagesAsync_UsesApiSessionsPathUnderServerRoot()
    {
        // /api/sessions is a native Hermes route, not under the /v1 OpenAI prefix.
        var handler = new RecordingHandler
        {
            ResponseJson = "{\"messages\":[" +
                "{\"role\":\"user\",\"content\":\"first question\"}," +
                "{\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":\"part1 part2\"}]}" +
                "]}"
        };
        var client = new HermesClient(new HttpClient(handler), Config("https://hermes.test/v1"));

        var turns = await client.GetSessionMessagesAsync("sess-9");

        var req = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("https://hermes.test/api/sessions/sess-9/messages", req.Uri.ToString());
        Assert.Equal(new[] { "user", "assistant" }, turns.Select(t => t.Role));
        Assert.Equal(new[] { "first question", "part1 part2" }, turns.Select(t => t.Content));
    }

    [Fact]
    public async Task GetSessionMessagesAsync_ThrowsOnNonSuccessStatus()
    {
        var handler = new RecordingHandler { Status = System.Net.HttpStatusCode.NotFound };
        var client = new HermesClient(new HttpClient(handler), Config("https://hermes.test/v1"));

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetSessionMessagesAsync("missing"));
    }

    [Fact]
    public async Task DeleteHermesSessionAsync_UsesDeleteVerb_AndToleratesNotFound()
    {
        var handler = new RecordingHandler { Status = System.Net.HttpStatusCode.NotFound };
        var client = new HermesClient(new HttpClient(handler), Config("https://hermes.test/v1"));

        await client.DeleteHermesSessionAsync("gone-already");

        var req = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Delete, req.Method);
        Assert.Equal("https://hermes.test/api/sessions/gone-already", req.Uri.ToString());
    }

    [Theory]
    [InlineData("[{\"role\":\"user\",\"content\":\"q\"}]", 1)]                          // bare array
    [InlineData("{\"messages\":[{\"role\":\"user\",\"content\":\"q\"}]}", 1)]           // messages wrapper
    [InlineData("{\"history\":[{\"role\":\"user\",\"content\":\"q\"}]}", 1)]            // history wrapper
    [InlineData("{\"messages\":[{\"role\":\"system\",\"content\":\"sys\"},{\"role\":\"tool\",\"content\":\"out\"},{\"role\":\"user\",\"content\":\"q\"}]}", 1)] // system/tool filtered
    [InlineData("{\"messages\":[{\"role\":\"assistant\"}]}", 0)]                        // contentless turn skipped
    public void ExtractSessionMessages_HandlesKnownShapes(string json, int expectedTurns)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(expectedTurns, HermesClient.ExtractSessionMessages(doc.RootElement).Count);
    }

    private record ChatPayload(string Model, ChatMessage[] Messages);
    private record ChatMessage(string Role, string Content);
    private record SchedulePayload(ScheduleDto Dto, string UserId);
}

/// <summary>
/// HttpMessageHandler stub that records every request and replies with canned JSON.
/// </summary>
public class RecordingHandler : HttpMessageHandler
{
    public System.Collections.Generic.List<RecordedRequest> Requests { get; } = new();
    // Default body is a valid OpenAI-style completion so the proxy tests exercise the
    // real parsing path.
    public string ResponseJson { get; set; } =
        "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"stub-reply\"}}]}";
    public System.Net.HttpStatusCode Status { get; set; } = System.Net.HttpStatusCode.OK;

    // When set, the response is text/event-stream carrying this body instead of the JSON
    // reply, so the chat streaming path (SSE parsing, session announcement) can be
    // exercised end-to-end against the stub.
    public string? ResponseSse { get; set; }

    protected override async System.Threading.Tasks.Task<System.Net.Http.HttpResponseMessage> SendAsync(
        System.Net.Http.HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
    {
        var body = request.Content != null
            ? await request.Content.ReadAsStringAsync(cancellationToken)
            : string.Empty;
        // Headers are recorded too, so tests can assert the session-continuity header
        // (X-Hermes-Session-Id) that tells Hermes to carry the conversation itself.
        var headers = new System.Collections.Generic.Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase);
        foreach (var h in request.Headers) headers[h.Key] = string.Join(",", h.Value);
        Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, body, headers));

        var content = ResponseSse is null
            ? new StringContent(ResponseJson, System.Text.Encoding.UTF8, "application/json")
            : new StringContent(ResponseSse, System.Text.Encoding.UTF8, "text/event-stream");

        return new System.Net.Http.HttpResponseMessage(Status) { Content = content };
    }

    public record RecordedRequest(
        HttpMethod Method,
        Uri Uri,
        string Body,
        System.Collections.Generic.IReadOnlyDictionary<string, string> Headers);
}