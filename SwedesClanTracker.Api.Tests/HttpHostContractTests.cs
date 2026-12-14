using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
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
    private const string Attempts = "/api/promotions/wom-attempts";
    private static string ManualPets(int id) => $"/api/players/{id}/manual-pets";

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

    [Theory]
    [InlineData("", "")]
    [InlineData("CHANGE_ME", "CHANGE_ME")]
    [InlineData("YOUR_ADMIN_USER", "YOUR_ADMIN_PASS")]
    public async Task Startup_rejects_both_invalid_auth_settings(string username, string password)
    {
        await using var app = IsolatedBuilder(new LoginRequest(username, password)).Build();
        var validator = app.Services.GetRequiredService<IStartupValidator>();
        var error = Assert.Throws<OptionsValidationException>(validator.Validate);

        Assert.Equal(typeof(AuthOptions), error.OptionsType);
        Assert.Contains(error.Failures, failure => failure.Contains("Auth:Username"));
        Assert.Contains(error.Failures, failure => failure.Contains("Auth:Password"));
    }

    public static TheoryData<string, string?> InvalidAuthSettings()
    {
        string?[] invalidValues =
        [
            null, "", " \t ",
            "CHANGE_ME", "YOUR_ADMIN_USER", "YOUR_ADMIN_PASS",
            " Change_Me\t", " your_Admin_User ", "\tYOUR_admin_Pass "
        ];
        var cases = new TheoryData<string, string?>();
        foreach (var value in invalidValues)
        {
            cases.Add("Auth:Username", value);
            cases.Add("Auth:Password", value);
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(InvalidAuthSettings))]
    public async Task ConfigureApp_rejects_invalid_auth_before_resolving_the_database(string key, string? value)
    {
        var settings = AuthSettings(Credentials());
        if (value is null) settings.Remove(key);
        else settings[key] = value;

        // No TrackerDbContext is registered: reaching the migration would throw a service resolution error.
        await using var app = IsolatedBuilder(settings).Build();
        var error = Assert.Throws<OptionsValidationException>(() => Program.ConfigureApp(app));

        Assert.Equal(typeof(AuthOptions), error.OptionsType);
        Assert.Equal($"{key} must be set to a non-placeholder value.", Assert.Single(error.Failures));
    }

    [Fact]
    public async Task Custom_credentials_are_preserved_verbatim_even_when_they_contain_example_text()
    {
        var credentials = new LoginRequest("  Change_Me-User ", $" Your_Admin_Pass:{Credentials().Password} ");
        await using var app = IsolatedBuilder(credentials).Build();

        var auth = app.Services.GetRequiredService<IOptions<AuthOptions>>().Value;
        Assert.Equal(credentials.Username, auth.Username);
        Assert.Equal(credentials.Password, auth.Password);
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

        var player = new Player
        {
            Username = "Existing", Status = PlayerStatus.ACTIVE, LastSeen = DateTimeOffset.UtcNow,
            StoredPetCount = 8, ManualPetOverride = 9
        };
        player.Snapshots.Add(new PlayerSnapshot { Timestamp = player.LastSeen, PetCount = 9 });
        session.Players.Add(player);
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

            await AssertSignedOutAsync(client, player.Id);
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

            await AssertManualPetsAsync(client, session, player.Id);

            using var sync = await client.PostAsync(RunOnce, null);
            Assert.Equal(HttpStatusCode.OK, sync.StatusCode);
            var count = Assert.Single((await sync.Content.ReadFromJsonAsync<JsonElement>()).EnumerateObject());
            Assert.Equal("queued", count.Name);
            Assert.Equal(2, count.Value.GetInt32());

            var roster = await client.GetFromJsonAsync<JsonElement>($"{Roster}?status=NEW_PENDING_REVIEW");
            Assert.Equal(1, roster.GetProperty("totalCount").GetInt32());
            Assert.Equal("Discovered", Assert.Single(roster.GetProperty("items").EnumerateArray()).GetProperty("username").GetString());

            var wom = Assert.IsType<RunSyncContractTests.Rosters>(app.Services.GetRequiredService<IWiseOldManClient>());
            await AssertProtectedPromotionsAsync(client, session, player.Id, wom);
            await AssertReconciliationAsync(app, client, session, player.Id, wom);

            using var logout = await client.PostAsync("/api/auth/logout", null);
            Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
            Assert.Empty(cookies.GetCookies(address));
            using var secondLogout = await client.PostAsync("/api/auth/logout", null);
            Assert.Equal(HttpStatusCode.Unauthorized, secondLogout.StatusCode);
            await AssertSignedOutAsync(client, player.Id);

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

    private static async Task AssertReconciliationAsync(
        WebApplication app, HttpClient client, TrackerDbContext db, int playerId, RunSyncContractTests.Rosters wom)
    {
        var proposal = await db.PromotionCandidates.SingleAsync();
        using var dismissal = await client.PostAsync($"/api/promotions/{proposal.Id}/dismiss", null);
        Assert.Equal(HttpStatusCode.OK, dismissal.StatusCode);
        var attempt = new LifecycleEvent
        {
            PlayerId = playerId, EventType = LifecycleActionHistory.PromotionWriteAttempt, CreatedAt = DateTimeOffset.UtcNow,
            MetadataJson = JsonUtil.Serialize(new
            {
                CandidateId = proposal.Id, PlayerId = playerId, Player = "Existing", OldRank = "Brassican",
                RequestedRole = "Commander", Outcome = "Unknown", HandledBy = "previous", Source = "discord"
            })
        };
        db.Add(attempt);
        await db.SaveChangesAsync();
        var url = $"{Attempts}/{attempt.Id}/reconcile";
        var displayed = Assert.Single((await client.GetFromJsonAsync<WomAttemptReview[]>(Attempts))!);
        Assert.Equal(attempt.Id, displayed.AttemptId);
        Assert.NotNull(displayed.ReviewVersion);
        var body = new { displayed.ReviewVersion, confirmObservation = true };
        var settings = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme);
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "reader")], "Cookies"));
        var cookie = settings.TicketDataFormat.Protect(new AuthenticationTicket(user, "Cookies"));
        using var reader = new HttpClient(new HttpClientHandler
        {
            UseCookies = false, AllowAutoRedirect = false, UseProxy = false
        }) { BaseAddress = client.BaseAddress };
        reader.DefaultRequestHeaders.Add("Cookie", $"{settings.Cookie.Name}={cookie}");
        using var privateList = await reader.GetAsync(Attempts);
        using var forbidden = await reader.PostAsJsonAsync(url, body);
        Assert.Equal(HttpStatusCode.Forbidden, privateList.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        using var empty = await client.PostAsync(url, null);
        using var unconfirmed = await client.PostAsJsonAsync(url, new { displayed.ReviewVersion });
        using var missing = await client.PostAsJsonAsync(url, new { confirmObservation = true });
        using var stale = await client.PostAsJsonAsync(url, new { reviewVersion = "stale", confirmObservation = true });
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, empty.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unconfirmed.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        wom.FreshRole = "Brassican";
        using var lower = await client.PostAsJsonAsync(url, body);
        Assert.Equal(HttpStatusCode.Conflict, lower.StatusCode);
        wom.FreshRole = null;
        using var unavailable = await client.PostAsJsonAsync(url, body);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        Assert.Equal("OPEN", (await db.LifecycleEvents.AsNoTracking().SingleAsync(e => e.Id == attempt.Id)).Status);
        wom.FreshRole = "Captain";
        using var reconciled = await client.PostAsJsonAsync(url, body);
        Assert.Equal(HttpStatusCode.OK, reconciled.StatusCode);
        Assert.Equal("Captain", (await reconciled.Content.ReadFromJsonAsync<WomReconciliationResult>())!.ObservedRole);
        using var replay = await client.PostAsJsonAsync(url, body);
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<WomAttemptReview[]>(Attempts))!);
        var saved = await db.LifecycleEvents.AsNoTracking().SingleAsync(e => e.Id == attempt.Id);
        Assert.Equal("DONE", saved.Status);
        Assert.Equal(attempt.MetadataJson, saved.MetadataJson);
        var audit = await db.LifecycleEvents.AsNoTracking().SingleAsync(e => e.EventType == PromotionWomRecovery.ReconciledEvent);
        Assert.True(LifecycleMetadataMatcher.HasStringProperty(audit.MetadataJson, "HandledBy", "contract-user"));
        Assert.True(LifecycleMetadataMatcher.HasIntProperty(audit.MetadataJson, "AttemptId", attempt.Id));
        Assert.False(await db.LifecycleEvents.AnyAsync(e => e.EventType == "WOM_ROLE_UPDATE_APPLIED"));
        Assert.Equal(PromotionStatus.DISMISSED, (await db.PromotionCandidates.AsNoTracking().SingleAsync()).Status);
        Assert.Equal("Brassican", (await db.Players.AsNoTracking().SingleAsync(p => p.Id == playerId)).CurrentRank);
    }

    private static async Task AssertProtectedPromotionsAsync(
        HttpClient client, TrackerDbContext db, int playerId, RunSyncContractTests.Rosters wom)
    {
        var player = await db.Players.SingleAsync(p => p.Id == playerId);
        player.EligibleRank = "Commander";
        var proposal = new PromotionCandidate
        {
            Player = player, OldRank = "Brassican", NewRank = "Commander", CreatedAt = DateTimeOffset.UtcNow,
            WomRoleAtEvaluation = "Brassican", CandidateType = PromotionCandidateType.needs_wom_rank_update
        };
        db.Add(proposal);
        db.PlayerSnapshots.Add(new PlayerSnapshot { PlayerId = playerId, TotalLevel = 2200, Timestamp = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        wom.FreshRole = "iMp";
        using var single = await client.PostAsync($"/api/promotions/{proposal.Id}/approve", null);
        Assert.Equal(HttpStatusCode.Conflict, single.StatusCode);
        Assert.Contains("protected", await single.Content.ReadAsStringAsync());
        wom.FreshRole = "Member";
        using var bulk = await client.PostAsync("/api/promotions/approve-all", null);
        Assert.Equal(HttpStatusCode.OK, bulk.StatusCode);
        var summary = await bulk.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, summary.GetProperty("approved").GetInt32());
        var skipped = Assert.Single(summary.GetProperty("womUpdates").EnumerateArray());
        Assert.False(skipped.GetProperty("success").GetBoolean());
        Assert.False(skipped.GetProperty("retryable").GetBoolean());
        Assert.Contains("individually", skipped.GetProperty("details").GetString());
        Assert.Equal(PromotionStatus.PENDING, (await db.PromotionCandidates.AsNoTracking().SingleAsync()).Status);
        Assert.Equal("Brassican", (await db.Players.AsNoTracking().SingleAsync(p => p.Id == playerId)).CurrentRank);
        Assert.False(await db.LifecycleEvents.AnyAsync(e =>
            e.EventType == "WOM_ROLE_UPDATE_APPLIED" || e.EventType == "PROMOTION_WOM_WRITE_ATTEMPT" ||
            e.EventType == "PROMOTION_DISCORD_ACTION_APPLIED"));
    }

    [PostgresFact]
    public async Task Authenticated_removal_checks_Temple_before_locking_and_rejects_a_replaced_episode()
    {
        await using var cluster = new DisposablePostgres();
        await cluster.StartAsync();
        await using var session = await cluster.OpenAsync();
        await using var admin = await cluster.OpenAsync();
        var credentials = Credentials();
        var settings = AuthSettings(credentials);
        settings["WiseOldMan:GroupId"] = "1";
        settings["WiseOldMan:VerificationCode"] = "fake";
        var builder = IsolatedBuilder(settings);
        var options = new DbContextOptionsBuilder<TrackerDbContext>().UseNpgsql(session.Database.GetDbConnection()).Options;
        builder.Services.AddScoped(_ => new TrackerDbContext(options));
        var providers = new ReviewControllerTests.FakeHttp { TempleJson = """["test_player"]""" };
        builder.Services.RemoveAll<IHttpClientFactory>().AddSingleton<IHttpClientFactory>(providers);
        await using var app = builder.Build();
        Program.ConfigureApp(app);

        var player = new Player { Username = "Test Player", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        admin.Add(player);
        await admin.SaveChangesAsync();
        LifecycleEvent Signal() => new()
        {
            PlayerId = player.Id, EventType = "TEMPLE_MISSING_ACTION_REQUIRED",
            MetadataJson = JsonUtil.Serialize(new { player.Username }), CreatedAt = DateTimeOffset.UtcNow
        };
        var first = Signal();
        admin.AddRange(first, new PromotionCandidate { PlayerId = player.Id });
        await admin.SaveChangesAsync();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await app.StartAsync(timeout.Token);
        try
        {
            var address = new Uri(Assert.Single(app.Urls));
            Assert.Equal("127.0.0.1", address.Host);
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
                { BaseAddress = address, Timeout = TimeSpan.FromSeconds(15) };
            using var login = await client.PostAsJsonAsync("/api/auth/login", credentials);
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            async Task<string> RemovalUrl()
            {
                var queue = await client.GetFromJsonAsync<JsonElement>("/api/review/queue");
                var version = Assert.Single(queue.EnumerateArray()).GetProperty("reviewVersion").GetString();
                return $"/api/review/players/{player.Id}/temple-missing/remove-db?reviewVersion={version}";
            }
            var url = await RemovalUrl();
            using var caughtUp = await client.PostAsync(url, null);
            Assert.Equal(HttpStatusCode.Conflict, caughtUp.StatusCode);
            Assert.Empty(providers.WomMethods);

            providers.TempleJson = "[]";
            foreach (var lockPlayer in new[] { true, false })
            {
                await using var busy = await admin.Database.BeginTransactionAsync();
                if (lockPlayer)
                    await admin.Database.ExecuteSqlInterpolatedAsync($"""SELECT "Id" FROM "Players" WHERE "Id" = {player.Id} FOR UPDATE""");
                else
                    await admin.Database.ExecuteSqlInterpolatedAsync($"""SELECT "Id" FROM "LifecycleEvents" WHERE "Id" = {first.Id} FOR UPDATE""");

                using var blocked = await client.PostAsync(url, null);
                Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
                Assert.Contains(MissingReviewLifecycle.Busy, await blocked.Content.ReadAsStringAsync());
                Assert.Empty(providers.WomMethods);
            }
            providers.DuringRequest = async () =>
            {
                // Both records must be writable from another session while the roster is in flight.
                await using var tx = await admin.Database.BeginTransactionAsync();
                await admin.Database.ExecuteSqlInterpolatedAsync($"""SELECT "Id" FROM "Players" WHERE "Id" = {player.Id} FOR UPDATE NOWAIT""");
                await admin.Database.ExecuteSqlInterpolatedAsync($"""SELECT "Id" FROM "LifecycleEvents" WHERE "Id" = {first.Id} FOR UPDATE NOWAIT""");
                first.Status = "DONE";
                admin.Add(Signal());
                await admin.SaveChangesAsync();
                await tx.CommitAsync();
            };
            using var replaced = await client.PostAsync(url, null);
            Assert.Equal(HttpStatusCode.Conflict, replaced.StatusCode);
            Assert.Empty(providers.WomMethods);
            Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, (await admin.Players.AsNoTracking().SingleAsync()).Status);
            Assert.Equal(PromotionStatus.PENDING, (await admin.PromotionCandidates.AsNoTracking().SingleAsync()).Status);
            Assert.False(await admin.LifecycleEvents.AnyAsync(e => e.EventType.EndsWith("_APPLIED")));

            providers.DuringRequest = null;
            var fresh = await RemovalUrl();
            Assert.NotEqual(url, fresh);
            using var removed = await client.PostAsync(fresh, null);
            Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
            Assert.Equal(HttpMethod.Delete, Assert.Single(providers.WomMethods));
            Assert.Equal(PlayerStatus.REMOVED_CONFIRMED, (await admin.Players.AsNoTracking().SingleAsync()).Status);
            Assert.Equal(PromotionStatus.DISMISSED, (await admin.PromotionCandidates.AsNoTracking().SingleAsync()).Status);
        }
        finally
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await app.StopAsync(shutdown.Token);
        }
    }

    private static async Task AssertManualPetsAsync(HttpClient client, TrackerDbContext db, int playerId)
    {
        using var missing = await client.PostAsJsonAsync(ManualPets(int.MaxValue), new { count = 10 });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        using var rejected = await client.PostAsJsonAsync(ManualPets(playerId), new { count = -1 });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("nonnegative", await rejected.Content.ReadAsStringAsync());
        await AssertOverrideAsync(9);

        // Ten pets would qualify for Captain, but this endpoint only saves the override.
        foreach (var count in new int?[] { 0, 10, null })
        {
            using var response = await client.PostAsJsonAsync(ManualPets(playerId), new { count });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await AssertOverrideAsync(count);
        }

        async Task AssertOverrideAsync(int? expected)
        {
            var saved = await db.Players.AsNoTracking().SingleAsync();
            Assert.Equal(playerId, saved.Id);
            Assert.Equal(expected, saved.ManualPetOverride);
            Assert.Equal(8, saved.StoredPetCount);
            Assert.Equal("Brassican", saved.EligibleRank);
            Assert.Equal("Brassican", saved.CurrentRank);
            Assert.Null(saved.LastSynced);
            Assert.Equal(9, (await db.PlayerSnapshots.AsNoTracking().SingleAsync()).PetCount);
            Assert.False(await db.PromotionCandidates.AnyAsync());
            Assert.False(await db.LifecycleEvents.AnyAsync());
        }
    }

    private static async Task AssertSignedOutAsync(HttpClient client, int playerId)
    {
        using var attempts = await client.GetAsync(Attempts);
        using var confirm = await client.PostAsJsonAsync($"{Attempts}/1/reconcile", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, attempts.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, confirm.StatusCode);
        using var session = await client.GetAsync("/api/auth/session");
        using var roster = await client.GetAsync(Roster);
        using var sync = await client.PostAsync(RunOnce, null);
        using var pets = await client.PostAsJsonAsync(ManualPets(playerId), new { count = -1 });
        Assert.Equal(HttpStatusCode.Unauthorized, pets.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, session.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, roster.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, sync.StatusCode);
    }

    private static LoginRequest Credentials() =>
        new("contract-user", Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));

    private static Dictionary<string, string?> AuthSettings(LoginRequest credentials) => new()
    {
        ["Auth:Username"] = credentials.Username, ["Auth:Password"] = credentials.Password
    };

    private static WebApplicationBuilder IsolatedBuilder(LoginRequest credentials) =>
        IsolatedBuilder(AuthSettings(credentials));

    private static WebApplicationBuilder IsolatedBuilder(Dictionary<string, string?> settings)
    {
        // No appsettings, user secrets, host-supplied URLs, connection strings or provider settings.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(Program).Assembly.GetName().Name,
            EnvironmentName = "ContractTest"
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(settings);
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
