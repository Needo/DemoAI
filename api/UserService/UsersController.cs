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
    public UsersController(UserManager<IdentityUser> userMgr, IConfiguration configuration)
    {
        _userMgr = userMgr;
        _configuration = configuration;
    }

    [HttpPost] // Create
    public async Task<IActionResult> Create([FromBody] RegisterDto dto)
    {
        var user = new IdentityUser { UserName = dto.Username, Email = dto.Email };
        var res = await _userMgr.CreateAsync(user, dto.Password);
        return res.Succeeded ? Ok() : BadRequest(res.Errors);
    }

    [HttpGet] // List
    public async Task<IActionResult> List([FromQuery] int take = 50)
    {
        var users = await _userMgr.Users.Take(take).ToListAsync();
        return Ok(users.Select(u => new { u.Id, u.UserName, u.Email }));
    }

    [HttpGet("{id}")] // Read
    public async Task<IActionResult> Get(string id)
    {
        var user = await _userMgr.FindByIdAsync(id);
        if (user == null) return NotFound();
        return Ok(new { user.Id, user.UserName, user.Email });
    }

    [HttpPut("{id}")] // Update
    public async Task<IActionResult> Edit(string id, [FromBody] EditDto dto)
    {
        var user = await _userMgr.FindByIdAsync(id);
        if (user == null) return NotFound();
        user.UserName = dto.Username ?? user.UserName;
        user.Email = dto.Email ?? user.Email;
        var res = await _userMgr.UpdateAsync(user);
        return res.Succeeded ? Ok() : BadRequest(res.Errors);
    }

    [HttpDelete("{id}")] // Delete
    public async Task<IActionResult> Delete(string id)
    {
        var user = await _userMgr.FindByIdAsync(id);
        if (user == null) return NotFound();
        var res = await _userMgr.DeleteAsync(user);
        return res.Succeeded ? Ok() : BadRequest(res.Errors);
    }

    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] LoginDto dto)
    {
        var user = await _userMgr.FindByNameAsync(dto.Username);
        if (user == null || !await _userMgr.CheckPasswordAsync(user, dto.Password))
            return Unauthorized();
        var token = GenerateJwtToken(user);
        return Ok(new { Token = token });
    }

    [HttpPost("token-login")]
    public async Task<IActionResult> TokenLogin([FromBody] TokenLoginDto dto)
    {
        var user = await _userMgr.FindByIdAsync(dto.UserId);
        if (user == null) return Unauthorized();
        bool valid = HermesClient.ValidateRefreshToken(user.Id, dto.RefreshToken);
        if (!valid) return Unauthorized();
        var token = GenerateJwtToken(user);
        return Ok(new { Token = token });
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
