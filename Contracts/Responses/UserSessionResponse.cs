namespace DoIt.Api.Contracts.Responses;

public sealed record UserSessionResponse(
    Guid Id,
    string? Device,
    DateTime StartedAt,
    DateTime LastUsedAt,
    bool IsCurrent);
