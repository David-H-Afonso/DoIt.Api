using DoIt.Api.Application.Interfaces;
using DoIt.Api.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Security.Cryptography;

namespace DoIt.Api.Tests;

public sealed class DoItApiFactory : WebApplicationFactory<Program>, IAsyncDisposable
{
    public const string HouseholdRedirectUri = "https://household.test/api/integrations/callback/doit";
    private readonly string _jwtSigningKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DateTimeOffset? _utcNow;
    private readonly IWebPushSender? _webPushSender;
    private readonly bool _enableWebPush;
    private readonly bool _allowRegistration;

    public DoItApiFactory(
        DateTimeOffset? utcNow = null,
        IWebPushSender? webPushSender = null,
        bool enableWebPush = false,
        bool allowRegistration = true)
    {
        _utcNow = utcNow;
        _webPushSender = webPushSender;
        _enableWebPush = enableWebPush;
        _allowRegistration = allowRegistration;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureLogging(logging => logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Information));
        builder.UseSetting("JwtSettings:SecretKey", _jwtSigningKey);
        builder.UseSetting("Auth:AllowRegistration", _allowRegistration ? "true" : "false");
        builder.UseSetting("HouseholdIntegration:ClientId", "household");
        builder.UseSetting("HouseholdIntegration:RedirectUris", HouseholdRedirectUri);
        builder.UseSetting("HouseholdIntegration:AccessTokenMinutes", "15");
        builder.UseSetting("HouseholdIntegration:RefreshTokenDays", "30");
        builder.UseSetting("HouseholdIntegration:AuthorizationCodeMinutes", "5");
        builder.UseSetting("WebPush:Enabled", _enableWebPush ? "true" : "false");
        builder.UseSetting("WebPush:PublicKey", "test-public-key");
        builder.UseSetting("WebPush:PrivateKey", "test-private-key");
        builder.UseSetting("WebPush:Subject", "mailto:test@example.com");
        builder.UseSetting("WebPush:WorkerIntervalSeconds", "30");
        builder.UseSetting("WebPush:LookbackSeconds", "120");
        builder.UseSetting("WebPush:BatchSize", "100");
        builder.UseSetting("WebPush:MaxAttempts", "3");
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IHostedService>();
            if (_webPushSender is not null)
            {
                services.RemoveAll<IWebPushSender>();
                services.AddSingleton(_webPushSender);
            }
            services.RemoveAll<DbContextOptions<DoItDbContext>>();
            if (_utcNow is not null)
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new FixedTimeProvider(_utcNow.Value));
            }
            _connection.Open();
            services.AddDbContext<DoItDbContext>(options => options.UseSqlite(_connection));

            var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<DoItDbContext>();
            dbContext.Database.EnsureCreated();
        });
    }

    public override async ValueTask DisposeAsync()
    {
        await _connection.DisposeAsync();
        await base.DisposeAsync();
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
