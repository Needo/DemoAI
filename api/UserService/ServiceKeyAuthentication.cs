using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

/// <summary>
/// Authentication for non-human callers - currently Hermes calling back through the MCP
/// tools. It presents a static key from configuration instead of a user's password, which
/// matters for two reasons: Hermes never holds a user credential it could use beyond audit
/// reads, and its calls carry an identity of their own so the audit trail can show what the
/// agent did rather than attributing it to whichever user happens to be signed in.
///
/// Deliberately narrow. The resulting principal carries only "service" as its role, and the
/// MCP endpoints are the only places that require it, so a leaked key cannot reach the user,
/// chat or settings endpoints.
/// </summary>
public class ServiceKeyAuthenticationHandler : AuthenticationHandler<ServiceKeyOptions>
{
    /// <summary>The scheme name the MCP endpoints authenticate against.</summary>
    public const string SchemeName = "ServiceKey";

    private readonly IConfiguration _configuration;

    public ServiceKeyAuthenticationHandler(
        IOptionsMonitor<ServiceKeyOptions> options,
        ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder,
        IConfiguration configuration)
        : base(options, logger, encoder)
    {
        _configuration = configuration;
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var configured = _configuration["ServiceKey:Key"];
        if (string.IsNullOrWhiteSpace(configured))
            // No key configured means the feature is off. Returning NoResult rather than
            // Fail keeps the request anonymous, so callers get 401 without this showing up
            // as an authentication error against unrelated requests.
            return Task.FromResult(AuthenticateResult.NoResult());

        // Accept the key as a bearer token or a plain header; MCP clients differ in which
        // they can set depending on transport.
        var presented =
            Request.Headers.TryGetValue("X-Service-Key", out var custom) ? custom.ToString() :
            Request.Headers.TryGetValue("Authorization", out var auth) &&
            auth.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? auth.ToString()["Bearer ".Length..].Trim()
                : null;

        if (string.IsNullOrWhiteSpace(presented))
            return Task.FromResult(AuthenticateResult.NoResult());

        // Constant-time comparison: this is a secret, and a timing side channel on a
        // machine key is the same class of problem as one on a password.
        if (!FixedTimeEquals(presented, configured))
            return Task.FromResult(AuthenticateResult.Fail("Invalid service key."));

        var identity = new ClaimsIdentity(
            new[]
            {
                new Claim(ClaimTypes.Name, Options.ServiceName),
                new Claim(ClaimTypes.NameIdentifier, "service:" + Options.ServiceName),
                new Claim(ClaimTypes.Role, "service")
            },
            Scheme.Name);

        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }

    private static bool FixedTimeEquals(string a, string b)
    {
        var ba = System.Text.Encoding.UTF8.GetBytes(a);
        var bb = System.Text.Encoding.UTF8.GetBytes(b);
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(ba, bb);
    }
}

public class ServiceKeyOptions : Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions
{
    public string ServiceName { get; set; } = "hermes";
}
