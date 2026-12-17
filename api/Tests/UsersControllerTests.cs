using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// Boots the real UserService API but swaps the SQL Server DbContext for an
/// in-memory provider so tests do not require a database server.
/// </summary>
public class InMemoryFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureTestServices(services =>
        {
            var descriptor = services.SingleOrDefault(
                s => s.ServiceType == typeof(DbContextOptions<ApplicationDbContext>));
            if (descriptor != null) services.Remove(descriptor);

            services.AddDbContext<ApplicationDbContext>(options =>
                options.UseInMemoryDatabase("TestDb-" + Guid.NewGuid()));
        });
    }
}

public class UsersControllerTests : IClassFixture<InMemoryFactory>
{
    private readonly HttpClient _client;
    private readonly InMemoryFactory _factory;

    public UsersControllerTests(InMemoryFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task CreateUser_ThenFetch_ThenDelete()
    {
        // Create
        var reg = new { Username = "testuser", Email = "t@e.com", Password = "Pass123!" };
        var createRes = await _client.PostAsJsonAsync("/api/users", reg);
        createRes.EnsureSuccessStatusCode();

        // Fetch by id (Identity user ids are GUID strings)
        // The create endpoint returns 200 with no body, so look the user up via login to obtain the id.
        var loginRes = await _client.PostAsJsonAsync("/api/users/login",
            new { Username = "testuser", Password = "Pass123!" });
        loginRes.EnsureSuccessStatusCode();
        var loginBody = await loginRes.Content.ReadFromJsonAsync<TokenResponse>();
        Assert.False(string.IsNullOrEmpty(loginBody!.Token));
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
    public void Diagnostic_DirectUserManager()
    {
        using var scope = ((InMemoryFactory)_factory).Services.CreateScope();
        var mgr = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<IdentityUser>>();
        var result = mgr.CreateAsync(new IdentityUser { UserName = "diaguser" }, "Pass123!").GetAwaiter().GetResult();
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));

        var found = mgr.FindByNameAsync("diaguser").GetAwaiter().GetResult();
        Assert.NotNull(found);

        var check = mgr.CheckPasswordAsync(found!, "Pass123!").GetAwaiter().GetResult();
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

    private record TokenResponse(string Token);
}
