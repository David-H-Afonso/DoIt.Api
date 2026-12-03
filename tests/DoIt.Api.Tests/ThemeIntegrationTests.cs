using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using DoIt.Api.Contracts.Requests;
using DoIt.Api.Contracts.Responses;

namespace DoIt.Api.Tests;

public sealed class ThemeIntegrationTests
{
    [Fact]
    public async Task Theme_CanBeReadUpdatedAndValidated()
    {
        await using var factory = new DoItApiFactory();
        var client = factory.CreateClient();
        var authResponse = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest("admin", "Admin", "Password123!", "es"));
        authResponse.EnsureSuccessStatusCode();
        var auth = await authResponse.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(auth);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        var initial = await client.GetFromJsonAsync<ThemePreferenceResponse>("/api/theme/me");
        Assert.NotNull(initial);
        Assert.Equal("#2563eb", initial.PrimaryColor);

        var updateResponse = await client.PutAsJsonAsync("/api/theme/me", new UpdateThemePreferenceRequest("custom", "#7c3aed", "#f97316", "#111827", "#1f2937", "#f9fafb", null, "#111827", 0.82m));
        updateResponse.EnsureSuccessStatusCode();
        var updated = await updateResponse.Content.ReadFromJsonAsync<ThemePreferenceResponse>();
        Assert.NotNull(updated);
        Assert.Equal("custom", updated.ThemeMode);
        Assert.Equal("#7c3aed", updated.PrimaryColor);
        Assert.Equal(0.82m, updated.BackgroundOverlayOpacity);

        var invalidResponse = await client.PutAsJsonAsync("/api/theme/me", new UpdateThemePreferenceRequest(null, "purple", null, null, null, null, null, null, null));
        Assert.Equal(HttpStatusCode.BadRequest, invalidResponse.StatusCode);
    }
}
