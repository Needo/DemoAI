using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.IdentityModel.Tokens;
using Microsoft.EntityFrameworkCore;
using System.Text;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);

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
builder.Services.AddIdentity<IdentityUser, IdentityRole>()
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
    }
    catch (Exception ex)
    {
        // A corrupt settings file must not stop the API from starting.
        Console.WriteLine($"Ignoring unreadable hermes-settings.json: {ex.Message}");
    }
}

builder.Services.AddHttpClient<HermesClient>();

var app = builder.Build();

if (app.Environment.IsDevelopment()) app.UseDeveloperExceptionPage();

app.UseSwagger();
app.UseSwaggerUI();

app.UseHttpsRedirection();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();

app.Run();

// Exposes the generated Program class to other assemblies (e.g. WebApplicationFactory<Program> in tests).
public partial class Program { }
