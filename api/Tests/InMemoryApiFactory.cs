using System;
using System.Linq;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Boots the real UserService API against an in-memory DbContext, so tests do not require
/// a database server.
///
/// Entity Framework 11 refuses to build a service provider that carries two database
/// providers, and it detects them by reading the options instance rather than the DI
/// descriptors: UseSqlServer attaches a SqlServerOptionsExtension to DbContextOptions, which
/// survives any amount of descriptor removal. The only reliable swap is therefore to replace
/// the DbContextOptions factory itself so the context is built from options that carry just
/// the InMemory extension.
/// </summary>
public abstract class InMemoryApiFactory : WebApplicationFactory<Program>
{
    // Stable for the factory's lifetime: a name generated inside the options lambda would
    // re-run per DI scope and hand each scope its own empty database, making users created
    // over HTTP invisible to login and to other scopes.
    private readonly string _dbName;

    protected InMemoryApiFactory(string dbNamePrefix)
    {
        _dbName = dbNamePrefix + "-" + Guid.NewGuid();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        // A service key must exist for the MCP tests to exercise the happy path. Without it
        // the scheme reports "not configured" and every request stays anonymous, which would
        // make a passing 401 test prove nothing.
        builder.UseSetting("ServiceKey:Key", TestServiceKey.Value);

        builder.ConfigureTestServices(services =>
        {
            // Drop everything the SQL Server wiring contributed, including the options
            // descriptors that AddDbContext registered.
            var doomed = services
                .Where(d =>
                    d.ServiceType == typeof(DbContextOptions<ApplicationDbContext>) ||
                    d.ServiceType == typeof(DbContextOptions) ||
                    d.ServiceType == typeof(ApplicationDbContext))
                .ToList();
            foreach (var descriptor in doomed) services.Remove(descriptor);

            // Re-register the options from scratch so no SqlServerOptionsExtension is present.
            services.AddSingleton(sp =>
            {
                var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                    .UseInMemoryDatabase(_dbName)
                    .Options;
                return options;
            });
            services.AddScoped<ApplicationDbContext>();

            ConfigureTestOverrides(services);
        });
    }

    /// <summary>Hook for factories that also replace the outgoing Hermes HttpClient.</summary>
    protected virtual void ConfigureTestOverrides(IServiceCollection services) { }
}
