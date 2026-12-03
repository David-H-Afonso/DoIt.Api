using System.Net.Http.Headers;
using System.Net.Http.Json;
using DoIt.Api.Contracts.Requests;
using DoIt.Api.Contracts.Responses;
using DoIt.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DoIt.Api.Tests;

public sealed class XpReviewIntegrationTests
{
    [Fact]
    public async Task Done_AwardsXp_UpdatesProfile_AndUndoRevertsXp()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await CreateTaskAsync(client, new CreateTaskRequest("Importante", null, null, "Personal", "Routine", "High", "Medium", null, new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed")));

        var now = await client.GetFromJsonAsync<NowResponse>("/api/now?scope=me");
        Assert.NotNull(now);
        var occurrenceId = now.Zones.Single().Available.Single().OccurrenceId;

        var completeResponse = await client.PostAsync($"/api/occurrences/{occurrenceId}/complete", null);
        completeResponse.EnsureSuccessStatusCode();
        var completed = await completeResponse.Content.ReadFromJsonAsync<OccurrenceActionResponse>();
        Assert.NotNull(completed);
        Assert.Equal(25, completed.XpEarned);
        Assert.Equal(25, completed.UserXp?.TotalXp);

        var xp = await client.GetFromJsonAsync<UserXpResponse>("/api/xp/me");
        Assert.NotNull(xp);
        Assert.Equal(25, xp.TotalXp);
        Assert.Equal(1, xp.CurrentLevel);

        var undoResponse = await client.PostAsync($"/api/occurrences/{occurrenceId}/undo", null);
        undoResponse.EnsureSuccessStatusCode();
        var undone = await undoResponse.Content.ReadFromJsonAsync<OccurrenceActionResponse>();
        Assert.NotNull(undone);
        Assert.Equal(0, undone.UserXp?.TotalXp);
    }

    [Fact]
    public async Task MissedAndNotApplicable_DoNotAwardXp_AndReviewGroupsStatuses()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await CreateTaskAsync(client, new CreateTaskRequest("Hecha", null, null, "Personal", "Routine", null, "Easy", null, new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed")));
        await CreateTaskAsync(client, new CreateTaskRequest("No hecha", null, null, "Personal", "Routine", null, "Easy", null, new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed")));
        await CreateTaskAsync(client, new CreateTaskRequest("No aplica", null, null, "Personal", "Routine", null, "Easy", null, new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed")));

        var now = await client.GetFromJsonAsync<NowResponse>("/api/now?scope=me");
        Assert.NotNull(now);
        var tasks = now.Zones.SelectMany(zone => zone.Available).ToDictionary(task => task.Title, task => task.OccurrenceId);
        await client.PostAsync($"/api/occurrences/{tasks["Hecha"]}/complete", null);
        var missResponse = await client.PostAsync($"/api/occurrences/{tasks["No hecha"]}/miss", null);
        var naResponse = await client.PostAsync($"/api/occurrences/{tasks["No aplica"]}/not-applicable", null);
        var missed = await missResponse.Content.ReadFromJsonAsync<OccurrenceActionResponse>();
        var notApplicable = await naResponse.Content.ReadFromJsonAsync<OccurrenceActionResponse>();
        Assert.NotNull(missed);
        Assert.NotNull(notApplicable);
        Assert.Equal(0, missed.XpEarned);
        Assert.Equal(0, notApplicable.XpEarned);

        var review = await client.GetFromJsonAsync<ReviewResponse>($"/api/review/{today:yyyy-MM-dd}");
        Assert.NotNull(review);
        Assert.Equal(10, review.XpEarned);
        Assert.Single(review.Done);
        Assert.Single(review.Missed);
        Assert.Single(review.NotApplicable);
        Assert.Empty(review.Pending);
    }

    [Fact]
    public async Task Review_DoesNotShowUntouchedTasksAsNotDoneBeforeTheDayEnds()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await CreateTaskAsync(client, new CreateTaskRequest("Desayuno gatos", null, null, "Personal", "Routine", null, "Easy", null, new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed")));

        var review = await client.GetFromJsonAsync<ReviewResponse>($"/api/review/{today:yyyy-MM-dd}");

        Assert.NotNull(review);
        Assert.DoesNotContain(review.Pending, item => item.Title == "Desayuno gatos");
        Assert.DoesNotContain(review.Missed, item => item.Title == "Desayuno gatos");
    }

    [Fact]
    public async Task Review_ShowsCreatedAndCompletedOnTheirActualDates()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var startDate = today.AddDays(-1);
        var task = await CreateTaskAsync(client, new CreateTaskRequest("Recoger cocina", null, null, "Personal", "OneTime", null, "Easy", null, new TaskScheduleRequest("Manual", startDate, null, null, null, null, null, null, null, "Dimmed")));

        var now = await client.GetFromJsonAsync<NowResponse>($"/api/now?scope=me&date={today:yyyy-MM-dd}");
        Assert.NotNull(now);
        var occurrenceId = now.Zones.SelectMany(zone => zone.Available.Concat(zone.Overdue)).Single(item => item.Id == task.Id).OccurrenceId;
        var complete = await client.PostAsync($"/api/occurrences/{occurrenceId}/complete", null);
        complete.EnsureSuccessStatusCode();

        var todayReview = await client.GetFromJsonAsync<ReviewResponse>($"/api/review/{today:yyyy-MM-dd}");
        var previousReview = await client.GetFromJsonAsync<ReviewResponse>($"/api/review/{startDate:yyyy-MM-dd}");
        Assert.NotNull(todayReview);
        Assert.NotNull(previousReview);
        Assert.Contains(todayReview.Created, item => item.TaskId == task.Id);
        Assert.Contains(todayReview.Done, item => item.TaskId == task.Id);
        Assert.DoesNotContain(previousReview.Missed, item => item.TaskId == task.Id);
        Assert.DoesNotContain(previousReview.Pending, item => item.TaskId == task.Id);
    }

    [Fact]
    public async Task PendingRecurringOccurrence_CarriesUntilTheNextOccurrence()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var previousOccurrenceDate = today.AddDays(-2);
        var task = await CreateTaskAsync(client, new CreateTaskRequest(
            "Tarea arrastrada",
            null,
            null,
            "Personal",
            "Routine",
            null,
            "Easy",
            null,
            new TaskScheduleRequest("Weekday", previousOccurrenceDate, null, previousOccurrenceDate.DayOfWeek, null, null, null, null, null, "Dimmed", "UTC")));

        var now = await client.GetFromJsonAsync<NowResponse>($"/api/now?scope=me&date={today:yyyy-MM-dd}");
        Assert.NotNull(now);
        var carried = now.Zones.SelectMany(zone => zone.Available.Concat(zone.Overdue)).Single(item => item.Id == task.Id);
        Assert.Equal(previousOccurrenceDate, carried.OccurrenceDate);
        Assert.Equal("available", carried.Status);

        var nextOccurrenceDate = previousOccurrenceDate.AddDays(7);
        var nextNow = await client.GetFromJsonAsync<NowResponse>($"/api/now?scope=me&date={nextOccurrenceDate:yyyy-MM-dd}");
        Assert.NotNull(nextNow);
        var next = nextNow.Zones.SelectMany(zone => zone.Available.Concat(zone.Overdue)).Single(item => item.Id == task.Id);
        Assert.Equal(nextOccurrenceDate, next.OccurrenceDate);
    }

    [Fact]
    public async Task Review_CanCompletePendingOccurrenceOnSelectedDateAtEndOfDay()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var occurrenceDate = today.AddDays(-3);
        var reviewDate = occurrenceDate.AddDays(1);
        var task = await CreateTaskAsync(client, new CreateTaskRequest(
            "Tarea retroactiva",
            null,
            null,
            "Personal",
            "Routine",
            null,
            "Easy",
            null,
            new TaskScheduleRequest("Weekday", occurrenceDate, null, occurrenceDate.DayOfWeek, null, null, null, null, null, "Dimmed", "UTC")));
        await BackdateTaskAsync(factory, task.Id, occurrenceDate);

        var review = await client.GetFromJsonAsync<ReviewResponse>($"/api/review/{reviewDate:yyyy-MM-dd}");
        Assert.NotNull(review);
        var missed = Assert.Single(review.Missed, item => item.TaskId == task.Id);

        var complete = await client.PostAsJsonAsync(
            $"/api/occurrences/{missed.OccurrenceId}/complete-retroactive",
            new CompleteOccurrenceRetroactivelyRequest(reviewDate));
        complete.EnsureSuccessStatusCode();
        var action = await complete.Content.ReadFromJsonAsync<OccurrenceActionResponse>();
        Assert.NotNull(action);
        Assert.Equal(occurrenceDate, action.Date);
        Assert.Equal("Done", action.Status);

        var completedReview = await client.GetFromJsonAsync<ReviewResponse>($"/api/review/{reviewDate:yyyy-MM-dd}");
        Assert.NotNull(completedReview);
        var done = Assert.Single(completedReview.Done, item => item.TaskId == task.Id);
        Assert.Equal(DateTime.SpecifyKind(reviewDate.ToDateTime(new TimeOnly(23, 59)), DateTimeKind.Utc), done.CompletedAt);
        Assert.DoesNotContain(completedReview.Missed, item => item.TaskId == task.Id);
    }

    [Fact]
    public async Task Review_CanCompletePendingOccurrenceOneMinuteBeforeItsEndTime()
    {
        await using var factory = new DoItApiFactory();
        var client = await CreateAuthenticatedClientAsync(factory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var occurrenceDate = today.AddDays(-3);
        var reviewDate = occurrenceDate.AddDays(1);
        var task = await CreateTaskAsync(client, new CreateTaskRequest(
            "Tarea con cierre",
            null,
            null,
            "Personal",
            "Routine",
            null,
            "Easy",
            null,
            new TaskScheduleRequest("Weekday", occurrenceDate, null, occurrenceDate.DayOfWeek, null, null, null, new TimeOnly(18, 0), null, "Dimmed", "UTC")));
        await BackdateTaskAsync(factory, task.Id, occurrenceDate);

        var review = await client.GetFromJsonAsync<ReviewResponse>($"/api/review/{reviewDate:yyyy-MM-dd}");
        Assert.NotNull(review);
        var missed = Assert.Single(review.Missed, item => item.TaskId == task.Id);

        var complete = await client.PostAsJsonAsync(
            $"/api/occurrences/{missed.OccurrenceId}/complete-retroactive",
            new CompleteOccurrenceRetroactivelyRequest(reviewDate));
        complete.EnsureSuccessStatusCode();

        var completedReview = await client.GetFromJsonAsync<ReviewResponse>($"/api/review/{reviewDate:yyyy-MM-dd}");
        Assert.NotNull(completedReview);
        var done = Assert.Single(completedReview.Done, item => item.TaskId == task.Id);
        Assert.Equal(DateTime.SpecifyKind(reviewDate.ToDateTime(new TimeOnly(17, 59)), DateTimeKind.Utc), done.CompletedAt);
    }

    private static async Task BackdateTaskAsync(DoItApiFactory factory, Guid taskId, DateOnly date)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<DoItDbContext>();
        var task = await dbContext.Tasks.Include(candidate => candidate.Schedule).SingleAsync(candidate => candidate.Id == taskId);
        task.CreatedAt = DateTime.SpecifyKind(date.ToDateTime(new TimeOnly(10, 0)), DateTimeKind.Utc);
        task.UpdatedAt = task.CreatedAt;
        await dbContext.SaveChangesAsync();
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

    private static async Task<TaskResponse> CreateTaskAsync(HttpClient client, CreateTaskRequest request)
    {
        var response = await client.PostAsJsonAsync("/api/tasks", request);
        response.EnsureSuccessStatusCode();
        var task = await response.Content.ReadFromJsonAsync<TaskResponse>();
        Assert.NotNull(task);
        return task;
    }
}
