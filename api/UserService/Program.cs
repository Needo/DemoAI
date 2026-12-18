using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.IdentityModel.Tokens;
using Microsoft.EntityFrameworkCore;
using System.Text;

var builder = WebApplication.CreateBuilder(args);
string LogPath(string key) => System.IO.Path.GetFullPath(System.IO.Path.Combine(builder.Environment.ContentRootPath, builder.Configuration[$"LogFiles:{key}"] ?? $"logs/{key}.txt"));

// DbContext + Identity
builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("Default")));
builder.Services.AddIdentity<IdentityUser, IdentityRole>()
    .AddEntityFrameworkStores<ApplicationDbContext>();

// JWT Auth
var key = Encoding.ASCII.GetBytes(builder.Configuration["Jwt:Key"] ?? "SuperSecretKeyThatShouldBeLongEnough");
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
        opts.Events = new Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerEvents
        {
            OnAuthenticationFailed = ctx =>
            {
                System.IO.File.AppendAllText(LogPath("Jwt"),
                    $"[JWT-AUTH-FAILED] {ctx.Exception?.GetType().FullName}: {ctx.Exception?.Message}\n");
                return System.Threading.Tasks.Task.CompletedTask;
            },
            OnTokenValidated = ctx =>
            {
                System.IO.File.AppendAllText(LogPath("Jwt"), "[JWT-TOKEN-VALIDATED]\n");
                return System.Threading.Tasks.Task.CompletedTask;
            }
        };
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

// Hermes client configuration
builder.Services.AddHttpClient<HermesClient>();
builder.Configuration["Hermes:Endpoint"] = "https://mock.hermees.ai/v1";
builder.Configuration["Hermes:ApiKey"] = "<YOUR_KEY>";

// Overrides saved from the Settings page
var hermesFile = System.IO.Path.Combine(builder.Environment.ContentRootPath, "hermes-settings.json");
if (System.IO.File.Exists(hermesFile))
{
    var saved = System.Text.Json.JsonSerializer.Deserialize<HermesSettingsDto>(
        System.IO.File.ReadAllText(hermesFile),
        new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
    if (!string.IsNullOrWhiteSpace(saved?.Endpoint)) builder.Configuration["Hermes:Endpoint"] = saved.Endpoint;
    if (!string.IsNullOrWhiteSpace(saved?.ApiKey)) builder.Configuration["Hermes:ApiKey"] = saved.ApiKey;
}

var app = builder.Build();

// TEMP DIAGNOSTIC
app.Use(async (ctx, next) =>
{
    var hadAuthHeader = ctx.Request.Headers.ContainsKey("Authorization");
    var authHeaderVal = ctx.Request.Headers["Authorization"].ToString();
    await next();
    System.IO.File.AppendAllText(LogPath("Request"),
        $"{ctx.Request.Method} {ctx.Request.Path} => {ctx.Response.StatusCode} | hadAuthHeader={hadAuthHeader} headerVal='{authHeaderVal.Substring(0, System.Math.Min(20, authHeaderVal.Length))}' | authn={ctx.User?.Identity?.IsAuthenticated} | authScheme={ctx.User?.Identity?.AuthenticationType}\n");
});

if (app.Environment.IsDevelopment()) app.UseDeveloperExceptionPage();

app.UseSwagger();
app.UseSwaggerUI();

app.UseHttpsRedirection();
app.UseAuthentication();
// TEMP DIAGNOSTIC: state right after the authentication middleware
app.Use(async (ctx, next) =>
{
    System.IO.File.AppendAllText(LogPath("Authentication"),
        $"AFTER-AUTH {ctx.Request.Path} => authn={ctx.User?.Identity?.IsAuthenticated} type='{ctx.User?.Identity?.AuthenticationType}'\n");
    await next();
});
app.UseAuthorization();
app.MapControllers();

app.Run();

// Exposes the generated Program class to other assemblies (e.g. WebApplicationFactory<Program> in tests).
public partial class Program { }
