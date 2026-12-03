using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DoIt.Api.Application.Interfaces;
using DoIt.Api.Contracts.Requests;
using DoIt.Api.Contracts.Responses;
using DoIt.Api.Domain.Entities;
using DoIt.Api.Domain.Enums;
using DoIt.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DoIt.Api.Tests;

public sealed class WebPushIntegrationTests
{
    [Fact]
    public async Task Config_IsDisabledByDefault_AndExposesKeyWhenEnabled()
    {
        await using var disabledFactory = new DoItApiFactory();
        var disabledClient = await CreateAuthenticatedClientAsync(disabledFactory, "webpush-disabled");
        var disabled = await disabledClient.GetFromJsonAsync<WebPushConfigResponse>("/api/notifications/config");

        Assert.NotNull(disabled);
        Assert.False(disabled.Enabled);
        Assert.Null(disabled.PublicKey);

        await using var enabledFactory = new DoItApiFactory(enableWebPush: true);
        var enabledClient = await CreateAuthenticatedClientAsync(enabledFactory, "webpush-enabled");
        var enabled = await enabledClient.GetFromJsonAsync<WebPushConfigResponse>("/api/notifications/config");

        Assert.NotNull(enabled);
        Assert.True(enabled.Enabled);
        Assert.Equal("test-public-key", enabled.PublicKey);
    }

    [Fact]
    public async Task Subscriptions_AreUpsertedAndIsolatedByUser()
    {
        await using var factory = new DoItApiFactory();
        var firstClient = await CreateAuthenticatedClientAsync(factory, "webpush-owner");
        var secondClient = await CreateAuthenticatedClientAsync(factory, "webpush-other");
        const string endpoint = "https://push.example.test/subscription/one";

        var firstResponse = await firstClient.PostAsJsonAsync("/api/notifications/subscription", new PushSubscriptionRequest(endpoint, "p256dh-one", "auth-one", "Laptop"));
        firstResponse.EnsureSuccessStatusCode();
        var first = await firstResponse.Content.ReadFromJsonAsync<PushSubscriptionStatusResponse>();
        Assert.NotNull(first);
        Assert.True(first.IsActive);

        var upsertResponse = await firstClient.PostAsJsonAsync("/api/notifications/subscription", new PushSubscriptionRequest(endpoint, "p256dh-two", "auth-two", "Phone"));
        upsertResponse.EnsureSuccessStatusCode();
        var upserted = await upsertResponse.Content.ReadFromJsonAsync<PushSubscriptionStatusResponse>();
        Assert.NotNull(upserted);
        Assert.Equal(first.Id, upserted.Id);
        Assert.Equal("Phone", upserted.DeviceName);

        var foreignUpsert = await secondClient.PostAsJsonAsync("/api/notifications/subscription", new PushSubscriptionRequest(endpoint, "p256dh-other", "auth-other"));
        Assert.Equal(HttpStatusCode.Conflict, foreignUpsert.StatusCode);

        var foreignDelete = await secondClient.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/notifications/subscription")
        {
            Content = JsonContent.Create(new DeletePushSubscriptionRequest(endpoint))
        });
        Assert.Equal(HttpStatusCode.NoContent, foreignDelete.StatusCode);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DoItDbContext>();
            var stored = await db.PushSubscriptions.SingleAsync();
            Assert.Equal(first.Id, stored.Id);
            Assert.True(stored.IsActive);
            Assert.Equal("p256dh-two", stored.P256dh);
        }

        var delete = await firstClient.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/notifications/subscription")
        {
            Content = JsonContent.Create(new DeletePushSubscriptionRequest(null, first.Id))
        });
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DoItDbContext>();
            var stored = await db.PushSubscriptions.SingleAsync();
            Assert.False(stored.IsActive);
        }
    }

    [Fact]
    public async Task Subscriptions_RejectInvalidEndpointAndKeys()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory, "webpush-validation");

        var httpEndpoint = await client.PostAsJsonAsync("/api/notifications/subscription", new PushSubscriptionRequest("http://push.example.test/subscription", "p256dh", "auth"));
        var emptyKey = await client.PostAsJsonAsync("/api/notifications/subscription", new PushSubscriptionRequest("https://push.example.test/subscription", "", "auth"));

        Assert.Equal(HttpStatusCode.BadRequest, httpEndpoint.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, emptyKey.StatusCode);
    }

    [Fact]
    public async Task Dispatcher_SendsCalendarReminderAndDeduplicatesIt()
    {
        var now = new DateTimeOffset(2030, 1, 2, 12, 2, 0, TimeSpan.Zero);
        var sender = new FakeWebPushSender();
        await using var factory = new DoItApiFactory(now, sender, enableWebPush: true);
        var client = await CreateAuthenticatedClientAsync(factory, "webpush-dispatch");
        await RegisterSubscriptionAsync(client, "https://push.example.test/subscription/dispatch");
        var reminder = await CreateDueCalendarEventAsync(client, now, "Reunion de equipo");

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<INotificationDispatcher>();
            Assert.Equal(1, await dispatcher.DispatchAsync(CancellationToken.None));
            Assert.Equal(0, await dispatcher.DispatchAsync(CancellationToken.None));
        }

        Assert.Single(sender.Payloads);
        using var payload = JsonDocument.Parse(sender.Payloads[0]);
        Assert.Equal("Recordatorio: Reunion de equipo", payload.RootElement.GetProperty("title").GetString());
        Assert.Equal("/calendar", payload.RootElement.GetProperty("url").GetString());
        Assert.Equal("CalendarEventReminder", payload.RootElement.GetProperty("data").GetProperty("sourceType").GetString());
        Assert.Equal(reminder.Reminders[0].Id.ToString(), payload.RootElement.GetProperty("data").GetProperty("sourceId").GetString());

        await using var verificationScope = factory.Services.CreateAsyncScope();
        var db = verificationScope.ServiceProvider.GetRequiredService<DoItDbContext>();
        var delivery = await db.NotificationDeliveries.SingleAsync();
        Assert.Equal(NotificationDeliveryStatus.Sent, delivery.Status);
        Assert.Equal(1, delivery.AttemptCount);
    }

    [Fact]
    public async Task Dispatcher_DoesNotCreateOrSendAcknowledgedOrCancelledReminders()
    {
        var now = new DateTimeOffset(2030, 1, 2, 12, 2, 0, TimeSpan.Zero);
        var sender = new FakeWebPushSender();
        await using var factory = new DoItApiFactory(now, sender, enableWebPush: true);
        var client = await CreateAuthenticatedClientAsync(factory, "webpush-suppressed");
        await RegisterSubscriptionAsync(client, "https://push.example.test/subscription/suppressed");

        var acknowledged = await CreateDueCalendarEventAsync(client, now, "Ya visto");
        var acknowledgeResponse = await client.PostAsync($"/api/calendar/reminders/{acknowledged.Reminders[0].Id}/acknowledge", null);
        acknowledgeResponse.EnsureSuccessStatusCode();

        var cancelled = await CreateDueCalendarEventAsync(client, now, "Cancelado");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<DoItDbContext>();
            var storedEvent = await dbContext.CalendarEvents.SingleAsync(calendarEvent => calendarEvent.Id == cancelled.Id);
            storedEvent.IsCancelled = true;
            await dbContext.SaveChangesAsync();
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<INotificationDispatcher>();
            Assert.Equal(0, await dispatcher.DispatchAsync(CancellationToken.None));
        }

        Assert.Empty(sender.Payloads);
        await using var verificationScope = factory.Services.CreateAsyncScope();
        var db = verificationScope.ServiceProvider.GetRequiredService<DoItDbContext>();
        Assert.Empty(await db.NotificationDeliveries.ToListAsync());
    }

    [Fact]
    public async Task Dispatcher_DeactivatesSubscriptionOnGoneResponse()
    {
        var now = new DateTimeOffset(2030, 1, 2, 12, 0, 0, TimeSpan.Zero);
        var sender = new FakeWebPushSender
        {
            Result = WebPushSendResult.Failure("gone", 410)
        };
        await using var factory = new DoItApiFactory(now, sender, enableWebPush: true);
        var client = await CreateAuthenticatedClientAsync(factory, "webpush-gone");
        await RegisterSubscriptionAsync(client, "https://push.example.test/subscription/gone");
        await CreateDueCalendarEventAsync(client, now, "Suscripcion caducada");

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<INotificationDispatcher>();
            Assert.Equal(1, await dispatcher.DispatchAsync(CancellationToken.None));
        }

        await using var verificationScope = factory.Services.CreateAsyncScope();
        var db = verificationScope.ServiceProvider.GetRequiredService<DoItDbContext>();
        var subscription = await db.PushSubscriptions.SingleAsync();
        var delivery = await db.NotificationDeliveries.SingleAsync();
        Assert.False(subscription.IsActive);
        Assert.Equal(NotificationDeliveryStatus.Failed, delivery.Status);
        Assert.Null(delivery.NextAttemptAtUtc);
        Assert.Equal(3, delivery.AttemptCount);
    }

    private static async Task<HttpClient> CreateAuthenticatedClientAsync(DoItApiFactory factory, string username)
    {
        var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(username, username, "Password123!", "es"));
        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(auth);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return client;
    }

    private static async Task<PushSubscriptionStatusResponse> RegisterSubscriptionAsync(HttpClient client, string endpoint)
    {
        var response = await client.PostAsJsonAsync("/api/notifications/subscription", new PushSubscriptionRequest(endpoint, "p256dh", "auth", "Test device"));
        response.EnsureSuccessStatusCode();
        var subscription = await response.Content.ReadFromJsonAsync<PushSubscriptionStatusResponse>();
        Assert.NotNull(subscription);
        return subscription;
    }

    private static async Task<CalendarEventResponse> CreateDueCalendarEventAsync(HttpClient client, DateTimeOffset now, string title)
    {
        // The reminder is due two minutes before dispatch so the grouped Push bucket has closed.
        var start = now.AddMinutes(3);
        var createResponse = await client.PostAsJsonAsync("/api/calendar/events", new CreateCalendarEventRequest(
            title,
            null,
            null,
            start,
            start.AddHours(1),
            false,
            "UTC",
            [new CalendarReminderRequest(5)]));
        createResponse.EnsureSuccessStatusCode();
        var calendarEvent = await createResponse.Content.ReadFromJsonAsync<CalendarEventResponse>();
        Assert.NotNull(calendarEvent);
        return calendarEvent;
    }

    private sealed class FakeWebPushSender : IWebPushSender
    {
        public List<string> Payloads { get; } = [];
        public WebPushSendResult Result { get; set; } = WebPushSendResult.Success();

        public Task<WebPushSendResult> SendAsync(PushSubscription subscription, string payload, CancellationToken cancellationToken)
        {
            Payloads.Add(payload);
            return Task.FromResult(Result);
        }
    }
}
