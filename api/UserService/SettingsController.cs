using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

[Authorize]
[ApiController]
[Route("api/settings/hermes")]
public class SettingsController : ControllerBase
{
    private readonly IConfiguration _cfg;
    private readonly IWebHostEnvironment _env;
    private readonly AuditService _audit;
    public SettingsController(IConfiguration cfg, IWebHostEnvironment env, AuditService audit)
    {
        _cfg = cfg;
        _env = env;
        _audit = audit;
    }

    [HttpGet]
    public IActionResult Get()
    {
        var key = _cfg["Hermes:ApiKey"];
        return Ok(new
        {
            endpoint = _cfg["Hermes:Endpoint"],
            hasKey = !string.IsNullOrWhiteSpace(key) && key != "<YOUR_KEY>"
        });
    }

    [HttpPut]
    public async Task<IActionResult> Put([FromBody] HermesSettingsDto dto)
    {
        if (!string.IsNullOrWhiteSpace(dto.Endpoint)) _cfg["Hermes:Endpoint"] = dto.Endpoint.Trim();
        if (!string.IsNullOrWhiteSpace(dto.ApiKey)) _cfg["Hermes:ApiKey"] = dto.ApiKey.Trim();

        // Persist so the settings survive an API restart (file is git-ignored).
        // Merge into the existing file rather than rewriting it: hermes-settings.json also
        // holds the MCP service key, which this endpoint never reads and never returns, so a
        // save from the Settings page must not be able to delete a credential it knows
        // nothing about. Only the two keys this endpoint owns are touched.
        var file = System.IO.Path.Combine(_env.ContentRootPath, "hermes-settings.json");
        System.Text.Json.Nodes.JsonObject saved;
        try
        {
            saved = System.Text.Json.Nodes.JsonNode.Parse(
                System.IO.File.Exists(file) ? System.IO.File.ReadAllText(file) : "{}")
                as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject();
        }
        catch (System.Text.Json.JsonException)
        {
            // A corrupt file should not block saving the endpoint; start fresh instead.
            saved = new System.Text.Json.Nodes.JsonObject();
        }
        saved["endpoint"] = _cfg["Hermes:Endpoint"];
        saved["apiKey"] = _cfg["Hermes:ApiKey"];
        System.IO.File.WriteAllText(file, saved.ToJsonString(
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));

        // The endpoint is recorded because redirecting the agent URL is a meaningful change
        // to where user prompts are sent. The key itself is never written to the audit trail.
        await _audit.WriteAsync("settings", "update-hermes",
            details: $"Endpoint -> {_cfg["Hermes:Endpoint"]}; API key {(string.IsNullOrWhiteSpace(dto.ApiKey) ? "unchanged" : "updated")}");
        return Ok();
    }
}
