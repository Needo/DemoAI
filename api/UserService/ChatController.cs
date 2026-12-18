using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public class ChatController : ControllerBase
{
    private readonly HermesClient _hermes;
    public ChatController(HermesClient hermes)=>_hermes=hermes;

    [HttpPost] // /api/chat
    public async Task<IActionResult> Send([FromBody] ChatDto dto)
    {
        var userId = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "unknown";
        var reply = await _hermes.SendChatAsync(dto.Message, userId);
        return Ok(new { Reply = reply });
    }

    [HttpPost("stream")]
    public async Task Stream([FromBody] ChatDto dto, CancellationToken cancellationToken)
    {
        Response.Headers.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache";
        var userId = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "unknown";
        await Response.WriteAsync("event: stage\ndata: thinking\n\n", cancellationToken);
        await Response.Body.FlushAsync(cancellationToken);
        await _hermes.StreamChatAsync(dto.Message, userId, async delta =>
        {
            var json = System.Text.Json.JsonSerializer.Serialize(delta);
            await Response.WriteAsync($"event: delta\ndata: {json}\n\n", cancellationToken);
            await Response.Body.FlushAsync(cancellationToken);
        }, cancellationToken);
        await Response.WriteAsync("event: stage\ndata: complete\n\n", cancellationToken);
    }
}

public record ChatDto(string Message);
