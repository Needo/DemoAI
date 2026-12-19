using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using System.Threading.Tasks;
using System.Security.Claims;

[ApiController]
[Route("api/[controller]")]
public class UsersController : ControllerBase
{
    private readonly UserManager<IdentityUser> _userMgr;
    private readonly IConfiguration _configuration;
    private readonly AuditService _audit;
    public UsersController(UserManager<IdentityUser> userMgr, IConfiguration configuration, AuditService audit)
    {
        _userMgr = userMgr;
        _configuration = configuration;
        _audit = audit;
    }

    [HttpPost] // Create
    public async Task<IActionResult> Create([FromBody] RegisterDto dto)
    {
        var user = new IdentityUser { UserName = dto.Username, Email = dto.Email };
        var res = await _userMgr.CreateAsync(user, dto.Password);
        if (!res.Succeeded)
        {
            await _audit.WriteAsync("users", "create-failed", targetId: user.Id,
                details: Summarise(res.Errors));
            return BadRequest(res.Errors);
        }

        // Records the created id explicitly: the new user's own id is otherwise invisible
        // to an auditor, who needs it to follow later actions against that account.
        await _audit.WriteAsync("users", "create", targetId: user.Id,
            details: $"Created user '{dto.Username}'");
        return Ok();
    }

    [Authorize]
    [HttpGet] // List
    public async Task<IActionResult> List([FromQuery] int take = 50)
    {
        var users = await _userMgr.Users.Take(take).ToListAsync();
        return Ok(users.Select(u => new { u.Id, u.UserName, u.Email }));
    }

    [Authorize]
    [HttpGet("{id}")] // Read
    public async Task<IActionResult> Get(string id)
    {
        var user = await _userMgr.FindByIdAsync(id);
        if (user == null) return NotFound();
        return Ok(new { user.Id, user.UserName, user.Email });
    }

    // Registration and login are the only intentionally anonymous endpoints: they are how a
    // session starts. Everything that reads or mutates the account store requires a token.
    // The Angular client already sends one on every request and guards the Users route, so
    // this closes the server side without changing any UI flow.
    [Authorize]
    [HttpPut("{id}")] // Update
    public async Task<IActionResult> Edit(string id, [FromBody] EditDto dto)
    {
        var user = await _userMgr.FindByIdAsync(id);
        if (user == null) return NotFound();

        // Capture the previous values before mutating: an audit row that only says "updated"
        // cannot answer the question auditors actually ask, which is what changed.
        var beforeUsername = user.UserName;
        var beforeEmail = user.Email;

        user.UserName = dto.Username ?? user.UserName;
        user.Email = dto.Email ?? user.Email;
        var res = await _userMgr.UpdateAsync(user);
        if (!res.Succeeded)
        {
            await _audit.WriteAsync("users", "update-failed", targetId: id,
                details: Summarise(res.Errors));
            return BadRequest(res.Errors);
        }

        await _audit.WriteAsync("users", "update", targetId: id,
            details: DescribeChange(beforeUsername, user.UserName, beforeEmail, user.Email));
        return Ok();
    }

    [Authorize]
    [HttpDelete("{id}")] // Delete
    public async Task<IActionResult> Delete(string id)
    {
        var user = await _userMgr.FindByIdAsync(id);
        if (user == null) return NotFound();

        // Name and id are captured before deletion: after DeleteAsync the row is gone, so
        // an audit entry quoting only the id would be unresolvable.
        var name = user.UserName;
        var res = await _userMgr.DeleteAsync(user);
        if (!res.Succeeded)
        {
            await _audit.WriteAsync("users", "delete-failed", targetId: id,
                details: Summarise(res.Errors));
            return BadRequest(res.Errors);
        }

        await _audit.WriteAsync("users", "delete", targetId: id,
            details: $"Deleted user '{name}'");
        return Ok();
    }

    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] LoginDto dto)
    {
        var user = await _userMgr.FindByNameAsync(dto.Username);
        if (user == null || !await _userMgr.CheckPasswordAsync(user, dto.Password))
        {
            // Both cases are recorded identically: distinguishing "no such user" from "wrong
            // password" in the audit log hands an attacker a username-enumeration oracle.
            await _audit.WriteAsync("auth", "login-failed",
                actorName: dto.Username,
                targetId: user?.Id);
            return Unauthorized();
        }

        var token = GenerateJwtToken(user);
        // The actor is not yet authenticated on this request - there is no principal to fall
        // back on - so the identity has to be named explicitly.
        await _audit.WriteAsync("auth", "login",
            actorUserId: user.Id, actorName: user.UserName, targetId: user.Id);
        return Ok(new { Token = token });
    }

    [Authorize]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout()
    {
        // A JWT is stateless, so logging out is a client-side discard and the server cannot
        // revoke anything. The entry is still worth recording: "when did this session end"
        // is an audit question, and without it the trail shows logins with no terminations.
        await _audit.WriteAsync("auth", "logout");
        return Ok();
    }

    [HttpPost("token-login")]
    public async Task<IActionResult> TokenLogin([FromBody] TokenLoginDto dto)
    {
        var user = await _userMgr.FindByIdAsync(dto.UserId);
        if (user == null) return Unauthorized();
        bool valid = HermesClient.ValidateRefreshToken(user.Id, dto.RefreshToken);
        if (!valid)
        {
            await _audit.WriteAsync("auth", "token-login-failed",
                actorUserId: user.Id, actorName: user.UserName, targetId: user.Id);
            return Unauthorized();
        }
        var token = GenerateJwtToken(user);
        await _audit.WriteAsync("auth", "token-login",
            actorUserId: user.Id, actorName: user.UserName, targetId: user.Id);
        return Ok(new { Token = token });
    }

    // Identity returns error objects with codes and descriptions; joined into one line so the
    // audit Details column stays readable.
    private static string Summarise(IEnumerable<IdentityError> errors) =>
        string.Join("; ", errors.Select(e => $"{e.Code}: {e.Description}"));

    private static string DescribeChange(
        string? beforeUsername, string? afterUsername, string? beforeEmail, string? afterEmail)
    {
        var parts = new List<string>();
        if (beforeUsername != afterUsername) parts.Add($"username '{beforeUsername}' -> '{afterUsername}'");
        if (beforeEmail != afterEmail) parts.Add($"email '{beforeEmail}' -> '{afterEmail}'");
        // An edit that changed nothing is still an action worth seeing in the trail, so it
        // gets an explicit note rather than an empty Details field.
        return parts.Count == 0 ? "no fields changed" : string.Join(", ", parts);
    }

    private string GenerateJwtToken(IdentityUser user)
    {
        // Program.cs resolves the effective key (JWT_KEY env var > Jwt:Key config > default)
        // and publishes it back through configuration, so signing here always matches the
        // key the bearer handler validates against.
        var key = new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(
            System.Text.Encoding.UTF8.GetBytes(_configuration["Jwt:Key"] ?? "SuperSecretKeyThatShouldBeLongEnough"));
        var creds = new Microsoft.IdentityModel.Tokens.SigningCredentials(key, Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256);
        var claims = new[] {
            new Claim(ClaimTypes.NameIdentifier, user.Id),
            new Claim(ClaimTypes.Name, user.UserName ?? string.Empty)
        };
        var token = new System.IdentityModel.Tokens.Jwt.JwtSecurityToken(
            issuer: null,
            audience: null,
            claims: claims,
            expires: DateTime.UtcNow.AddHours(1),
            signingCredentials: creds);
        return new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().WriteToken(token);
    }
}
