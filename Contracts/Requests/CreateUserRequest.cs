using System.ComponentModel.DataAnnotations;

namespace DoIt.Api.Contracts.Requests;

public sealed record CreateUserRequest(
    [Required] [MinLength(3)] string Username,
    [Required] [MinLength(1)] string DisplayName,
    [Required] [MinLength(1)] string Password,
    string? Locale,
    string? Role,
    string? Email = null);
