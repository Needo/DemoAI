using System;

/// <summary>
/// A named time window for audit searches. Presets exist so that "last 24 hours" means
/// exactly the same thing whether a human picked it in the UI, a scheduler asked for it,
/// or Hermes requested it - computing the window here keeps callers from each inventing
/// their own boundary and silently disagreeing about what they counted.
/// </summary>
public static class AuditRanges
{
    public static readonly string[] Names =
    {
        "last24h", "today", "week", "month", "2months", "year", "all"
    };

    /// <summary>
    /// Resolve a preset name to a half-open UTC window [FromUtc, ToUtc). Returns false for
    /// unknown names so the caller can report them rather than silently falling back to a
    /// different window.
    /// </summary>
    public static bool TryResolve(string? name, out DateTime? fromUtc, out DateTime? toUtc)
    {
        fromUtc = null;
        toUtc = null;

        if (string.IsNullOrWhiteSpace(name)) return true;

        // "now" is captured once: a range computed against two different clocks could make
        // the window drift while a caller is still using it.
        var now = DateTime.UtcNow;

        switch (name.Trim().ToLowerInvariant())
        {
            case "last24h":
            case "last-24h":
            case "24h":
                fromUtc = now.AddHours(-24);
                toUtc = now;
                return true;
            case "today":
                fromUtc = now.Date;
                toUtc = now.Date.AddDays(1);
                return true;
            case "week":
            case "last7d":
            case "7d":
                fromUtc = now.AddDays(-7);
                toUtc = now;
                return true;
            case "month":
            case "last30d":
            case "30d":
                fromUtc = now.AddDays(-30);
                toUtc = now;
                return true;
            case "2months":
            case "two-months":
            case "60d":
                fromUtc = now.AddDays(-60);
                toUtc = now;
                return true;
            case "year":
            case "365d":
                fromUtc = now.AddDays(-365);
                toUtc = now;
                return true;
            case "all":
            case "alltime":
                // Unbounded: leave both ends null and let the query return everything.
                return true;
            default:
                return false;
        }
    }

    public static string Describe(string? name) =>
        string.IsNullOrWhiteSpace(name) ? "all time" : name.Trim().ToLowerInvariant();
}
