using System;
using System.ComponentModel.DataAnnotations;

// Usernames are capped at 20 characters. ASP.NET Identity imposes no maximum, so a long
// name used to reach SQL Server and fail there as a truncation error (column nvarchar(256)),
// surfacing to the UI as an opaque HTTP 500. Rejecting here returns a readable 400 instead.
public record RegisterDto(
    [Required, StringLength(20, MinimumLength = 1)] string Username,
    [EmailAddress] string Email,
    [Required] string Password);

public record EditDto(
    [StringLength(20, MinimumLength = 1)] string? Username,
    [EmailAddress] string? Email);
public record LoginDto(string Username, string Password);
public record TokenLoginDto(string UserId, string RefreshToken);
public record HermesSettingsDto(string? Endpoint, string? ApiKey);
// The MCP machine credential lives in the same gitignored file but is deliberately kept out
// of HermesSettingsDto: the Settings page round-trips its DTO through the browser, and a
// write-back must never blank out or expose the service key.
public record HermesSecretsDto(string? ServiceKey);
