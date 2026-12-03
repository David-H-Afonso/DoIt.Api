using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using DoIt.Api.Contracts.Requests;
using DoIt.Api.Contracts.Responses;

namespace DoIt.Api.Tests;

public sealed class MultiuserIntegrationTests
{
    [Fact]
    public async Task Admin_CanManageUsers_AndUserCannotCreateUsers()
    {
        await using var factory = new DoItApiFactory();
        var admin = factory.CreateClient();
        var adminAuth = await RegisterAsync(admin, "admin");
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminAuth.AccessToken);

        var createResponse = await admin.PostAsJsonAsync("/api/users", new CreateUserRequest("member", "Member", "Password123!", "es", "User"));
        createResponse.EnsureSuccessStatusCode();
        var created = await createResponse.Content.ReadFromJsonAsync<UserResponse>();
        Assert.NotNull(created);
        Assert.Equal("member", created.Username);

        var list = await admin.GetFromJsonAsync<IReadOnlyList<UserResponse>>("/api/users");
        Assert.NotNull(list);
        Assert.Contains(list, user => user.Username == "member");

        var member = factory.CreateClient();
        var memberAuth = await LoginAsync(member, "member");
        member.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", memberAuth.AccessToken);
        var forbidden = await member.PostAsJsonAsync("/api/users", new CreateUserRequest("blocked", "Blocked", "Password123!", "es", "User"));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task Admin_CanUpdateDeactivateReactivateAndResetPassword()
    {
        await using var factory = new DoItApiFactory();
        var admin = factory.CreateClient();
        var adminAuth = await RegisterAsync(admin, "admin");
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminAuth.AccessToken);

        var member = await CreateUserAsync(admin, "member");
        var update = await admin.PutAsJsonAsync($"/api/users/{member.Id}", new UpdateUserRequest("Updated member", "es", "User", true));
        update.EnsureSuccessStatusCode();

        var reset = await admin.PostAsJsonAsync($"/api/users/{member.Id}/reset-password", new ResetUserPasswordRequest("NewPassword123!"));
        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);

        var memberClient = factory.CreateClient();
        var loggedIn = await LoginAsync(memberClient, "member", "NewPassword123!");
        Assert.Equal(member.Id, loggedIn.User.Id);

        var deactivate = await admin.PostAsync($"/api/users/{member.Id}/deactivate", null);
        Assert.Equal(HttpStatusCode.NoContent, deactivate.StatusCode);
        var inactiveLogin = await memberClient.PostAsJsonAsync("/api/auth/login", new LoginRequest("member", "NewPassword123!"));
        Assert.Equal(HttpStatusCode.Unauthorized, inactiveLogin.StatusCode);

        var reactivate = await admin.PutAsJsonAsync($"/api/users/{member.Id}", new UpdateUserRequest("Updated member", "es", "User", true));
        reactivate.EnsureSuccessStatusCode();
        var activeLogin = await memberClient.PostAsJsonAsync("/api/auth/login", new LoginRequest("member", "NewPassword123!"));
        Assert.Equal(HttpStatusCode.OK, activeLogin.StatusCode);
    }

    [Fact]
    public async Task Now_AppliesPersonalAnyoneAndSingleUserAssignmentRules()
    {
        await using var factory = new DoItApiFactory();
        var admin = factory.CreateClient();
        var adminAuth = await RegisterAsync(admin, "admin");
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminAuth.AccessToken);
        var first = await CreateUserAsync(admin, "first");
        var second = await CreateUserAsync(admin, "second");
        var firstClient = await LoginClientAsync(factory, "first");
        var secondClient = await LoginClientAsync(factory, "second");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        await CreateTaskAsync(firstClient, new CreateTaskRequest("Personal first", null, null, "Personal", "Routine", null, null, null, new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed")));
        await CreateTaskAsync(admin, new CreateTaskRequest("Casa cualquiera", null, null, "House", "Routine", null, null, null, new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed"), "Anyone"));
        await CreateTaskAsync(admin, new CreateTaskRequest("Solo first", null, null, "House", "Routine", null, null, null, new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed"), "SingleUser", [first.Id]));

        var firstNow = await firstClient.GetFromJsonAsync<NowResponse>("/api/now?scope=me");
        var secondNow = await secondClient.GetFromJsonAsync<NowResponse>("/api/now?scope=me");

        Assert.NotNull(firstNow);
        Assert.NotNull(secondNow);
        var firstTitles = firstNow.Zones.SelectMany(zone => zone.Available).Select(task => task.Title).ToList();
        var secondTitles = secondNow.Zones.SelectMany(zone => zone.Available).Select(task => task.Title).ToList();
        Assert.Contains("Personal first", firstTitles);
        Assert.Contains("Casa cualquiera", firstTitles);
        Assert.Contains("Solo first", firstTitles);
        Assert.DoesNotContain("Personal first", secondTitles);
        Assert.Contains("Casa cualquiera", secondTitles);
        Assert.DoesNotContain("Solo first", secondTitles);

        var secondHouse = await secondClient.GetFromJsonAsync<NowResponse>("/api/now?scope=house");
        Assert.NotNull(secondHouse);
        var secondHouseTitles = secondHouse.Zones.SelectMany(zone => zone.Available).Select(task => task.Title).ToList();
        Assert.Contains("Casa cualquiera", secondHouseTitles);
        Assert.Contains("Solo first", secondHouseTitles);

        var anyone = secondNow.Zones.SelectMany(zone => zone.Available).Single(task => task.Title == "Casa cualquiera");
        var completeAnyone = await secondClient.PostAsync($"/api/occurrences/{anyone.OccurrenceId}/complete", null);
        completeAnyone.EnsureSuccessStatusCode();

        var secondMeAfter = await secondClient.GetFromJsonAsync<NowResponse>("/api/now?scope=me");
        var secondHouseAfter = await secondClient.GetFromJsonAsync<NowResponse>("/api/now?scope=house");
        Assert.NotNull(secondMeAfter);
        Assert.NotNull(secondHouseAfter);
        Assert.Contains(secondMeAfter.Zones.SelectMany(zone => zone.Completed), task => task.Title == "Casa cualquiera");
        Assert.Contains(secondHouseAfter.Zones.SelectMany(zone => zone.Completed), task => task.Title == "Casa cualquiera");
    }

    [Fact]
    public async Task AllAssignees_RequiresEveryAssignedUserToComplete()
    {
        await using var factory = new DoItApiFactory();
        var admin = factory.CreateClient();
        var adminAuth = await RegisterAsync(admin, "admin");
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminAuth.AccessToken);
        var first = await CreateUserAsync(admin, "first");
        var second = await CreateUserAsync(admin, "second");
        var firstClient = await LoginClientAsync(factory, "first");
        var secondClient = await LoginClientAsync(factory, "second");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        await CreateTaskAsync(admin, new CreateTaskRequest("Todos", null, null, "House", "Routine", null, null, null, new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed"), "AllAssignees", [first.Id, second.Id]));

        var firstNow = await firstClient.GetFromJsonAsync<NowResponse>("/api/now?scope=me");
        Assert.NotNull(firstNow);
        var occurrenceId = firstNow.Zones.SelectMany(zone => zone.Available).Single(task => task.Title == "Todos").OccurrenceId;
        var firstDone = await firstClient.PostAsync($"/api/occurrences/{occurrenceId}/complete", null);
        firstDone.EnsureSuccessStatusCode();
        var firstResult = await firstDone.Content.ReadFromJsonAsync<OccurrenceActionResponse>();
        Assert.NotNull(firstResult);
        Assert.Equal("Pending", firstResult.Status);

        var secondDone = await secondClient.PostAsync($"/api/occurrences/{occurrenceId}/complete", null);
        secondDone.EnsureSuccessStatusCode();
        var secondResult = await secondDone.Content.ReadFromJsonAsync<OccurrenceActionResponse>();
        Assert.NotNull(secondResult);
        Assert.Equal("Done", secondResult.Status);
    }

    [Fact]
    public async Task Admin_CanUndoAnotherUsersHouseAction_AndRecalculatesAllAssigneesXp()
    {
        await using var factory = new DoItApiFactory();
        var admin = factory.CreateClient();
        var adminAuth = await RegisterAsync(admin, "admin");
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminAuth.AccessToken);
        var first = await CreateUserAsync(admin, "first");
        var second = await CreateUserAsync(admin, "second");
        var firstClient = await LoginClientAsync(factory, "first");
        var secondClient = await LoginClientAsync(factory, "second");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        await CreateTaskAsync(admin, new CreateTaskRequest(
            "Todos deshacer",
            null,
            null,
            "House",
            "Routine",
            null,
            null,
            null,
            new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed"),
            "AllAssignees",
            [first.Id, second.Id]));

        var firstNow = await firstClient.GetFromJsonAsync<NowResponse>("/api/now?scope=me");
        Assert.NotNull(firstNow);
        var occurrenceId = firstNow.Zones.SelectMany(zone => zone.Available).Single(task => task.Title == "Todos deshacer").OccurrenceId;
        (await firstClient.PostAsync($"/api/occurrences/{occurrenceId}/complete", null)).EnsureSuccessStatusCode();
        await Task.Delay(10);
        (await secondClient.PostAsync($"/api/occurrences/{occurrenceId}/complete", null)).EnsureSuccessStatusCode();

        var undo = await admin.PostAsync($"/api/occurrences/{occurrenceId}/undo", null);
        undo.EnsureSuccessStatusCode();
        var undone = await undo.Content.ReadFromJsonAsync<OccurrenceActionResponse>();
        Assert.NotNull(undone);
        Assert.Equal("Pending", undone.Status);
        Assert.Equal(0, undone.UserXp?.TotalXp);

        var firstXp = await firstClient.GetFromJsonAsync<UserXpResponse>("/api/xp/me");
        var secondXp = await secondClient.GetFromJsonAsync<UserXpResponse>("/api/xp/me");
        Assert.NotNull(firstXp);
        Assert.NotNull(secondXp);
        Assert.Equal(10, firstXp.TotalXp);
        Assert.Equal(0, secondXp.TotalXp);
    }

    [Fact]
    public async Task Admin_CannotUndoAnotherUsersPersonalAction()
    {
        await using var factory = new DoItApiFactory();
        var admin = factory.CreateClient();
        var adminAuth = await RegisterAsync(admin, "admin");
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminAuth.AccessToken);
        await CreateUserAsync(admin, "owner");
        var owner = await LoginClientAsync(factory, "owner");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var task = await CreateTaskAsync(owner, new CreateTaskRequest(
            "Personal ajena",
            null,
            null,
            "Personal",
            "Routine",
            null,
            null,
            null,
            new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed")));

        var ownerTasks = await owner.GetFromJsonAsync<IReadOnlyList<TaskResponse>>("/api/tasks");
        Assert.NotNull(ownerTasks);
        var occurrenceId = ownerTasks.Single(item => item.Id == task.Id).OccurrenceId;
        (await owner.PostAsync($"/api/occurrences/{occurrenceId}/complete", null)).EnsureSuccessStatusCode();

        var undo = await admin.PostAsync($"/api/occurrences/{occurrenceId}/undo", null);

        Assert.Equal(HttpStatusCode.NotFound, undo.StatusCode);
    }

    private static async Task<AuthResponse> RegisterAsync(HttpClient client, string username)
    {
        var response = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(username, username, "Password123!", "es"));
        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(auth);
        return auth;
    }

    private static async Task<AuthResponse> LoginAsync(HttpClient client, string username, string password = "Password123!")
    {
        var response = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(username, password));
        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(auth);
        return auth;
    }

    private static async Task<HttpClient> LoginClientAsync(DoItApiFactory factory, string username)
    {
        var client = factory.CreateClient();
        var auth = await LoginAsync(client, username);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return client;
    }

    private static async Task<UserResponse> CreateUserAsync(HttpClient admin, string username)
    {
        var response = await admin.PostAsJsonAsync("/api/users", new CreateUserRequest(username, username, "Password123!", "es", "User"));
        response.EnsureSuccessStatusCode();
        var user = await response.Content.ReadFromJsonAsync<UserResponse>();
        Assert.NotNull(user);
        return user;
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
