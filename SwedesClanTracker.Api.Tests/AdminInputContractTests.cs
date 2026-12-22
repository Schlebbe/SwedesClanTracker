using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SwedesClanTracker.Api.Controllers;
using SwedesClanTracker.Core;
using SwedesClanTracker.Core.Tests.Postgres;

namespace SwedesClanTracker.Api.Tests;

public sealed class AdminInputContractTests
{
    private static readonly object?[] InvalidStatuses = [null, "unknown", -1, 999, "999", "NEW_PENDING_REVIEW, MISSING_PENDING_REVIEW"];

    [Fact]
    public void Missing_values_are_not_replaced_by_defaults_and_only_single_defined_statuses_bind()
    {
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SetManualPetRequest>("{}", json));
        Assert.Null(JsonSerializer.Deserialize<SetManualPetRequest>("""{"count":null}""", json)!.Count);

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SetStatusRequest>("{}", json));
        foreach (var invalid in InvalidStatuses)
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SetStatusRequest>(
                JsonSerializer.Serialize(new { status = invalid }), json));

        foreach (var status in Enum.GetValues<PlayerStatus>())
        {
            foreach (var value in new object[] { status.ToString(), (int)status, ((int)status).ToString() })
            {
                var body = JsonSerializer.Serialize(new { status = value });
                Assert.Equal(status, JsonSerializer.Deserialize<SetStatusRequest>(body, json)!.Status);
            }
        }
    }

    [PostgresFact]
    public async Task Admin_writes_require_explicit_values_before_changing_a_review_or_pet_override()
    {
        await using var cluster = new DisposablePostgres();
        await cluster.StartAsync();
        await using var db = await cluster.OpenAsync();
        var credentials = new LoginRequest("admin-test", Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        await using var app = BuildHost(db, credentials);
        Program.ConfigureApp(app);
        Assert.NotEmpty(await db.Database.GetAppliedMigrationsAsync());
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());

        var player = new Player
        {
            Username = "Pending", Status = PlayerStatus.NEW_PENDING_REVIEW,
            LastSeen = DateTimeOffset.UtcNow, StoredPetCount = 8, ManualPetOverride = 9
        };
        player.Snapshots.Add(new PlayerSnapshot { Timestamp = player.LastSeen, PetCount = 9 });
        db.Players.Add(player);
        await db.SaveChangesAsync();
        db.LifecycleEvents.Add(new LifecycleEvent { PlayerId = player.Id, EventType = "NEW_PLAYER", CreatedAt = player.LastSeen });
        await db.SaveChangesAsync();

        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await app.StartAsync(startup.Token);
        var address = new Uri(Assert.Single(app.Urls));
        Assert.Equal("127.0.0.1", address.Host);
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            BaseAddress = address, Timeout = TimeSpan.FromSeconds(15)
        };

        var pets = $"/api/players/{player.Id}/manual-pets";
        var review = $"/api/review/players/{player.Id}";
        await Post(pets, new { }, HttpStatusCode.Unauthorized);
        await Post($"{review}/status", new { }, HttpStatusCode.Unauthorized);
        await Post("/api/auth/login", credentials, HttpStatusCode.OK);
        var status = await StatusUrl();
        await Post($"/api/review/players/{int.MaxValue}/status", new { status = "ACTIVE" }, HttpStatusCode.NotFound);
        await Post($"/api/players/{int.MaxValue}/manual-pets", new { count = 0 }, HttpStatusCode.NotFound);
        await Post($"{review}/status", new { status = "ACTIVE" }, HttpStatusCode.Conflict);

        await Post(pets, new { }, HttpStatusCode.BadRequest);
        await Post(status, new { }, HttpStatusCode.BadRequest);
        await Post(pets, new { pets = 0 }, HttpStatusCode.BadRequest);
        await Post(pets, new { count = -1 }, HttpStatusCode.BadRequest);
        await Post(status, new { state = "ACTIVE" }, HttpStatusCode.BadRequest);
        foreach (var invalid in InvalidStatuses)
            await Post(status, new { status = invalid }, HttpStatusCode.BadRequest);

        var saved = await db.Players.AsNoTracking().SingleAsync();
        Assert.Equal(9, saved.ManualPetOverride);
        Assert.Equal(PlayerStatus.NEW_PENDING_REVIEW, saved.Status);
        var pending = Assert.Single(await db.LifecycleEvents.AsNoTracking().ToListAsync());
        Assert.Equal("NEW_PLAYER", pending.EventType);
        Assert.Equal("OPEN", pending.Status);

        await Post(pets, new { count = (int?)null }, HttpStatusCode.OK);
        saved = await db.Players.AsNoTracking().SingleAsync();
        Assert.Null(saved.ManualPetOverride);
        Assert.Equal(8, saved.StoredPetCount);
        Assert.Equal("Brassican", saved.EligibleRank);
        Assert.Equal(9, (await db.PlayerSnapshots.AsNoTracking().SingleAsync()).PetCount);
        Assert.False(await db.PromotionCandidates.AnyAsync());

        await Post(status, new { status = 0 }, HttpStatusCode.OK);
        Assert.Equal(PlayerStatus.ACTIVE, (await db.Players.AsNoTracking().SingleAsync()).Status);
        Assert.Equal("DONE", (await db.LifecycleEvents.AsNoTracking().SingleAsync(e => e.Id == pending.Id)).Status);
        Assert.Equal(1, await db.LifecycleEvents.CountAsync(e => e.EventType == "STATUS_UPDATED"));
        await Post(status, new { status = "REMOVED_CONFIRMED" }, HttpStatusCode.Conflict);
        await Post(await StatusUrl(), new { status = "removed_confirmed" }, HttpStatusCode.OK);
        Assert.Equal(PlayerStatus.REMOVED_CONFIRMED, (await db.Players.AsNoTracking().SingleAsync()).Status);

        async Task<string> StatusUrl()
        {
            var json = await client.GetFromJsonAsync<JsonElement>($"{review}/version");
            return $"{review}/status?reviewVersion={json.GetProperty("reviewVersion").GetString()}";
        }

        async Task Post(string url, object body, HttpStatusCode expected)
        {
            using var result = await client.PostAsJsonAsync(url, body);
            Assert.Equal(expected, result.StatusCode);
        }
    }

    private static WebApplication BuildHost(TrackerDbContext db, LoginRequest credentials)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(Program).Assembly.GetName().Name, EnvironmentName = "ContractTest"
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.Configuration["Auth:Username"] = credentials.Username;
        builder.Configuration["Auth:Password"] = credentials.Password;
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddRouting();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        Program.ConfigureServices(builder);

        // Only serial requests on the fixture's already verified connection. No real providers.
        var options = new DbContextOptionsBuilder<TrackerDbContext>().UseNpgsql(db.Database.GetDbConnection()).Options;
        builder.Services.RemoveAll<TrackerDbContext>().AddScoped(_ => new TrackerDbContext(options));
        var rosters = new RunSyncContractTests.Rosters();
        builder.Services.RemoveAll<ITempleClient>().AddSingleton<ITempleClient>(rosters);
        builder.Services.RemoveAll<IWiseOldManClient>().AddSingleton<IWiseOldManClient>(rosters);
        builder.Services.ConfigureHttpClientDefaults(client =>
            client.ConfigurePrimaryHttpMessageHandler(() => throw new InvalidOperationException("Outbound HTTP disabled.")));
        return builder.Build();
    }
}
