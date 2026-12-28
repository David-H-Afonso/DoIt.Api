using DoIt.Api.Contracts.Requests;
using DoIt.Api.Contracts.Responses;

namespace DoIt.Api.Application.Interfaces;

public interface IAuthService
{
    Task<bool> IsRegistrationOpenAsync(CancellationToken cancellationToken);
    Task<AuthResponse> RegisterAsync(RegisterRequest request, string? ipAddress, string? device, CancellationToken cancellationToken);
    Task<AuthResponse> LoginAsync(LoginRequest request, string? ipAddress, string? device, CancellationToken cancellationToken);
    Task<AuthResponse> RefreshAsync(RefreshTokenRequest request, string? ipAddress, string? device, CancellationToken cancellationToken);
    Task LogoutAsync(RefreshTokenRequest request, CancellationToken cancellationToken);
    Task<UserResponse> GetCurrentUserAsync(Guid userId, CancellationToken cancellationToken);
    Task<UserResponse> UpdateEmailAsync(Guid userId, string? email, CancellationToken cancellationToken);
    Task<bool> IsSessionActiveAsync(Guid userId, Guid sessionId, CancellationToken cancellationToken);
    Task<IReadOnlyList<UserSessionResponse>> ListSessionsAsync(Guid userId, Guid? currentSessionId, CancellationToken cancellationToken);
    Task<bool> RevokeSessionAsync(Guid userId, Guid sessionId, CancellationToken cancellationToken);
    Task RevokeOtherSessionsAsync(Guid userId, Guid? currentSessionId, CancellationToken cancellationToken);
}
