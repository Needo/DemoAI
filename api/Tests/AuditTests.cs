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
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// Covers the audit trail end-to-end: that actions are recorded, and that the search
/// endpoint filters them by date, entity, actor and text. Uses the real API with an
/// in-memory store, so it exercises the controllers' wiring rather than AuditService alone.
/// Hermes is stubbed via HermesStubFactory so chat turns can be audited without a live agent.
/// </summary>
public class AuditTests : IClassFixture<HermesStubFactory>
{
    private static readonly JsonSerializerOptions CaseInsensitive = new() { PropertyNameCaseInsensitive = true };

    private readonly HttpClient _client;
    private readonly HermesStubFactory _factory;

    public AuditTests(HermesStubFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private record AuditSearchResponse(int Count, bool Truncated, AuditEntryDto[] Entries);
    private record AuditEntryDto(long Id, DateTime TimestampUtc, string Category, string Action,
        string? ActorUserId, string? ActorName, string? TargetId, string? Details,
        string? CorrelationId, string? IpAddress);

    private async Task<AuditSearchResponse> SearchAsync(string query)
    {
        var res = await _client.GetAsync($"/api/audit{query}");
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<AuditSearchResponse>(CaseInsensitive))!;
    }

    /// <summary>
    /// The audit endpoints are [Authorize], and every other test in this project reaches the
    /// API anonymously. A token is minted through the real login endpoint so the audit rows
    /// also carry a genuine actor rather than a hand-built claim.
    /// </summary>
    private async Task AuthenticateAsync(string username)
    {
        await _client.PostAsJsonAsync("/api/users",
            new { Username = username, Email = $"{username}@e.com", Password = "Pass123!" });
        var loginRes = await _client.PostAsJsonAsync("/api/users/login",
            new { Username = username, Password = "Pass123!" });
        loginRes.EnsureSuccessStatusCode();
        var login = await loginRes.Content.ReadFromJsonAsync<TokenBody>(CaseInsensitive);
        Assert.False(string.IsNullOrEmpty(login!.Token));
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
    }

    [Fact]
    public async Task Login_RecordsAuthEntry_AndFailedLoginIsRecorded()
    {
        await _client.PostAsJsonAsync("/api/users",
            new { Username = "auditlogin", Email = "auditlogin@e.com", Password = "Pass123!" });

        var okRes = await _client.PostAsJsonAsync("/api/users/login",
            new { Username = "auditlogin", Password = "Pass123!" });
        okRes.EnsureSuccessStatusCode();

        var badRes = await _client.PostAsJsonAsync("/api/users/login",
            new { Username = "auditlogin", Password = "wrong-password" });
        Assert.Equal(HttpStatusCode.Unauthorized, badRes.StatusCode);

        // The endpoints need a token, and this one now has the good session's token.
        var okLogin = await okRes.Content.ReadFromJsonAsync<TokenBody>(CaseInsensitive);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", okLogin!.Token);

        var found = await SearchAsync("?category=auth");
        Assert.Contains(found.Entries, e => e.Action == "login" && e.ActorName == "auditlogin");
        // A failed attempt is recorded too - that is the entry an intrusion review looks for.
        Assert.Contains(found.Entries, e => e.Action == "login-failed" && e.ActorName == "auditlogin");
    }

    [Fact]
    public async Task UserUpdate_RecordsOldAndNewValues()
    {
        await AuthenticateAsync("auditedit");
        var id = await FindUserIdAsync("auditedit");

        var put = await _client.PutAsJsonAsync($"/api/users/{id}",
            new { Username = "auditedit", Email = "changed@e.com" });
        put.EnsureSuccessStatusCode();

        var found = await SearchAsync("?category=users&q=update");
        var entry = Assert.Single(found.Entries, e => e.Action == "update" && e.TargetId == id);

        // The point of the row is answering "what changed", so both sides must be present.
        Assert.Contains("auditedit@e.com", entry.Details);
        Assert.Contains("changed@e.com", entry.Details);
        Assert.NotNull(entry.ActorName);
    }

    [Fact]
    public async Task UserDelete_RecordsTargetNameBeforeItIsGone()
    {
        await AuthenticateAsync("auditdel");
        var id = await FindUserIdAsync("auditdel");

        (await _client.DeleteAsync($"/api/users/{id}")).EnsureSuccessStatusCode();

        var found = await SearchAsync("?category=users&q=delete");
        var entry = Assert.Single(found.Entries, e => e.Action == "delete" && e.TargetId == id);
        // The user row no longer exists, so the name has to live in the audit detail.
        Assert.Contains("auditdel", entry.Details);
    }

    [Fact]
    public async Task ChatTurn_RecordsSessionWithoutStoringContent()
    {
        await AuthenticateAsync("auditchat");

        var res = await _client.PostAsJsonAsync("/api/chat", new { Message = "the secret question" });
        res.EnsureSuccessStatusCode();

        var found = await SearchAsync("?category=chat");
        // The fixture is shared across tests in this class, so other chat turns are present.
        // Assert on every row rather than expecting one: any row carrying message text would
        // fail, which is the property actually under test.
        Assert.NotEmpty(found.Entries);
        var entry = found.Entries.First(e => e.Action == "send");

        // Chat content lives in the Hermes agent; the audit trail records that a turn
        // happened, never what was said. This assertion is the guard against a future
        // change quietly copying prompts into the database.
        Assert.DoesNotContain("the secret question", entry.Details ?? string.Empty);
        Assert.All(found.Entries, e => Assert.DoesNotContain("secret question", e.Details ?? string.Empty));
        Assert.Contains("chars", entry.Details);
    }

    [Fact]
    public async Task CategoryFilter_ReturnsOnlyThatEntity()
    {
        await AuthenticateAsync("auditcat");
        await _client.PostAsJsonAsync("/api/chat", new { Message = "hi" });

        var authOnly = await SearchAsync("?category=auth");
        Assert.NotEmpty(authOnly.Entries);
        Assert.All(authOnly.Entries, e => Assert.Equal("auth", e.Category));

        var chatOnly = await SearchAsync("?category=chat");
        Assert.NotEmpty(chatOnly.Entries);
        Assert.All(chatOnly.Entries, e => Assert.Equal("chat", e.Category));
    }

    [Fact]
    public async Task DateRange_EndDayIsInclusive()
    {
        await AuthenticateAsync("auditdate");

        var today = DateTime.UtcNow.ToString("yyyy-MM-dd");

        // A range covering only today must still find the login that happened a moment ago.
        var sameDay = await SearchAsync($"?from={today}&to={today}&category=auth");
        Assert.NotEmpty(sameDay.Entries);

        // A range entirely in the past must exclude it.
        var longAgo = DateTime.UtcNow.AddDays(-5).ToString("yyyy-MM-dd");
        var pastOnly = await SearchAsync($"?from={longAgo}&to={DateTime.UtcNow.AddDays(-4):yyyy-MM-dd}&category=auth");
        Assert.Empty(pastOnly.Entries);
    }

    [Fact]
    public async Task InvalidDateRange_IsRejectedWithReadableError()
    {
        await AuthenticateAsync("auditbad");

        var res = await _client.GetAsync("/api/audit?from=2026-13-40");
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Contains("yyyy-MM-dd", await res.Content.ReadAsStringAsync());

        var reversed = await _client.GetAsync("/api/audit?from=2026-12-19&to=2026-01-01");
        Assert.Equal(HttpStatusCode.BadRequest, reversed.StatusCode);
    }

    [Fact]
    public async Task CategoriesEndpoint_ListsRecordedEntities()
    {
        await AuthenticateAsync("auditcats");
        await _client.PostAsJsonAsync("/api/chat", new { Message = "hi" });

        var res = await _client.GetAsync("/api/audit/categories");
        res.EnsureSuccessStatusCode();
        var categories = await res.Content.ReadFromJsonAsync<string[]>(CaseInsensitive);

        Assert.Contains("auth", categories!);
        Assert.Contains("chat", categories!);
    }

    [Fact]
    public async Task AuditSearch_RequiresAuthentication()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        var res = await _client.GetAsync("/api/audit");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    private async Task<string?> FindUserIdAsync(string username)
    {
        using var scope = _factory.Services.CreateScope();
        var mgr = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var user = await mgr.FindByNameAsync(username);
        return user?.Id;
    }

    private record TokenBody(string Token);
}
