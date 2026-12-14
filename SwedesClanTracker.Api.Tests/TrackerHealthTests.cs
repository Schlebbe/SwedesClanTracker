using System.Data.Common;
using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using SwedesClanTracker.Api.Controllers;
using SwedesClanTracker.Api.Services;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Api.Tests;

public sealed class TrackerHealthTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Fact]
    public async Task Fresh_discord_and_newer_status_rows_cannot_hide_a_stale_tracker()
    {
        await using var db = CreateDatabase();
        db.Players.Add(Member("Fresh", Now));
        db.LifecycleEvents.AddRange(
            Heartbeat("Tracker", "Waiting", Now.AddMinutes(-11), Now.AddDays(-1)),
            Heartbeat("Tracker", "Processing player", Now.AddMinutes(-4), Now.AddDays(-2), "Slow"),
            Heartbeat("Discord", "Working", Now, Now),
            Heartbeat("API", "Error", Now, Now));
        for (var index = 0; index < 52; index++)
            db.LifecycleEvents.Add(Heartbeat($"Other{index}", "Online", Now, Now));
        await db.SaveChangesAsync();

        var console = Console(db);
        var overview = await console.GetOverview(default);
        Assert.Equal("warning", overview.Health.Overall);
        Assert.Equal("stale", overview.Health.Worker.State);
        Assert.Equal("Slow", overview.Health.Worker.RelatedPlayer);
        Assert.Equal(Now.AddMinutes(-4), overview.Health.Worker.ObservedAt);
        var system = await console.GetSystem(default);
        Assert.Equal("stale", system.Checks.Single(x => x.Component == "Worker").State);
        Assert.Equal("working", system.Checks.Single(x => x.Component == "Discord").State);
        var app = new AppController(db, Config());
        var home = Value<HomeResponseDto>(await app.GetHome(default));
        Assert.Equal("warning", home.Health.Overall);
        Assert.Equal("Slow", home.Health.Worker.CurrentPlayer);
        var readiness = Value<ReadinessResponseDto>(await app.GetReadiness(default));
        Assert.Equal("Stale", readiness.Runtime.Single(x => x.Label == "Worker").State);
        Assert.Contains("Slow", readiness.Runtime.Single(x => x.Label == "Worker").Detail);
        var status = Value<LiveStatusResponse>(await new StatusController(db).Get(default));
        Assert.True(status.Components.Single(x => x.Component == "Tracker").IsStale);
        Assert.False(status.Components.Single(x => x.Component == "Discord").IsStale);
        Assert.Equal("Online", status.Components.Single(x => x.Component == "API").State);
    }

    [Fact]
    public async Task Latest_sync_is_not_roster_coverage_and_never_synced_is_not_zero_age()
    {
        await using var db = CreateDatabase();
        db.Players.AddRange(Member("Fresh", Now), Member("Late", Now.AddDays(-2)),
            Member("Waiting", null), Member("Tombstone", null, PlayerStatus.REMOVED_CONFIRMED));
        db.LifecycleEvents.AddRange(Heartbeat("Tracker", "Waiting", Now, Now), Heartbeat("Discord", "Online", Now, Now));
        await db.SaveChangesAsync();

        var overview = await Console(db).GetOverview(default);
        Assert.Equal("healthy", overview.Health.LatestSync.State);
        Assert.Equal("warning", overview.Health.Overall);
        var coverage = overview.Health.RosterSync;
        Assert.Equal("stale", coverage.State);
        Assert.Equal(3, coverage.TotalCount);
        Assert.Equal(1, coverage.OverdueCount);
        Assert.Equal(1, coverage.NeverSyncedCount);
        var stale = Assert.Single(overview.RosterAttention, x => x.Kind == "stale");
        Assert.Equal(2, stale.Count);
        Assert.Equal(Now.AddDays(-2), stale.OldestAt);
        var roster = await Console(db).GetRoster(null, null, null, "stale", null);
        Assert.Equal(["Late", "Waiting"], roster.Items.Select(x => x.Username));
        var home = Value<HomeResponseDto>(await new AppController(db, Config()).GetHome(default));
        Assert.Equal("warning", home.Health.Overall);
        Assert.Equal(2, home.RosterPosture.Single(x => x.Label == "Stale Sync").Value);
    }

    [Theory]
    [InlineData("Waiting", "Disabled", "healthy")]
    [InlineData("Processing player", "Online", "healthy")]
    [InlineData("Waiting", "Misconfigured", "warning")]
    [InlineData("Error", "Waiting", "warning")]
    [InlineData("Waiting", "Error", "warning")]
    [InlineData("Starting", "Waiting", "warning")]
    [InlineData("Unexpected", "Waiting", "warning")]
    public async Task Independent_worker_states_are_not_blanket_success(string tracker, string discord, string overall)
    {
        await using var db = CreateDatabase();
        db.Players.Add(Member("Fresh", Now));
        db.LifecycleEvents.AddRange(Heartbeat("Tracker", tracker, Now, Now),
            Heartbeat("Discord", discord, discord == "Disabled" ? Now.AddDays(-1) : Now, Now.AddDays(-1)));
        await db.SaveChangesAsync();

        var system = await Console(db).GetSystem(default);
        Assert.Equal(overall, system.Health.Overall);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(system));
    }

    [Fact]
    public async Task Empty_data_and_invalid_heartbeat_are_not_health_evidence()
    {
        await using var db = CreateDatabase();
        var empty = await Console(db).GetSystem(default);
        Assert.Equal("unknown", empty.Health.Worker.State);
        Assert.Equal("unavailable", empty.Health.LatestSync.State);
        Assert.Equal("warning", empty.Health.Overall);
        Assert.Equal(0, empty.Health.RosterSync.TotalCount);

        db.Players.Add(Member("Waiting", null));
        db.LifecycleEvents.AddRange(Heartbeat("Tracker", "Waiting", null, Now),
            Heartbeat("Discord", "Online", Now, Now));
        await db.SaveChangesAsync();
        var system = await Console(db).GetSystem(default);
        Assert.Equal("unknown", system.Health.Worker.State);
        Assert.Null(system.Health.Worker.ObservedAt);
        var live = Value<LiveStatusResponse>(await new StatusController(db).Get(default));
        Assert.True(live.Components.Single(x => x.Component == "Tracker").IsStale);
    }

    [Fact]
    public async Task Only_actual_client_keys_and_valid_explicit_group_ids_count_as_configured()
    {
        await using var db = CreateDatabase();
        var config = Config();
        var legacy = Value<ReadinessResponseDto>(await new AppController(db, config).GetReadiness(default));
        Assert.Equal("Configured", legacy.Config.Single(x => x.Key == "Temple API key").Value);
        Assert.Equal("Configured", legacy.Config.Single(x => x.Key == "WOM verification code").Value);
        config["Tracker:TempleApiCallsPerMinute"] = "private";
        config["Tracker:TempleApiKey"] = "private";
        config["Tracker:WomVerificationCode"] = "private";
        config["TempleOsrs:ApiKey"] = "";
        config["WiseOldMan:VerificationCode"] = null;
        config["TempleOsrs:GroupId"] = "bad-id";
        config["WiseOldMan:GroupId"] = "0";

        var system = await new ReadOnlyConsoleQueryService(db, config).GetSystemAsync(default);
        Assert.Equal(0, system.Health.Readiness.ConfiguredCount);
        Assert.All(system.Configuration, row => Assert.Equal("unavailable", row.State));
        legacy = Value<ReadinessResponseDto>(await new AppController(db, config).GetReadiness(default));
        Assert.Equal("Missing", legacy.Config.Single(x => x.Key == "Temple API key").Value);
        Assert.Equal("Missing", legacy.Config.Single(x => x.Key == "WOM verification code").Value);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(legacy));
    }

    [Fact]
    public async Task Diagnostic_endpoints_degrade_on_read_errors_but_never_manufacture_empty_work()
    {
        await using var db = CreateDatabase(new ThrowOnRead());
        var console = Console(db);
        var system = await console.GetSystem(default);
        Assert.Equal("warning", system.Health.Overall);
        Assert.Equal("healthy", system.Health.Api.State);
        Assert.Equal("unavailable", system.Health.Database.State);
        Assert.Equal("unavailable", system.Health.Worker.State);
        Assert.Null(system.Health.RosterSync.StaleCount);
        Assert.Null(system.Health.RosterSync.TotalCount);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(system));
        var legacy = Value<ReadinessResponseDto>(await new AppController(db, Config()).GetReadiness(default));
        Assert.Equal("Unavailable", legacy.Runtime.Single(x => x.Label == "PostgreSQL").State);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(legacy));
        await Assert.ThrowsAsync<ReadFailure>(() => console.GetOverview(default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => console.GetSystem(new CancellationToken(true)));
    }

    [Fact]
    public async Task Old_discord_does_not_mask_current_tracker_and_future_time_is_not_recent()
    {
        await using var db = CreateDatabase();
        db.Players.Add(Member("Fresh", Now));
        db.LifecycleEvents.AddRange(Heartbeat("Tracker", "Waiting", Now, Now),
            Heartbeat("Discord", "Online", Now.AddMinutes(-11), Now.AddDays(-1)),
            Heartbeat("Discord", "Waiting", Now.AddDays(1), Now),
            new LifecycleEvent { PlayerId = 1, EventType = AppStatusConstants.EventType, MetadataJson = "{" });
        await db.SaveChangesAsync();

        var system = await Console(db).GetSystem(default);
        Assert.Equal("healthy", system.Health.Worker.State);
        Assert.Equal("offline", system.Health.Discord.State);
        Assert.Equal("warning", system.Health.Overall);
        var readiness = Value<ReadinessResponseDto>(await new AppController(db, Config()).GetReadiness(default));
        Assert.Equal("Waiting", readiness.Runtime.Single(x => x.Label == "Worker").State);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" private response")]
    public async Task Temple_only_warning_is_allowlisted_without_exposing_provider_text(string suffix)
    {
        await using var db = CreateDatabase();
        db.Players.Add(Member("Fresh", Now));
        var tracker = Heartbeat("Tracker", "Error", Now, Now);
        tracker.MetadataJson = JsonUtil.Serialize(new { Component = "Tracker", State = "Error",
            HeartbeatAt = Now, Message = AppStatusConstants.TempleStatsOnly + suffix });
        db.LifecycleEvents.AddRange(tracker, Heartbeat("Discord", "Online", Now, Now));
        await db.SaveChangesAsync();

        var health = (await Console(db).GetSystem(default)).Health;
        var status = Value<LiveStatusResponse>(await new StatusController(db).Get(default));
        var message = status.Components.Single(x => x.Component == "Tracker").Message;
        Assert.Equal("warning", health.Overall);
        Assert.Equal("error", health.Worker.State);
        Assert.Equal(suffix.Length == 0 ? AppStatusConstants.TempleStatsOnly : "Component reported an error.", message);
        Assert.Equal(suffix.Length == 0, health.Worker.Detail.Contains(AppStatusConstants.TempleStatsOnly));
        Assert.DoesNotContain("private", health.Worker.Detail);
    }

    private static TrackerDbContext CreateDatabase(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<TrackerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .AddInterceptors(interceptors).Options);

    private static IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["TempleOsrs:ApiKey"] = "private",
        ["TempleOsrs:GroupId"] = "1",
        ["WiseOldMan:VerificationCode"] = "private",
        ["WiseOldMan:GroupId"] = "2"
    }).Build();

    private static T Value<T>(IActionResult result) => Assert.IsType<T>(Assert.IsType<OkObjectResult>(result).Value);
    private static ReadOnlyConsoleController Console(TrackerDbContext db) => new(new(db, Config()));

    private static Player Member(string name, DateTimeOffset? synced, PlayerStatus status = PlayerStatus.ACTIVE) =>
        new() { Username = name, LastSynced = synced, Status = status, LastSeen = Now };

    private static LifecycleEvent Heartbeat(string component, string state, DateTimeOffset? at, DateTimeOffset created, string? username = null) =>
        new()
        {
            PlayerId = 1, EventType = AppStatusConstants.EventType, CreatedAt = created,
            MetadataJson = JsonUtil.Serialize(new
            {
                Component = component, State = state, HeartbeatAt = at, Message = "private",
                Details = new { Username = username }
            })
        };

    private sealed class ReadFailure() : DbException("private diagnostic detail");

    private sealed class ThrowOnRead : IQueryExpressionInterceptor
    {
        public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData)
            => throw new ReadFailure();
    }
}
