using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SwedesClanTracker.Core;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public sealed partial class DiscordMissingActionBehaviorTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Slow_priority_roster_does_not_reopen_removal_or_acknowledge_superseded_request(bool newerRoster)
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var admin = new TrackerDbContext(options);
        var player = new Player { Username = "Original", Status = PlayerStatus.ACTIVE };
        admin.Add(player);
        await admin.SaveChangesAsync();
        var request = new LifecycleEvent { PlayerId = player.Id, EventType = "PRIORITY_UPDATE_REQUEST" };
        admin.Add(request);
        await admin.SaveChangesAsync();

        var temple = new DelayedRoster(async () =>
        {
            if (newerRoster)
            {
                // A faster run-once pass changes only LastSeen, not status or review IDs.
                var roles = new FakeWiseOldManClient(new Dictionary<string, string?> { [player.Username] = player.CurrentRank });
                var service = new TrackerSyncService(admin, new FakeTempleRoster([player.Username]), roles);
                Assert.Equal([player.Id], await service.SyncRosterAndQueueAsync(default));
            }
            else
            {
                player.Status = PlayerStatus.REMOVED_CONFIRMED;
                await admin.SaveChangesAsync();
            }
        });
        await using var services = new ServiceCollection()
            .AddScoped(_ => new TrackerDbContext(options))
            .AddSingleton<IWiseOldManClient>(new FakeWiseOldManClient())
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<ITempleClient>(temple)
            .AddScoped<ITrackerSyncService, TrackerSyncService>()
            .BuildServiceProvider();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var status = new AppStatusReporter(factory, NullLogger<AppStatusReporter>.Instance);
        using var tracker = new TrackerWorker(factory, new PlayerUpdateQueue(), status, NullLogger<TrackerWorker>.Instance);
        await tracker.StartAsync(default);
        try
        {
            // The regular roster starts after the priority pass has committed.
            await temple.RegularRoster.Task.WaitAsync(TimeSpan.FromSeconds(10));
            admin.ChangeTracker.Clear();
            var saved = await admin.Players.SingleAsync();
            Assert.Equal(newerRoster ? PlayerStatus.ACTIVE : PlayerStatus.REMOVED_CONFIRMED, saved.Status);
            if (newerRoster) Assert.NotEqual(default, saved.LastSeen);
            Assert.Equal("OPEN", (await admin.LifecycleEvents.SingleAsync(e => e.Id == request.Id)).Status);
            Assert.False(await admin.LifecycleEvents.AnyAsync(e => e.EventType == "TEMPLE_MISSING_ACTION_REQUIRED"));
        }
        finally
        {
            await tracker.StopAsync(default);
        }
    }

    [Postgres.PostgresFact]
    public async Task Postgres_busy_priority_owner_stays_open_while_unrelated_missing_request_completes()
    {
        await using var cluster = new Postgres.DisposablePostgres();
        await cluster.StartAsync();
        await using var admin = await cluster.OpenAsync();
        await admin.Database.MigrateAsync();
        var busy = new Player { Username = "Busy", Status = PlayerStatus.ACTIVE };
        var free = new Player { Username = "Free", Status = PlayerStatus.ACTIVE };
        admin.AddRange(busy, free);
        await admin.SaveChangesAsync();
        foreach (var player in new[] { busy, free })
            admin.Add(new LifecycleEvent { PlayerId = player.Id, EventType = "PRIORITY_UPDATE_REQUEST" });
        await admin.SaveChangesAsync();
        await using var held = await ReviewCases.LockAsync(admin, default, busy.Id);
        Assert.NotNull(held);
        await using var worker = await cluster.OpenAsync();
        var temple = new DelayedRoster(() => Task.CompletedTask);
        await using var services = new ServiceCollection()
            .AddSingleton(worker)
            .AddSingleton<IWiseOldManClient>(new FakeWiseOldManClient())
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<ITempleClient>(temple)
            .AddScoped<ITrackerSyncService, TrackerSyncService>()
            .BuildServiceProvider();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var status = new AppStatusReporter(factory, NullLogger<AppStatusReporter>.Instance);
        using var tracker = new TrackerWorker(factory, new PlayerUpdateQueue(), status, NullLogger<TrackerWorker>.Instance);
        await tracker.StartAsync(default);
        try
        {
            await temple.RegularRoster.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var players = await admin.Players.AsNoTracking().ToDictionaryAsync(p => p.Id);
            var requests = await admin.LifecycleEvents.AsNoTracking().Where(e => e.EventType == "PRIORITY_UPDATE_REQUEST")
                .ToDictionaryAsync(e => e.PlayerId, e => e.Status);
            Assert.Equal(PlayerStatus.ACTIVE, players[busy.Id].Status);
            Assert.Equal("OPEN", requests[busy.Id]);
            Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, players[free.Id].Status);
            Assert.Equal("DONE", requests[free.Id]);
            Assert.Equal(free.Id, (await admin.LifecycleEvents.AsNoTracking()
                .SingleAsync(e => e.EventType == "TEMPLE_MISSING_ACTION_REQUIRED")).PlayerId);
        }
        finally
        {
            await tracker.StopAsync(default);
        }
    }

    private sealed class DelayedRoster(Func<Task> edit) : ITempleClient
    {
        public TaskCompletionSource RegularRoster { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int calls;

        public async Task<IReadOnlyList<string>> GetRosterAsync(CancellationToken ct)
        {
            if (++calls == 1) await edit();
            else
            {
                RegularRoster.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            return [];
        }

        public Task<PlayerStatsDto?> GetPlayerStatsAsync(string username, CancellationToken ct) => throw new NotSupportedException();
        public Task<int?> GetPetsAsync(string username, CancellationToken ct) => throw new NotSupportedException();
    }
}
