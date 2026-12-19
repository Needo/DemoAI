using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using ModelContextProtocol.Server;

/// <summary>
/// The audit trail, exposed as MCP tools so Hermes can answer questions like "who logged in
/// in the last 24 hours" by asking for exactly the rows it needs.
///
/// Design notes:
/// - These call the same AuditService the web UI uses. There is one query implementation,
///   so an agent and a human looking at the audit trail cannot get different answers.
/// - Time windows come from named presets resolved server-side. Hermes asks for "last24h"
///   rather than computing dates itself, which removes the class of error where the model
///   gets today's date wrong and reports on the wrong day.
/// - Read-only. Nothing here can write or delete an audit row, so a misinterpreted prompt
///   cannot damage the trail it is reporting on.
/// </summary>
[McpServerToolType]
public sealed class AuditMcpTools
{
    private const int DefaultTake = 200;
    private const int MaxTake = 1000;

    private readonly AuditService _audit;
    public AuditMcpTools(AuditService audit) => _audit = audit;

    [McpServerTool(Name = "audit_search"), Description(
        "Search the application audit trail: logins, logouts, user create/update/delete, chat turns and settings changes. " +
        "Prefer 'range' for relative windows (last24h, today, week, month, 2months, year, all) instead of computing dates yourself.")]
    public static async Task<AuditSearchResult> Search(
        AuditService audit,
        [Description("Time window preset: last24h, today, week, month, 2months, year, all. Ignored if from/to are given.")] string? range = null,
        [Description("Explicit start date, yyyy-MM-dd (UTC). Overrides 'range'.")] string? from = null,
        [Description("Explicit end date, yyyy-MM-dd (UTC), inclusive of that whole day. Overrides 'range'.")] string? to = null,
        [Description("Entity filter: auth, users, chat, settings, schedules. Leave empty for all.")] string? category = null,
        [Description("Filter by user name or id.")] string? actor = null,
        [Description("Free-text match on action, details, target and correlation id. For example 'login'.")] string? q = null,
        [Description("Maximum rows to return (default 200, max 1000).")] int take = DefaultTake)
    {
        var (fromUtc, toUtc, error) = ResolveWindow(range, from, to);
        if (error != null)
            return new AuditSearchResult(0, false, null, Array.Empty<AuditEntryView>(), error);

        if (take <= 0) take = DefaultTake;
        if (take > MaxTake) take = MaxTake;

        var rows = await audit.QueryAsync(new AuditQuery(fromUtc, toUtc, category, actor, q, take));

        return new AuditSearchResult(
            rows.Count,
            Truncated: rows.Count == take,
            Range: new AuditWindowView(AuditRanges.Describe(range), fromUtc, toUtc),
            Entries: rows.Select(a => new AuditEntryView(
                a.TimestampUtc.ToString("u"),
                a.Category,
                a.Action,
                a.ActorName ?? a.ActorUserId,
                a.TargetId,
                a.Details,
                a.CorrelationId)).ToList(),
            Error: null);
    }

    [McpServerTool(Name = "audit_categories"), Description(
        "List the audit entity categories that actually exist, for use as the category filter in audit_search.")]
    public static async Task<List<string>> Categories(AuditService audit) =>
        await audit.CategoriesAsync();

    /// <summary>
    /// Same precedence rules as the HTTP endpoint: explicit dates win, otherwise the named
    /// preset is resolved server-side so the window is consistent across every caller.
    /// </summary>
    private static (DateTime? From, DateTime? To, string? Error) ResolveWindow(
        string? range, string? from, string? to)
    {
        if (!TryParseDay(from, out var fromUtc))
            return (null, null, "'from' must be a date in yyyy-MM-dd format.");
        if (!TryParseDay(to, out var toDay))
            return (null, null, "'to' must be a date in yyyy-MM-dd format.");

        var toUtc = toDay?.AddDays(1);

        if (fromUtc == null && toUtc == null)
        {
            if (!AuditRanges.TryResolve(range, out var presetFrom, out var presetTo))
                return (null, null, $"'range' must be one of: {string.Join(", ", AuditRanges.Names)}.");
            fromUtc = presetFrom;
            toUtc = presetTo;
        }

        if (fromUtc.HasValue && toUtc.HasValue && fromUtc > toUtc)
            return (null, null, "'from' cannot be after 'to'.");

        return (fromUtc, toUtc, null);
    }

    private static bool TryParseDay(string? value, out DateTime? utc)
    {
        utc = null;
        if (string.IsNullOrWhiteSpace(value)) return true;
        if (!DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var parsed))
            return false;
        utc = DateTime.SpecifyKind(parsed.Date, DateTimeKind.Utc);
        return true;
    }
}

// Explicit result shapes: the MCP SDK generates the tool's JSON schema from these, so a
// record states exactly what Hermes receives instead of serialising an EF entity.
public sealed record AuditSearchResult(
    int Count,
    bool Truncated,
    AuditWindowView? Range,
    IReadOnlyList<AuditEntryView> Entries,
    string? Error);

public sealed record AuditWindowView(string Name, DateTime? FromUtc, DateTime? ToUtc);

public sealed record AuditEntryView(
    string TimestampUtc,
    string Category,
    string Action,
    string? Actor,
    string? TargetId,
    string? Details,
    string? CorrelationId);
