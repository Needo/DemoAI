using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public class ChatController : ControllerBase
{
    private readonly HermesClient _hermes;
    private readonly ILogger<ChatController> _logger;
    private readonly AuditService _audit;
    public ChatController(HermesClient hermes, ILogger<ChatController> logger, AuditService audit)
    {
        _hermes = hermes;
        _logger = logger;
        _audit = audit;
    }

    [HttpPost] // /api/chat
    public async Task<IActionResult> Send([FromBody] ChatDto dto)
    {
        var userId = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "unknown";
        try
        {
            var reply = await _hermes.SendChatAsync(dto.Message, userId);
            // Only the fact of the turn is audited, never the message or the reply: chat
            // history lives in the Hermes agent and can be pulled back into the chat window,
            // so duplicating content here would create a second, unmanaged copy to protect.
            await _audit.WriteAsync("chat", "send", targetId: userId,
                details: $"Chat turn completed ({dto.Message?.Length ?? 0} chars)");
            return Ok(new { Reply = reply });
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
        Response.Headers.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache";
        var userId = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "unknown";
        await Response.WriteAsync("event: stage\ndata: thinking\n\n", cancellationToken);
        await Response.Body.FlushAsync(cancellationToken);

        // Counted rather than collected: the audit row should say how much was delivered
        // without holding the whole reply in memory or copying chat content into the DB.
        var deltas = 0;
        try
        {
            await _hermes.StreamChatAsync(dto.Message, userId, async delta =>
            {
                deltas++;
                var json = System.Text.Json.JsonSerializer.Serialize(delta);
                await Response.WriteAsync($"event: delta\ndata: {json}\n\n", cancellationToken);
                await Response.Body.FlushAsync(cancellationToken);
            }, cancellationToken);
            await Response.WriteAsync("event: stage\ndata: complete\n\n", cancellationToken);
            await _audit.WriteAsync("chat", "stream", targetId: userId,
                details: $"Streamed chat turn ({deltas} chunks, {dto.Message?.Length ?? 0} chars)");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Chat stream cancelled by client (user={UserId})", userId);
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
            await _audit.WriteAsync("chat", "stream-failed", targetId: userId, details: ex.Message);
            var detail = System.Text.Json.JsonSerializer.Serialize(ex.Message);
            await Response.WriteAsync($"event: error\ndata: {detail}\n\n", cancellationToken);
        }
    }
}

public record ChatDto(string Message);
