using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DoIt.Api.Application.Interfaces;
using DoIt.Api.Contracts.Requests;
using DoIt.Api.Contracts.Responses;
using DoIt.Api.Domain.Enums;
using DoIt.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DoIt.Api.Tests;

public sealed class TaskNotificationIntegrationTests
{
    [Fact]
    public async Task Preferences_ArePersistentAndIsolatedByUser()
    {
        await using var factory = new DoItApiFactory();
        var first = await RegisterClientAsync(factory, "notification-preferences-first");
        var second = await RegisterClientAsync(factory, "notification-preferences-second");

        var defaults = await first.GetFromJsonAsync<NotificationPreferenceResponse>("/api/notifications/preferences");
        Assert.NotNull(defaults);
        Assert.True(defaults.AvailableFromEnabled);
        Assert.True(defaults.RecommendedEnabled);
        Assert.True(defaults.BeforeAvailableUntilEnabled);
        Assert.True(defaults.TaskExpiredEnabled);
        Assert.True(defaults.TaskCompletedEnabled);
        Assert.Equal(30, defaults.BeforeAvailableUntilMinutes);

        var update = await first.PutAsJsonAsync(
            "/api/notifications/preferences",
            new UpdateNotificationPreferencesRequest(false, true, false, false, false, 45));
        update.EnsureSuccessStatusCode();

        var firstPreferences = await update.Content.ReadFromJsonAsync<NotificationPreferenceResponse>();
        var secondPreferences = await second.GetFromJsonAsync<NotificationPreferenceResponse>("/api/notifications/preferences");
        Assert.NotNull(firstPreferences);
        Assert.NotNull(secondPreferences);
        Assert.False(firstPreferences.AvailableFromEnabled);
        Assert.True(firstPreferences.RecommendedEnabled);
        Assert.False(firstPreferences.BeforeAvailableUntilEnabled);
        Assert.False(firstPreferences.TaskExpiredEnabled);
        Assert.False(firstPreferences.TaskCompletedEnabled);
        Assert.Equal(45, firstPreferences.BeforeAvailableUntilMinutes);
        Assert.True(secondPreferences.AvailableFromEnabled);
        Assert.Equal(30, secondPreferences.BeforeAvailableUntilMinutes);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DoItDbContext>();
        Assert.Equal(2, await db.UserNotificationPreferences.CountAsync());
    }

    [Fact]
    public async Task TaskOverrides_AreInheritedAndOnlyOwnerCanChangeHouseOverride()
    {
        await using var factory = new DoItApiFactory();
        var owner = await RegisterClientAsync(factory, "notification-override-owner");
        var assigneeAuth = await RegisterAsync(factory.CreateClient(), "notification-override-assignee");
        var assignee = factory.CreateClient();
        assignee.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", assigneeAuth.AccessToken);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var task = await CreateTaskAsync(owner, new CreateTaskRequest(
            "Override house task",
            null,
            null,
            "House",
            "Routine",
            null,
            null,
            null,
            new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed"),
            "SingleUser",
            [assigneeAuth.User.Id]));

        var inherited = await assignee.GetFromJsonAsync<TaskNotificationOverrideResponse>($"/api/notifications/tasks/{task.Id}");
        Assert.NotNull(inherited);
        Assert.Equal(task.Id, inherited.TaskId);
        Assert.Null(inherited.AvailableFromEnabled);
        Assert.Null(inherited.BeforeAvailableUntilMinutes);

        var forbidden = await assignee.PutAsJsonAsync(
            $"/api/notifications/tasks/{task.Id}",
            new UpdateTaskNotificationOverrideRequest(false, null, null, null, null, 50));
        Assert.Equal(HttpStatusCode.NotFound, forbidden.StatusCode);

        var updated = await owner.PutAsJsonAsync(
            $"/api/notifications/tasks/{task.Id}",
            new UpdateTaskNotificationOverrideRequest(false, true, null, null, false, 50));
        updated.EnsureSuccessStatusCode();
        var stored = await updated.Content.ReadFromJsonAsync<TaskNotificationOverrideResponse>();
        Assert.NotNull(stored);
        Assert.False(stored.AvailableFromEnabled);
        Assert.True(stored.RecommendedEnabled);
        Assert.Null(stored.BeforeAvailableUntilEnabled);
        Assert.Null(stored.TaskExpiredEnabled);
        Assert.False(stored.TaskCompletedEnabled);
        Assert.Equal(50, stored.BeforeAvailableUntilMinutes);

        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"/api/notifications/tasks/{task.Id}")).StatusCode);
        var afterDelete = await owner.GetFromJsonAsync<TaskNotificationOverrideResponse>($"/api/notifications/tasks/{task.Id}");
        Assert.NotNull(afterDelete);
        Assert.Null(afterDelete.AvailableFromEnabled);
        Assert.Null(afterDelete.BeforeAvailableUntilMinutes);
    }

    [Fact]
    public async Task TaskSettings_ListDefaultsAndOverridesWithoutCreatingPreferencesOrLeakingPrivateTasks()
    {
        await using var factory = new DoItApiFactory();
        var owner = await RegisterClientAsync(factory, "notification-list-owner");
        var other = await RegisterClientAsync(factory, "notification-list-other");
        var owned = await CreateTaskAsync(owner, new CreateTaskRequest("Owned task", null, null, "Personal", null, null, null, null, null));
        var shared = await CreateTaskAsync(other, new CreateTaskRequest("Shared task", null, null, "House", null, null, null, null, null, "Anyone", []));
        var hidden = await CreateTaskAsync(other, new CreateTaskRequest("Private task", null, null, "Personal", null, null, null, null, null));
        (await owner.PutAsJsonAsync($"/api/notifications/tasks/{owned.Id}", new UpdateTaskNotificationOverrideRequest(false, false, false, false, false, 45))).EnsureSuccessStatusCode();

        var result = await owner.GetFromJsonAsync<TaskNotificationSettingsResponse>("/api/notifications/tasks");
        Assert.NotNull(result);
        Assert.True(result.Preferences.RecommendedEnabled);
        Assert.Equal(30, result.Preferences.BeforeAvailableUntilMinutes);
        Assert.Equal(2, result.Tasks.Count);
        Assert.False(Assert.Single(result.Tasks, task => task.TaskId == owned.Id).RecommendedEnabled);
        Assert.Null(Assert.Single(result.Tasks, task => task.TaskId == shared.Id).RecommendedEnabled);
        Assert.DoesNotContain(result.Tasks, task => task.TaskId == hidden.Id);

        await using var scope = factory.Services.CreateAsyncScope();
        Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<DoItDbContext>().UserNotificationPreferences.CountAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().GetAsync("/api/notifications/tasks")).StatusCode);
    }

    [Fact]
    public async Task TaskOverrides_BatchMuteAndRestorePreserveEachTasksExactSettings()
    {
        await using var factory = new DoItApiFactory();
        var owner = await RegisterClientAsync(factory, "notification-batch-owner");
        var first = await CreateTaskAsync(owner, new CreateTaskRequest("First batch task", null, null, "Personal", null, null, null, null, null));
        var second = await CreateTaskAsync(owner, new CreateTaskRequest("Second batch task", null, null, "Personal", null, null, null, null, null));
        var custom = new UpdateTaskNotificationOverrideRequest(null, true, false, null, false, 45);
        (await owner.PutAsJsonAsync($"/api/notifications/tasks/{second.Id}", custom)).EnsureSuccessStatusCode();
        var muted = new UpdateTaskNotificationOverrideRequest(false, false, false, false, false, null);
        var response = await owner.PutAsJsonAsync("/api/notifications/tasks", new UpdateTaskNotificationsRequest([
            new(first.Id, muted), new(second.Id, muted)
        ]));
        response.EnsureSuccessStatusCode();
        var saved = await response.Content.ReadFromJsonAsync<List<TaskNotificationOverrideResponse>>();
        Assert.NotNull(saved);
        Assert.Equal(2, saved.Count);
        Assert.All(saved, item => { Assert.False(item.AvailableFromEnabled); Assert.False(item.RecommendedEnabled); Assert.False(item.TaskCompletedEnabled); });

        var inherited = new UpdateTaskNotificationOverrideRequest(null, null, null, null, null, null);
        (await owner.PutAsJsonAsync("/api/notifications/tasks", new UpdateTaskNotificationsRequest([
            new(first.Id, inherited), new(second.Id, custom)
        ]))).EnsureSuccessStatusCode();
        var firstAfterUndo = await owner.GetFromJsonAsync<TaskNotificationOverrideResponse>($"/api/notifications/tasks/{first.Id}");
        var secondAfterUndo = await owner.GetFromJsonAsync<TaskNotificationOverrideResponse>($"/api/notifications/tasks/{second.Id}");
        Assert.Null(firstAfterUndo!.RecommendedEnabled);
        Assert.True(secondAfterUndo!.RecommendedEnabled);
        Assert.False(secondAfterUndo.BeforeAvailableUntilEnabled);
        Assert.Equal(45, secondAfterUndo.BeforeAvailableUntilMinutes);
    }

    [Fact]
    public async Task TaskOverrides_BatchRejectsUnauthorizedAndInvalidUpdatesAtomically()
    {
        await using var factory = new DoItApiFactory();
        var owner = await RegisterClientAsync(factory, "notification-batch-validation");
        var other = await RegisterClientAsync(factory, "notification-batch-foreign");
        var owned = await CreateTaskAsync(owner, new CreateTaskRequest("Owned batch task", null, null, "Personal", null, null, null, null, null));
        var foreign = await CreateTaskAsync(other, new CreateTaskRequest("Foreign batch task", null, null, "House", null, null, null, null, null, "Anyone", []));
        var muted = new UpdateTaskNotificationOverrideRequest(false, false, false, false, false, null);
        var forbidden = await owner.PutAsJsonAsync("/api/notifications/tasks", new UpdateTaskNotificationsRequest([new(owned.Id, muted), new(foreign.Id, muted)]));
        Assert.Equal(HttpStatusCode.NotFound, forbidden.StatusCode);
        var invalid = await owner.PutAsJsonAsync("/api/notifications/tasks", new UpdateTaskNotificationsRequest([new(owned.Id, muted with { BeforeAvailableUntilMinutes = 1441 })]));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var duplicate = await owner.PutAsJsonAsync("/api/notifications/tasks", new UpdateTaskNotificationsRequest([new(owned.Id, muted), new(owned.Id, muted)]));
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        var empty = await owner.PutAsJsonAsync("/api/notifications/tasks", new UpdateTaskNotificationsRequest([]));
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);

        await using var scope = factory.Services.CreateAsyncScope();
        Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<DoItDbContext>().TaskNotificationOverrides.CountAsync());
    }

    [Fact]
    public async Task Dispatcher_UsesOccurrenceUtcTimesAndDeduplicatesTaskEvent()
    {
        var now = new DateTimeOffset(2030, 1, 2, 7, 2, 0, TimeSpan.Zero);
        var sender = new FakeWebPushSender();
        await using var factory = new DoItApiFactory(now, sender, enableWebPush: true);
        var client = await RegisterClientAsync(factory, "notification-time-zone");
        await RegisterSubscriptionAsync(client, "https://push.example.test/task-time-zone");
        var task = await CreateTaskAsync(client, new CreateTaskRequest(
            "Tarea con zona",
            null,
            null,
            "Personal",
            "Routine",
            null,
            null,
            null,
            new TaskScheduleRequest(
                "Daily",
                new DateOnly(2030, 1, 2),
                null,
                null,
                null,
                null,
                new TimeOnly(8, 0),
                new TimeOnly(20, 0),
                new TimeOnly(10, 0),
                "Dimmed",
                "Europe/Madrid")));

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<INotificationDispatcher>();
            Assert.Equal(1, await dispatcher.DispatchAsync(CancellationToken.None));
            Assert.Equal(0, await dispatcher.DispatchAsync(CancellationToken.None));
        }

        Assert.Single(sender.Payloads);
        using var payload = JsonDocument.Parse(sender.Payloads[0]);
        Assert.Equal("TaskAvailableFrom", payload.RootElement.GetProperty("data").GetProperty("sourceType").GetString());
        Assert.Equal("/now", payload.RootElement.GetProperty("url").GetString());
        Assert.Equal(task.Id.ToString(), payload.RootElement.GetProperty("data").GetProperty("taskId").GetString());
        Assert.Equal("2030-01-02T07:00:00Z", payload.RootElement.GetProperty("data").GetProperty("dueAtUtc").GetString());

        await using var verificationScope = factory.Services.CreateAsyncScope();
        var db = verificationScope.ServiceProvider.GetRequiredService<DoItDbContext>();
        var delivery = await db.NotificationDeliveries.SingleAsync();
        Assert.Equal(NotificationDeliveryStatus.Sent, delivery.Status);
        Assert.Equal(TaskNotificationSourceType.AvailableFrom, delivery.SourceType);
    }

    [Fact]
    public async Task Dispatcher_AppliesGlobalDisabledAndTaskEnabledOverrideWithEndOffset()
    {
        var now = new DateTimeOffset(2030, 1, 2, 6, 32, 0, TimeSpan.Zero);
        var sender = new FakeWebPushSender();
        await using var factory = new DoItApiFactory(now, sender, enableWebPush: true);
        var client = await RegisterClientAsync(factory, "notification-override-dispatch");
        await RegisterSubscriptionAsync(client, "https://push.example.test/task-override-dispatch");
        (await client.PutAsJsonAsync(
            "/api/notifications/preferences",
            new UpdateNotificationPreferencesRequest(false, false, true, false, false, 60))).EnsureSuccessStatusCode();
        var task = await CreateTaskAsync(client, new CreateTaskRequest(
            "Tarea con override",
            null,
            null,
            "Personal",
            "Routine",
            null,
            null,
            null,
            new TaskScheduleRequest(
                "Daily",
                new DateOnly(2030, 1, 2),
                null,
                null,
                null,
                null,
                null,
                new TimeOnly(8, 0),
                null,
                "Dimmed",
                "Europe/Madrid")));
        (await client.PutAsJsonAsync(
            $"/api/notifications/tasks/{task.Id}",
            new UpdateTaskNotificationOverrideRequest(null, null, null, null, null, 30))).EnsureSuccessStatusCode();

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<INotificationDispatcher>();
            Assert.Equal(1, await dispatcher.DispatchAsync(CancellationToken.None));
        }

        Assert.Single(sender.Payloads);
        using var payload = JsonDocument.Parse(sender.Payloads[0]);
        Assert.Equal("TaskBeforeAvailableUntil", payload.RootElement.GetProperty("data").GetProperty("sourceType").GetString());
        Assert.Equal("2030-01-02T06:30:00Z", payload.RootElement.GetProperty("data").GetProperty("dueAtUtc").GetString());
    }

    [Fact]
    public async Task Dispatcher_KeepsInboxItemWhenAutomaticTaskAlertIsDisabled()
    {
        var now = new DateTimeOffset(2030, 1, 2, 7, 2, 0, TimeSpan.Zero);
        var sender = new FakeWebPushSender();
        await using var factory = new DoItApiFactory(now, sender, enableWebPush: true);
        var client = await RegisterClientAsync(factory, "notification-inbox-only");
        await RegisterSubscriptionAsync(client, "https://push.example.test/inbox-only");
        (await client.PutAsJsonAsync(
            "/api/notifications/preferences",
            new UpdateNotificationPreferencesRequest(false, false, false, false, false, 30))).EnsureSuccessStatusCode();

        var task = await CreateTaskAsync(client, new CreateTaskRequest(
            "Aviso solo en bandeja",
            null,
            null,
            "Personal",
            "Routine",
            null,
            null,
            null,
            new TaskScheduleRequest("Daily", new DateOnly(2030, 1, 2), null, null, null, null, new TimeOnly(7, 0), null, null, "Dimmed", "UTC")));

        await using var scope = factory.Services.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<INotificationDispatcher>();
        Assert.Equal(0, await dispatcher.DispatchAsync(CancellationToken.None));

        var inbox = await client.GetFromJsonAsync<List<NotificationInboxItemResponse>>("/api/notifications/inbox");
        Assert.NotNull(inbox);
        Assert.Contains(inbox, item => item.SourceType == TaskNotificationSourceType.AvailableFrom && item.Data?.ToString()?.Contains(task.Id.ToString(), StringComparison.OrdinalIgnoreCase) == true);
        Assert.Empty(sender.Payloads);
    }

    [Fact]
    public async Task Dispatcher_NotifiesWhenTaskWindowExpires()
    {
        // Grouped Push deliveries are released when the two-minute grouping window closes.
        var now = new DateTimeOffset(2030, 1, 2, 10, 2, 0, TimeSpan.Zero);
        var sender = new FakeWebPushSender();
        await using var factory = new DoItApiFactory(now, sender, enableWebPush: true);
        var client = await RegisterClientAsync(factory, "notification-expired");
        await RegisterSubscriptionAsync(client, "https://push.example.test/task-expired");
        (await client.PutAsJsonAsync(
            "/api/notifications/preferences",
            new UpdateNotificationPreferencesRequest(false, false, false, true, false, 30))).EnsureSuccessStatusCode();
        await CreateTaskAsync(client, new CreateTaskRequest(
            "Tarea vencida",
            null,
            null,
            "Personal",
            "Routine",
            null,
            null,
            null,
            new TaskScheduleRequest(
                "Daily",
                new DateOnly(2030, 1, 2),
                null,
                null,
                null,
                null,
                null,
                new TimeOnly(10, 0),
                null,
                "Dimmed",
                "UTC")));

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<INotificationDispatcher>();
            Assert.Equal(1, await dispatcher.DispatchAsync(CancellationToken.None));
        }

        Assert.Single(sender.Payloads);
        using var payload = JsonDocument.Parse(sender.Payloads[0]);
        Assert.Equal("TaskExpired", payload.RootElement.GetProperty("data").GetProperty("sourceType").GetString());
        Assert.Equal("2030-01-02T10:00:00Z", payload.RootElement.GetProperty("data").GetProperty("dueAtUtc").GetString());
    }

    [Fact]
    public async Task Dispatcher_CollapsesRecommendedNotificationWhenItSharesStartOrEnd()
    {
        var now = new DateTimeOffset(2030, 1, 2, 10, 2, 0, TimeSpan.Zero);
        var sender = new FakeWebPushSender();
        await using var factory = new DoItApiFactory(now, sender, enableWebPush: true);
        var client = await RegisterClientAsync(factory, "notification-collisions");
        await RegisterSubscriptionAsync(client, "https://push.example.test/task-collisions");
        (await client.PutAsJsonAsync(
            "/api/notifications/preferences",
            new UpdateNotificationPreferencesRequest(false, true, false, true, false, 30))).EnsureSuccessStatusCode();

        await CreateTaskAsync(client, new CreateTaskRequest(
            "Inicio y recomendada juntas",
            null,
            null,
            "Personal",
            "Routine",
            null,
            null,
            null,
            new TaskScheduleRequest("Daily", new DateOnly(2030, 1, 2), null, null, null, null, new TimeOnly(10, 0), new TimeOnly(11, 0), new TimeOnly(10, 0), "Dimmed", "UTC")));
        await CreateTaskAsync(client, new CreateTaskRequest(
            "Recomendada y fin juntas",
            null,
            null,
            "Personal",
            "Routine",
            null,
            null,
            null,
            new TaskScheduleRequest("Daily", new DateOnly(2030, 1, 2), null, null, null, null, new TimeOnly(8, 0), new TimeOnly(10, 0), new TimeOnly(10, 0), "Dimmed", "UTC")));

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<INotificationDispatcher>();
            Assert.Equal(1, await dispatcher.DispatchAsync(CancellationToken.None));
        }

        var payload = Assert.Single(sender.Payloads);
        using var document = JsonDocument.Parse(payload);
        Assert.Equal("2 notificaciones", document.RootElement.GetProperty("title").GetString());
        Assert.StartsWith("/inbox?groupKey=", document.RootElement.GetProperty("url").GetString(), StringComparison.Ordinal);
        Assert.Equal(2, document.RootElement.GetProperty("data").GetProperty("notifications").GetArrayLength());
    }

    [Fact]
    public async Task HouseCompletion_NotifiesActiveUsersExceptActor()
    {
        var now = DateTimeOffset.UtcNow.AddMinutes(10);
        var sender = new FakeWebPushSender();
        await using var factory = new DoItApiFactory(now, sender, enableWebPush: true);
        var adminAuth = await RegisterAsync(factory.CreateClient(), "notification-house-owner");
        var admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminAuth.AccessToken);
        var actorAuth = await RegisterAsync(factory.CreateClient(), "notification-house-actor");
        var otherAuth = await RegisterAsync(factory.CreateClient(), "notification-house-other");
        var actor = factory.CreateClient();
        actor.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", actorAuth.AccessToken);

        await RegisterSubscriptionAsync(admin, "https://push.example.test/house-owner");
        await RegisterSubscriptionAsync(actor, "https://push.example.test/house-actor");
        var other = factory.CreateClient();
        other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", otherAuth.AccessToken);
        await RegisterSubscriptionAsync(other, "https://push.example.test/house-other");

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var task = await CreateTaskAsync(admin, new CreateTaskRequest(
            "Tarea de casa completada",
            null,
            null,
            "House",
            "Routine",
            null,
            null,
            null,
            new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed"),
            "Anyone"));
        Assert.NotNull(task.OccurrenceId);

        var complete = await actor.PostAsync($"/api/occurrences/{task.OccurrenceId}/complete", null);
        complete.EnsureSuccessStatusCode();

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<INotificationDispatcher>();
            Assert.Equal(2, await dispatcher.DispatchAsync(CancellationToken.None));
        }

        await using var verificationScope = factory.Services.CreateAsyncScope();
        var db = verificationScope.ServiceProvider.GetRequiredService<DoItDbContext>();
        var deliveries = await db.NotificationDeliveries
            .Where(delivery => delivery.SourceType == TaskNotificationSourceType.Completed)
            .ToListAsync();
        Assert.Equal(2, deliveries.Count);
        Assert.DoesNotContain(deliveries, delivery => delivery.UserId == actorAuth.User.Id);
        Assert.Contains(deliveries, delivery => delivery.UserId == adminAuth.User.Id);
        Assert.Contains(deliveries, delivery => delivery.UserId == otherAuth.User.Id);
        Assert.All(deliveries, delivery => Assert.Equal(NotificationDeliveryStatus.Sent, delivery.Status));
        Assert.All(sender.Payloads, payload => Assert.Contains("/now", payload, StringComparison.Ordinal));
    }

    [Fact]
    public async Task PersonalCompletion_DoesNotNotifyTheActor()
    {
        var now = DateTimeOffset.UtcNow.AddMinutes(10);
        var sender = new FakeWebPushSender();
        await using var factory = new DoItApiFactory(now, sender, enableWebPush: true);
        var client = await RegisterClientAsync(factory, "notification-personal-actor");
        await RegisterSubscriptionAsync(client, "https://push.example.test/personal-actor");

        var task = await CreateTaskAsync(client, new CreateTaskRequest(
            "Tarea personal completada",
            null,
            null,
            "Personal",
            "Routine",
            null,
            null,
            null,
            new TaskScheduleRequest("Daily", DateOnly.FromDateTime(DateTime.UtcNow), null, null, null, null, null, null, null, "Dimmed")));
        Assert.NotNull(task.OccurrenceId);

        var complete = await client.PostAsync($"/api/occurrences/{task.OccurrenceId}/complete", null);
        complete.EnsureSuccessStatusCode();

        await using var scope = factory.Services.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<INotificationDispatcher>();
        Assert.Equal(0, await dispatcher.DispatchAsync(CancellationToken.None));

        Assert.Empty(sender.Payloads);
        var db = scope.ServiceProvider.GetRequiredService<DoItDbContext>();
        Assert.Empty(await db.NotificationDeliveries
            .Where(delivery => delivery.SourceType == TaskNotificationSourceType.Completed)
            .ToListAsync());
    }

    [Fact]
    public async Task HouseCompletion_NotifiesAssignedUsersExceptActor()
    {
        var now = DateTimeOffset.UtcNow.AddMinutes(10);
        var sender = new FakeWebPushSender();
        await using var factory = new DoItApiFactory(now, sender, enableWebPush: true);
        var creatorAuth = await RegisterAsync(factory.CreateClient(), "notification-assigned-creator");
        var assigneeAuth = await RegisterAsync(factory.CreateClient(), "notification-assigned-owner");
        var actorAuth = await RegisterAsync(factory.CreateClient(), "notification-assigned-actor");
        var otherAuth = await RegisterAsync(factory.CreateClient(), "notification-assigned-other");

        var creator = factory.CreateClient();
        creator.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", creatorAuth.AccessToken);
        var assignee = factory.CreateClient();
        assignee.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", assigneeAuth.AccessToken);
        var actor = factory.CreateClient();
        actor.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", actorAuth.AccessToken);
        var other = factory.CreateClient();
        other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", otherAuth.AccessToken);

        await RegisterSubscriptionAsync(creator, "https://push.example.test/assigned-creator");
        await RegisterSubscriptionAsync(assignee, "https://push.example.test/assigned-owner");
        await RegisterSubscriptionAsync(actor, "https://push.example.test/assigned-actor");
        await RegisterSubscriptionAsync(other, "https://push.example.test/assigned-other");

        var task = await CreateTaskAsync(creator, new CreateTaskRequest(
            "Tarea asignada completada por otra persona",
            null,
            null,
            "House",
            "Routine",
            null,
            null,
            null,
            new TaskScheduleRequest("Daily", DateOnly.FromDateTime(DateTime.UtcNow), null, null, null, null, null, null, null, "Dimmed"),
            "MultipleUsers",
            [assigneeAuth.User.Id, actorAuth.User.Id]));

        var complete = await actor.PostAsync($"/api/occurrences/{task.OccurrenceId}/complete", null);
        complete.EnsureSuccessStatusCode();

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<INotificationDispatcher>();
            Assert.Equal(1, await dispatcher.DispatchAsync(CancellationToken.None));
        }

        await using var verificationScope = factory.Services.CreateAsyncScope();
        var db = verificationScope.ServiceProvider.GetRequiredService<DoItDbContext>();
        var deliveries = await db.NotificationDeliveries
            .Where(delivery => delivery.SourceType == TaskNotificationSourceType.Completed)
            .ToListAsync();
        var delivery = Assert.Single(deliveries);
        Assert.Equal(assigneeAuth.User.Id, delivery.UserId);
        Assert.DoesNotContain(deliveries, item => item.UserId == creatorAuth.User.Id);
        Assert.DoesNotContain(deliveries, item => item.UserId == actorAuth.User.Id);
        Assert.DoesNotContain(deliveries, item => item.UserId == otherAuth.User.Id);
        Assert.Single(sender.Payloads);
    }

    [Fact]
    public async Task Dispatcher_DoesNotNotifyNonEligibleOccurrenceStates()
    {
        var now = DateTimeOffset.UtcNow.AddMinutes(1);
        var sender = new FakeWebPushSender();
        await using var factory = new DoItApiFactory(now, sender, enableWebPush: true);
        var client = await RegisterClientAsync(factory, "notification-ineligible");
        await RegisterSubscriptionAsync(client, "https://push.example.test/task-ineligible");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var tasks = new List<TaskResponse>();
        foreach (var status in new[] { OccurrenceStatus.Done, OccurrenceStatus.Missed, OccurrenceStatus.NotApplicable })
        {
            tasks.Add(await CreateTaskAsync(client, new CreateTaskRequest(
                $"No avisar {status}",
                null,
                null,
                "Personal",
                "Routine",
                null,
                null,
                null,
                new TaskScheduleRequest("Daily", today, null, null, null, null, new TimeOnly(0, 0), null, null, "Dimmed"))));
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DoItDbContext>();
            for (var index = 0; index < tasks.Count; index++)
            {
                var task = tasks[index];
                var occurrence = await db.TaskOccurrences.SingleAsync(candidate => candidate.Id == task.OccurrenceId);
                occurrence.AvailableFromAt = now.UtcDateTime;
                occurrence.Status = index switch
                {
                    0 => OccurrenceStatus.Done,
                    1 => OccurrenceStatus.Missed,
                    _ => OccurrenceStatus.NotApplicable
                };
            }

            await db.SaveChangesAsync();

            var dispatcher = scope.ServiceProvider.GetRequiredService<INotificationDispatcher>();
            Assert.Equal(0, await dispatcher.DispatchAsync(CancellationToken.None));
        }

        Assert.Empty(sender.Payloads);
    }

    private static async Task<HttpClient> RegisterClientAsync(DoItApiFactory factory, string username)
    {
        var client = factory.CreateClient();
        var auth = await RegisterAsync(client, username);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return client;
    }

    private static async Task<AuthResponse> RegisterAsync(HttpClient client, string username)
    {
        var response = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(username, username, "Password123!", "es"));
        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(auth);
        return auth;
    }

    private static async Task<TaskResponse> CreateTaskAsync(HttpClient client, CreateTaskRequest request)
    {
        var response = await client.PostAsJsonAsync("/api/tasks", request);
        response.EnsureSuccessStatusCode();
        var task = await response.Content.ReadFromJsonAsync<TaskResponse>();
        Assert.NotNull(task);
        return task;
    }

    private static async Task<PushSubscriptionStatusResponse> RegisterSubscriptionAsync(HttpClient client, string endpoint)
    {
        var response = await client.PostAsJsonAsync(
            "/api/notifications/subscription",
            new PushSubscriptionRequest(endpoint, "p256dh", "auth", "Test device"));
        response.EnsureSuccessStatusCode();
        var subscription = await response.Content.ReadFromJsonAsync<PushSubscriptionStatusResponse>();
        Assert.NotNull(subscription);
        return subscription;
    }

    private sealed class FakeWebPushSender : IWebPushSender
    {
        public List<string> Payloads { get; } = [];

        public Task<WebPushSendResult> SendAsync(
            DoIt.Api.Domain.Entities.PushSubscription subscription,
            string payload,
            CancellationToken cancellationToken)
        {
            Payloads.Add(payload);
            return Task.FromResult(WebPushSendResult.Success());
        }
    }

    private static class TaskNotificationSourceType
    {
        public const string AvailableFrom = "TaskAvailableFrom";
        public const string Completed = "TaskCompleted";
    }
}
