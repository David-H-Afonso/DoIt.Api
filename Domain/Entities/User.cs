using DoIt.Api.Domain.Enums;

namespace DoIt.Api.Domain.Entities;

public sealed class User
{
    public Guid Id { get; set; }
    public string Username { get; set; } = string.Empty;
    /// <summary>Optional second way to sign in, stored trimmed and in lower case.</summary>
    public string? Email { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public UserRole Role { get; set; } = UserRole.User;
    public string PreferredLocale { get; set; } = "es";
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? LastLoginAt { get; set; }

    public ICollection<RefreshToken> RefreshTokens { get; set; } = new List<RefreshToken>();
    public ICollection<BackupSchedule> BackupSchedules { get; set; } = new List<BackupSchedule>();
    public ICollection<HouseholdConnection> HouseholdConnections { get; set; } = new List<HouseholdConnection>();
    public ICollection<PushSubscription> PushSubscriptions { get; set; } = new List<PushSubscription>();
    public ICollection<NotificationDelivery> NotificationDeliveries { get; set; } = new List<NotificationDelivery>();
    public ICollection<NotificationInboxItem> NotificationInboxItems { get; set; } = new List<NotificationInboxItem>();
    public UserNotificationPreference? NotificationPreference { get; set; }
}
