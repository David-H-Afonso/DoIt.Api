using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using DoIt.Api.Contracts.Requests;
using DoIt.Api.Contracts.Responses;
using DoIt.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DoIt.Api.Tests;

public sealed class AuthIntegrationTests
{
    [Fact]
    public async Task Register_CreatesFirstAdmin_AndMeReturnsSafeUser()
    {
        await using var factory = new DoItApiFactory();
        var client = factory.CreateClient();

        var auth = await RegisterAsync(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        var me = await client.GetFromJsonAsync<UserResponse>("/api/auth/me");

        Assert.NotNull(me);
        Assert.Equal("admin", me.Username);
        Assert.Equal("Admin", me.Role);
        Assert.False(string.IsNullOrWhiteSpace(auth.RefreshToken));
        Assert.True(auth.RefreshTokenExpiresAt > DateTime.UtcNow.AddDays(360));
    }

    [Fact]
    public async Task Register_DuplicateUsername_ReturnsConflict()
    {
        await using var factory = new DoItApiFactory();
        var client = factory.CreateClient();

        await RegisterAsync(client);
        var response = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest("Admin", "Admin Two", "Password123!", "es"));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorResponse>();
        Assert.NotNull(error);
        Assert.Equal("user_exists", error.Code);
        Assert.Equal("conflict", error.Category);
        Assert.False(string.IsNullOrWhiteSpace(error.RequestId));
    }

    [Fact]
    public async Task Login_InvalidPassword_ReturnsUnauthorized()
    {
        await using var factory = new DoItApiFactory();
        var client = factory.CreateClient();

        await RegisterAsync(client);
        var response = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest("admin", "WrongPassword123!"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Refresh_RotatesRefreshToken_AndRejectsOldToken()
    {
        await using var factory = new DoItApiFactory();
        var client = factory.CreateClient();

        var auth = await RegisterAsync(client);
        var refreshResponse = await client.PostAsJsonAsync("/api/auth/refresh", new RefreshTokenRequest(auth.RefreshToken));
        refreshResponse.EnsureSuccessStatusCode();
        var refreshed = await refreshResponse.Content.ReadFromJsonAsync<AuthResponse>();

        Assert.NotNull(refreshed);
        Assert.NotEqual(auth.RefreshToken, refreshed.RefreshToken);

        var oldTokenResponse = await client.PostAsJsonAsync("/api/auth/refresh", new RefreshTokenRequest(auth.RefreshToken));
        Assert.Equal(HttpStatusCode.Unauthorized, oldTokenResponse.StatusCode);
    }

    [Fact]
    public async Task Logout_RevokesRefreshToken()
    {
        await using var factory = new DoItApiFactory();
        var client = factory.CreateClient();

        var auth = await RegisterAsync(client);
        var logoutResponse = await client.PostAsJsonAsync("/api/auth/logout", new RefreshTokenRequest(auth.RefreshToken));
        Assert.Equal(HttpStatusCode.NoContent, logoutResponse.StatusCode);

        var refreshResponse = await client.PostAsJsonAsync("/api/auth/refresh", new RefreshTokenRequest(auth.RefreshToken));
        Assert.Equal(HttpStatusCode.Unauthorized, refreshResponse.StatusCode);
    }

    [Fact]
    public async Task Register_StoresRefreshTokenHash_NotPlainToken()
    {
        await using var factory = new DoItApiFactory();
        var client = factory.CreateClient();

        var auth = await RegisterAsync(client);

        await using var scope = factory.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<DoItDbContext>();
        var token = await dbContext.RefreshTokens.SingleAsync();

        Assert.NotEqual(auth.RefreshToken, token.TokenHash);
        Assert.False(string.IsNullOrWhiteSpace(token.TokenHash));
    }

    [Fact]
    public async Task Registration_ClosesAfterTheFirstAccount()
    {
        await using var factory = new DoItApiFactory(allowRegistration: false);
        var client = factory.CreateClient();
        Assert.True((await client.GetFromJsonAsync<RegistrationResponse>("/api/auth/registration"))!.Open);

        var first = await RegisterAsync(client);

        Assert.Equal("Admin", first.User.Role);
        Assert.False((await client.GetFromJsonAsync<RegistrationResponse>("/api/auth/registration"))!.Open);
        var second = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest("other", "Other", "1", "es"));
        Assert.Equal(HttpStatusCode.Forbidden, second.StatusCode);
    }

    private static async Task<AuthResponse> RegisterAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest("admin", "Admin", "Password123!", "es"));
        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(auth);
        return auth;
    }
}
