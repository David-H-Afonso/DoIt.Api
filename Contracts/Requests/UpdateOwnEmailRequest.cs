using System.ComponentModel.DataAnnotations;

namespace DoIt.Api.Contracts.Requests;

/// <summary>An empty email removes the stored one.</summary>
public sealed record UpdateOwnEmailRequest([MaxLength(254)] string? Email);
