using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using DoIt.Api.Common;
using DoIt.Api.Contracts.Requests;
using DoIt.Api.Contracts.Responses;

namespace DoIt.Api.Tests;

public sealed class NowIntegrationTests
{
    [Fact]
    public async Task Now_RequiresAuth()
    {
        await using var factory = new DoItApiFactory();
        var client = factory.CreateClient();

        var response = await client.GetAsync("/api/now");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Now_GroupsApplicableTasksByZoneAndAvailability()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var zone = await CreateZoneAsync(client, "Cocina");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var currentTime = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneHelper.Find("Europe/Madrid")));

        await CreateTaskAsync(client, new CreateTaskRequest("Fregar", null, zone.Id, "Personal", "Routine", null, null, null, new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, new TimeOnly(9, 0), "Dimmed", "Europe/Madrid")));
        await CreateTaskAsync(client, new CreateTaskRequest("Compra puntual", null, null, "Personal", "OneTime", null, null, null, new TaskScheduleRequest("Manual", today, null, null, null, null, null, null, null, "Dimmed", "Europe/Madrid")));
        await CreateTaskAsync(client, new CreateTaskRequest("Luego visible", null, zone.Id, "Personal", "Routine", null, null, null, new TaskScheduleRequest("Daily", today, null, null, null, null, currentTime.AddHours(1), null, null, "Dimmed", "Europe/Madrid")));
        await CreateTaskAsync(client, new CreateTaskRequest("Luego oculta", null, zone.Id, "Personal", "Routine", null, null, null, new TaskScheduleRequest("Daily", today, null, null, null, null, currentTime.AddHours(1), null, null, "Hidden", "Europe/Madrid")));
        await CreateTaskAsync(client, new CreateTaskRequest("Vencida", null, zone.Id, "Personal", "Routine", null, null, null, new TaskScheduleRequest("Daily", today, null, null, null, null, null, currentTime.AddHours(-1), null, "Dimmed", "Europe/Madrid")));
        await CreateTaskAsync(client, new CreateTaskRequest("Futura", null, zone.Id, "Personal", "OneTime", null, null, null, new TaskScheduleRequest("Manual", today.AddDays(1), null, null, null, null, null, null, null, "Dimmed", "Europe/Madrid")));

        var now = await client.GetFromJsonAsync<NowResponse>($"/api/now?scope=me&date={today:yyyy-MM-dd}");

        Assert.NotNull(now);
        Assert.Equal("me", now.Scope);
        Assert.Equal(4, now.Progress.Total);
        Assert.Contains(now.Zones, candidate => candidate.ZoneId == zone.Id && candidate.ZoneName == "Cocina");
        Assert.Contains(now.Zones, candidate => candidate.ZoneId is null && candidate.ZoneName == "General");

        var kitchen = now.Zones.Single(candidate => candidate.ZoneId == zone.Id);
        Assert.Contains(kitchen.Available, task => task.Title == "Fregar");
        Assert.NotEqual(Guid.Empty, kitchen.Available.Single(task => task.Title == "Fregar").OccurrenceId);
        Assert.Contains(now.Upcoming, task => task.Title == "Luego visible" && task.AvailableFromTime is not null && task.OccurrenceDate == today);
        Assert.Contains(kitchen.Overdue, task => task.Title == "Vencida" && task.AvailableUntilTime is not null);
        Assert.DoesNotContain(now.Upcoming, task => task.Title == "Luego oculta");
        Assert.DoesNotContain(kitchen.Available, task => task.Title == "Futura");
    }

    [Fact]
    public async Task Now_DoesNotMarkOneTimeTaskWithoutDeadlineAsOverdue()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var yesterday = today.AddDays(-1);

        await CreateTaskAsync(client, new CreateTaskRequest("Puntual pendiente", null, null, "Personal", "OneTime", null, null, null, new TaskScheduleRequest("Manual", yesterday, null, null, null, null, null, null, null, "Dimmed")));

        var now = await client.GetFromJsonAsync<NowResponse>($"/api/now?scope=me&date={today:yyyy-MM-dd}");

        Assert.NotNull(now);
        Assert.Contains(now.Zones.SelectMany(zone => zone.Available), task => task.Title == "Puntual pendiente");
    }

    [Fact]
    public async Task Now_MarksOneTimeTaskWithDeadlineAsOverdue()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var yesterday = today.AddDays(-1);

        await CreateTaskAsync(client, new CreateTaskRequest("Puntual con límite", null, null, "Personal", "OneTime", null, null, null,
            new TaskScheduleRequest("Manual", yesterday, null, null, null, null, null, TimeOnly.MinValue, null, "Dimmed")));

        var now = await client.GetFromJsonAsync<NowResponse>($"/api/now?scope=me&date={today:yyyy-MM-dd}");

        Assert.NotNull(now);
        Assert.Contains(now.Zones.SelectMany(zone => zone.Overdue), task => task.Title == "Puntual con límite");
    }

    [Fact]
    public async Task TimesPerWeek_AllowsFlexibleDaysUntilTheWeeklyTargetBecomesImpossible()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var monday = today.AddDays(-((int)today.DayOfWeek + 6) % 7).AddDays(-7);
        var finalDay = monday.AddDays(6);
        var task = await CreateTaskAsync(client, new CreateTaskRequest("Estudiar Japonés", null, null, "Personal", "Routine", null, null, null, new TaskScheduleRequest("TimesPerWeek", monday, null, null, 3, null, null, null, null, "Dimmed")));

        var mondayNow = await client.GetFromJsonAsync<NowResponse>($"/api/now?scope=me&date={monday:yyyy-MM-dd}");
        Assert.NotNull(mondayNow);
        var mondayOccurrence = mondayNow.Zones.SelectMany(zone => zone.Available).Single(item => item.Id == task.Id).OccurrenceId;
        var completeResponse = await client.PostAsync($"/api/occurrences/{mondayOccurrence}/complete", null);
        completeResponse.EnsureSuccessStatusCode();

        var finalDayNow = await client.GetFromJsonAsync<NowResponse>($"/api/now?scope=me&date={finalDay:yyyy-MM-dd}");
        Assert.NotNull(finalDayNow);
        var weeklyItem = finalDayNow.Zones.SelectMany(zone => zone.Available).Single(item => item.Id == task.Id);
        Assert.Equal("Pending", weeklyItem.OccurrenceStatus);

        var notTodayResponse = await client.PostAsync($"/api/occurrences/{weeklyItem.OccurrenceId}/not-applicable", null);
        notTodayResponse.EnsureSuccessStatusCode();

        var finalDayReview = await client.GetFromJsonAsync<ReviewResponse>($"/api/review/{finalDay:yyyy-MM-dd}");
        Assert.NotNull(finalDayReview);
        Assert.DoesNotContain(finalDayReview.Pending, item => item.TaskId == task.Id);

        var nextWeek = await client.GetFromJsonAsync<NowResponse>($"/api/now?scope=me&date={finalDay.AddDays(1):yyyy-MM-dd}");
        Assert.NotNull(nextWeek);
        Assert.Contains(nextWeek.Zones.SelectMany(zone => zone.Available), item => item.Id == task.Id);
    }

    [Fact]
    public async Task OccurrenceActions_UpdateStatusAndProgressWithUndo()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await CreateTaskAsync(client, new CreateTaskRequest("Fregar", null, null, "Personal", "Routine", null, null, null, new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed")));

        var initial = await client.GetFromJsonAsync<NowResponse>("/api/now?scope=me");
        Assert.NotNull(initial);
        var occurrenceId = initial.Zones.Single().Available.Single().OccurrenceId;

        var completeResponse = await client.PostAsync($"/api/occurrences/{occurrenceId}/complete", null);
        completeResponse.EnsureSuccessStatusCode();
        var completed = await completeResponse.Content.ReadFromJsonAsync<OccurrenceActionResponse>();
        Assert.NotNull(completed);
        Assert.Equal("Done", completed.Status);

        var afterComplete = await client.GetFromJsonAsync<NowResponse>("/api/now?scope=me");
        Assert.NotNull(afterComplete);
        Assert.Equal(1, afterComplete.Progress.Done);
        Assert.Equal(0, afterComplete.Progress.Pending);
        Assert.Empty(afterComplete.Zones.Single().Available);
        Assert.Contains(afterComplete.Zones.Single().Completed, task => task.Title == "Fregar");

        var duplicateResponse = await client.PostAsync($"/api/occurrences/{occurrenceId}/complete", null);
        duplicateResponse.EnsureSuccessStatusCode();

        var undoResponse = await client.PostAsync($"/api/occurrences/{occurrenceId}/undo", null);
        undoResponse.EnsureSuccessStatusCode();
        var undone = await undoResponse.Content.ReadFromJsonAsync<OccurrenceActionResponse>();
        Assert.NotNull(undone);
        Assert.Equal("Pending", undone.Status);

        var afterUndo = await client.GetFromJsonAsync<NowResponse>("/api/now?scope=me");
        Assert.NotNull(afterUndo);
        Assert.Equal(0, afterUndo.Progress.Done);
        Assert.Equal(1, afterUndo.Progress.Pending);
        Assert.Single(afterUndo.Zones.Single().Available);
    }

    [Fact]
    public async Task CompletedOverdueOccurrenceAppearsOnlyInCompleted()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var task = await CreateTaskAsync(client, new CreateTaskRequest(
            "Desayuno gatos",
            null,
            null,
            "Personal",
            "Routine",
            null,
            null,
            null,
            new TaskScheduleRequest("Daily", today, null, null, null, null, null, TimeOnly.MinValue, null, "Dimmed")));

        var initial = await client.GetFromJsonAsync<NowResponse>("/api/now?scope=me");
        Assert.NotNull(initial);
        var occurrence = initial.Zones.SelectMany(zone => zone.Overdue).Single(item => item.Id == task.Id);

        var complete = await client.PostAsync($"/api/occurrences/{occurrence.OccurrenceId}/complete", null);
        complete.EnsureSuccessStatusCode();

        var afterComplete = await client.GetFromJsonAsync<NowResponse>("/api/now?scope=me");
        Assert.NotNull(afterComplete);
        Assert.DoesNotContain(afterComplete.Zones.SelectMany(zone => zone.Overdue), item => item.Id == task.Id);
        Assert.Single(afterComplete.Zones.SelectMany(zone => zone.Completed), item => item.Id == task.Id);
    }

    [Fact]
    public async Task Tasks_IncludeTheCurrentRecurringOccurrenceAfterCompletion()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var timeZoneId = "UTC";
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneHelper.Find(timeZoneId)).Date);
        var task = await CreateTaskAsync(client, new CreateTaskRequest(
            "Diaria",
            null,
            null,
            "Personal",
            "Routine",
            null,
            null,
            null,
            new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed", timeZoneId)));

        var initial = await client.GetFromJsonAsync<IReadOnlyList<TaskResponse>>("/api/tasks");
        Assert.NotNull(initial);
        var initialTask = initial.Single(item => item.Id == task.Id);
        Assert.Equal(today, initialTask.OccurrenceDate);
        Assert.Equal("Pending", initialTask.OccurrenceStatus);
        Assert.NotNull(initialTask.OccurrenceId);

        var complete = await client.PostAsync($"/api/occurrences/{initialTask.OccurrenceId}/complete", null);
        complete.EnsureSuccessStatusCode();

        var afterComplete = await client.GetFromJsonAsync<IReadOnlyList<TaskResponse>>("/api/tasks");
        Assert.NotNull(afterComplete);
        var completedTask = afterComplete.Single(item => item.Id == task.Id);
        Assert.Equal(initialTask.OccurrenceId, completedTask.OccurrenceId);
        Assert.Equal(today, completedTask.OccurrenceDate);
        Assert.Equal("Done", completedTask.OccurrenceStatus);
        Assert.NotNull(completedTask.OccurrenceCompletedAt);
    }

    [Fact]
    public async Task Tasks_DoNotCreateCurrentOccurrenceBeforeFutureStartDate()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var future = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(2);
        var task = await CreateTaskAsync(client, new CreateTaskRequest("Empieza después", null, null, "Personal", "Routine", null, null, null,
            new TaskScheduleRequest("Daily", future, null, null, null, null, null, null, null, "Dimmed")));

        var tasks = await client.GetFromJsonAsync<IReadOnlyList<TaskResponse>>("/api/tasks");

        Assert.NotNull(tasks);
        Assert.Null(tasks.Single(item => item.Id == task.Id).OccurrenceId);
    }

    [Fact]
    public async Task OccurrenceActions_HandleMissedNotApplicableAndOwnership()
    {
        await using var factory = new DoItApiFactory();
        var owner = await CreateAuthenticatedClientAsync(factory, "owner");
        var other = await CreateAuthenticatedClientAsync(factory, "other");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await CreateTaskAsync(owner, new CreateTaskRequest("Basura", null, null, "Personal", "Routine", null, null, null, new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed")));

        var now = await owner.GetFromJsonAsync<NowResponse>("/api/now?scope=me");
        Assert.NotNull(now);
        var occurrenceId = now.Zones.Single().Available.Single().OccurrenceId;

        var otherResponse = await other.PostAsync($"/api/occurrences/{occurrenceId}/miss", null);
        Assert.Equal(HttpStatusCode.NotFound, otherResponse.StatusCode);

        var missResponse = await owner.PostAsync($"/api/occurrences/{occurrenceId}/miss", null);
        missResponse.EnsureSuccessStatusCode();
        var missed = await missResponse.Content.ReadFromJsonAsync<OccurrenceActionResponse>();
        Assert.NotNull(missed);
        Assert.Equal("Missed", missed.Status);

        var notApplicableResponse = await owner.PostAsync($"/api/occurrences/{occurrenceId}/not-applicable", null);
        notApplicableResponse.EnsureSuccessStatusCode();
        var notApplicable = await notApplicableResponse.Content.ReadFromJsonAsync<OccurrenceActionResponse>();
        Assert.NotNull(notApplicable);
        Assert.Equal("NotApplicable", notApplicable.Status);
    }

    [Fact]
    public async Task CompletingOneTimeTaskArchivesItAndUndoRestoresIt()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var task = await CreateTaskAsync(client, new CreateTaskRequest("Puntual", null, null, "Personal", "OneTime", null, null, null, new TaskScheduleRequest("Manual", today, null, null, null, null, null, null, null, "Dimmed")));

        var now = await client.GetFromJsonAsync<NowResponse>("/api/now?scope=me");
        Assert.NotNull(now);
        var occurrenceId = now.Zones.SelectMany(zone => zone.Available).Single(taskItem => taskItem.Id == task.Id).OccurrenceId;

        var complete = await client.PostAsync($"/api/occurrences/{occurrenceId}/complete", null);
        complete.EnsureSuccessStatusCode();
        var archived = await client.GetFromJsonAsync<IReadOnlyList<TaskResponse>>("/api/tasks");
        Assert.NotNull(archived);
        Assert.True(archived.Single(item => item.Id == task.Id).IsArchived);

        var undo = await client.PostAsync($"/api/occurrences/{occurrenceId}/undo", null);
        undo.EnsureSuccessStatusCode();
        var restored = await client.GetFromJsonAsync<IReadOnlyList<TaskResponse>>("/api/tasks");
        Assert.NotNull(restored);
        Assert.False(restored.Single(item => item.Id == task.Id).IsArchived);
    }

    [Fact]
    public async Task Now_DoesNotExposeOccurrencesFromFutureDates()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var saturday = today.AddDays(7);

        await CreateTaskAsync(client, new CreateTaskRequest("Raparme", null, null, "Personal", "Routine", null, null, null, new TaskScheduleRequest("Weekly", saturday, null, null, null, null, null, null, null, "Dimmed", "Europe/Madrid")));

        var upcoming = await client.GetFromJsonAsync<NowResponse>("/api/now?scope=me");
        Assert.NotNull(upcoming);
        Assert.Empty(upcoming.Upcoming);
    }

    [Fact]
    public async Task ExtendingRecurringTaskCarriesPendingOccurrenceUntilTheNextScheduledDate()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var previousSaturday = today.AddDays(-((int)today.DayOfWeek + 1) % 7).AddDays(-7);
        if (previousSaturday >= today)
        {
            previousSaturday = previousSaturday.AddDays(-7);
        }

        var task = await CreateTaskAsync(client, new CreateTaskRequest(
            "Raparme con extensión",
            null,
            null,
            "Personal",
            "Routine",
            null,
            null,
            null,
            new TaskScheduleRequest("Weekly", previousSaturday, null, null, null, null, null, null, null, "Dimmed", "UTC", null, null, true)));
        var untouchedTask = await CreateTaskAsync(client, new CreateTaskRequest(
            "Raparme con extensión sin hacer",
            null,
            null,
            "Personal",
            "Routine",
            null,
            null,
            null,
            new TaskScheduleRequest("Weekly", previousSaturday, null, null, null, null, null, null, null, "Dimmed", "UTC", null, null, true)));

        var sunday = await client.GetFromJsonAsync<NowResponse>($"/api/now?scope=me&date={previousSaturday.AddDays(1):yyyy-MM-dd}");
        Assert.NotNull(sunday);
        var carried = sunday.Zones.SelectMany(zone => zone.Available).Single(item => item.Id == task.Id);
        Assert.Equal(previousSaturday, carried.OccurrenceDate);

        var complete = await client.PostAsync($"/api/occurrences/{carried.OccurrenceId}/complete", null);
        complete.EnsureSuccessStatusCode();

        var nextSaturday = await client.GetFromJsonAsync<NowResponse>($"/api/now?scope=me&date={previousSaturday.AddDays(7):yyyy-MM-dd}");
        Assert.NotNull(nextSaturday);
        var nextOccurrence = nextSaturday.Zones.SelectMany(zone => zone.Available).Single(item => item.Id == task.Id);
        Assert.Equal(previousSaturday.AddDays(7), nextOccurrence.OccurrenceDate);
        Assert.NotEqual(carried.OccurrenceId, nextOccurrence.OccurrenceId);

        var previousReview = await client.GetFromJsonAsync<ReviewResponse>($"/api/review/{previousSaturday:yyyy-MM-dd}");
        Assert.NotNull(previousReview);
        Assert.DoesNotContain(previousReview.Pending, item => item.TaskId == task.Id);
        Assert.DoesNotContain(previousReview.Missed, item => item.TaskId == task.Id);
        Assert.DoesNotContain(previousReview.Pending, item => item.TaskId == untouchedTask.Id);
        Assert.DoesNotContain(previousReview.Missed, item => item.TaskId == untouchedTask.Id);
    }

    [Fact]
    public async Task RecurringTaskCanBeCompletedEarlyWithoutAppearingInNowBeforeItsDate()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var daysUntilSaturday = ((int)DayOfWeek.Saturday - (int)today.DayOfWeek + 7) % 7;
        var saturday = today.AddDays(daysUntilSaturday == 0 ? 7 : daysUntilSaturday);
        var task = await CreateTaskAsync(client, new CreateTaskRequest(
            "Raparme",
            null,
            null,
            "Personal",
            "Routine",
            null,
            null,
            null,
            new TaskScheduleRequest("Weekly", saturday, null, null, null, null, null, null, null, "Dimmed", "UTC")));

        var before = await client.GetFromJsonAsync<NowResponse>($"/api/now?scope=me&date={today:yyyy-MM-dd}");
        Assert.NotNull(before);
        Assert.DoesNotContain(before.Zones.SelectMany(zone => zone.Available), item => item.Id == task.Id);
        Assert.DoesNotContain(before.Zones.SelectMany(zone => zone.Completed), item => item.Id == task.Id);

        var tasks = await client.GetFromJsonAsync<IReadOnlyList<TaskResponse>>("/api/tasks");
        Assert.NotNull(tasks);
        var listedTask = tasks.Single(item => item.Id == task.Id);
        Assert.NotNull(listedTask.UpcomingOccurrence);
        Assert.Equal(saturday, listedTask.UpcomingOccurrence!.Date);

        var completeEarly = await client.PostAsync($"/api/occurrences/{listedTask.UpcomingOccurrence.Id}/complete-early", null);
        completeEarly.EnsureSuccessStatusCode();

        var afterEarly = await client.GetFromJsonAsync<NowResponse>($"/api/now?scope=me&date={today:yyyy-MM-dd}");
        Assert.NotNull(afterEarly);
        Assert.DoesNotContain(afterEarly.Zones.SelectMany(zone => zone.Available), item => item.Id == task.Id);
        Assert.DoesNotContain(afterEarly.Zones.SelectMany(zone => zone.Completed), item => item.Id == task.Id);

        var saturdayNow = await client.GetFromJsonAsync<NowResponse>($"/api/now?scope=me&date={saturday:yyyy-MM-dd}");
        Assert.NotNull(saturdayNow);
        var completed = saturdayNow.Zones.SelectMany(zone => zone.Completed).Single(item => item.Id == task.Id);
        Assert.Equal("Done", completed.OccurrenceStatus);
        Assert.Equal("Early", completed.CompletionTiming);
    }

    [Fact]
    public async Task CompletingAnUpcomingOccurrenceIsRejectedThroughTheNormalEndpoint()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var nextWeek = today.AddDays(7);
        var task = await CreateTaskAsync(client, new CreateTaskRequest("Siguiente semana", null, null, "Personal", "Routine", null, null, null,
            new TaskScheduleRequest("Weekly", nextWeek, null, null, null, null, null, null, null, "Dimmed", "UTC")));
        var tasks = await client.GetFromJsonAsync<IReadOnlyList<TaskResponse>>("/api/tasks");
        Assert.NotNull(tasks);
        var upcoming = tasks.Single(item => item.Id == task.Id).UpcomingOccurrence;
        Assert.NotNull(upcoming);

        var response = await client.PostAsync($"/api/occurrences/{upcoming!.Id}/complete", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task SnoozingMovesATaskToUpcomingAndCanBeCancelled()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var task = await CreateTaskAsync(client, new CreateTaskRequest(
            "Posponer tarea",
            null,
            null,
            "Personal",
            "Routine",
            null,
            null,
            null,
            new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed", "UTC")));

        var initial = await client.GetFromJsonAsync<NowResponse>("/api/now?scope=me");
        Assert.NotNull(initial);
        var occurrence = initial.Zones.SelectMany(zone => zone.Available).Single(item => item.Id == task.Id);

        var snoozeResponse = await client.PostAsJsonAsync($"/api/occurrences/{occurrence.OccurrenceId}/snooze", new SnoozeOccurrenceRequest("1h"));
        snoozeResponse.EnsureSuccessStatusCode();
        var snooze = await snoozeResponse.Content.ReadFromJsonAsync<OccurrenceSnoozeResponse>();
        Assert.NotNull(snooze);
        Assert.True(snooze.SnoozedUntilUtc > DateTime.UtcNow);

        var snoozed = await client.GetFromJsonAsync<NowResponse>("/api/now?scope=me");
        Assert.NotNull(snoozed);
        var upcoming = Assert.Single(snoozed.Upcoming, item => item.Id == task.Id);
        Assert.Equal("upcoming", upcoming.Status);
        Assert.NotNull(upcoming.SnoozedUntilUtc);

        var cancelResponse = await client.DeleteAsync($"/api/occurrences/{occurrence.OccurrenceId}/snooze");
        Assert.Equal(HttpStatusCode.NoContent, cancelResponse.StatusCode);

        var restored = await client.GetFromJsonAsync<NowResponse>("/api/now?scope=me");
        Assert.NotNull(restored);
        Assert.Contains(restored.Zones.SelectMany(zone => zone.Available), item => item.Id == task.Id);
    }

    [Fact]
    public async Task SnoozeDoesNotCarryToTheNextRecurringOccurrence()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var tomorrow = today.AddDays(1);
        var task = await CreateTaskAsync(client, new CreateTaskRequest(
            "Nueva iteración",
            null,
            null,
            "Personal",
            "Routine",
            null,
            null,
            null,
            new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed", "UTC")));

        var initial = await client.GetFromJsonAsync<NowResponse>("/api/now?scope=me");
        Assert.NotNull(initial);
        var occurrence = initial.Zones.SelectMany(zone => zone.Available).Single(item => item.Id == task.Id);
        (await client.PostAsJsonAsync($"/api/occurrences/{occurrence.OccurrenceId}/snooze", new SnoozeOccurrenceRequest("tomorrow"))).EnsureSuccessStatusCode();

        var hiddenToday = await client.GetFromJsonAsync<NowResponse>("/api/now?scope=me");
        Assert.NotNull(hiddenToday);
        Assert.DoesNotContain(hiddenToday.Zones.SelectMany(zone => zone.Available), item => item.Id == task.Id);
        Assert.DoesNotContain(hiddenToday.Upcoming, item => item.Id == task.Id);

        var nextDay = await client.GetFromJsonAsync<NowResponse>($"/api/now?scope=me&date={tomorrow:yyyy-MM-dd}");
        Assert.NotNull(nextDay);
        var nextOccurrence = Assert.Single(nextDay.Zones.SelectMany(zone => zone.Available), item => item.Id == task.Id);
        Assert.NotEqual(occurrence.OccurrenceId, nextOccurrence.OccurrenceId);
        Assert.Null(nextOccurrence.SnoozedUntilUtc);
    }

    [Fact]
    public async Task UpdatingAvailabilityStartAllowsCompletionBeforeTheOriginalStartTime()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var task = await CreateTaskAsync(client, new CreateTaskRequest(
            "Tarea adelantada",
            null,
            null,
            "Personal",
            "Routine",
            null,
            null,
            null,
            new TaskScheduleRequest("Daily", today, null, null, null, null, new TimeOnly(23, 59, 59), null, null, "Dimmed", "UTC")));

        var updateResponse = await client.PutAsJsonAsync($"/api/tasks/{task.Id}", new UpdateTaskRequest(
            task.Title,
            null,
            null,
            "Personal",
            "Routine",
            null,
            null,
            null,
            new TaskScheduleRequest("Daily", today, null, null, null, null, TimeOnly.MinValue, null, null, "Dimmed", "UTC")));
        updateResponse.EnsureSuccessStatusCode();

        var now = await client.GetFromJsonAsync<NowResponse>("/api/now?scope=me");
        Assert.NotNull(now);
        var occurrence = now.Zones.SelectMany(zone => zone.Available).Single(item => item.Id == task.Id);

        var completeResponse = await client.PostAsync($"/api/occurrences/{occurrence.OccurrenceId}/complete", null);

        completeResponse.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task MonthlyOrdinalWeekdaySchedulesTheRequestedWeekday()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var firstOfNextMonth = new DateOnly(today.Year, today.Month, 1).AddMonths(1);

        await CreateTaskAsync(client, new CreateTaskRequest("Humble Choice", null, null, "Personal", "Routine", null, null, null, new TaskScheduleRequest("MonthlyOrdinalWeekday", firstOfNextMonth, null, DayOfWeek.Tuesday, null, null, null, null, new TimeOnly(19, 0), "Dimmed", "Europe/Madrid", 1)));

        var statistics = await client.GetFromJsonAsync<StatisticsResponse>($"/api/statistics?from={firstOfNextMonth:yyyy-MM-dd}&to={firstOfNextMonth.AddMonths(1).AddDays(-1):yyyy-MM-dd}&groupBy=day");

        Assert.NotNull(statistics);
        Assert.Equal(1, statistics.Summary.Scheduled);
        Assert.Equal(DayOfWeek.Tuesday, new DateTime(statistics.Tasks.Single().Occurrences.Single().ScheduledDate.Year, statistics.Tasks.Single().Occurrences.Single().ScheduledDate.Month, statistics.Tasks.Single().Occurrences.Single().ScheduledDate.Day).DayOfWeek);
        Assert.InRange(statistics.Tasks.Single().Occurrences.Single().ScheduledDate.Day, 1, 7);
    }

    [Fact]
    public async Task MonthlySchedulesClampDayToLastDayWithoutShiftingTheAnchor()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var start = new DateOnly(2026, 1, 31);
        await CreateTaskAsync(client, new CreateTaskRequest("Cierre mensual", null, null, "Personal", "Routine", null, null, null,
            new TaskScheduleRequest("Monthly", start, null, null, null, null, null, null, null, "Dimmed")));

        var statistics = await client.GetFromJsonAsync<StatisticsResponse>("/api/statistics?from=2026-02-01&to=2026-04-30&groupBy=day");

        Assert.NotNull(statistics);
        Assert.Equal([new DateOnly(2026, 2, 28), new DateOnly(2026, 3, 31), new DateOnly(2026, 4, 30)], statistics.Tasks.Single().Occurrences.Select(item => item.ScheduledDate).ToArray());
    }

    [Fact]
    public async Task LongWeekAndLeapYearIntervalsUseTheStartDateAnchor()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        await CreateTaskAsync(client, new CreateTaskRequest("Cada 38 semanas", null, null, "Personal", "Routine", null, null, null,
            new TaskScheduleRequest("EveryNWeeks", new DateOnly(2025, 1, 1), null, null, null, null, null, null, null, "Dimmed", "UTC", null, 38)));
        await CreateTaskAsync(client, new CreateTaskRequest("Anual 29 febrero", null, null, "Personal", "Routine", null, null, null,
            new TaskScheduleRequest("EveryNYears", new DateOnly(2024, 2, 29), null, null, null, null, null, null, null, "Dimmed", "UTC", null, 1)));

        var statistics = await client.GetFromJsonAsync<StatisticsResponse>("/api/statistics?from=2025-01-01&to=2025-09-30&groupBy=day");

        Assert.NotNull(statistics);
        Assert.Contains(statistics.Tasks.Single(task => task.Title == "Anual 29 febrero").Occurrences, occurrence => occurrence.ScheduledDate == new DateOnly(2025, 2, 28));
        var longIntervalDates = statistics.Tasks.Single(task => task.Title == "Cada 38 semanas").Occurrences.Select(occurrence => occurrence.ScheduledDate).ToArray();
        Assert.Contains(new DateOnly(2025, 1, 1), longIntervalDates);
        Assert.Contains(new DateOnly(2025, 9, 24), longIntervalDates);
    }

    [Fact]
    public async Task Now_AppliesBasicScopeFilter()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        await CreateTaskAsync(client, new CreateTaskRequest("Personal", null, null, "Personal", "Routine", null, null, null, new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed")));
        await CreateTaskAsync(client, new CreateTaskRequest("Casa", null, null, "House", "Routine", null, null, null, new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed")));

        var me = await client.GetFromJsonAsync<NowResponse>("/api/now?scope=me");
        var house = await client.GetFromJsonAsync<NowResponse>("/api/now?scope=house");
        var all = await client.GetFromJsonAsync<NowResponse>("/api/now?scope=all");

        Assert.NotNull(me);
        Assert.NotNull(house);
        Assert.NotNull(all);
        var meTitles = me.Zones.SelectMany(zone => zone.Available).Select(task => task.Title).ToList();
        Assert.Contains("Personal", meTitles);
        Assert.Contains("Casa", meTitles);
        Assert.Single(house.Zones.SelectMany(zone => zone.Available));
        Assert.Equal("Casa", house.Zones.SelectMany(zone => zone.Available).Single().Title);
        Assert.Equal(2, all.Progress.Total);
    }

    private static async Task<HttpClient> CreateAuthenticatedClientAsync(DoItApiFactory factory, string username = "admin")
    {
        var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(username, username, "Password123!", "es"));
        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(auth);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return client;
    }

    private static async Task<ZoneResponse> CreateZoneAsync(HttpClient client, string name)
    {
        var response = await client.PostAsJsonAsync("/api/zones", new CreateZoneRequest(name, null, null, null, null));
        response.EnsureSuccessStatusCode();
        var zone = await response.Content.ReadFromJsonAsync<ZoneResponse>();
        Assert.NotNull(zone);
        return zone;
    }

    private static async Task<TaskResponse> CreateTaskAsync(HttpClient client, CreateTaskRequest request)
    {
        var response = await client.PostAsJsonAsync("/api/tasks", request);
        response.EnsureSuccessStatusCode();
        var task = await response.Content.ReadFromJsonAsync<TaskResponse>();
        Assert.NotNull(task);
        return task;
    }
}
