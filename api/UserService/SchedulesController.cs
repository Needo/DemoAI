using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public class SchedulesController : ControllerBase
{
    private readonly HermesClient _hermes;
    private readonly AuditService _audit;
    public SchedulesController(HermesClient hermes, AuditService audit)
    {
        _hermes = hermes;
        _audit = audit;
    }

    [HttpPost] // /api/schedules
    public async Task<IActionResult> Create([FromBody] ScheduleDto dto)
    {
        var userId = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "unknown";
        await _hermes.CreateScheduleAsync(dto, userId);
        // Scheduling an agent task is an action with downstream effects, so it belongs in the
        // trail even though the user did not list it explicitly.
        await _audit.WriteAsync("schedules", "create", targetId: userId,
            details: $"Created schedule '{dto.Name}' (cron '{dto.CronExpression}' -> {dto.ActionUrl})");
        return Ok();
    }
}
