using System.ComponentModel.DataAnnotations;

namespace DoIt.Api.Contracts.Requests;

public sealed record ResetUserPasswordRequest(
    [Required] [MinLength(1)] string Password);
