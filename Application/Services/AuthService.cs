using DoIt.Api.Application.Interfaces;
using DoIt.Api.Application.Mapping;
using DoIt.Api.Common;
using DoIt.Api.Configuration;
using DoIt.Api.Contracts.Requests;
using DoIt.Api.Contracts.Responses;
using DoIt.Api.Domain.Entities;
using DoIt.Api.Domain.Enums;
using DoIt.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DoIt.Api.Application.Services;

public sealed class AuthService(
    DoItDbContext dbContext,
    IPasswordHasher passwordHasher,
    IJwtTokenService jwtTokenService,
    IOptions<JwtSettings> jwtOptions,
    IConfiguration configuration) : IAuthService
{
    private readonly JwtSettings _jwtSettings = jwtOptions.Value;

    /// <summary>Only the first account registers itself, and it administers. Administrators create the others.</summary>
    public async Task<bool> IsRegistrationOpenAsync(CancellationToken cancellationToken) =>
        configuration.GetValue<bool>("Auth:AllowRegistration") || !await dbContext.Users.AnyAsync(cancellationToken);

    public async Task<AuthResponse> RegisterAsync(RegisterRequest request, string? ipAddress, string? device, CancellationToken cancellationToken)
    {
        if (!await IsRegistrationOpenAsync(cancellationToken))
        {
            throw new ApiException(StatusCodes.Status403Forbidden, "registration_closed", "Accounts are created by an administrator.");
        }

        var username = NormalizeUsername(request.Username);
        if (await AccountNames.IsTakenAsync(dbContext, username, null, cancellationToken))
        {
            throw new ApiException(StatusCodes.Status409Conflict, "user_exists", "Username already exists.");
        }

        var isFirstUser = !await dbContext.Users.AnyAsync(cancellationToken);
        var now = DateTime.UtcNow;
        var user = new User
        {
            Id = Guid.NewGuid(),
            Username = username,
            DisplayName = request.DisplayName.Trim(),
            PasswordHash = passwordHasher.HashPassword(request.Password),
            PreferredLocale = string.IsNullOrWhiteSpace(request.Locale) ? "es" : request.Locale.Trim(),
            Role = isFirstUser ? UserRole.Admin : UserRole.User,
            CreatedAt = now,
            UpdatedAt = now,
            LastLoginAt = now
        };

        dbContext.Users.Add(user);
        var response = CreateAuthResponse(user, Guid.NewGuid(), now, ipAddress, device, now).Response;
        await dbContext.SaveChangesAsync(cancellationToken);

        return response;
    }

    public async Task<AuthResponse> LoginAsync(LoginRequest request, string? ipAddress, string? device, CancellationToken cancellationToken)
    {
        var username = NormalizeUsername(request.Username);
        var user = await dbContext.Users.FirstOrDefaultAsync(candidate => candidate.Username == username || candidate.Email == username, cancellationToken);

        if (user is null || !user.IsActive || !passwordHasher.VerifyPassword(request.Password, user.PasswordHash))
        {
            throw new ApiException(StatusCodes.Status401Unauthorized, "invalid_credentials", "Invalid username or password.");
        }

        var now = DateTime.UtcNow;
        user.LastLoginAt = now;
        user.UpdatedAt = now;

        var response = CreateAuthResponse(user, Guid.NewGuid(), now, ipAddress, device, now).Response;
        await dbContext.SaveChangesAsync(cancellationToken);

        return response;
    }

    public async Task<AuthResponse> RefreshAsync(RefreshTokenRequest request, string? ipAddress, string? device, CancellationToken cancellationToken)
    {
        var tokenHash = jwtTokenService.HashRefreshToken(request.RefreshToken);
        var storedToken = await dbContext.RefreshTokens
            .Include(token => token.User)
            .FirstOrDefaultAsync(token => token.TokenHash == tokenHash, cancellationToken);

        if (storedToken is null || storedToken.User is null || !storedToken.IsActive)
        {
            throw new ApiException(StatusCodes.Status401Unauthorized, "invalid_refresh_token", "Invalid refresh token.");
        }

        if (!storedToken.User.IsActive)
        {
            throw new ApiException(StatusCodes.Status401Unauthorized, "inactive_user", "User is inactive.");
        }

        var now = DateTime.UtcNow;
        var (response, replacementTokenId) = CreateAuthResponse(
            storedToken.User, storedToken.SessionId, storedToken.SessionStartedAt, ipAddress, device ?? storedToken.DeviceName, now);
        storedToken.RevokedAt = now;
        storedToken.ReplacedByTokenId = replacementTokenId;
        storedToken.User.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        return response;
    }

    public async Task LogoutAsync(RefreshTokenRequest request, CancellationToken cancellationToken)
    {
        var tokenHash = jwtTokenService.HashRefreshToken(request.RefreshToken);
        var storedToken = await dbContext.RefreshTokens.FirstOrDefaultAsync(token => token.TokenHash == tokenHash, cancellationToken);
        if (storedToken is null)
        {
            return;
        }

        storedToken.RevokedAt ??= DateTime.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<UserResponse> GetCurrentUserAsync(Guid userId, CancellationToken cancellationToken)
    {
        var user = await dbContext.Users.FirstOrDefaultAsync(candidate => candidate.Id == userId, cancellationToken);
        if (user is null || !user.IsActive)
        {
            throw new ApiException(StatusCodes.Status404NotFound, "user_not_found", "User not found.");
        }

        return user.ToResponse();
    }

    public async Task<UserResponse> UpdateEmailAsync(Guid userId, string? email, CancellationToken cancellationToken)
    {
        var user = await dbContext.Users.FirstOrDefaultAsync(candidate => candidate.Id == userId, cancellationToken)
            ?? throw new ApiException(StatusCodes.Status404NotFound, "user_not_found", "User not found.");
        user.Email = await AccountNames.ValidateEmailAsync(dbContext, email, userId, cancellationToken);
        user.UpdatedAt = DateTime.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return user.ToResponse();
    }

    public Task<bool> IsSessionActiveAsync(Guid userId, Guid sessionId, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        return dbContext.RefreshTokens.AsNoTracking().AnyAsync(
            token => token.SessionId == sessionId && token.UserId == userId && token.RevokedAt == null && token.ExpiresAt > now && token.User!.IsActive,
            cancellationToken);
    }

    public async Task<IReadOnlyList<UserSessionResponse>> ListSessionsAsync(Guid userId, Guid? currentSessionId, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        return await dbContext.RefreshTokens.AsNoTracking()
            .Where(token => token.UserId == userId && token.RevokedAt == null && token.ExpiresAt > now)
            .OrderByDescending(token => token.CreatedAt)
            .Select(token => new UserSessionResponse(
                token.SessionId,
                token.DeviceName,
                DateTime.SpecifyKind(token.SessionStartedAt, DateTimeKind.Utc),
                DateTime.SpecifyKind(token.CreatedAt, DateTimeKind.Utc),
                token.SessionId == currentSessionId))
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> RevokeSessionAsync(Guid userId, Guid sessionId, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        return await dbContext.RefreshTokens
            .Where(token => token.UserId == userId && token.SessionId == sessionId && token.RevokedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(token => token.RevokedAt, now), cancellationToken) > 0;
    }

    public Task RevokeOtherSessionsAsync(Guid userId, Guid? currentSessionId, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        return dbContext.RefreshTokens
            .Where(token => token.UserId == userId && token.SessionId != currentSessionId && token.RevokedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(token => token.RevokedAt, now), cancellationToken);
    }

    private (AuthResponse Response, Guid RefreshTokenId) CreateAuthResponse(
        User user, Guid sessionId, DateTime sessionStartedAt, string? ipAddress, string? device, DateTime now)
    {
        var accessTokenExpiresAt = now.AddMinutes(_jwtSettings.AccessTokenMinutes);
        var refreshTokenExpiresAt = now.AddDays(_jwtSettings.RefreshTokenDays);
        var refreshToken = jwtTokenService.CreateRefreshToken();
        var storedRefreshToken = new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            SessionId = sessionId,
            SessionStartedAt = sessionStartedAt,
            DeviceName = string.IsNullOrWhiteSpace(device) ? null : device[..Math.Min(device.Length, 200)],
            TokenHash = jwtTokenService.HashRefreshToken(refreshToken),
            CreatedAt = now,
            ExpiresAt = refreshTokenExpiresAt,
            CreatedByIp = ipAddress
        };

        dbContext.RefreshTokens.Add(storedRefreshToken);

        return (new AuthResponse(
            user.ToResponse(),
            jwtTokenService.CreateAccessToken(user, sessionId, accessTokenExpiresAt),
            refreshToken,
            accessTokenExpiresAt,
            refreshTokenExpiresAt), storedRefreshToken.Id);
    }

    private static string NormalizeUsername(string username)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new ApiException(StatusCodes.Status400BadRequest, "username_required", "Username is required.");
        }

        return username.Trim().ToLowerInvariant();
    }
}
