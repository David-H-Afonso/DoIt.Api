using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using DoIt.Api.Contracts.Requests;
using DoIt.Api.Contracts.Responses;

namespace DoIt.Api.Tests;

public sealed class CalendarIntegrationTests
{
    [Fact]
    public async Task User_CanCreateCalendarEventWithMultipleReminders()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var start = DateTimeOffset.UtcNow.AddDays(3).AddHours(2);

        var response = await client.PostAsJsonAsync("/api/calendar/events", new CreateCalendarEventRequest(
            "Palworld 1.0",
            "Preparar la partida",
            null,
            start,
            start.AddHours(2),
            false,
            "Europe/Madrid",
            [new CalendarReminderRequest(4320), new CalendarReminderRequest(60)]));

        response.EnsureSuccessStatusCode();
        var calendarEvent = await response.Content.ReadFromJsonAsync<CalendarEventResponse>();

        Assert.NotNull(calendarEvent);
        Assert.Equal("Palworld 1.0", calendarEvent.Title);
        Assert.Equal("Europe/Madrid", calendarEvent.TimeZoneId);
        Assert.Equal(2, calendarEvent.Reminders.Count);
        Assert.Equal(60, calendarEvent.Reminders[0].OffsetMinutes);
    }

    [Fact]
    public async Task User_CanUpdateCalendarEventWhenReminderOffsetIsKept()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var start = DateTimeOffset.UtcNow.AddDays(3).AddHours(2);

        var createResponse = await client.PostAsJsonAsync("/api/calendar/events", new CreateCalendarEventRequest(
            "Evento original",
            "Descripcion original",
            null,
            start,
            start.AddHours(2),
            false,
            "Europe/Madrid",
            [new CalendarReminderRequest(4320), new CalendarReminderRequest(60)]));
        createResponse.EnsureSuccessStatusCode();
        var created = await createResponse.Content.ReadFromJsonAsync<CalendarEventResponse>();
        Assert.NotNull(created);

        var updateResponse = await client.PutAsJsonAsync($"/api/calendar/events/{created.Id}", new UpdateCalendarEventRequest(
            "Evento editado",
            "Descripcion editada",
            null,
            start.AddMinutes(1),
            start.AddHours(2).AddMinutes(1),
            false,
            "Europe/Madrid",
            false,
            [new CalendarReminderRequest(1), new CalendarReminderRequest(60)]));

        updateResponse.EnsureSuccessStatusCode();
        var updated = await updateResponse.Content.ReadFromJsonAsync<CalendarEventResponse>();
        Assert.NotNull(updated);
        Assert.Equal("Evento editado", updated.Title);
        Assert.Equal([1, 60], updated.Reminders.Select(reminder => reminder.OffsetMinutes).ToArray());
    }

    [Fact]
    public async Task Calendar_RejectsDuplicateReminderOffsetsAndInvalidRange()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var start = DateTimeOffset.UtcNow.AddDays(1);

        var duplicateResponse = await client.PostAsJsonAsync("/api/calendar/events", new CreateCalendarEventRequest(
            "Duplicado", null, null, start, start.AddHours(1), false, "UTC", [new CalendarReminderRequest(60), new CalendarReminderRequest(60)]));
        var rangeResponse = await client.PostAsJsonAsync("/api/calendar/events", new CreateCalendarEventRequest(
            "Rango", null, null, start.AddHours(1), start, false, "UTC", null));

        Assert.Equal(HttpStatusCode.BadRequest, duplicateResponse.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, rangeResponse.StatusCode);
    }

    [Fact]
    public async Task Calendar_CanAcknowledgeReminderAndReadMonthlyReport()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var start = new DateTimeOffset(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 15, 12, 0, 0, TimeSpan.Zero);
        var createResponse = await client.PostAsJsonAsync("/api/calendar/events", new CreateCalendarEventRequest(
            "Informe mensual", null, null, start, start.AddHours(1), false, "UTC", [new CalendarReminderRequest(1440)]));
        createResponse.EnsureSuccessStatusCode();
        var created = await createResponse.Content.ReadFromJsonAsync<CalendarEventResponse>();
        Assert.NotNull(created);

        var acknowledgeResponse = await client.PostAsync($"/api/calendar/reminders/{created.Reminders[0].Id}/acknowledge", null);
        acknowledgeResponse.EnsureSuccessStatusCode();
        var report = await client.GetFromJsonAsync<CalendarMonthlyReportResponse>($"/api/calendar/reports/monthly?year={start.Year}&month={start.Month}&timeZoneId=UTC");

        Assert.NotNull(report);
        Assert.Equal(1, report.TotalEvents);
        Assert.Equal(1, report.AcknowledgedReminders);
    }

    private static async Task<HttpClient> CreateAuthenticatedClientAsync(DoItApiFactory factory)
    {
        var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest($"user-{Guid.NewGuid():N}", "Calendar user", "Password123!", "es"));
        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(auth);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return client;
    }
}
