using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using DoIt.Api.Application.Services;
using DoIt.Api.Contracts.Requests;
using DoIt.Api.Contracts.Responses;

namespace DoIt.Api.Tests;

public sealed class EmailAndSessionTests
{
    private static HttpClient Client(DoItApiFactory factory, string? accessToken = null)
    {
        var client = factory.CreateClient();
        if (accessToken is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client;
    }

    private static async Task<AuthResponse> RegisterAsync(DoItApiFactory factory, string username)
    {
        var response = await Client(factory).PostAsJsonAsync("/api/auth/register", new RegisterRequest(username, username, "1", "es"));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static Task<HttpResponseMessage> LoginAsync(DoItApiFactory factory, string name, string password = "1") =>
        Client(factory).PostAsJsonAsync("/api/auth/login", new LoginRequest(name, password));

    private static async Task<AuthResponse> SignInAsync(DoItApiFactory factory, string name, string password = "1")
    {
        var response = await LoginAsync(factory, name, password);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    [Fact]
    public async Task Email_IsAnOptionalSecondName_ThatNobodyElseCanUse()
    {
        await using var factory = new DoItApiFactory();
        var admin = Client(factory, (await RegisterAsync(factory, "admin")).AccessToken);
        var eva = await RegisterAsync(factory, "eva");

        (await admin.PutAsJsonAsync("/api/auth/email", new { email = " Me@Example.test " })).EnsureSuccessStatusCode();
        Assert.Equal("admin", (await SignInAsync(factory, "ME@example.test")).User.Username);
        Assert.Equal("me@example.test", (await admin.GetFromJsonAsync<UserResponse>("/api/auth/me"))!.Email);

        var evaClient = Client(factory, eva.AccessToken);
        Assert.Equal(HttpStatusCode.Conflict, (await evaClient.PutAsJsonAsync("/api/auth/email", new { email = "me@example.test" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await evaClient.PutAsJsonAsync("/api/auth/email", new { email = "nope" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Client(factory).PostAsJsonAsync("/api/auth/register", new RegisterRequest("me@example.test", "x", "1", null))).StatusCode);

        var url = $"/api/users/{eva.User.Id}";
        (await admin.PutAsJsonAsync(url, new UpdateUserRequest("Eva", null, null, true, "eva@example.test"))).EnsureSuccessStatusCode();
        (await admin.PutAsJsonAsync(url, new { displayName = "Eva 2", isActive = true })).EnsureSuccessStatusCode();
        Assert.Equal("eva", (await SignInAsync(factory, "eva@example.test")).User.Username);
        (await admin.PutAsJsonAsync(url, new UpdateUserRequest("Eva", null, null, true, ""))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(factory, "eva@example.test")).StatusCode);
    }

    [Fact]
    public async Task Sessions_SurviveRenewal_AndStopAtOnceWhenClosed()
    {
        await using var factory = new DoItApiFactory();
        var phone = await RegisterAsync(factory, "admin");
        var pc = await SignInAsync(factory, "admin");
        var renewal = await Client(factory).PostAsJsonAsync("/api/auth/refresh", new RefreshTokenRequest(pc.RefreshToken));
        var pcClient = Client(factory, (await renewal.Content.ReadFromJsonAsync<AuthResponse>())!.AccessToken);

        var sessions = await pcClient.GetFromJsonAsync<List<UserSessionResponse>>("/api/auth/sessions");
        Assert.Equal(2, sessions!.Count);
        var other = Assert.Single(sessions, session => !session.IsCurrent);

        var eva = Client(factory, (await RegisterAsync(factory, "eva")).AccessToken);
        Assert.Equal(HttpStatusCode.NotFound, (await eva.DeleteAsync($"/api/auth/sessions/{other.Id}")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await pcClient.DeleteAsync($"/api/auth/sessions/{other.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(factory, phone.AccessToken).GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(factory).PostAsJsonAsync("/api/auth/refresh", new RefreshTokenRequest(phone.RefreshToken))).StatusCode);

        var tablet = await SignInAsync(factory, "admin");
        Assert.Equal(HttpStatusCode.NoContent, (await pcClient.DeleteAsync("/api/auth/sessions")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(factory, tablet.AccessToken).GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await pcClient.GetAsync("/api/auth/me")).StatusCode);
    }

    [Fact]
    public async Task AdminResetAndDeactivation_CloseEverySession()
    {
        await using var factory = new DoItApiFactory();
        var admin = Client(factory, (await RegisterAsync(factory, "admin")).AccessToken);
        var eva = await RegisterAsync(factory, "eva");

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"/api/users/{eva.User.Id}/reset-password", new { password = "" })).StatusCode);
        (await admin.PostAsJsonAsync($"/api/users/{eva.User.Id}/reset-password", new { password = "2" })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(factory, eva.AccessToken).GetAsync("/api/auth/me")).StatusCode);

        var again = Client(factory, (await SignInAsync(factory, "eva", "2")).AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await again.GetAsync("/api/now")).StatusCode);
        (await admin.PostAsync($"/api/users/{eva.User.Id}/deactivate", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await again.GetAsync("/api/now")).StatusCode);
    }

    [Fact]
    public async Task Attempts_AreLimitedPerAccount()
    {
        await using var factory = new DoItApiFactory();
        for (var i = 0; i < LoginThrottle.AttemptsPerWindow; i++)
        {
            var client = Client(factory);
            client.DefaultRequestHeaders.Add("X-Real-IP", $"10.0.0.{i}");
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/auth/login", new LoginRequest("bot", "x"))).StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await LoginAsync(factory, "BOT")).StatusCode);
    }
}
