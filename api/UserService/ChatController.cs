using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;   // SqlException = "Invalid object name" when the ChatSessions table is missing
using Microsoft.EntityFrameworkCore;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public class ChatController : ControllerBase
{
    // Conversation content is NOT stored in this database: each app session is also a Hermes
    // session (its Guid goes out as the X-Hermes-Session-Id header), Hermes keeps the
    // transcript in its own state.db, and the history endpoints below read it back from there.
    // ChatSessions is only the per-user index Hermes cannot provide (which sessions, whose, titled what).
    private readonly HermesClient _hermes;
    private readonly ILogger<ChatController> _logger;
    private readonly AuditService _audit;
    private readonly ApplicationDbContext _db;
    public ChatController(HermesClient hermes, ILogger<ChatController> logger, AuditService audit, ApplicationDbContext db)
    {
        _hermes = hermes;
        _logger = logger;
        _audit = audit;
        _db = db;
    }

    private string UserId => User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "unknown";

    // ---- history panel endpoints -------------------------------------------------------

    [HttpGet("sessions")]
    public async Task<IActionResult> Sessions()
    {
        // One user's sessions, most recently active first; the panel never needs more.
        var sessions = await _db.ChatSessions
            .Where(s => s.UserId == UserId)
            .OrderByDescending(s => s.UpdatedUtc)
            .Take(200)
            .Select(s => new { s.Id, s.Title, s.CreatedUtc, s.UpdatedUtc })
            .ToListAsync();
        return Ok(sessions);
    }

    [HttpGet("sessions/{id:guid}/messages")]
    public async Task<IActionResult> Messages(Guid id, CancellationToken cancellationToken)
    {
        // Ownership is enforced here, not by guessing at ids: another user's session reads
        // as 404, so the endpoint leaks nothing about which sessions exist. The transcript
        // itself is then fetched from Hermes, which is the system of record for its content.
        var session = await _db.ChatSessions.FirstOrDefaultAsync(s => s.Id == id && s.UserId == UserId);
        if (session is null) return NotFound(new { error = "Chat session not found." });

        try
        {
            var turns = await _hermes.GetSessionMessagesAsync(session.Id.ToString(), cancellationToken);
            return Ok(new
            {
                session = new { session.Id, session.Title, session.CreatedUtc, session.UpdatedUtc },
                messages = turns.Select(t => new { role = t.Role, content = t.Content })
            });
        }
        catch (HttpRequestException ex)
        {
            // Hermes unreachable, endpoint missing on an older Hermes, or the session does
            // not exist there anymore. The index row is kept either way; nothing to fix locally.
            _logger.LogError(ex, "Could not read chat history from Hermes (session={SessionId})", id);
            return StatusCode(StatusCodes.Status502BadGateway, new
            {
                error = "Hermes could not return this session's history. Is its API server reachable, and does this Hermes version expose /api/sessions/{id}/messages?"
            });
        }
        catch (InvalidOperationException ex)
        {
            // Hermes answered, but in a shape we do not understand.
            _logger.LogError(ex, "Unexpected Hermes session-history shape (session={SessionId})", id);
            return StatusCode(StatusCodes.Status502BadGateway,
                new { error = "Hermes returned an unexpected history response. Check the Logs page for details." });
        }
    }

    [HttpDelete("sessions/{id:guid}")]
    public async Task<IActionResult> DeleteSession(Guid id)
    {
        var session = await _db.ChatSessions.FirstOrDefaultAsync(s => s.Id == id && s.UserId == UserId);
        if (session is null) return NotFound(new { error = "Chat session not found." });

        // Delete on the Hermes side first so its history is not orphaned when the index row
        // disappears. If Hermes is unreachable the index row still goes - a "deleted" chat
        // that reappears on refresh would be worse than history that lingers server-side.
        var hermesDeleted = true;
        try
        {
            await _hermes.DeleteHermesSessionAsync(session.Id.ToString());
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            hermesDeleted = false;
            _logger.LogWarning(ex,
                "Hermes could not delete session {SessionId}; removing it from the local index anyway.", id);
        }
        _db.ChatSessions.Remove(session);
        await _db.SaveChangesAsync();

        // No message content in the audit row, as always (see
        // AuditTests.ChatTurn_RecordsSessionWithoutStoringContent) - and none to count:
        // the transcript was never in this database.
        await _audit.WriteAsync("chat", "delete-session", targetId: session.Id.ToString(),
            details: hermesDeleted
                ? "Deleted chat session (Hermes history removed)"
                : "Deleted chat session (Hermes history removal failed)");
        return NoContent();
    }

    // ---- chat turns ---------------------------------------------------------------------

    [HttpPost] // /api/chat
    public async Task<IActionResult> Send([FromBody] ChatDto dto, CancellationToken cancellationToken)
    {
        var userId = UserId;
        var (session, notFound) = await ResolveSessionAsync(dto.SessionId, dto.Message);
        if (notFound) return NotFound(new { error = "Chat session not found." });

        try
        {
            // Only the new message travels to Hermes; the session header makes Hermes itself
            // responsible for the multi-turn context.
            var reply = await _hermes.SendChatAsync(dto.Message, userId, HermesSessionId(session));
            // Only the fact of the turn is audited, never the message or the reply: the
            // conversation lives in Hermes' session storage, and AuditEntries stays
            // content-free so the audit table never becomes a second copy to protect.
            await _audit.WriteAsync("chat", "send", targetId: userId,
                details: $"Chat turn completed ({dto.Message?.Length ?? 0} chars)");
            return Ok(new { Reply = reply, SessionId = session?.Id });
        }
        catch (HttpRequestException ex)
        {
            // Hermes unreachable or returned an error: report a clean 502 rather than
            // letting the exception surface as an unhandled 500.
            _logger.LogError(ex, "Chat request could not be proxied to Hermes (user={UserId})", userId);
            await _audit.WriteAsync("chat", "send-failed", targetId: userId, details: ex.Message);
            return StatusCode(StatusCodes.Status502BadGateway,
                new { error = "The AI service is unreachable or returned an error. Check the Logs page for details." });
        }
        catch (InvalidOperationException ex)
        {
            // Hermes answered, but in a shape we do not understand.
            _logger.LogError(ex, "Unexpected Hermes response shape (user={UserId})", userId);
            await _audit.WriteAsync("chat", "send-failed", targetId: userId, details: ex.Message);
            return StatusCode(StatusCodes.Status502BadGateway,
                new { error = "The AI service returned an unexpected response. Check the Logs page for details." });
        }
    }

    [HttpPost("stream")]
    public async Task Stream([FromBody] ChatDto dto, CancellationToken cancellationToken)
    {
        var userId = UserId;

        // Resolve the session before a single SSE byte goes out: an unknown or foreign
        // sessionId should be an honest 404, not an event-stream that quietly errors.
        var (session, notFound) = await ResolveSessionAsync(dto.SessionId, dto.Message);
        if (notFound)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        Response.Headers.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache";

        // Tell the client which session this turn belongs to (new session ids arrive here;
        // existing ones echo back so the client stays in sync).
        var hermesSessionId = HermesSessionId(session);
        if (hermesSessionId is not null)
        {
            await Response.WriteAsync($"event: session\ndata: \"{session!.Id}\"\n\n", cancellationToken);
            await Response.Body.FlushAsync(cancellationToken);
        }

        await Response.WriteAsync("event: stage\ndata: thinking\n\n", cancellationToken);
        await Response.Body.FlushAsync(cancellationToken);

        // Chunks are counted for the audit row only - nothing is buffered, because Hermes
        // is the one storing the conversation.
        var deltas = 0;
        try
        {
            await _hermes.StreamChatAsync(dto.Message, userId, async delta =>
            {
                deltas++;
                var json = System.Text.Json.JsonSerializer.Serialize(delta);
                await Response.WriteAsync($"event: delta\ndata: {json}\n\n", cancellationToken);
                await Response.Body.FlushAsync(cancellationToken);
            }, cancellationToken, hermesSessionId);
            await Response.WriteAsync("event: stage\ndata: complete\n\n", cancellationToken);
            await _audit.WriteAsync("chat", "stream", targetId: userId,
                details: $"Streamed chat turn ({deltas} chunks, {dto.Message?.Length ?? 0} chars)");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Chat stream cancelled by client (user={UserId})", userId);
            // Nothing to salvage locally: whatever Hermes delivered before the hang-up is
            // already part of its own session record.
            // A client hanging up is normal usage, but it is still a completed session event,
            // so it is recorded.
            await _audit.WriteAsync("chat", "stream-cancelled", targetId: userId,
                details: $"Stream cancelled after {deltas} chunks");
        }
        catch (Exception ex)
        {
            // Without this, a Hermes failure mid-stream produced no log entry and the UI
            // showed a generic network error with nothing to diagnose. Headers are already
            // sent, so we report the failure inside the SSE stream instead of via status code.
            _logger.LogError(ex, "Chat stream failed (user={UserId})", userId);
            await _audit.WriteAsync("chat", "stream-failed", targetId: userId, details: ex.Message);
            var detail = System.Text.Json.JsonSerializer.Serialize(ex.Message);
            await Response.WriteAsync($"event: error\ndata: {detail}\n\n", cancellationToken);
        }
    }

    // ---- session helpers -----------------------------------------------------------------

    /// <summary>
    /// Loads (owned) or creates the session index row for this turn. A null session with
    /// notFound=true means the client named a session it does not own. A non-null session
    /// whose save failed is still returned for the turn itself - chat keeps working, the
    /// history panel stays empty until db/03_chat_schema.sql has been applied.
    /// </summary>
    private async Task<(ChatSession? Session, bool NotFound)> ResolveSessionAsync(Guid? sessionId, string? message)
    {
        if (sessionId is null)
        {
            var s = new ChatSession
            {
                Id = Guid.NewGuid(),
                UserId = UserId,
                Title = TitleFrom(message),
                CreatedUtc = DateTime.UtcNow,
                UpdatedUtc = DateTime.UtcNow
            };
            _db.ChatSessions.Add(s);
            try
            {
                await _db.SaveChangesAsync();
            }
            catch (Exception ex) when (ex is DbUpdateException or SqlException)
            {
                _logger.LogWarning(ex,
                    "Chat session could not be stored (is db/03_chat_schema.sql applied to the database?). Continuing without a persistent session.");
                _db.ChangeTracker.Clear();
                return (null, false); // no index row -> HermesSessionId() below yields null: stateless single turns
            }
            return (s, false);
        }

        ChatSession? existing;
        try
        {
            existing = await _db.ChatSessions.FirstOrDefaultAsync(x => x.Id == sessionId && x.UserId == UserId);
        }
        catch (Exception ex) when (ex is DbUpdateException or SqlException)
        {
            _logger.LogWarning(ex, "Chat sessions table is not readable (is db/03_chat_schema.sql applied?)");
            return (null, false); // treat as "no session for this turn" rather than failing chat
        }
        return existing is null ? (null, true) : (existing, false);
    }

    /// <summary>
    /// The Guid that identifies this app session doubles as the Hermes session id; null when
    /// the index row is unavailable (schema not applied), which degrades to stateless turns.
    /// </summary>
    private static string? HermesSessionId(ChatSession? session)
        => session is null ? null : session.Id.ToString();

    // Session titles come from the first message so the panel is recognisable without a
    // rename UI; newlines collapse and the title is capped so the sidebar stays readable.
    // Hermes does not store a per-session title, so this column is the panel's label.
    private static string TitleFrom(string? message)
    {
        var t = System.Text.RegularExpressions.Regex.Replace(message ?? string.Empty, @"\s+", " ").Trim();
        if (t.Length == 0) return "New chat";
        return t.Length <= 60 ? t : t[..60].TrimEnd() + "…";
    }
}

// SessionId null (or absent) = start a new session; a Guid = continue that session.
public record ChatDto(string Message, Guid? SessionId);
