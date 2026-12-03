using System.Net.Http.Headers;
using System.Net.Http.Json;
using DoIt.Api.Contracts.Requests;
using DoIt.Api.Contracts.Responses;

namespace DoIt.Api.Tests;

public sealed class TaskManagementIntegrationTests
{
    [Fact]
    public async Task Admin_CanConvertHouseTaskToPersonalForCreatorOrSelf()
    {
        await using var factory = new DoItApiFactory();
        var adminClient = factory.CreateClient();
        var adminAuth = await RegisterAsync(adminClient, "task-management-admin");
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminAuth.AccessToken);

        var creatorClient = factory.CreateClient();
        var creatorAuth = await RegisterAsync(creatorClient, "task-management-creator");
        creatorClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", creatorAuth.AccessToken);

        var creatorTask = await CreateHouseTaskAsync(creatorClient, "House to creator");
        var selfTask = await CreateHouseTaskAsync(creatorClient, "House to admin");

        var creatorResult = await adminClient.PutAsJsonAsync(
            $"/api/tasks/{creatorTask.Id}",
            ToUpdateRequest(creatorTask, "creator"));
        Assert.True(creatorResult.IsSuccessStatusCode, await creatorResult.Content.ReadAsStringAsync());
        var convertedForCreator = await creatorResult.Content.ReadFromJsonAsync<TaskResponse>();

        var selfResult = await adminClient.PutAsJsonAsync(
            $"/api/tasks/{selfTask.Id}",
            ToUpdateRequest(selfTask, "admin"));
        Assert.True(selfResult.IsSuccessStatusCode, await selfResult.Content.ReadAsStringAsync());
        var convertedForAdmin = await selfResult.Content.ReadFromJsonAsync<TaskResponse>();

        Assert.NotNull(convertedForCreator);
        Assert.Equal("Personal", convertedForCreator.Scope);
        Assert.Equal(creatorAuth.User.Id, convertedForCreator.CreatedByUserId);
        Assert.Equal([creatorAuth.User.Id], convertedForCreator.AssigneeIds);

        Assert.NotNull(convertedForAdmin);
        Assert.Equal("Personal", convertedForAdmin.Scope);
        Assert.Equal(adminAuth.User.Id, convertedForAdmin.CreatedByUserId);
        Assert.Equal([adminAuth.User.Id], convertedForAdmin.AssigneeIds);

        var creatorTasks = await creatorClient.GetFromJsonAsync<IReadOnlyList<TaskResponse>>("/api/tasks");
        Assert.NotNull(creatorTasks);
        Assert.Contains(creatorTasks, task => task.Id == creatorTask.Id);
        Assert.DoesNotContain(creatorTasks, task => task.Id == selfTask.Id);
    }

    private static async Task<TaskResponse> CreateHouseTaskAsync(HttpClient client, string title)
    {
        var response = await client.PostAsJsonAsync(
            "/api/tasks",
            new CreateTaskRequest(title, null, null, "House", "OneTime", null, null, null, null));
        response.EnsureSuccessStatusCode();
        var task = await response.Content.ReadFromJsonAsync<TaskResponse>();
        Assert.NotNull(task);
        return task;
    }

    private static UpdateTaskRequest ToUpdateRequest(TaskResponse task, string personalOwner) => new(
        task.Title,
        task.Description,
        task.ZoneId,
        "Personal",
        task.TaskType,
        task.Importance,
        task.Complexity,
        task.Obligation,
        task.Schedule is null
            ? null
            : new TaskScheduleRequest(
                task.Schedule.RecurrenceType,
                task.Schedule.StartDate,
                task.Schedule.EndDate,
                task.Schedule.Weekday,
                task.Schedule.TimesPerWeek,
                task.Schedule.EveryNDays,
                task.Schedule.AvailableFromTime,
                task.Schedule.AvailableUntilTime,
                task.Schedule.RecommendedTime,
                task.Schedule.UnavailableVisibilityMode,
                task.Schedule.TimeZoneId,
                task.Schedule.WeekOfMonth,
                task.Schedule.Interval,
                task.Schedule.ExtendsUntilNextOccurrence),
        "SingleUser",
        [],
        personalOwner);

    private static async Task<AuthResponse> RegisterAsync(HttpClient client, string username)
    {
        var response = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(username, username, "Password123!", "es"));
        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(auth);
        return auth;
    }
}
