using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

[Authorize]
[ApiController]
[Route("api/logs")]
public class LogsController : ControllerBase
{
    private static readonly string[] LogFiles = { "diag-req.txt", "diag-auth.txt", "diag-jwt.txt" };
    private readonly IWebHostEnvironment _env;
    public LogsController(IWebHostEnvironment env) => _env = env;

    [HttpGet]
    public IActionResult List() => Ok(LogFiles.Select(f => new { name = f }));

    [HttpGet("{name}/stream")]
    public async Task Stream(string name, CancellationToken cancellationToken)
    {
        if (!LogFiles.Contains(name, StringComparer.OrdinalIgnoreCase)) { Response.StatusCode = 404; return; }
        var path = Path.GetFullPath(Path.Combine(_env.ContentRootPath, "..", "..", name));
        Response.Headers.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";
        long position = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            if (System.IO.File.Exists(path))
            {
                await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (file.Length < position) position = 0;
                file.Position = position;
                using var reader = new StreamReader(file);
                while (await reader.ReadLineAsync(cancellationToken) is { } line)
                {
                    position = file.Position;
                    await Response.WriteAsync($"data: {System.Text.Json.JsonSerializer.Serialize(line)}\n\n", cancellationToken);
                    await Response.Body.FlushAsync(cancellationToken);
                }
            }
            await Task.Delay(500, cancellationToken);
        }
    }
}
