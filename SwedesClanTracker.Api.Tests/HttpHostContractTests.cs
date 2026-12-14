using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using SwedesClanTracker.Core;
using SwedesClanTracker.Core.Tests.Postgres;

namespace SwedesClanTracker.Api.Tests;

public sealed class HttpHostContractTests
{
    private const string Roster = "/api/app/console/roster";
    private const string RunOnce = "/api/sync/run-once";

    [Fact]
    public async Task Isolated_builder_has_no_database_or_provider_fallback()
    {
        await using var app = IsolatedBuilder(Credentials()).Build();

        Assert.Null(app.Configuration.GetConnectionString("DefaultConnection"));
        using var scope = app.Services.CreateScope();
        var services = scope.ServiceProvider;
        Assert.Null(services.GetService<TrackerDbContext>());
        Assert.IsType<RunSyncContractTests.Rosters>(services.GetRequiredService<ITempleClient>());
        Assert.IsType<RunSyncContractTests.Rosters>(services.GetRequiredService<IWiseOldManClient>());
        var factory = services.GetRequiredService<IHttpClientFactory>();
        Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
    }

    [Fact]
    public async Task Startup_requires_both_auth_settings_even_when_the_environment_might_supply_them()
    {
        await using var app = IsolatedBuilder(new LoginRequest("", "")).Build();
        var validator = app.Services.GetRequiredService<IStartupValidator>();
        var error = Assert.Throws<OptionsValidationException>(validator.Validate);

        Assert.Equal(typeof(AuthOptions), error.OptionsType);
        Assert.Contains(error.Failures, failure => failure.Contains("Auth:Username"));
        Assert.Contains(error.Failures, failure => failure.Contains("Auth:Password"));
    }

    [PostgresFact]
    public async Task Cookie_session_protects_console_and_legacy_sync_until_logout()
    {
        await using var cluster = new DisposablePostgres();
        await cluster.StartAsync();
        await using var session = await cluster.OpenAsync();
        var credentials = Credentials();
        var builder = IsolatedBuilder(credentials);

        // Only serial requests. Each scope gets a fresh context over the same already-open,
        // identity-checked connection; the fixture owns it until after host disposal.
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseNpgsql(session.Database.GetDbConnection()).Options;
        builder.Services.AddScoped(_ => new TrackerDbContext(options));
        await using var app = builder.Build();
        Program.ConfigureApp(app);
        Assert.NotEmpty(await session.Database.GetAppliedMigrationsAsync());
        Assert.Empty(await session.Database.GetPendingMigrationsAsync());

        session.Players.Add(new Player { Username = "Existing", Status = PlayerStatus.ACTIVE, LastSeen = DateTimeOffset.UtcNow });
        await session.SaveChangesAsync();

        try
        {
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await app.StartAsync(startup.Token);
            var address = new Uri(Assert.Single(app.Urls));
            Assert.Equal("http", address.Scheme);
            Assert.Equal("127.0.0.1", address.Host);
            Assert.True(address.Port > 0);
            var cookies = new CookieContainer();
            using var client = new HttpClient(new HttpClientHandler
            {
                AllowAutoRedirect = false, UseProxy = false, CookieContainer = cookies
            }) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(15) };

            await AssertSignedOutAsync(client);
            Assert.Equal(1, await session.Players.CountAsync());

            using var login = await client.PostAsJsonAsync("/api/auth/login", new
            {
                username = credentials.Username, password = credentials.Password
            });
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            Assert.Equal(1, cookies.Count);
            Assert.True(cookies.GetCookies(address)[0].HttpOnly);
            var identity = await client.GetFromJsonAsync<JsonElement>("/api/auth/session");
            Assert.Equal(credentials.Username, identity.GetProperty("username").GetString());
            Assert.Equal("Admin", Assert.Single(identity.GetProperty("roles").EnumerateArray()).GetString());
            Assert.True(identity.GetProperty("isAdmin").GetBoolean());

            var dashboard = await client.GetFromJsonAsync<JsonElement>("/api/dashboard");
            Assert.Equal(1, dashboard.GetProperty("players").GetInt32());

            using var sync = await client.PostAsync(RunOnce, null);
            Assert.Equal(HttpStatusCode.OK, sync.StatusCode);
            var count = Assert.Single((await sync.Content.ReadFromJsonAsync<JsonElement>()).EnumerateObject());
            Assert.Equal("queued", count.Name);
            Assert.Equal(2, count.Value.GetInt32());

            var roster = await client.GetFromJsonAsync<JsonElement>($"{Roster}?status=NEW_PENDING_REVIEW");
            Assert.Equal(1, roster.GetProperty("totalCount").GetInt32());
            Assert.Equal("Discovered", Assert.Single(roster.GetProperty("items").EnumerateArray()).GetProperty("username").GetString());

            using var logout = await client.PostAsync("/api/auth/logout", null);
            Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
            Assert.Empty(cookies.GetCookies(address));
            await AssertSignedOutAsync(client);

            await using var check = await cluster.OpenAsync();
            Assert.Equal(2, await check.Players.CountAsync());
            Assert.False(await check.Players.AnyAsync(p => p.LastSynced != null));
            Assert.False(await check.LifecycleEvents.AnyAsync(e => e.EventType == "PRIORITY_UPDATE_REQUEST"));
        }
        finally
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await app.StopAsync(shutdown.Token);
        }
    }

    private static async Task AssertSignedOutAsync(HttpClient client)
    {
        using var session = await client.GetAsync("/api/auth/session");
        using var roster = await client.GetAsync(Roster);
        using var sync = await client.PostAsync(RunOnce, null);
        Assert.Equal(HttpStatusCode.Unauthorized, session.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, roster.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, sync.StatusCode);
    }

    private static LoginRequest Credentials() =>
        new("contract-user", Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));

    private static WebApplicationBuilder IsolatedBuilder(LoginRequest credentials)
    {
        // No appsettings, user secrets, host-supplied URLs, connection strings or provider settings.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(Program).Assembly.GetName().Name,
            EnvironmentName = "ContractTest"
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Auth:Username"] = credentials.Username, ["Auth:Password"] = credentials.Password
        });
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddRouting();
        builder.Services.AddDataProtection().AddKeyManagementOptions(options => options.XmlRepository = new MemoryKeys());

        Program.ConfigureServices(builder);
        var rosters = new RunSyncContractTests.Rosters();
        builder.Services.RemoveAll<TrackerDbContext>();
        builder.Services.RemoveAll<ITempleClient>().AddSingleton<ITempleClient>(rosters);
        builder.Services.RemoveAll<IWiseOldManClient>().AddSingleton<IWiseOldManClient>(rosters);
        builder.Services.ConfigureHttpClientDefaults(client =>
            client.ConfigurePrimaryHttpMessageHandler(() => throw new InvalidOperationException("Outbound HTTP disabled.")));
        return builder;
    }

    private sealed class MemoryKeys : IXmlRepository
    {
        private readonly ConcurrentBag<XElement> keys = [];
        public IReadOnlyCollection<XElement> GetAllElements() => keys.ToArray();
        public void StoreElement(XElement element, string friendlyName) => keys.Add(new XElement(element));
    }
}
