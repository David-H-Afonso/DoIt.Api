using System.Net.Http.Headers;
using System.Net.Http.Json;
using DoIt.Api.Contracts.Requests;
using DoIt.Api.Contracts.Responses;

namespace DoIt.Api.Tests;

public sealed class BackupIntegrationTests
{
    [Fact]
    public async Task Admin_CanConfigureAndRunUserBackup()
    {
        await using var factory = new DoItApiFactory();
        using var tempDirectory = new TempDirectory();
        var client = factory.CreateClient();

        var authResponse = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest("admin", "Admin", "Password123!", "es"));
        authResponse.EnsureSuccessStatusCode();
        var auth = await authResponse.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(auth);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        var zoneResponse = await client.PostAsJsonAsync("/api/zones", new CreateZoneRequest("Cocina", null, null, null, null));
        zoneResponse.EnsureSuccessStatusCode();
        var taskResponse = await client.PostAsJsonAsync("/api/tasks", new CreateTaskRequest("Fregar", null, null, null, null, null, null, null, null));
        taskResponse.EnsureSuccessStatusCode();

        var updateResponse = await client.PutAsJsonAsync($"/api/backups/users/{auth.User.Id}", new UpdateBackupScheduleRequest(tempDirectory.Path, 3, "test", "manual"));
        updateResponse.EnsureSuccessStatusCode();

        var runResponse = await client.PostAsync($"/api/backups/users/{auth.User.Id}/run-now", null);
        runResponse.EnsureSuccessStatusCode();
        var backup = await runResponse.Content.ReadFromJsonAsync<BackupScheduleResponse>();

        Assert.NotNull(backup);
        Assert.True(backup.LastRunStatus == "success", backup.LastRunMessage);
        var files = Directory.GetFiles(tempDirectory.Path, "*.json");
        Assert.Single(files);
        var content = await File.ReadAllTextAsync(files[0]);
        Assert.Contains("doit-user-backup-v1", content);
        Assert.Contains("Cocina", content);
        Assert.Contains("Fregar", content);
    }

    [Fact]
    public async Task Admin_CanCreateFullSqliteBackup()
    {
        await using var factory = new DoItApiFactory();
        using var tempDirectory = new TempDirectory();
        var client = factory.CreateClient();
        var authResponse = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest("admin-full", "Admin", "Password123!", "es"));
        authResponse.EnsureSuccessStatusCode();
        var auth = await authResponse.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(auth);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        var eventStart = DateTimeOffset.UtcNow.AddDays(1);
        var eventResponse = await client.PostAsJsonAsync("/api/calendar/events", new CreateCalendarEventRequest("Backup event", null, null, eventStart, eventStart.AddHours(1), false, "UTC", [new CalendarReminderRequest(60)]));
        eventResponse.EnsureSuccessStatusCode();
        var updateResponse = await client.PutAsJsonAsync($"/api/backups/users/{auth.User.Id}", new UpdateBackupScheduleRequest(tempDirectory.Path, 3, "", ""));
        updateResponse.EnsureSuccessStatusCode();

        var runResponse = await client.PostAsync("/api/backups/full/run-now", null);
        runResponse.EnsureSuccessStatusCode();
        var backup = await runResponse.Content.ReadFromJsonAsync<FullBackupResponse>();
        Assert.NotNull(backup);
        var files = Directory.GetFiles(tempDirectory.Path, "*.sqlite");
        Assert.Single(files);
        Assert.True(new FileInfo(files[0]).Length > 0);
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"doit-backup-test-{Guid.NewGuid():N}");

        public TempDirectory()
        {
            Directory.CreateDirectory(Path);
        }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
