using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.IdentityModel.Tokens;
using Microsoft.EntityFrameworkCore;
using System.Text;
using System.Text.Json;
using Serilog;
using Serilog.Events;

var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------------------
// Logging. One correlated stream instead of the previous three uncoordinated
// diag-*.txt files: every request gets a CorrelationId, and auth failures,
// EF queries and Hermes calls all land in the same rolling file tagged with it.
// Levels are driven from appsettings.json (Serilog:MinimumLevel) so they can be
// changed without recompiling. Console + file share the same formatter config.
// ---------------------------------------------------------------------------
Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration)
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .WriteTo.File(
        Path.Combine(builder.Environment.ContentRootPath, "logs", "demoai-.log"),
        rollingInterval: RollingInterval.Day,
        fileSizeLimitBytes: 10_000_000,
        rollOnFileSizeLimit: true,
        retainedFileCountLimit: 31,
        shared: true,                       // lets the Logs page tail while the app writes
        outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {CorrelationId} {Message:lj}{NewLine}{Exception}")
    .CreateLogger();

builder.Host.UseSerilog();

// Single source of truth for the JWT signing/validation key. Both the token issuer
// (UsersController) and the bearer handler must agree on this exact value, so it is
// resolved once here and published through IConfiguration for the controller to read.
// Precedence: JWT_KEY env var > Jwt:Key in configuration > built-in development default.
const string DefaultJwtKey = "SuperSecretKeyThatShouldBeLongEnough";
var jwtKey = Environment.GetEnvironmentVariable("JWT_KEY");
if (string.IsNullOrWhiteSpace(jwtKey)) jwtKey = builder.Configuration["Jwt:Key"];
if (string.IsNullOrWhiteSpace(jwtKey)) jwtKey = DefaultJwtKey;
builder.Configuration["Jwt:Key"] = jwtKey;

// DbContext + Identity
builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("Default")));
builder.Services.AddIdentity<IdentityUser, IdentityRole>(opts =>
{
    // Second layer behind the DTO validation: Identity has no username maximum of its own,
    // so without this an over-long name would reach SQL Server and fail as a truncation
    // error (HTTP 500) rather than being rejected with a readable message.
    opts.User.AllowedUserNameCharacters =
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._-";
})
    .AddEntityFrameworkStores<ApplicationDbContext>();

// JWT Auth
var key = Encoding.UTF8.GetBytes(jwtKey);
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(opts =>
    {
        opts.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(key),
            ValidateIssuer = false,
            ValidateAudience = false,
            ClockSkew = TimeSpan.Zero
        };
        // Replaces diag-jwt.txt. A token that fails validation is one of the most
        // common production complaints and previously produced no usable trace.
        opts.Events = new JwtBearerEvents
        {
            OnAuthenticationFailed = ctx =>
            {
                var logger = ctx.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("Auth.JwtBearer");
                var rawToken = ctx.Request.Headers.Authorization.ToString();
                logger.LogWarning(
                    "JWT validation failed: {ErrorType}: {ErrorMessage}. HasAuthHeader={HasAuthHeader}",
                    ctx.Exception?.GetType().FullName, ctx.Exception?.Message,
                    !string.IsNullOrWhiteSpace(rawToken));
                return Task.CompletedTask;
            },
            OnTokenValidated = ctx =>
            {
                var logger = ctx.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("Auth.JwtBearer");
                var principal = ctx.Principal;
                logger.LogDebug(
                    "JWT validated for user {UserId} ({UserName})",
                    principal?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
                    principal?.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value);
                return Task.CompletedTask;
            }
        };
    });

// Second scheme for machine callers (Hermes via MCP). It is not the default - the JWT
// scheme stays default so ordinary API auth is unaffected - and is only ever evaluated by
// the "McpService" policy below, which keeps a service key from unlocking user endpoints.
builder.Services.AddAuthentication()
    .AddScheme<ServiceKeyOptions, ServiceKeyAuthenticationHandler>(
        ServiceKeyAuthenticationHandler.SchemeName, _ => { });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("McpService", policy =>
    {
        policy.AuthenticationSchemes.Add(ServiceKeyAuthenticationHandler.SchemeName);
        policy.RequireAuthenticatedUser();
        policy.RequireRole("service");
    });
});

// Identity also registers a cookie handler, whose challenge would redirect unauthenticated
// API calls to a login page. This is a pure API (the Angular client lives elsewhere), so
// force challenges onto the JWT scheme to get proper 401 responses instead of redirects.
builder.Services.PostConfigure<Microsoft.AspNetCore.Authentication.AuthenticationOptions>(options =>
{
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
});

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// Hermes client configuration. Defaults live in appsettings.json and are only filled in
// here when absent, so the Settings page (hermes-settings.json) keeps priority on restart.
void DefaultConfig(string key, string value)
{
    if (string.IsNullOrWhiteSpace(builder.Configuration[key])) builder.Configuration[key] = value;
}
DefaultConfig("Hermes:Endpoint", "https://mock.hermees.ai/v1");
DefaultConfig("Hermes:ChatPath", "/chat/completions");
DefaultConfig("Hermes:SchedulePath", "/schedules");

// Overrides saved from the Settings page
var hermesFile = Path.Combine(builder.Environment.ContentRootPath, "hermes-settings.json");
if (File.Exists(hermesFile))
{
    try
    {
        var saved = JsonSerializer.Deserialize<HermesSettingsDto>(
            File.ReadAllText(hermesFile),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (!string.IsNullOrWhiteSpace(saved?.Endpoint)) builder.Configuration["Hermes:Endpoint"] = saved.Endpoint;
        if (!string.IsNullOrWhiteSpace(saved?.ApiKey)) builder.Configuration["Hermes:ApiKey"] = saved.ApiKey;

        // The MCP machine credential is read from the same gitignored file but through its own
        // record, so it survives even though the Settings page writes back only Endpoint/ApiKey.
        var secrets = JsonSerializer.Deserialize<HermesSecretsDto>(
            File.ReadAllText(hermesFile),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (!string.IsNullOrWhiteSpace(secrets?.ServiceKey)) builder.Configuration["ServiceKey:Key"] = secrets.ServiceKey;
    }
    catch (Exception ex)
    {
        // A corrupt settings file must not stop the API from starting.
        Log.Warning(ex, "Ignoring unreadable hermes-settings.json at {Path}", hermesFile);
    }
}

builder.Services.AddHttpClient<HermesClient>();

// Audit trail. IHttpContextAccessor lets AuditService stamp each row with the acting user,
// the correlation id and the caller's address without every controller having to pass them.
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<AuditService>();

// MCP server exposing the audit tools to Hermes. Stateless: each tool call is a single
// request, which suits a scheduler or agent that connects per question rather than holding
// a session open.
builder.Services.AddMcpServer()
    .WithHttpTransport(opts => opts.Stateless = true)
    .WithTools<AuditMcpTools>();

var app = builder.Build();

// Correlation id first, so every downstream log event (including Serilog's own
// request-logging middleware) carries it.
app.UseMiddleware<CorrelationIdMiddleware>();

// The Logs page polls /api/logs and holds /api/logs/stream open continuously, so its own
// traffic dominates the file and buries real activity - it is the first noise you meet when
// debugging the viewer itself. Serilog 8 exposes no message predicate on the request logger,
// so this middleware sits IN FRONT OF it (registration order decides that: whoever registers
// first wraps the others) and swaps in a logger that excludes events carrying a /api/logs
// RequestPath. Only the completion event has that property, so any other log written during
// those requests still lands; and a 500 is bumped to Error by GetLevel below, outside this
// filter's Information-only reach.
app.Use(async (context, next) =>
{
    if (!context.Request.Path.StartsWithSegments("/api/logs")) { await next(); return; }

    var quietLogger = new LoggerConfiguration()
        .MinimumLevel.Verbose()
        .WriteTo.Logger(lc => lc
            .Filter.ByExcluding(e =>
                e.Properties.TryGetValue("RequestPath", out var path)
                && path is Serilog.Events.ScalarValue { Value: string p }
                && p.StartsWith("/api/logs"))
            .WriteTo.File(
                Path.Combine(app.Environment.ContentRootPath, "logs", "demoai-.log"),
                rollingInterval: RollingInterval.Day,
                fileSizeLimitBytes: 10_000_000,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: 31,
                shared: true,
                outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {CorrelationId} {Message:lj}{NewLine}{Exception}"))
        .CreateLogger();

    var previous = Log.Logger;
    Log.Logger = quietLogger;
    try { await next(); }
    finally { Log.Logger = previous; quietLogger.Dispose(); }
});

// One line per request: method, path, status, elapsed. Replaces diag-req.txt.
app.UseSerilogRequestLogging(options =>
{
    options.MessageTemplate = "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0} ms";
    // 4xx is expected behaviour (expired token, bad login), not a server fault.
    // Keep those at Information so the log stays readable; only 5xx gets bumped.
    options.GetLevel = (httpContext, elapsed, ex) =>
        ex != null || httpContext.Response.StatusCode >= 500 ? LogEventLevel.Error : LogEventLevel.Information;
});

if (app.Environment.IsDevelopment()) app.UseDeveloperExceptionPage();

app.UseSwagger();
app.UseSwaggerUI();

// The launch profile opens https://localhost:56261/, which has no route and returned
// HTTP 404 in the browser. Send the root to Swagger so the default URL is useful.
app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();

app.UseHttpsRedirection();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();

// MCP server for Hermes. Mounted last so it is not affected by the controller pipeline,
// and protected by its own scheme: requests must present the service key, not a user JWT.
app.MapMcp("/mcp").RequireAuthorization("McpService");

try
{
    Log.Information("Starting DemoAI API ({Environment})", builder.Environment.EnvironmentName);
    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "DemoAI API terminated unexpectedly");
}
finally
{
    // Flushes the file sink so the last entries are not lost on shutdown.
    Log.CloseAndFlush();
}

// Exposes the generated Program class to other assemblies (e.g. WebApplicationFactory<Program> in tests).
public partial class Program { }
