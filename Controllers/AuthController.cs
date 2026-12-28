using System.Security.Claims;
using DoIt.Api.Application.Interfaces;
using DoIt.Api.Application.Services;
using DoIt.Api.Common;
using DoIt.Api.Contracts.Requests;
using DoIt.Api.Contracts.Responses;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace DoIt.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public sealed class AuthController(IAuthService authService, LoginThrottle throttle) : ControllerBase
{
    private string? Device => Request.Headers.UserAgent;
    private Guid UserId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    private Guid? SessionId => Guid.TryParse(User.FindFirstValue(JwtTokenService.SessionClaim), out var id) ? id : null;

    [HttpGet("registration")]
    [ProducesResponseType<RegistrationResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<RegistrationResponse>> Registration(CancellationToken cancellationToken)
    {
        return Ok(new RegistrationResponse(await authService.IsRegistrationOpenAsync(cancellationToken)));
    }

    [HttpPost("register")]
    [EnableRateLimiting("login")]
    [ProducesResponseType<AuthResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<AuthResponse>> Register(RegisterRequest request, CancellationToken cancellationToken)
    {
        return Ok(await authService.RegisterAsync(request, ClientAddress.Of(HttpContext), Device, cancellationToken));
    }

    [HttpPost("login")]
    [EnableRateLimiting("login")]
    [ProducesResponseType<AuthResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<AuthResponse>> Login(LoginRequest request, CancellationToken cancellationToken)
    {
        if (!throttle.TryEnter(request.Username))
        {
            throw new ApiException(StatusCodes.Status429TooManyRequests, "too_many_attempts", "Too many attempts. Try again in a few minutes.");
        }

        return Ok(await authService.LoginAsync(request, ClientAddress.Of(HttpContext), Device, cancellationToken));
    }

    [HttpPost("refresh")]
    [ProducesResponseType<AuthResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<AuthResponse>> Refresh(RefreshTokenRequest request, CancellationToken cancellationToken)
    {
        return Ok(await authService.RefreshAsync(request, ClientAddress.Of(HttpContext), Device, cancellationToken));
    }

    [HttpPost("logout")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Logout(RefreshTokenRequest request, CancellationToken cancellationToken)
    {
        await authService.LogoutAsync(request, cancellationToken);
        return NoContent();
    }

    [Authorize]
    [HttpGet("me")]
    [ProducesResponseType<UserResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<UserResponse>> Me(CancellationToken cancellationToken)
    {
        var userIdValue = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(userIdValue, out var userId))
        {
            return Unauthorized();
        }

        return Ok(await authService.GetCurrentUserAsync(userId, cancellationToken));
    }

    [Authorize]
    [HttpPut("email")]
    [ProducesResponseType<UserResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<UserResponse>> UpdateEmail(UpdateOwnEmailRequest request, CancellationToken cancellationToken) =>
        Ok(await authService.UpdateEmailAsync(UserId, request.Email, cancellationToken));

    [Authorize]
    [HttpGet("sessions")]
    [ProducesResponseType<IReadOnlyList<UserSessionResponse>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<UserSessionResponse>>> Sessions(CancellationToken cancellationToken) =>
        Ok(await authService.ListSessionsAsync(UserId, SessionId, cancellationToken));

    [Authorize]
    [HttpDelete("sessions/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> CloseSession(Guid id, CancellationToken cancellationToken) =>
        await authService.RevokeSessionAsync(UserId, id, cancellationToken) ? NoContent() : NotFound();

    [Authorize]
    [HttpDelete("sessions")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> CloseOtherSessions(CancellationToken cancellationToken)
    {
        await authService.RevokeOtherSessionsAsync(UserId, SessionId, cancellationToken);
        return NoContent();
    }
}
