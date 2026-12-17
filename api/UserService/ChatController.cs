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
}

public record ChatDto(string Message);