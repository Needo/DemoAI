using System;

public record RegisterDto(string Username, string Email, string Password);
public record EditDto(string? Username, string? Email);
public record LoginDto(string Username, string Password);
public record TokenLoginDto(string UserId, string RefreshToken);
public record HermesSettingsDto(string? Endpoint, string? ApiKey);