using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public class SchedulesController : ControllerBase
{
    private readonly HermesClient _hermes;
    public SchedulesController(HermesClient hermes)=>_hermes=hermes;

    [HttpPost] // /api/schedules
    public async Task<IActionResult> Create([FromBody] ScheduleDto dto)
    {
        var userId = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "unknown";
        await _hermes.CreateScheduleAsync(dto, userId);
        return Ok();
    }
}
