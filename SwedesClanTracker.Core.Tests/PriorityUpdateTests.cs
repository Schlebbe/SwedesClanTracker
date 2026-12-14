using System.Reflection;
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
    public async Task Priority_request_survives_interrupted_fetch_and_acks_only_its_own_work_on_restart()
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var read = new TrackerDbContext(options);
        var player = new Player { Username = "Retry", Status = PlayerStatus.ACTIVE };
        read.Add(player);
        await read.SaveChangesAsync();

        var requestMethod = typeof(DiscordPromotionBotWorker).GetMethod("QueuePriorityUpdateAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var roles = new FakeWiseOldManClient(new Dictionary<string, string?> { ["Retry"] = "Brassican" });
        var timeout = TimeSpan.FromSeconds(10);
        var fetches = 0;
        foreach (var phase in new[] { "interrupt", "recover", "warning" })
        {
            // Simulate process loss: new worker, queue and scoped contexts, same durable store.
            var queue = new PlayerUpdateQueue();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var roster = new PriorityRoster(["Retry"], async (_, ct) =>
            {
                Interlocked.Increment(ref fetches);
                entered.SetResult();
                await release.Task.WaitAsync(ct);
                return phase != "warning" ? new(2100, 500, 700, 200) : new(100, 1, 1, 1);
            });
            await using var services = new ServiceCollection()
                .AddScoped(_ =>
                {
                    var context = new TrackerDbContext(options);
                    context.SavedChanges += (_, _) =>
                    {
                        if (context.LifecycleEvents.Local.Any(x => x.EventType == "PRIORITY_UPDATE_REQUEST" && x.Status == "DONE"))
                            stored.TrySetResult();
                    };
                    return context;
                })
                .AddSingleton<IWiseOldManClient>(roles)
                .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
                .AddSingleton<ITempleClient>(roster)
                .AddScoped<ITrackerSyncService, TrackerSyncService>()
                .BuildServiceProvider();
            var factory = services.GetRequiredService<IServiceScopeFactory>();
            var status = new AppStatusReporter(factory, NullLogger<AppStatusReporter>.Instance);
            using var tracker = new TrackerWorker(factory, queue, status, NullLogger<TrackerWorker>.Instance);
            using var bot = CreateWorker(services, new RecordingHttpClientFactory(["Retry"]), new(), queue);
            async Task RequestAsync() =>
                Assert.Contains("priority update", await (Task<string>)requestMethod.Invoke(bot, ["Retry", "Tester"])!);

            if (phase == "interrupt") await RequestAsync();
            await tracker.StartAsync(default);
            try
            {
                await entered.Task.WaitAsync(timeout);
                Assert.Single(await read.LifecycleEvents.AsNoTracking().Where(e =>
                    e.EventType == "PRIORITY_UPDATE_REQUEST" && e.Status == "OPEN").ToListAsync());
                if (phase == "interrupt") continue;
                if (phase == "recover") await RequestAsync(); // accepted during provider I/O
                release.SetResult();
                await stored.Task.WaitAsync(timeout);
            }
            finally
            {
                await tracker.StopAsync(default);
            }

            var requests = await read.LifecycleEvents.AsNoTracking()
                .Where(e => e.EventType == "PRIORITY_UPDATE_REQUEST").OrderBy(e => e.Id).ToListAsync();
            Assert.Equal(2, requests.Count);
            Assert.Equal("DONE", requests[0].Status);
            Assert.Equal(phase == "recover" ? "OPEN" : "DONE", requests[1].Status);
            Assert.Equal(1, await read.LifecycleEvents.CountAsync(e =>
                e.EventType == RenameReviewEventTypes.RecheckRequested && e.Status == "OPEN"));
            Assert.Equal(2100, (await read.PlayerSnapshots.SingleAsync()).TotalLevel);
            Assert.Equal(phase == "warning", await read.LifecycleEvents.AnyAsync(e =>
                e.EventType == PlayerSnapshotContaminationGuard.EventType && e.Status == "OPEN"));
        }
        Assert.Equal(3, fetches);
    }

    [Fact]
    public async Task Priority_no_stats_remains_open_and_retries_share_turns_with_normal_work()
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var read = new TrackerDbContext(options);
        string[] names = ["RetryA", "RetryB", "RetryC", "Normal"];
        foreach (var name in names) read.Add(new Player { Username = name, Status = PlayerStatus.ACTIVE });
        await read.SaveChangesAsync();
        foreach (var player in read.Players.Local.Where(p => p.Username != "Normal"))
            read.Add(new LifecycleEvent { PlayerId = player.Id, EventType = "PRIORITY_UPDATE_REQUEST" });
        await read.SaveChangesAsync();

        var attempts = new List<string>();
        var observed = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var roster = new PriorityRoster(names, async (name, ct) =>
        {
            attempts.Add(name);
            if (attempts.Count == 6)
            {
                observed.SetResult(attempts.ToArray());
                await Task.Delay(Timeout.Infinite, ct);
            }
            return null;
        });
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tracker:TempleApiCallsPerMinute"] = "120000"
        }).Build();
        await using var services = new ServiceCollection()
            .AddScoped(_ => new TrackerDbContext(options))
            .AddSingleton<IWiseOldManClient>(new FakeWiseOldManClient(names.ToDictionary(x => x, _ => (string?)"Brassican")))
            .AddSingleton<IConfiguration>(config)
            .AddSingleton<ITempleClient>(roster)
            .AddScoped<ITrackerSyncService, TrackerSyncService>()
            .BuildServiceProvider();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var status = new AppStatusReporter(factory, NullLogger<AppStatusReporter>.Instance);
        using var tracker = new TrackerWorker(factory, new PlayerUpdateQueue(), status,
            NullLogger<TrackerWorker>.Instance, new RosterClock());
        await tracker.StartAsync(default);
        try
        {
            var order = await observed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(names[..3], order.Take(3).Order().ToArray());
            Assert.DoesNotContain("Normal", order[..5]);
            Assert.Equal("Normal", order[5]); // Three manual requests, two fair retries, one normal turn.
        }
        finally
        {
            await tracker.StopAsync(default);
        }

        Assert.Equal(3, await read.LifecycleEvents.CountAsync(e => e.EventType == "PRIORITY_UPDATE_REQUEST" && e.Status == "OPEN"));
        Assert.Empty(read.PlayerSnapshots);
    }

    private sealed class RosterClock : TimeProvider
    {
        private long _minute;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMinutes(Interlocked.Increment(ref _minute));
    }

    [Fact]
    public async Task Priority_failed_save_is_recoverable_and_stale_or_foreign_notifications_are_ignored()
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var read = new TrackerDbContext(options);
        var player = new Player { Username = "Retry", Status = PlayerStatus.ACTIVE };
        var other = new Player { Username = "Other", Status = PlayerStatus.ACTIVE };
        read.AddRange(player, other);
        await read.SaveChangesAsync();
        var first = new LifecycleEvent { PlayerId = player.Id, EventType = "PRIORITY_UPDATE_REQUEST" };
        var second = new LifecycleEvent { PlayerId = player.Id, EventType = "PRIORITY_UPDATE_REQUEST" };
        var foreign = new LifecycleEvent { PlayerId = other.Id, EventType = "PRIORITY_UPDATE_REQUEST" };
        read.AddRange(first, second, foreign);
        await read.SaveChangesAsync();

        var queue = new PlayerUpdateQueue();
        queue.EnqueueBack(player.Id);
        queue.EnqueueFront(player.Id, first.Id);
        queue.EnqueueFront(player.Id, first.Id); // direct + recovered notification
        queue.EnqueueMissingPriority(player.Id, second.Id);
        Assert.True(queue.TryDequeue(out var target, out var ids));
        Assert.False(queue.TryDequeue(out _));
        Assert.Equal(player.Id, target);
        Assert.Equal(new[] { first.Id, second.Id }, ids.Order().ToArray());

        var attempts = 0;
        var roster = new PriorityRoster(["Retry"], (_, _) =>
        {
            attempts++;
            return Task.FromResult<PlayerStatsDto?>(new(2100, 500, 700, 200));
        });
        var roles = new FakeWiseOldManClient(new Dictionary<string, string?> { ["Retry"] = "Brassican" });
        await using (var interrupted = new TrackerDbContext(options))
        {
            interrupted.SavingChanges += (_, _) =>
            {
                Assert.Single(interrupted.PlayerSnapshots.Local);
                Assert.Equal(2, interrupted.LifecycleEvents.Local.Count(e => e.EventType == "PRIORITY_UPDATE_REQUEST" && e.Status == "DONE"));
                throw new InvalidOperationException("Simulated storage failure");
            };
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new TrackerSyncService(interrupted, roster, roles).ProcessPlayerAsync(target, default, ids));
        }
        Assert.Equal(3, await read.LifecycleEvents.CountAsync(e => e.Status == "OPEN"));
        Assert.Empty(read.PlayerSnapshots);
        await using var recovered = new TrackerDbContext(options);
        var sync = new TrackerSyncService(recovered, roster, roles);
        await sync.ProcessPlayerAsync(target, default, ids);
        await sync.ProcessPlayerAsync(target, default, [.. ids, foreign.Id]);
        Assert.Equal(2, attempts);
        Assert.Single(read.PlayerSnapshots);
        Assert.Equal(foreign.Id, await read.LifecycleEvents.Where(e =>
            e.EventType == "PRIORITY_UPDATE_REQUEST" && e.Status == "OPEN").Select(e => e.Id).SingleAsync());
    }

    private sealed class PriorityRoster(string[] names, Func<string, CancellationToken, Task<PlayerStatsDto?>> fetch) : ITempleClient
    {
        public Task<IReadOnlyList<string>> GetRosterAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(names);
        public Task<PlayerStatsDto?> GetPlayerStatsAsync(string username, CancellationToken ct) => fetch(username, ct);
        public Task<int?> GetPetsAsync(string username, CancellationToken ct) => Task.FromResult<int?>(1);
    }
}
