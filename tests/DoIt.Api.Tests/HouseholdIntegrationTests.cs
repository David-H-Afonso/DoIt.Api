using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DoIt.Api.Contracts.Requests;
using DoIt.Api.Contracts.Responses;
using DoIt.Api.Domain.Entities;
using DoIt.Api.Domain.Enums;
using DoIt.Api.Infrastructure.Persistence;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DoIt.Api.Tests;

public sealed class HouseholdIntegrationTests
{
    private static readonly string[] FullScopes =
    [
        "profile.read", "tasks.read", "tasks.complete", "tasks.undo", "tasks.create"
    ];

    [Fact]
    public async Task AuthorizationCode_IsSingleUse_AndCredentialsAreStoredOnlyAsHashes()
    {
        await using var factory = new DoItApiFactory();
        var client = factory.CreateClient();
        var auth = await RegisterAsync(client, "code-user");
        var pkce = CreatePkce();
        var code = await AuthorizeAsync(client, auth.AccessToken, pkce.Challenge, FullScopes);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DoItDbContext>();
            var storedCode = await db.HouseholdAuthorizationCodes.SingleAsync();
            Assert.NotEqual(code, storedCode.CodeHash);
        }

        var tokens = await ExchangeCodeAsync(client, code, pkce.Verifier);
        var replay = await client.PostAsJsonAsync("/api/integrations/household/v1/token", AuthorizationCodeRequest(code, pkce.Verifier));

        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        await using var verificationScope = factory.Services.CreateAsyncScope();
        var verificationDb = verificationScope.ServiceProvider.GetRequiredService<DoItDbContext>();
        Assert.NotNull((await verificationDb.HouseholdAuthorizationCodes.SingleAsync()).ConsumedAt);
        Assert.DoesNotContain(await verificationDb.HouseholdAccessTokens.Select(token => token.TokenHash).ToListAsync(), hash => hash == tokens.AccessToken);
        Assert.DoesNotContain(await verificationDb.HouseholdRefreshTokens.Select(token => token.TokenHash).ToListAsync(), hash => hash == tokens.RefreshToken);
    }

    [Fact]
    public async Task AuthorizationCode_Expires()
    {
        await using var factory = new DoItApiFactory();
        var client = factory.CreateClient();
        var auth = await RegisterAsync(client, "expired-code-user");
        var pkce = CreatePkce();
        var code = await AuthorizeAsync(client, auth.AccessToken, pkce.Challenge, FullScopes);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DoItDbContext>();
            var storedCode = await db.HouseholdAuthorizationCodes.SingleAsync();
            storedCode.ExpiresAt = DateTime.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
        }

        var response = await client.PostAsJsonAsync("/api/integrations/household/v1/token", AuthorizationCodeRequest(code, pkce.Verifier));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task AuthorizationCode_RejectsBadPkceVerifier_AndConsumesTheCode()
    {
        await using var factory = new DoItApiFactory();
        var client = factory.CreateClient();
        var auth = await RegisterAsync(client, "pkce-user");
        var pkce = CreatePkce();
        var code = await AuthorizeAsync(client, auth.AccessToken, pkce.Challenge, FullScopes);

        var badVerifier = CreatePkce().Verifier;
        var bad = await client.PostAsJsonAsync("/api/integrations/household/v1/token", AuthorizationCodeRequest(code, badVerifier));
        var retry = await client.PostAsJsonAsync("/api/integrations/household/v1/token", AuthorizationCodeRequest(code, pkce.Verifier));

        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, retry.StatusCode);
    }

    [Fact]
    public async Task RedirectUri_MustMatchRegisteredValueExactly()
    {
        await using var factory = new DoItApiFactory();
        var client = factory.CreateClient();
        var auth = await RegisterAsync(client, "redirect-user");
        var pkce = CreatePkce();

        var unregistered = await SendAuthorizeAsync(
            client,
            auth.AccessToken,
            pkce.Challenge,
            FullScopes,
            $"{DoItApiFactory.HouseholdRedirectUri}/extra");
        Assert.Equal(HttpStatusCode.BadRequest, unregistered.StatusCode);

        var code = await AuthorizeAsync(client, auth.AccessToken, pkce.Challenge, FullScopes);
        var mismatch = await client.PostAsJsonAsync("/api/integrations/household/v1/token", new HouseholdTokenRequest(
            "authorization_code", "household", $"{DoItApiFactory.HouseholdRedirectUri}/extra", code, pkce.Verifier));
        Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);

        var valid = await ExchangeCodeAsync(client, code, pkce.Verifier);
        Assert.Equal("Bearer", valid.TokenType);
    }

    [Fact]
    public async Task Refresh_Rotates_AndReuseRevokesOnlyItsFamily()
    {
        await using var factory = new DoItApiFactory();
        var client = factory.CreateClient();
        var auth = await RegisterAsync(client, "rotation-user");
        var first = await ConnectAsync(client, auth.AccessToken, FullScopes);
        var independent = await ConnectAsync(client, auth.AccessToken, FullScopes);

        var rotatedResponse = await client.PostAsJsonAsync("/api/integrations/household/v1/token", RefreshRequest(first.RefreshToken));
        rotatedResponse.EnsureSuccessStatusCode();
        var rotated = await rotatedResponse.Content.ReadFromJsonAsync<HouseholdTokenResponse>();
        Assert.NotNull(rotated);
        Assert.NotEqual(first.RefreshToken, rotated.RefreshToken);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DoItDbContext>();
            var family = await db.HouseholdRefreshTokens
                .Where(token => token.ConnectionId == first.ConnectionId)
                .ToListAsync();
            Assert.Equal(2, family.Count);
            var predecessor = Assert.Single(family, token => token.ReplacedByTokenId is not null);
            Assert.NotNull(predecessor.RevokedAt);
            Assert.Contains(family, token => token.Id == predecessor.ReplacedByTokenId);
        }

        var reuse = await client.PostAsJsonAsync("/api/integrations/household/v1/token", RefreshRequest(first.RefreshToken));
        var familyAfterReuse = await client.PostAsJsonAsync("/api/integrations/household/v1/token", RefreshRequest(rotated.RefreshToken));
        var independentMe = await SendIntegrationAsync(client, HttpMethod.Get, "/api/integrations/household/v1/me", independent.AccessToken);
        var webMe = await SendIntegrationAsync(client, HttpMethod.Get, "/api/auth/me", auth.AccessToken);

        Assert.Equal(HttpStatusCode.BadRequest, reuse.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, familyAfterReuse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, independentMe.StatusCode);
        Assert.Equal(HttpStatusCode.OK, webMe.StatusCode);
    }

    [Fact]
    public async Task Revoke_IsIdempotent_AndIsolatedToOneConnection()
    {
        await using var factory = new DoItApiFactory();
        var client = factory.CreateClient();
        var auth = await RegisterAsync(client, "revoke-user");
        var revokedConnection = await ConnectAsync(client, auth.AccessToken, FullScopes);
        var otherConnection = await ConnectAsync(client, auth.AccessToken, FullScopes);

        var revoke = await client.PostAsJsonAsync("/api/integrations/household/v1/revoke", new HouseholdRevokeRequest(revokedConnection.AccessToken, "access_token"));
        var repeated = await client.PostAsJsonAsync("/api/integrations/household/v1/revoke", new HouseholdRevokeRequest(revokedConnection.AccessToken, "access_token"));
        var revokedMe = await SendIntegrationAsync(client, HttpMethod.Get, "/api/integrations/household/v1/me", revokedConnection.AccessToken);
        var otherMe = await SendIntegrationAsync(client, HttpMethod.Get, "/api/integrations/household/v1/me", otherConnection.AccessToken);

        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, repeated.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, revokedMe.StatusCode);
        Assert.Equal(HttpStatusCode.OK, otherMe.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersistentGrant_SurvivesRepeatedRenewal_AndCanBeRevoked(bool persistentAtConsent)
    {
        await using var factory = new DoItApiFactory();
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client, "persistent-user");
        var pkce = CreatePkce();
        var code = await AuthorizeAsync(client, auth.AccessToken, pkce.Challenge, FullScopes);
        var exchange = await client.PostAsJsonAsync("/api/integrations/household/v1/token",
            AuthorizationCodeRequest(code, pkce.Verifier) with { PersistentRefreshGrant = persistentAtConsent });
        exchange.EnsureSuccessStatusCode();
        var first = (await exchange.Content.ReadFromJsonAsync<HouseholdTokenResponse>())!;
        Assert.Equal(persistentAtConsent, first.PersistentRefreshGrant);

        var renewal = RefreshRequest(first.RefreshToken) with { PersistentRefreshGrant = true };
        var promoted = await client.PostAsJsonAsync("/api/integrations/household/v1/token", renewal);
        var retried = await client.PostAsJsonAsync("/api/integrations/household/v1/token", renewal);
        promoted.EnsureSuccessStatusCode();
        retried.EnsureSuccessStatusCode();
        var latest = (await retried.Content.ReadFromJsonAsync<HouseholdTokenResponse>())!;
        Assert.True(latest.PersistentRefreshGrant);
        Assert.Equal(first.RefreshToken, latest.RefreshToken);
        Assert.NotEqual(first.AccessToken, latest.AccessToken);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DoItDbContext>();
            Assert.Equal(DateTime.MaxValue, (await db.HouseholdRefreshTokens.SingleAsync()).ExpiresAt);
        }

        var revoked = await client.PostAsJsonAsync("/api/integrations/household/v1/revoke", new HouseholdRevokeRequest(first.RefreshToken, "refresh_token"));
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/integrations/household/v1/token", renewal)).StatusCode);
    }

    [Fact]
    public async Task IntegrationTokens_AreSeparateFromWebJwt_AndEnforceScopes()
    {
        await using var factory = new DoItApiFactory();
        var client = factory.CreateClient();
        var auth = await RegisterAsync(client, "scope-user");
        var profileOnly = await ConnectAsync(client, auth.AccessToken, ["profile.read"]);
        var readOnly = await ConnectAsync(client, auth.AccessToken, ["tasks.read"]);

        var profileMe = await SendIntegrationAsync(client, HttpMethod.Get, "/api/integrations/household/v1/me", profileOnly.AccessToken);
        var profileSummary = await SendIntegrationAsync(client, HttpMethod.Get, "/api/integrations/household/summary", profileOnly.AccessToken);
        var readSummary = await SendIntegrationAsync(client, HttpMethod.Get, "/api/integrations/household/summary", readOnly.AccessToken);
        var readMe = await SendIntegrationAsync(client, HttpMethod.Get, "/api/integrations/household/v1/me", readOnly.AccessToken);
        var webOnIntegration = await SendIntegrationAsync(client, HttpMethod.Get, "/api/integrations/household/summary", auth.AccessToken);
        var integrationOnWeb = await SendIntegrationAsync(client, HttpMethod.Get, "/api/auth/me", profileOnly.AccessToken);

        Assert.Equal(HttpStatusCode.OK, profileMe.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, profileSummary.StatusCode);
        Assert.Equal(HttpStatusCode.OK, readSummary.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, readMe.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, webOnIntegration.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, integrationOnWeb.StatusCode);
    }

    [Fact]
    public async Task IntegrationUser_IsResolvedFromConnection_AndCannotActAsAnotherUser()
    {
        await using var factory = new DoItApiFactory();
        var client = factory.CreateClient();
        var userA = await RegisterAsync(client, "connection-user-a");
        var userB = await RegisterAsync(client, "connection-user-b");
        var connectionA = await ConnectAsync(client, userA.AccessToken, FullScopes);
        var connectionB = await ConnectAsync(client, userB.AccessToken, FullScopes);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        var createAsA = new HttpRequestMessage(HttpMethod.Post, "/api/tasks")
        {
            Content = JsonContent.Create(new CreateTaskRequest(
                "Only user B may complete", null, null, "House", "Routine", null, null, null,
                new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed"),
                "SingleUser", [userB.User.Id]))
        };
        createAsA.Headers.Authorization = new AuthenticationHeaderValue("Bearer", userA.AccessToken);
        var createdResponse = await client.SendAsync(createAsA);
        createdResponse.EnsureSuccessStatusCode();
        var task = await createdResponse.Content.ReadFromJsonAsync<TaskResponse>();
        Assert.NotNull(task);

        var aSummaryResponse = await SendIntegrationAsync(client, HttpMethod.Get, $"/api/integrations/household/summary?date={today:yyyy-MM-dd}", connectionA.AccessToken);
        var bSummaryResponse = await SendIntegrationAsync(client, HttpMethod.Get, $"/api/integrations/household/summary?date={today:yyyy-MM-dd}", connectionB.AccessToken);
        aSummaryResponse.EnsureSuccessStatusCode();
        bSummaryResponse.EnsureSuccessStatusCode();
        var aSummary = await aSummaryResponse.Content.ReadFromJsonAsync<NowResponse>();
        var bSummary = await bSummaryResponse.Content.ReadFromJsonAsync<NowResponse>();
        Assert.NotNull(aSummary);
        Assert.NotNull(bSummary);
        Assert.DoesNotContain(AllSummaryTasks(aSummary), item => item.Id == task.Id);
        Assert.Contains(AllSummaryTasks(bSummary), item => item.Id == task.Id);

        var aResult = await SendIntegrationAsync(client, HttpMethod.Post, $"/api/integrations/household/tasks/{task.Id}/complete", connectionA.AccessToken);
        var bResult = await SendIntegrationAsync(client, HttpMethod.Post, $"/api/integrations/household/tasks/{task.Id}/complete", connectionB.AccessToken);
        var aMe = await ReadMeAsync(client, connectionA.AccessToken);
        var bMe = await ReadMeAsync(client, connectionB.AccessToken);

        Assert.Equal(HttpStatusCode.NotFound, aResult.StatusCode);
        Assert.Equal(HttpStatusCode.OK, bResult.StatusCode);
        Assert.NotEqual(aMe.Account.Id, bMe.Account.Id);
        Assert.Equal(userA.User.DisplayName, aMe.Account.DisplayName);
        Assert.Equal(userB.User.DisplayName, bMe.Account.DisplayName);
    }

    [Fact]
    public async Task Now_ReturnsCanonicalCurrentUserView_IncludingPersonalTasks()
    {
        await using var factory = new DoItApiFactory();
        var client = factory.CreateClient();
        var auth = await RegisterAsync(client, "now-user");
        var connection = await ConnectAsync(client, auth.AccessToken, ["tasks.read", "tasks.complete", "tasks.undo"]);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var create = new HttpRequestMessage(HttpMethod.Post, "/api/tasks")
        {
            Content = JsonContent.Create(new CreateTaskRequest(
                "Personal task in Household Now", null, null, "Personal", "Routine", null, null, null,
                new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed")))
        };
        create.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        (await client.SendAsync(create)).EnsureSuccessStatusCode();

        var response = await SendIntegrationAsync(
            client,
            HttpMethod.Get,
            $"/api/integrations/household/v1/now?date={today:yyyy-MM-dd}",
            connection.AccessToken);
        response.EnsureSuccessStatusCode();
        var now = await response.Content.ReadFromJsonAsync<NowResponse>();

        Assert.NotNull(now);
        Assert.Equal("me", now.Scope);
        var task = Assert.Single(AllSummaryTasks(now), task => task.Title == "Personal task in Household Now");

        var complete = await SendIntegrationAsync(
            client,
            HttpMethod.Post,
            $"/api/integrations/household/v1/occurrences/{task.OccurrenceId}/complete",
            connection.AccessToken);
        complete.EnsureSuccessStatusCode();
        var completed = await complete.Content.ReadFromJsonAsync<HouseholdOccurrenceActionResponse>();
        Assert.NotNull(completed);
        Assert.Equal(task.OccurrenceId, completed.OccurrenceId);
        Assert.Equal("Done", completed.OccurrenceStatus);

        var undo = await SendIntegrationAsync(
            client,
            HttpMethod.Post,
            $"/api/integrations/household/v1/occurrences/{task.OccurrenceId}/undo",
            connection.AccessToken);
        undo.EnsureSuccessStatusCode();
        var undone = await undo.Content.ReadFromJsonAsync<HouseholdOccurrenceActionResponse>();
        Assert.NotNull(undone);
        Assert.Equal("Pending", undone.OccurrenceStatus);
    }

    [Theory]
    [InlineData("Europe/Madrid")]
    [InlineData("Asia/Tokyo")]
    public async Task Now_WithoutDate_UsesRequestedTimeZoneLocalDate(string timeZoneId)
    {
        var utcNow = new DateTimeOffset(2026, 7, 23, 22, 30, 0, TimeSpan.Zero);
        await using var factory = new DoItApiFactory(utcNow);
        var client = factory.CreateClient();
        var auth = await RegisterAsync(client, $"local-date-{timeZoneId.Replace('/', '-').ToLowerInvariant()}");
        var connection = await ConnectAsync(client, auth.AccessToken, ["tasks.read"]);

        var response = await SendIntegrationAsync(
            client,
            HttpMethod.Get,
            $"/api/integrations/household/v1/now?timeZoneId={Uri.EscapeDataString(timeZoneId)}",
            connection.AccessToken);

        response.EnsureSuccessStatusCode();
        var now = await response.Content.ReadFromJsonAsync<NowResponse>();
        Assert.NotNull(now);
        Assert.Equal(new DateOnly(2026, 7, 24), now.Date);
        Assert.NotEqual(DateOnly.FromDateTime(utcNow.UtcDateTime), now.Date);
    }

    [Fact]
    public async Task Now_RejectsInvalidTimeZoneWithSafeBadRequest()
    {
        await using var factory = new DoItApiFactory();
        var client = factory.CreateClient();
        var auth = await RegisterAsync(client, "invalid-now-time-zone");
        var connection = await ConnectAsync(client, auth.AccessToken, ["tasks.read"]);

        var response = await SendIntegrationAsync(
            client,
            HttpMethod.Get,
            "/api/integrations/household/v1/now?timeZoneId=Mars%2FOlympus",
            connection.AccessToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorResponse>();
        Assert.NotNull(error);
        Assert.Equal("invalid_time_zone", error.Code);
        Assert.Equal("Time zone is invalid.", error.Message);
    }

    [Fact]
    public async Task Now_ExplicitDate_IsUnaffectedByRequestedTimeZone()
    {
        var utcNow = new DateTimeOffset(2026, 7, 23, 22, 30, 0, TimeSpan.Zero);
        await using var factory = new DoItApiFactory(utcNow);
        var client = factory.CreateClient();
        var auth = await RegisterAsync(client, "explicit-now-date");
        var connection = await ConnectAsync(client, auth.AccessToken, ["tasks.read"]);

        var response = await SendIntegrationAsync(
            client,
            HttpMethod.Get,
            "/api/integrations/household/v1/now?date=2026-07-20&timeZoneId=Asia%2FTokyo",
            connection.AccessToken);

        response.EnsureSuccessStatusCode();
        var now = await response.Content.ReadFromJsonAsync<NowResponse>();
        Assert.NotNull(now);
        Assert.Equal(new DateOnly(2026, 7, 20), now.Date);
    }

    [Fact]
    public async Task AdminIntegrationToken_CannotReadCompleteOrUndoAnotherUsersExclusiveTask()
    {
        await using var factory = new DoItApiFactory();
        var client = factory.CreateClient();
        var admin = await RegisterAsync(client, "integration-admin");
        var assignee = await RegisterAsync(client, "exclusive-assignee");
        var connection = await ConnectAsync(client, admin.AccessToken, ["tasks.read", "tasks.complete", "tasks.undo"]);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        var task = await CreateTaskAsync(client, admin.AccessToken, new CreateTaskRequest(
            "Exclusive household task", null, null, "House", "Routine", null, null, null,
            new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed", "UTC"),
            "SingleUser", [assignee.User.Id]));
        Assert.Equal("Admin", admin.User.Role);
        Assert.NotNull(task.OccurrenceId);

        var integrationNowResponse = await SendIntegrationAsync(
            client,
            HttpMethod.Get,
            $"/api/integrations/household/v1/now?date={today:yyyy-MM-dd}",
            connection.AccessToken);
        var webNowResponse = await SendIntegrationAsync(
            client,
            HttpMethod.Get,
            $"/api/now?scope=me&date={today:yyyy-MM-dd}",
            admin.AccessToken);
        integrationNowResponse.EnsureSuccessStatusCode();
        webNowResponse.EnsureSuccessStatusCode();
        var integrationNow = await integrationNowResponse.Content.ReadFromJsonAsync<NowResponse>();
        var webNow = await webNowResponse.Content.ReadFromJsonAsync<NowResponse>();
        Assert.NotNull(integrationNow);
        Assert.NotNull(webNow);
        Assert.DoesNotContain(AllSummaryTasks(integrationNow), item => item.Id == task.Id);
        Assert.Contains(AllSummaryTasks(webNow), item => item.Id == task.Id);

        var integrationComplete = await SendIntegrationAsync(
            client,
            HttpMethod.Post,
            $"/api/integrations/household/v1/occurrences/{task.OccurrenceId}/complete",
            connection.AccessToken);
        Assert.Equal(HttpStatusCode.NotFound, integrationComplete.StatusCode);
        await AssertOccurrenceAsync(factory, task.OccurrenceId.Value, "Pending", activeCompletions: 0);

        var webComplete = await SendIntegrationAsync(
            client,
            HttpMethod.Post,
            $"/api/occurrences/{task.OccurrenceId}/complete",
            admin.AccessToken);
        webComplete.EnsureSuccessStatusCode();

        var integrationUndo = await SendIntegrationAsync(
            client,
            HttpMethod.Post,
            $"/api/integrations/household/v1/occurrences/{task.OccurrenceId}/undo",
            connection.AccessToken);
        Assert.Equal(HttpStatusCode.NotFound, integrationUndo.StatusCode);
        await AssertOccurrenceAsync(factory, task.OccurrenceId.Value, "Done", activeCompletions: 1);

        var webUndo = await SendIntegrationAsync(
            client,
            HttpMethod.Post,
            $"/api/occurrences/{task.OccurrenceId}/undo",
            admin.AccessToken);
        webUndo.EnsureSuccessStatusCode();
        await AssertOccurrenceAsync(factory, task.OccurrenceId.Value, "Pending", activeCompletions: 0);
    }

    [Theory]
    [InlineData("Europe/Madrid")]
    [InlineData("Asia/Tokyo")]
    public async Task Now_SerializesCompletionTimestampAsCanonicalUtc_ForScheduleTimeZone(string timeZoneId)
    {
        await using var factory = new DoItApiFactory();
        var client = factory.CreateClient();
        var auth = await RegisterAsync(client, $"utc-{timeZoneId.Replace('/', '-').ToLowerInvariant()}");
        var connection = await ConnectAsync(client, auth.AccessToken, ["tasks.read", "tasks.complete"]);
        var localToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById(timeZoneId)));
        var task = await CreateTaskAsync(client, auth.AccessToken, new CreateTaskRequest(
            $"UTC completion {timeZoneId}", null, null, "Personal", "Routine", null, null, null,
            new TaskScheduleRequest("Daily", localToday, null, null, null, null, null, null, null, "Dimmed", timeZoneId)));
        Assert.NotNull(task.OccurrenceId);

        var before = DateTime.UtcNow;
        var complete = await SendIntegrationAsync(
            client,
            HttpMethod.Post,
            $"/api/integrations/household/v1/occurrences/{task.OccurrenceId}/complete",
            connection.AccessToken);
        complete.EnsureSuccessStatusCode();
        var after = DateTime.UtcNow;

        var nowResponse = await SendIntegrationAsync(
            client,
            HttpMethod.Get,
            $"/api/integrations/household/v1/now?date={localToday:yyyy-MM-dd}",
            connection.AccessToken);
        nowResponse.EnsureSuccessStatusCode();
        var json = await nowResponse.Content.ReadAsStringAsync();
        var now = JsonSerializer.Deserialize<NowResponse>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(now);
        var completed = Assert.Single(AllSummaryTasks(now), item => item.Id == task.Id);
        Assert.Equal(timeZoneId, completed.TimeZoneId);
        Assert.NotNull(completed.CompletedAt);
        Assert.Equal(DateTimeKind.Utc, completed.CompletedAt.Value.Kind);
        Assert.InRange(completed.CompletedAt.Value, before, after);
        AssertCanonicalUtcTimestamp(json, completed.OccurrenceId, completed.CompletedAt.Value);
    }

    [Fact]
    public async Task Now_PreservesCanonicalUtcAcrossMadridSpringForwardBoundary()
    {
        await using var factory = new DoItApiFactory();
        var client = factory.CreateClient();
        var auth = await RegisterAsync(client, "madrid-dst");
        var connection = await ConnectAsync(client, auth.AccessToken, ["tasks.read"]);
        var boundaryDate = new DateOnly(2026, 3, 29);
        var completedAt = new DateTime(2026, 3, 29, 1, 15, 0, DateTimeKind.Utc);
        var task = await CreateTaskAsync(client, auth.AccessToken, new CreateTaskRequest(
            "Madrid DST boundary", null, null, "Personal", "Routine", null, null, null,
            new TaskScheduleRequest(
                "Manual", boundaryDate, null, null, null, null,
                new TimeOnly(1, 30), new TimeOnly(3, 30), null, "Dimmed", "Europe/Madrid")));
        Assert.NotNull(task.OccurrenceId);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DoItDbContext>();
            var occurrence = await db.TaskOccurrences.SingleAsync(candidate => candidate.Id == task.OccurrenceId);
            Assert.Equal(new DateTime(2026, 3, 29, 0, 30, 0), occurrence.AvailableFromAt);
            Assert.Equal(new DateTime(2026, 3, 29, 1, 30, 0), occurrence.AvailableUntilAt);
            occurrence.Status = OccurrenceStatus.Done;
            occurrence.UpdatedAt = completedAt;
            db.TaskCompletions.Add(new TaskCompletion
            {
                Id = Guid.NewGuid(),
                OccurrenceId = occurrence.Id,
                UserId = auth.User.Id,
                Action = TaskCompletionAction.Done,
                CreatedAt = completedAt
            });
            await db.SaveChangesAsync();
        }

        var nowResponse = await SendIntegrationAsync(
            client,
            HttpMethod.Get,
            $"/api/integrations/household/v1/now?date={boundaryDate:yyyy-MM-dd}",
            connection.AccessToken);
        nowResponse.EnsureSuccessStatusCode();
        var json = await nowResponse.Content.ReadAsStringAsync();
        var now = JsonSerializer.Deserialize<NowResponse>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(now);
        var completed = Assert.Single(AllSummaryTasks(now), item => item.Id == task.Id);
        Assert.Equal("Europe/Madrid", completed.TimeZoneId);
        Assert.Equal(boundaryDate, completed.OccurrenceDate);
        Assert.Equal(completedAt, completed.CompletedAt);
        Assert.Null(completed.CompletionTiming);
        AssertCanonicalUtcTimestamp(json, completed.OccurrenceId, completedAt);
    }

    [Fact]
    public async Task NarrowTaskEndpoints_UseIntegrationBearer_ForCreateSummaryCompleteAndUndo()
    {
        await using var factory = new DoItApiFactory();
        var client = factory.CreateClient();
        var auth = await RegisterAsync(client, "task-flow-user");
        var connection = await ConnectAsync(client, auth.AccessToken, FullScopes);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var create = await SendIntegrationAsync(
            client,
            HttpMethod.Post,
            "/api/integrations/household/tasks",
            connection.AccessToken,
            new HouseholdCreateTaskRequest(
                "Integration task", null, null, "Routine", null, null, null,
                new TaskScheduleRequest("Daily", today, null, null, null, null, null, null, null, "Dimmed")));
        create.EnsureSuccessStatusCode();
        var task = await create.Content.ReadFromJsonAsync<TaskResponse>();
        Assert.NotNull(task);

        var summary = await SendIntegrationAsync(client, HttpMethod.Get, $"/api/integrations/household/summary?date={today:yyyy-MM-dd}", connection.AccessToken);
        var complete = await SendIntegrationAsync(client, HttpMethod.Post, $"/api/integrations/household/tasks/{task.Id}/complete", connection.AccessToken);
        var undo = await SendIntegrationAsync(client, HttpMethod.Post, $"/api/integrations/household/tasks/{task.Id}/undo", connection.AccessToken);

        Assert.Equal(HttpStatusCode.OK, summary.StatusCode);
        Assert.Equal(HttpStatusCode.OK, complete.StatusCode);
        Assert.Equal(HttpStatusCode.OK, undo.StatusCode);
    }

    private static async Task<AuthResponse> RegisterAsync(HttpClient client, string username)
    {
        var password = $"T!{Guid.NewGuid():N}a9";
        var response = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(username, $"Display {username}", password, "es"));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<HouseholdTokenResponse> ConnectAsync(HttpClient client, string webAccessToken, IReadOnlyCollection<string> scopes)
    {
        var pkce = CreatePkce();
        var code = await AuthorizeAsync(client, webAccessToken, pkce.Challenge, scopes);
        return await ExchangeCodeAsync(client, code, pkce.Verifier);
    }

    private static async Task<TaskResponse> CreateTaskAsync(HttpClient client, string accessToken, CreateTaskRequest request)
    {
        var response = await SendIntegrationAsync(client, HttpMethod.Post, "/api/tasks", accessToken, request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<TaskResponse>())!;
    }

    private static async Task AssertOccurrenceAsync(DoItApiFactory factory, Guid occurrenceId, string status, int activeCompletions)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DoItDbContext>();
        var occurrence = await db.TaskOccurrences.SingleAsync(candidate => candidate.Id == occurrenceId);
        var completionCount = await db.TaskCompletions.CountAsync(candidate => candidate.OccurrenceId == occurrenceId && candidate.RevertedAt == null);
        Assert.Equal(status, occurrence.Status.ToString());
        Assert.Equal(activeCompletions, completionCount);
    }

    private static void AssertCanonicalUtcTimestamp(string json, Guid occurrenceId, DateTime expected)
    {
        using var document = JsonDocument.Parse(json);
        var task = document.RootElement.GetProperty("zones")
            .EnumerateArray()
            .SelectMany(zone => zone.GetProperty("completed").EnumerateArray())
            .Single(item => item.GetProperty("occurrenceId").GetGuid() == occurrenceId);
        var rawTimestamp = task.GetProperty("completedAt").GetString();
        Assert.NotNull(rawTimestamp);
        Assert.EndsWith("Z", rawTimestamp);
        Assert.Equal(new DateTimeOffset(expected), DateTimeOffset.Parse(rawTimestamp));
    }

    private static async Task<string> AuthorizeAsync(
        HttpClient client,
        string webAccessToken,
        string challenge,
        IReadOnlyCollection<string> scopes)
    {
        var response = await SendAuthorizeAsync(client, webAccessToken, challenge, scopes, DoItApiFactory.HouseholdRedirectUri);
        response.EnsureSuccessStatusCode();
        var payload = await response.Content.ReadFromJsonAsync<HouseholdAuthorizeResponse>();
        Assert.NotNull(payload);
        var query = QueryHelpers.ParseQuery(new Uri(payload.RedirectUrl).Query);
        if (!query.TryGetValue("code", out var codes))
        {
            throw new InvalidOperationException("Authorization response did not contain a code.");
        }
        return Assert.Single(codes) ?? throw new InvalidOperationException("Authorization response contained an empty code.");
    }

    private static Task<HttpResponseMessage> SendAuthorizeAsync(
        HttpClient client,
        string webAccessToken,
        string challenge,
        IReadOnlyCollection<string> scopes,
        string redirectUri)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/integrations/household/v1/authorize")
        {
            Content = JsonContent.Create(new HouseholdAuthorizeRequest(
                "household",
                redirectUri,
                Base64Url(RandomNumberGenerator.GetBytes(32)),
                challenge,
                "S256",
                scopes,
                true))
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", webAccessToken);
        return client.SendAsync(request);
    }

    private static async Task<HouseholdTokenResponse> ExchangeCodeAsync(HttpClient client, string code, string verifier)
    {
        var response = await client.PostAsJsonAsync("/api/integrations/household/v1/token", AuthorizationCodeRequest(code, verifier));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<HouseholdTokenResponse>())!;
    }

    private static HouseholdTokenRequest AuthorizationCodeRequest(string code, string verifier) => new(
        "authorization_code", "household", DoItApiFactory.HouseholdRedirectUri, code, verifier);

    private static HouseholdTokenRequest RefreshRequest(string refreshToken) => new(
        "refresh_token", "household", RefreshToken: refreshToken);

    private static async Task<HttpResponseMessage> SendIntegrationAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        string accessToken,
        object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }
        return await client.SendAsync(request);
    }

    private static async Task<HouseholdMeResponse> ReadMeAsync(HttpClient client, string accessToken)
    {
        var response = await SendIntegrationAsync(client, HttpMethod.Get, "/api/integrations/household/v1/me", accessToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<HouseholdMeResponse>())!;
    }

    private static (string Verifier, string Challenge) CreatePkce()
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(64));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return (verifier, challenge);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes)
        .TrimEnd('=')
        .Replace('+', '-')
        .Replace('/', '_');

    private static IEnumerable<NowTaskResponse> AllSummaryTasks(NowResponse response) => response.Zones.SelectMany(zone =>
        zone.Overdue.Concat(zone.Available).Concat(zone.Unavailable).Concat(zone.Completed));
}
