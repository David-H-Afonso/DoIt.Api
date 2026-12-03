using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using DoIt.Api.Contracts.Requests;
using DoIt.Api.Contracts.Responses;

namespace DoIt.Api.Tests;

public sealed class DoItFeatureIntegrationTests
{
    [Fact]
    public async Task TaskProposal_AcceptCreatesRecipientOwnedTaskAndInboxItems()
    {
        await using var factory = new DoItApiFactory();
        var proposer = await RegisterClientAsync(factory, "proposal-proposer");
        var targetAuth = await RegisterAsync(factory, "proposal-target");
        var target = factory.CreateClient();
        target.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", targetAuth.AccessToken);

        var proposalResponse = await proposer.PostAsJsonAsync("/api/tasks/proposals", new CreateTaskProposalRequest(
            targetAuth.User.Id, "Proposed task", "details", null, "Personal", "Routine", null, null, null,
            new TaskScheduleRequest("Manual", DateOnly.FromDateTime(DateTime.UtcNow), null, null, null, null, null, null, null, "Dimmed")));
        proposalResponse.EnsureSuccessStatusCode();
        var proposal = await proposalResponse.Content.ReadFromJsonAsync<TaskProposalResponse>();
        Assert.NotNull(proposal);

        var inbox = await target.GetFromJsonAsync<IReadOnlyList<NotificationInboxItemResponse>>("/api/notifications/inbox");
        Assert.NotNull(inbox);
        Assert.Contains(inbox, item => item.SourceType == "TaskProposalCreated");

        var accepted = await target.PostAsync($"/api/tasks/proposals/{proposal.Id}/accept", null);
        accepted.EnsureSuccessStatusCode();
        var result = await accepted.Content.ReadFromJsonAsync<TaskProposalResponse>();
        Assert.NotNull(result);
        Assert.Equal("Accepted", result.Status);
        Assert.NotNull(result.ResultingTaskId);

        var targetTasks = await target.GetFromJsonAsync<IReadOnlyList<TaskResponse>>("/api/tasks");
        Assert.NotNull(targetTasks);
        var createdTask = Assert.Single(targetTasks, task => task.Id == result.ResultingTaskId);
        Assert.Equal(targetAuth.User.Id, createdTask.CreatedByUserId);
        Assert.DoesNotContain(proposal.Draft.AssigneeIds ?? [], id => id == targetAuth.User.Id);

        var proposerInbox = await proposer.GetFromJsonAsync<IReadOnlyList<NotificationInboxItemResponse>>("/api/notifications/inbox");
        Assert.NotNull(proposerInbox);
        Assert.Contains(proposerInbox, item => item.SourceType == "TaskProposalAccepted");
    }

    [Fact]
    public async Task Inbox_IsIsolatedAndReadEndpointIsIdempotent()
    {
        await using var factory = new DoItApiFactory();
        var first = await RegisterClientAsync(factory, "inbox-first");
        var second = await RegisterClientAsync(factory, "inbox-second");
        var secondProfile = await second.GetFromJsonAsync<UserResponse>("/api/auth/me");
        Assert.NotNull(secondProfile);
        var response = await first.PostAsJsonAsync("/api/tasks/proposals", new CreateTaskProposalRequest(
            secondProfile.Id, "Inbox task", null, null, "Personal", null, null, null, null, null));
        response.EnsureSuccessStatusCode();

        var items = await second.GetFromJsonAsync<IReadOnlyList<NotificationInboxItemResponse>>("/api/notifications/inbox?unreadOnly=true");
        var item = Assert.Single(items!);
        Assert.Equal(HttpStatusCode.NoContent, (await second.PostAsync($"/api/notifications/inbox/{item.Id}/read", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await second.PostAsync($"/api/notifications/inbox/{item.Id}/read", null)).StatusCode);
        var unread = await second.GetFromJsonAsync<IReadOnlyList<NotificationInboxItemResponse>>("/api/notifications/inbox?unreadOnly=true");
        Assert.Empty(unread!);
        var firstInbox = await first.GetFromJsonAsync<IReadOnlyList<NotificationInboxItemResponse>>("/api/notifications/inbox");
        Assert.NotNull(firstInbox);
        Assert.Empty(firstInbox);
    }

    private static async Task<HttpClient> RegisterClientAsync(DoItApiFactory factory, string username)
    {
        var client = factory.CreateClient();
        var auth = await RegisterAsync(factory, username);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return client;
    }

    private static async Task<AuthResponse> RegisterAsync(DoItApiFactory factory, string username)
    {
        var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(username, username, "Password123!", "es"));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }
}
