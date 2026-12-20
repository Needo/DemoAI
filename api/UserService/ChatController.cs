using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;   // SqlException = "Invalid object name" when the chat tables are missing
using Microsoft.EntityFrameworkCore;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public class ChatController : ControllerBase
{
    // How much of the stored transcript is replayed to Hermes each turn. Hermes treats every
    // request as stateless, so multi-turn context - including across a page reload - has to
    // come from our own database; a whole long session per turn would burn tokens for little
    // gain, so only the most recent window is sent.
    private const int MaxContextMessages = 20;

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
    public async Task<IActionResult> Messages(Guid id)
    {
        // Ownership is enforced here, not by guessing at ids: another user's session reads
        // as 404, so the endpoint leaks nothing about which sessions exist.
        var session = await _db.ChatSessions.FirstOrDefaultAsync(s => s.Id == id && s.UserId == UserId);
        if (session is null) return NotFound(new { error = "Chat session not found." });

        var messages = await _db.ChatMessages
            .Where(m => m.SessionId == id)
            .OrderBy(m => m.Id)
            .Select(m => new { m.Id, m.Role, m.Content, m.CreatedUtc })
            .ToListAsync();
        return Ok(new { session = new { session.Id, session.Title, session.CreatedUtc, session.UpdatedUtc }, messages });
    }

    [HttpDelete("sessions/{id:guid}")]
    public async Task<IActionResult> DeleteSession(Guid id)
    {
        var session = await _db.ChatSessions.FirstOrDefaultAsync(s => s.Id == id && s.UserId == UserId);
        if (session is null) return NotFound(new { error = "Chat session not found." });

        // SQL Server has ON DELETE CASCADE, but deleting through EF only honours it when the
        // rows are tracked, and the InMemory provider used by tests does not run SQL at all -
        // so the messages go explicitly to keep behaviour identical everywhere.
        var count = await _db.ChatMessages.Where(m => m.SessionId == id).CountAsync();
        _db.ChatMessages.RemoveRange(_db.ChatMessages.Where(m => m.SessionId == id));
        _db.ChatSessions.Remove(session);
        await _db.SaveChangesAsync();

        // Counts only: the session title is derived from message text and content never
        // enters AuditEntries (see AuditTests.ChatTurn_RecordsSessionWithoutStoringContent).
        await _audit.WriteAsync("chat", "delete-session", targetId: session.Id.ToString(),
            details: $"Deleted chat session ({count} messages)");
        return NoContent();
    }

    // ---- chat turns ---------------------------------------------------------------------

    [HttpPost] // /api/chat
    public async Task<IActionResult> Send([FromBody] ChatDto dto, CancellationToken cancellationToken)
    {
        var userId = UserId;
        var (session, notFound) = await ResolveSessionAsync(dto.SessionId, dto.Message);
        if (notFound) return NotFound(new { error = "Chat session not found." });

        var persisted = session is not null && await PersistTurnAsync(session, "user", dto.Message, cancellationToken);
        var history = persisted ? await BuildHistoryAsync(session!.Id) : null;

        try
        {
            var reply = await _hermes.SendChatAsync(dto.Message, userId, history);
            if (persisted) await PersistTurnAsync(session!, "assistant", reply, cancellationToken);
            // Only the fact of the turn is audited, never the message or the reply: the
            // conversation lives in ChatSessions/ChatMessages, and AuditEntries stays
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

        // Persist the user message first, then tell the client which session it landed in
        // (new session ids arrive here; existing ones echo back so the client stays in sync).
        var persisted = session is not null && await PersistTurnAsync(session, "user", dto.Message, cancellationToken);
        if (persisted)
        {
            await Response.WriteAsync($"event: session\ndata: \"{session!.Id}\"\n\n", cancellationToken);
            await Response.Body.FlushAsync(cancellationToken);
        }
        var history = persisted ? await BuildHistoryAsync(session!.Id) : null;

        await Response.WriteAsync("event: stage\ndata: thinking\n\n", cancellationToken);
        await Response.Body.FlushAsync(cancellationToken);

        // Counted for the audit row (chunk stats) and collected for the transcript. The
        // builder only ever holds one reply, which is bounded by what Hermes streams out.
        var deltas = 0;
        var reply = new System.Text.StringBuilder();
        try
        {
            await _hermes.StreamChatAsync(dto.Message, userId, async delta =>
            {
                deltas++;
                reply.Append(delta);
                var json = System.Text.Json.JsonSerializer.Serialize(delta);
                await Response.WriteAsync($"event: delta\ndata: {json}\n\n", cancellationToken);
                await Response.Body.FlushAsync(cancellationToken);
            }, cancellationToken, history);
            if (persisted) await PersistTurnAsync(session!, "assistant", reply.ToString(), cancellationToken);
            await Response.WriteAsync("event: stage\ndata: complete\n\n", cancellationToken);
            await _audit.WriteAsync("chat", "stream", targetId: userId,
                details: $"Streamed chat turn ({deltas} chunks, {dto.Message?.Length ?? 0} chars)");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Chat stream cancelled by client (user={UserId})", userId);
            // Keep whatever arrived: the transcript should match what the user actually saw.
            if (persisted && reply.Length > 0)
                await PersistTurnAsync(session!, "assistant", reply.ToString(), CancellationToken.None);
            // A client hanging up is normal usage, but it is still a completed session event,
            // so it is recorded - partial turns matter when reconstructing what happened.
            await _audit.WriteAsync("chat", "stream-cancelled", targetId: userId,
                details: $"Stream cancelled after {deltas} chunks");
        }
        catch (Exception ex)
        {
            // Without this, a Hermes failure mid-stream produced no log entry and the UI
            // showed a generic network error with nothing to diagnose. Headers are already
            // sent, so we report the failure inside the SSE stream instead of via status code.
            _logger.LogError(ex, "Chat stream failed (user={UserId})", userId);
            if (persisted && reply.Length > 0)
                await PersistTurnAsync(session!, "assistant", reply.ToString(), CancellationToken.None);
            await _audit.WriteAsync("chat", "stream-failed", targetId: userId, details: ex.Message);
            var detail = System.Text.Json.JsonSerializer.Serialize(ex.Message);
            await Response.WriteAsync($"event: error\ndata: {detail}\n\n", cancellationToken);
        }
    }

    // ---- session helpers -----------------------------------------------------------------

    /// <summary>
    /// Loads (owned) or creates the session for this turn. A null session with notFound=true
    /// means the client named a session it does not own. A non-null session whose save failed
    /// is still usable for the turn itself - chat keeps working, history stays empty until
    /// db/03_chat_schema.sql has been applied.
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
                    "Chat session could not be stored (is db/03_chat_schema.sql applied to the database?). Continuing without history.");
                _db.ChangeTracker.Clear();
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

    private async Task<bool> PersistTurnAsync(ChatSession session, string role, string? content, CancellationToken cancellationToken)
    {
        _db.ChatMessages.Add(new ChatMessage
        {
            SessionId = session.Id,
            Role = role,
            Content = content ?? string.Empty,
            CreatedUtc = DateTime.UtcNow
        });
        session.UpdatedUtc = DateTime.UtcNow;
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or SqlException)
        {
            _logger.LogWarning(ex,
                "Chat message could not be stored (role={Role}, session={SessionId}). Is db/03_chat_schema.sql applied?",
                role, session.Id);
            // Drop the failed entity; leaving it tracked would make every later save retry it.
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task<IReadOnlyList<ChatTurnDto>> BuildHistoryAsync(Guid sessionId)
    {
        // Newest N rows, then reversed to chronological order: the freshest context matters
        // most, but the request to Hermes has to read oldest-first.
        var rows = await _db.ChatMessages
            .Where(m => m.SessionId == sessionId)
            .OrderByDescending(m => m.Id)
            .Take(MaxContextMessages)
            .ToListAsync();
        rows.Reverse();
        return rows.Select(m => new ChatTurnDto(m.Role, m.Content)).ToList();
    }

    // Session titles come from the first message so the panel is recognisable without a
    // rename UI; newlines collapse and the title is capped so the sidebar stays readable.
    private static string TitleFrom(string? message)
    {
        var t = System.Text.RegularExpressions.Regex.Replace(message ?? string.Empty, @"\s+", " ").Trim();
        if (t.Length == 0) return "New chat";
        return t.Length <= 60 ? t : t[..60].TrimEnd() + "…";
    }
}

// SessionId null (or absent) = start a new session; a Guid = continue that session.
public record ChatDto(string Message, Guid? SessionId);
