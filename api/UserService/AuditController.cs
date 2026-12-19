using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

/// <summary>
/// Read side of the audit trail: a paged, filterable search over recorded actions.
/// Write-only from the other controllers - nothing here can create or alter a row.
/// </summary>
[Authorize]
[ApiController]
[Route("api/audit")]
public class AuditController : ControllerBase
{
    private const int DefaultTake = 200;
    private const int MaxTake = 2000;

    private readonly AuditService _audit;
    public AuditController(AuditService audit) => _audit = audit;

    [HttpGet]
    public async Task<IActionResult> Search(
        [FromQuery] string? from,
        [FromQuery] string? to,
        [FromQuery] string? range,
        [FromQuery] string? category,
        [FromQuery] string? actor,
        [FromQuery] string? q,
        [FromQuery] int take = DefaultTake)
    {
        // Dates arrive as yyyy-MM-dd from the UI date inputs and are interpreted as UTC day
        // boundaries. "to" is advanced a full day so the range is half-open ([from, to+1)):
        // an inclusive-looking end date then really does include that whole day, which is
        // what the user expects but a naive <= comparison would not deliver.
        if (!TryParseDay(from, out var fromUtc))
            return BadRequest(new { error = "'from' must be a date in yyyy-MM-dd format." });
        if (!TryParseDay(to, out var toDay))
            return BadRequest(new { error = "'to' must be a date in yyyy-MM-dd format." });

        // Upper bound is exclusive and one day past the named day, so selecting 2026-12-19
        // as the end date still returns rows written at 23:59 that day.
        var toUtc = toDay?.AddDays(1);

        // A named preset (last24h, today, week...) is the shared way to ask for a rolling
        // window. Explicit from/to win when both are given, so the UI's date inputs stay
        // authoritative and a caller cannot smuggle a second window through 'range'.
        if (string.IsNullOrWhiteSpace(from) && string.IsNullOrWhiteSpace(to))
        {
            if (!AuditRanges.TryResolve(range, out var presetFrom, out var presetTo))
                return BadRequest(new
                {
                    error = $"'range' must be one of: {string.Join(", ", AuditRanges.Names)}.",
                    ranges = AuditRanges.Names
                });
            fromUtc = presetFrom;
            toUtc = presetTo;
        }

        if (fromUtc.HasValue && toUtc.HasValue && fromUtc > toUtc)
            return BadRequest(new { error = "'from' cannot be after 'to'." });

        if (take <= 0) take = DefaultTake;
        if (take > MaxTake) take = MaxTake;

        var rows = await _audit.QueryAsync(new AuditQuery(
            fromUtc, toUtc, category, actor, q, take));

        return Ok(new
        {
            count = rows.Count,
            truncated = rows.Count == take,
            // Echo the window actually applied, in UTC. Callers that ask for "last 24 hours"
            // can state in their own output which span they counted instead of assuming.
            range = new
            {
                name = AuditRanges.Describe(range),
                fromUtc,
                toUtc
            },
            entries = rows.Select(a => new
            {
                a.Id,
                a.TimestampUtc,
                a.Category,
                a.Action,
                a.ActorUserId,
                a.ActorName,
                a.TargetId,
                a.Details,
                a.CorrelationId,
                a.IpAddress
            })
        });
    }

    // Feeds the UI's entity dropdown so it never drifts from the categories actually in use.
    [HttpGet("categories")]
    public async Task<IActionResult> Categories() => Ok(await _audit.CategoriesAsync());

    private static bool TryParseDay(string? value, out DateTime? utc)
    {
        utc = null;
        if (string.IsNullOrWhiteSpace(value)) return true;
        if (!DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var parsed))
            return false;
        // Normalise to a day boundary; the caller adds a day for the upper bound.
        utc = DateTime.SpecifyKind(parsed.Date, DateTimeKind.Utc);
        return true;
    }
}
