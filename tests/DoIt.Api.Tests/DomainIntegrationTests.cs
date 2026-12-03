using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using DoIt.Api.Contracts.Requests;
using DoIt.Api.Contracts.Responses;

namespace DoIt.Api.Tests;

public sealed class DomainIntegrationTests
{
    [Fact]
    public async Task Zones_CreateListUpdateAndArchive()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);

        var createResponse = await client.PostAsJsonAsync("/api/zones", new CreateZoneRequest("Oficina", "Trabajo y estudio", "#2563eb", "desk", null));
        createResponse.EnsureSuccessStatusCode();
        var created = await createResponse.Content.ReadFromJsonAsync<ZoneResponse>();

        Assert.NotNull(created);
        Assert.Equal("Oficina", created.Name);
        Assert.Equal(0, created.SortOrder);

        var list = await client.GetFromJsonAsync<IReadOnlyList<ZoneResponse>>("/api/zones");
        Assert.NotNull(list);
        Assert.Single(list);

        var updateResponse = await client.PutAsJsonAsync($"/api/zones/{created.Id}", new UpdateZoneRequest("Despacho", "Actualizada", "#16a34a", "office", 3));
        updateResponse.EnsureSuccessStatusCode();
        var updated = await updateResponse.Content.ReadFromJsonAsync<ZoneResponse>();

        Assert.NotNull(updated);
        Assert.Equal("Despacho", updated.Name);
        Assert.Equal(3, updated.SortOrder);

        var archiveResponse = await client.DeleteAsync($"/api/zones/{created.Id}");
        Assert.Equal(HttpStatusCode.NoContent, archiveResponse.StatusCode);
    }

    [Fact]
    public async Task Zones_RejectBlankName()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);

        var response = await client.PostAsJsonAsync("/api/zones", new CreateZoneRequest(" ", null, null, null, null));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Tasks_CreateOneTimeTaskWithDefaultsAndZone()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var zone = await CreateZoneAsync(client);

        var task = await CreateTaskAsync(client, new CreateTaskRequest("Recoger escritorio", null, zone.Id, null, null, null, null, null, null));

        Assert.Equal("Recoger escritorio", task.Title);
        Assert.Equal(zone.Id, task.ZoneId);
        Assert.Equal("Personal", task.Scope);
        Assert.Equal("OneTime", task.TaskType);
        Assert.Equal("Normal", task.Importance);
        Assert.Equal("Easy", task.Complexity);
        Assert.Equal("Required", task.Obligation);
        Assert.NotNull(task.Schedule);
        Assert.Equal("Manual", task.Schedule.RecurrenceType);
        Assert.Equal("Dimmed", task.Schedule.UnavailableVisibilityMode);
    }

    [Fact]
    public async Task Tasks_RejectDuplicateTitleForSameUser()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        await CreateTaskAsync(client, new CreateTaskRequest("Dientes", null, null, null, null, null, null, null, null));

        var response = await client.PostAsJsonAsync("/api/tasks", new CreateTaskRequest(" dientes ", null, null, null, null, null, null, null, null));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Tasks_CreateDailyRoutineWithTimeWindow()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);

        var request = new CreateTaskRequest(
            "Dientes",
            null,
            null,
            "Personal",
            "Routine",
            "High",
            "VeryQuick",
            "Required",
            new TaskScheduleRequest("Daily", DateOnly.FromDateTime(DateTime.UtcNow), null, null, null, null, new TimeOnly(7, 0), new TimeOnly(23, 0), new TimeOnly(9, 0), "Hidden"));

        var task = await CreateTaskAsync(client, request);

        Assert.Equal("Routine", task.TaskType);
        Assert.Equal("High", task.Importance);
        Assert.Equal("VeryQuick", task.Complexity);
        Assert.Equal("Daily", task.Schedule?.RecurrenceType);
        Assert.Equal("Hidden", task.Schedule?.UnavailableVisibilityMode);
    }

    [Fact]
    public async Task Tasks_CreateSupportedObsidianRecurrences()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        var weekly = await CreateTaskAsync(client, new CreateTaskRequest("Epic Games Store", null, null, "Personal", "Routine", null, null, null, new TaskScheduleRequest("Weekday", today, null, DayOfWeek.Thursday, null, null, null, null, new TimeOnly(17, 0), "Dimmed", "Europe/Madrid")));
        var timesPerWeek = await CreateTaskAsync(client, new CreateTaskRequest("Japonés", null, null, "Personal", "Routine", null, null, null, new TaskScheduleRequest("TimesPerWeek", today, null, null, 3, null, null, null, null, "Dimmed")));
        var everyNDays = await CreateTaskAsync(client, new CreateTaskRequest("Limpiar robot", null, null, "Personal", "Routine", null, null, null, new TaskScheduleRequest("EveryNDays", today, null, null, null, 7, null, null, null, "Dimmed")));

        Assert.Equal("Weekday", weekly.Schedule?.RecurrenceType);
        Assert.Equal(DayOfWeek.Thursday, weekly.Schedule?.Weekday);
        Assert.Equal("TimesPerWeek", timesPerWeek.Schedule?.RecurrenceType);
        Assert.Equal(3, timesPerWeek.Schedule?.TimesPerWeek);
        Assert.Equal("EveryNDays", everyNDays.Schedule?.RecurrenceType);
        Assert.Equal(7, everyNDays.Schedule?.EveryNDays);
    }

    [Fact]
    public async Task Tasks_UpdateExistingTaskWithScheduleDoesNotFail()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var task = await CreateTaskAsync(client, new CreateTaskRequest("Epic Games", null, null, "Personal", "Routine", null, null, null, new TaskScheduleRequest("Weekday", DateOnly.FromDateTime(DateTime.UtcNow), null, DayOfWeek.Thursday, null, null, null, null, new TimeOnly(16, 0), "Dimmed", "Europe/Madrid")));

        var response = await client.PutAsJsonAsync($"/api/tasks/{task.Id}", new UpdateTaskRequest("Epic Games Store", null, null, "Personal", "Routine", null, null, null, new TaskScheduleRequest("Weekday", task.Schedule!.StartDate, null, DayOfWeek.Thursday, null, null, null, null, new TimeOnly(16, 0), "Dimmed", "Europe/Madrid")));

        response.EnsureSuccessStatusCode();
        var updated = await response.Content.ReadFromJsonAsync<TaskResponse>();
        Assert.NotNull(updated);
        Assert.Equal("Epic Games Store", updated.Title);
        Assert.Equal("Europe/Madrid", updated.Schedule?.TimeZoneId);
    }

    [Fact]
    public async Task Tasks_RejectInvalidSchedules()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);

        var weekdayResponse = await client.PostAsJsonAsync("/api/tasks", new CreateTaskRequest("Jueves", null, null, null, null, null, null, null, new TaskScheduleRequest("Weekday", null, null, null, null, null, null, null, null, null)));
        var everyNDaysResponse = await client.PostAsJsonAsync("/api/tasks", new CreateTaskRequest("Cada cero", null, null, null, null, null, null, null, new TaskScheduleRequest("EveryNDays", null, null, null, null, 0, null, null, null, null)));
        var timeWindowResponse = await client.PostAsJsonAsync("/api/tasks", new CreateTaskRequest("Ventana mal", null, null, null, null, null, null, null, new TaskScheduleRequest("Daily", null, null, null, null, null, new TimeOnly(20, 0), new TimeOnly(8, 0), null, null)));

        Assert.Equal(HttpStatusCode.BadRequest, weekdayResponse.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, everyNDaysResponse.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, timeWindowResponse.StatusCode);
    }

    [Fact]
    public async Task Tasks_ArchivedTaskCanBeRestored()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var task = await CreateTaskAsync(client, new CreateTaskRequest("Restaurar", null, null, null, null, null, null, null, null));

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/tasks/{task.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/tasks/{task.Id}/restore", null)).StatusCode);

        var tasks = await client.GetFromJsonAsync<IReadOnlyList<TaskResponse>>("/api/tasks");
        Assert.NotNull(tasks);
        Assert.False(tasks.Single(item => item.Id == task.Id).IsArchived);
    }

    [Fact]
    public async Task Tasks_ShowHouseToEveryone_ButKeepPersonalPrivateAndReadOnly()
    {
        await using var factory = new DoItApiFactory();
        var firstClient = await CreateAuthenticatedClientAsync(factory, "first");
        var secondClient = await CreateAuthenticatedClientAsync(factory, "second");
        var zone = await CreateZoneAsync(firstClient);

        await CreateTaskAsync(firstClient, new CreateTaskRequest("Privada", null, null, null, null, null, null, null, null));
        var house = await CreateTaskAsync(firstClient, new CreateTaskRequest(
            "Casa compartida",
            null,
            zone.Id,
            "House",
            "Routine",
            null,
            null,
            null,
            new TaskScheduleRequest("Daily", DateOnly.FromDateTime(DateTime.UtcNow), null, null, null, null, null, null, null, "Dimmed"),
            "Anyone"));

        var firstList = await firstClient.GetFromJsonAsync<IReadOnlyList<TaskResponse>>("/api/tasks");
        var secondList = await secondClient.GetFromJsonAsync<IReadOnlyList<TaskResponse>>("/api/tasks");

        Assert.NotNull(firstList);
        Assert.NotNull(secondList);
        Assert.Equal(2, firstList.Count);
        Assert.Single(secondList);
        Assert.Equal(house.Id, secondList[0].Id);
        Assert.Equal("Oficina", secondList[0].ZoneName);

        var forbiddenUpdate = await secondClient.PutAsJsonAsync($"/api/tasks/{house.Id}", new UpdateTaskRequest(
            "No editar",
            null,
            null,
            "House",
            "Routine",
            null,
            null,
            null,
            new TaskScheduleRequest("Daily", DateOnly.FromDateTime(DateTime.UtcNow), null, null, null, null, null, null, null, "Dimmed"),
            "Anyone"));
        Assert.Equal(HttpStatusCode.NotFound, forbiddenUpdate.StatusCode);

        var afterForbiddenUpdate = await firstClient.GetFromJsonAsync<IReadOnlyList<TaskResponse>>("/api/tasks");
        Assert.NotNull(afterForbiddenUpdate);
        Assert.Equal("Casa compartida", afterForbiddenUpdate.Single(task => task.Id == house.Id).Title);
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

    private static async Task<ZoneResponse> CreateZoneAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/zones", new CreateZoneRequest("Oficina", null, null, null, null));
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
