using Microsoft.EntityFrameworkCore;

public record AuditQuery(
    DateTime? FromUtc,
    DateTime? ToUtc,
    string? Category,
    string? Actor,
    string? Search,
    int Take);

/// <summary>
/// Writes and reads the audit trail. Write() never throws: an audit failure must not turn a
/// successful login or a saved chat reply into an error for the user. Losing one row on a
/// database outage is acceptable; failing the request is not. The failure itself is logged,
/// so the gap is visible rather than silent.
/// </summary>
public class AuditService
{
    private readonly ApplicationDbContext _db;
    private readonly IHttpContextAccessor _http;
    private readonly ILogger<AuditService> _logger;

    public AuditService(ApplicationDbContext db, IHttpContextAccessor http, ILogger<AuditService> logger)
    {
        _db = db;
        _http = http;
        _logger = logger;
    }

    public async Task WriteAsync(
        string category,
        string action,
        string? targetId = null,
        string? details = null,
        string? actorUserId = null,
        string? actorName = null)
    {
        try
        {
            var context = _http.HttpContext;

            // Fall back to the authenticated principal when the caller did not name an
            // actor, so no call site can accidentally record an unattributed action.
            var principal = context?.User;
            actorUserId ??= principal?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            actorName ??= principal?.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value;

            _db.AuditEntries.Add(new AuditEntry
            {
                TimestampUtc = DateTime.UtcNow,
                Category = Truncate(category, 50),
                Action = Truncate(action, 100),
                TargetId = targetId is null ? null : Truncate(targetId, 450),
                Details = details is null ? null : Truncate(details, 2000),
                ActorUserId = actorUserId is null ? null : Truncate(actorUserId, 450),
                ActorName = actorName is null ? null : Truncate(actorName, 256),
                CorrelationId = context?.Items.TryGetValue("CorrelationId", out var cid) == true
                    ? (cid is null ? null : Truncate(cid.ToString(), 64))
                    : null,
                IpAddress = context?.Connection.RemoteIpAddress is { } ip
                    ? Truncate(ip.ToString(), 64)
                    : null
            });

            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            // Swallowed on purpose - see the class summary.
            _logger.LogError(ex, "Failed to write audit entry {Category}/{Action}", category, action);
        }
    }

    public async Task<List<AuditEntry>> QueryAsync(AuditQuery query)
    {
        var rows = _db.AuditEntries.AsNoTracking().AsQueryable();

        // Date bounds arrive as date-only from the UI. The caller normalises them to a
        // half-open UTC range so an inclusive-looking "to" date still includes that day.
        if (query.FromUtc is { } from) rows = rows.Where(a => a.TimestampUtc >= from);
        if (query.ToUtc is { } to) rows = rows.Where(a => a.TimestampUtc < to);

        if (!string.IsNullOrWhiteSpace(query.Category))
            rows = rows.Where(a => a.Category == query.Category);

        if (!string.IsNullOrWhiteSpace(query.Actor))
        {
            var actor = query.Actor.Trim();
            rows = rows.Where(a =>
                (a.ActorName != null && a.ActorName.Contains(actor)) ||
                (a.ActorUserId != null && a.ActorUserId.Contains(actor)));
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim();
            rows = rows.Where(a =>
                a.Action.Contains(term) ||
                (a.Details != null && a.Details.Contains(term)) ||
                (a.TargetId != null && a.TargetId.Contains(term)) ||
                (a.CorrelationId != null && a.CorrelationId.Contains(term)));
        }

        // Newest first: the audit list is read like a feed, and paging from the oldest
        // entry means the interesting rows are always on a later page.
        return await rows
            .OrderByDescending(a => a.Id)
            .Take(query.Take)
            .ToListAsync();
    }

    public async Task<List<string>> CategoriesAsync() =>
        await _db.AuditEntries.Select(a => a.Category).Distinct().OrderBy(c => c).ToListAsync();

    // Category and Action are NOT NULL columns, so the helpers keep their non-null contract:
    // a null argument falls back to empty rather than returning string?, which would leak a
    // nullability warning into every assignment site.
    private static string Truncate(string? value, int max) =>
        string.IsNullOrEmpty(value) ? string.Empty : (value.Length <= max ? value : value[..max]);
}
