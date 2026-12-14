using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SwedesClanTracker.Core;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public sealed partial class DiscordMissingActionBehaviorTests
{
    [Fact]
    public async Task Slow_priority_roster_does_not_reopen_removal_or_acknowledge_superseded_request()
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
            player.Status = PlayerStatus.REMOVED_CONFIRMED;
            await admin.SaveChangesAsync();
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
            Assert.Equal(PlayerStatus.REMOVED_CONFIRMED, (await admin.Players.SingleAsync()).Status);
            Assert.Equal("OPEN", (await admin.LifecycleEvents.SingleAsync(e => e.Id == request.Id)).Status);
            Assert.False(await admin.LifecycleEvents.AnyAsync(e => e.EventType == "TEMPLE_MISSING_ACTION_REQUIRED"));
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
