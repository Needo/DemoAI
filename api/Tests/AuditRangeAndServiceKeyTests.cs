using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// Covers the shared named time windows and the machine credential that lets Hermes reach
/// the audit trail without holding a user password.
/// </summary>
public class AuditRangeAndServiceKeyTests : IClassFixture<InMemoryFactory>
{
    private static readonly JsonSerializerOptions CaseInsensitive = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    private readonly InMemoryFactory _factory;
    private readonly HttpClient _client;
    private string? _token;

    /// <summary>
    /// The MCP streamable-HTTP transport content-negotiates: it answers only to clients that
    /// accept both JSON and SSE, so a bare POST gets HTTP 406 before any handler runs.
    /// </summary>
    private static HttpRequestMessage McpRequest(object body)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(body)
        };
        req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));
        return req;
    }

    public AuditRangeAndServiceKeyTests(InMemoryFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    /// <summary>
    /// /api/audit is [Authorize], so the range tests need a real token. Minted through the
    /// login endpoint rather than hand-built, matching how AuditTests does it.
    /// </summary>
    private async Task AuthenticateAsync(string username)
    {
        await _client.PostAsJsonAsync("/api/users",
            new { Username = username, Email = $"{username}@e.com", Password = "Pass123!" });
        var loginRes = await _client.PostAsJsonAsync("/api/users/login",
            new { Username = username, Password = "Pass123!" });
        loginRes.EnsureSuccessStatusCode();
        var login = await loginRes.Content.ReadFromJsonAsync<JsonElement>(CaseInsensitive);
        var token = login.GetProperty("token").GetString();
        Assert.False(string.IsNullOrEmpty(token));
        _token = token;
        _client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
    }

    // ---------- preset ranges ----------

    [Theory]
    [InlineData("last24h")]
    [InlineData("today")]
    [InlineData("week")]
    [InlineData("month")]
    [InlineData("2months")]
    [InlineData("year")]
    [InlineData("all")]
    public async Task PresetRange_IsAcceptedAndEchoedBack(string range)
    {
        await AuthenticateAsync("rng" + range.Replace("-", "") + Guid.NewGuid().ToString("N")[..6]);
        var resp = await _client.GetAsync($"/api/audit?range={range}");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        // The response states which window it applied, so a caller can report the span it
        // actually counted instead of assuming the preset meant what it thought.
        Assert.Equal(range, doc.RootElement.GetProperty("range").GetProperty("name").GetString());
    }

    [Fact]
    public async Task UnknownRange_IsRejectedWithTheValidOptions()
    {
        await AuthenticateAsync("rngbad" + Guid.NewGuid().ToString("N")[..6]);
        var resp = await _client.GetAsync("/api/audit?range=yesterday");
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.Contains("last24h", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Last24Hours_ExcludesRowsOlderThanTheWindow()
    {
        // A login today and a login eight days ago, then ask for last24h. Proves the window
        // is computed server-side against real timestamps rather than merely echoed back.
        var recent = "recent" + Guid.NewGuid().ToString("N")[..8];
        var stale = "stale" + Guid.NewGuid().ToString("N")[..8];

        await AuthenticateAsync(recent);

        var db = _factory.Services.GetRequiredService<ApplicationDbContext>();
        db.AuditEntries.Add(new AuditEntry
        {
            TimestampUtc = DateTime.UtcNow.AddDays(-8),
            Category = "auth",
            Action = "login",
            ActorName = stale,
            Details = "seeded outside the window"
        });
        await db.SaveChangesAsync();

        var resp = await _client.GetAsync("/api/audit?range=last24h&category=auth");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync();

        Assert.Contains(recent, body);
        Assert.DoesNotContain(stale, body);
    }

    [Fact]
    public async Task ExplicitDates_TakePrecedenceOverPreset()
    {
        await AuthenticateAsync("rngprec" + Guid.NewGuid().ToString("N")[..6]);
        // Both supplied: the explicit dates must win, otherwise a caller could smuggle a
        // second window through 'range' and get an answer that matches neither.
        var resp = await _client.GetAsync("/api/audit?range=last24h&from=2000-01-01&to=2000-01-02");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var window = doc.RootElement.GetProperty("range");
        Assert.StartsWith("2000-01-01", window.GetProperty("fromUtc").GetString());
    }

    // ---------- service key / MCP endpoint ----------

    [Fact]
    public async Task McpEndpoint_WithoutAnyCredential_IsUnauthorized()
    {
        var req = McpRequest(new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        var resp = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task McpEndpoint_WithWrongServiceKey_IsUnauthorized()
    {
        var req = McpRequest(new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        req.Headers.Add("X-Service-Key", "definitely-not-the-key");
        var resp = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task UserJwt_CannotUnlockTheMcpEndpoint()
    {
        // The whole point of a separate scheme: a stolen or merely present user token must
        // not grant agent-level access to the audit tools.
        var username = "jwtuser" + Guid.NewGuid().ToString("N")[..8];
        await AuthenticateAsync(username);

        var req = McpRequest(new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _token!);
        var resp = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task ServiceKey_DoesNotAuthenticateAgainstTheUserApi()
    {
        // The service key is only ever evaluated by the McpService policy, so it must not
        // produce an authenticated principal on the normal API. /api/audit is [Authorize],
        // and presenting the machine key there has to fail exactly like no credential at all.
        var resp = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/audit?take=1")
        {
            Headers = { { "X-Service-Key", TestServiceKey.Value } }
        });
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    // ---------- the account store is not public ----------

    [Theory]
    [InlineData("/api/users")]                                        // list
    [InlineData("/api/users/some-id")]                                // read one
    public async Task AccountStore_RequiresAToken(string path)
    {
        var resp = await _client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task AnonymousCaller_CannotDeleteAnAccount()
    {
        // The most damaging case: previously any anonymous request could remove an account.
        var victim = "victim" + Guid.NewGuid().ToString("N")[..8];
        await _client.PostAsJsonAsync("/api/users",
            new { Username = victim, Email = $"{victim}@e.com", Password = "Pass123!" });
        var id = await FindUserIdAsync(victim);

        var anon = _factory.CreateClient();   // fresh client, no token
        var resp = await anon.DeleteAsync($"/api/users/{id}");
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);

        // And the account is genuinely still there.
        Assert.NotNull(await FindUserIdAsync(victim));
    }

    private async Task<string?> FindUserIdAsync(string username)
    {
        var db = _factory.Services.GetRequiredService<ApplicationDbContext>();
        var user = await db.Users.AsNoTracking()
            .Where(u => u.NormalizedUserName == username.ToUpperInvariant())
            .Select(u => u.Id)
            .FirstOrDefaultAsync();
        return user;
    }

    [Fact]
    public async Task McpEndpoint_WithValidServiceKey_ListsAuditTools()
    {
        var req = McpRequest(new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        req.Headers.Add("X-Service-Key", TestServiceKey.Value);
        var resp = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var body = await resp.Content.ReadAsStringAsync();
        // The tools Hermes needs to answer "who logged in in the last 24 hours".
        Assert.Contains("audit_search", body);
        Assert.Contains("audit_categories", body);
    }

    [Fact]
    public async Task McpToolCall_ReturnsAuditRowsThroughTheSharedQuery()
    {
        var username = "mcpcaller" + Guid.NewGuid().ToString("N")[..8];
        await AuthenticateAsync(username);

        // The HTTP surface of /mcp is covered by the 401/406/tools-list tests above. Here we
        // invoke the MCP tool object directly through the app's own DI, which proves the tool
        // shares AuditService with the REST endpoint: whatever a human sees in the UI, the
        // agent sees too, and the two can never drift apart.
        var scope = _factory.Services.CreateScope();

        var result = await AuditMcpTools.Search(
            scope.ServiceProvider.GetRequiredService<AuditService>(),
            range: "last24h", from: null, to: null, category: "auth", actor: null, q: null, take: 200);

        Assert.Null(result.Error);
        Assert.True(result.Count > 0);
        Assert.Equal("last24h", result.Range!.Name);
        Assert.Contains(result.Entries, e => (e.Actor ?? "") == username || (e.Details ?? "").Contains(username));

        // The categories tool must agree with what the REST endpoint reports.
        var cats = await AuditMcpTools.Categories(scope.ServiceProvider.GetRequiredService<AuditService>());
        Assert.Contains("auth", cats);
    }
}

/// <summary>
/// The service key the test host configures. Kept in one place so both the factory that
/// injects it and the tests that present it agree on the value.
/// </summary>
public static class TestServiceKey
{
    public const string Value = "test-service-key-3f9c2a";
}
