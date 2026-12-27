using System.Net.Mail;
using DoIt.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DoIt.Api.Common;

/// <summary>Usernames and emails share one namespace, so whatever is typed at sign-in means a single account.</summary>
public static class AccountNames
{
    /// <summary>Returns the email as it is stored, or null when it is empty.</summary>
    public static string? NormalizeEmail(string? email)
    {
        var value = email?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(value)) return null;
        if (value.Length > 254 || !MailAddress.TryCreate(value, out var parsed) || parsed.Address != value)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, "invalid_email", "The email is not valid.");
        }

        return value;
    }

    public static Task<bool> IsTakenAsync(DoItDbContext dbContext, string name, Guid? exceptUserId, CancellationToken cancellationToken) =>
        dbContext.Users.AnyAsync(user => user.Id != exceptUserId && (user.Username == name || user.Email == name), cancellationToken);

    public static async Task<string?> ValidateEmailAsync(DoItDbContext dbContext, string? email, Guid? userId, CancellationToken cancellationToken)
    {
        var value = NormalizeEmail(email);
        if (value is not null && await IsTakenAsync(dbContext, value, userId, cancellationToken))
        {
            throw new ApiException(StatusCodes.Status409Conflict, "email_exists", "The email is already in use.");
        }

        return value;
    }
}
