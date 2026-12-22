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
    public async Task Bounded_priority_update_stops_requeueing_no_stats_and_accepts_a_fresh_command()
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var read = new TrackerDbContext(options);
        string[] names = ["Alpha", "Bravo", "Charlie", "Retry_Name"];
        foreach (var name in names) read.Add(new Player { Username = name, Status = PlayerStatus.ACTIVE });
        await read.SaveChangesAsync();

        var order = new List<string>();
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var responses = new RecordingHttpClientFactory { RosterJson = """{"error":"Unknown player"}""" };
        using var http = responses.CreateClient("Temple");
        var parser = new TempleClient(http, NullLogger<TempleClient>.Instance);
        var temple = new PriorityRoster(names, async (name, ct) =>
        {
            order.Add(name);
            if (order.Count == 6)
            {
                observed.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            return await parser.GetPlayerStatsAsync(name, ct);
        });
        var roles = new FakeWiseOldManClient(names.ToDictionary(UsernameRules.NormalizeUsername, _ => (string?)"Brassican"));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tracker:TempleApiCallsPerMinute"] = "120000"
        }).Build();
        await using var services = new ServiceCollection()
            .AddScoped(_ => new TrackerDbContext(options))
            .AddSingleton<IWiseOldManClient>(roles)
            .AddSingleton<IConfiguration>(config)
            .AddSingleton<ITempleClient>(temple)
            .AddScoped<ITrackerSyncService, TrackerSyncService>()
            .BuildServiceProvider();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var status = new AppStatusReporter(factory, NullLogger<AppStatusReporter>.Instance);
        var queue = new PlayerUpdateQueue();
        using var bot = CreateWorker(services, new RecordingHttpClientFactory(names), new(), queue);
        await InvokePrivateAsync(bot, "QueuePriorityUpdateAsync", "retry name", "Tester");
        using var tracker = new TrackerWorker(factory, queue, status, NullLogger<TrackerWorker>.Instance, new RosterClock());
        await tracker.StartAsync(default);
        try
        {
            await observed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await tracker.StopAsync(default);
        }

        // Every turn began a new roster pass. After three real attempts the normal FIFO
        // advances instead of losing two turns out of three to the same request forever.
        Assert.Equal(["Retry_Name", "Retry_Name", "Retry_Name", "Alpha", "Bravo", "Charlie"], order);
        Assert.Equal(5, responses.RequestCount);
        var failed = await read.LifecycleEvents.AsNoTracking().SingleAsync(e => e.EventType == "PRIORITY_UPDATE_REQUEST");
        Assert.Equal("FAILED", failed.Status);
        Assert.True(LifecycleMetadataMatcher.HasIntProperty(failed.MetadataJson, "FailedAttempts", 3));
        Assert.True(LifecycleMetadataMatcher.HasStringProperty(failed.MetadataJson, "RequestedBy", "Tester"));
        var history = LifecycleActionHistory.Read(failed.EventType, failed.MetadataJson);
        Assert.Equal("Priority update failed", history?.Title);
        Assert.Contains("no stats", history!.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(read.PlayerSnapshots);
        Assert.Empty(read.PromotionCandidates);
        Assert.Null((await read.Players.AsNoTracking().SingleAsync(p => p.Id == failed.PlayerId)).LastSynced);

        await InvokePrivateAsync(bot, "QueuePriorityUpdateAsync", "Retry_Name", "Tester");
        Assert.True(queue.TryDequeue(out var target, out var ids));
        Assert.Equal(failed.PlayerId, target);
        Assert.NotEqual(failed.Id, Assert.Single(ids));
        var ready = new PriorityRoster(names, (_, _) => Task.FromResult<PlayerStatsDto?>(new(1800, 10, 10, 1)));
        await using var retry = new TrackerDbContext(options);
        await new TrackerSyncService(retry, ready, roles).ProcessPlayerAsync(target, default, ids);
        var requests = await read.LifecycleEvents.AsNoTracking().Where(e => e.EventType == "PRIORITY_UPDATE_REQUEST")
            .OrderBy(e => e.Id).ToArrayAsync();
        Assert.Equal(["FAILED", "DONE"], requests.Select(e => e.Status));
        Assert.Equal(1800, (await read.PlayerSnapshots.SingleAsync()).TotalLevel);
    }

    [Fact]
    public async Task Bounded_priority_retry_survives_restart_and_charges_only_the_requests_fetched()
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var read = new TrackerDbContext(options);
        var player = new Player { Username = "Retry", Status = PlayerStatus.ACTIVE };
        var other = new Player { Username = "Waiting", Status = PlayerStatus.ACTIVE };
        read.AddRange(player, other);
        await read.SaveChangesAsync();
        var old = new LifecycleEvent { PlayerId = player.Id, EventType = "PRIORITY_UPDATE_REQUEST", MetadataJson = "invalid" };
        var newer = new LifecycleEvent { PlayerId = player.Id, EventType = old.EventType };
        read.Add(old);
        await read.SaveChangesAsync();

        string[] names = [player.Username, other.Username];
        var roles = new FakeWiseOldManClient(names.ToDictionary(x => x, _ => (string?)"Brassican"));
        async Task AttemptAsync(ITempleClient source, params int[] ids)
        {
            await using var scope = new TrackerDbContext(options);
            await new TrackerSyncService(scope, source, roles).ProcessPlayerAsync(player.Id, default, ids);
        }
        Task<LifecycleEvent> RequestAsync(int id) => read.LifecycleEvents.AsNoTracking().SingleAsync(e => e.Id == id);
        var timeout = new PriorityRoster(names, (_, _) => throw new TaskCanceledException("private-timeout"));
        await Assert.ThrowsAsync<TaskCanceledException>(() => AttemptAsync(timeout, old.Id));
        var retry = await RequestAsync(old.Id);
        Assert.Equal("OPEN", retry.Status);
        Assert.True(LifecycleMetadataMatcher.HasStringProperty(retry.MetadataJson, "LastFailure", "Timeout"));
        Assert.DoesNotContain("private-timeout", retry.MetadataJson);
        Assert.Null(LifecycleActionHistory.Read(retry.EventType, retry.MetadataJson));

        // A restart forgets the in-memory set of attempts. This retry still
        // goes behind a waiting review, not back to the manual front.
        var queue = new PlayerUpdateQueue();
        queue.EnqueueMissingPriority(other.Id);
        var roster = new FakeTempleRoster(names);
        await using var services = new ServiceCollection()
            .AddScoped(_ => new TrackerDbContext(options))
            .AddSingleton<IWiseOldManClient>(roles)
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<ITempleClient>(roster)
            .AddScoped<ITrackerSyncService, TrackerSyncService>()
            .BuildServiceProvider();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var status = new AppStatusReporter(factory, NullLogger<AppStatusReporter>.Instance);
        using var tracker = new TrackerWorker(factory, queue, status, NullLogger<TrackerWorker>.Instance);
        await tracker.StartAsync(default);
        try { Assert.Equal(other.Username, await roster.FirstLookup.Task.WaitAsync(TimeSpan.FromSeconds(10))); }
        finally { await tracker.StopAsync(default); }
        Assert.True(queue.TryDequeue(out var target, out var ids));
        Assert.Equal(player.Id, target);
        Assert.Equal(old.Id, Assert.Single(ids));
        Assert.Equal(retry.MetadataJson, (await RequestAsync(old.Id)).MetadataJson);

        var ready = new PriorityRoster(names, (_, _) => Task.FromResult<PlayerStatsDto?>(new(1800, 10, 10, 1)));
        roles.DuringRoleRead = async _ =>
        {
            read.Add(newer);
            await read.SaveChangesAsync();
            throw new WiseOldManRateLimitException(DateTimeOffset.UtcNow.AddMinutes(2), "private-provider-message");
        };
        await Assert.ThrowsAsync<WiseOldManRateLimitException>(() => AttemptAsync(ready, ids));
        Assert.Equal("{}", (await RequestAsync(newer.Id)).MetadataJson);
        var error = new PriorityRoster(names, (_, _) => throw new HttpRequestException("private-provider-message"));
        await Assert.ThrowsAsync<HttpRequestException>(() => AttemptAsync(error, old.Id, newer.Id));
        var failed = await RequestAsync(old.Id);
        Assert.Equal("FAILED", failed.Status);
        Assert.True(LifecycleMetadataMatcher.HasStringProperty(failed.MetadataJson, "LastFailure", "ProviderError"));
        Assert.DoesNotContain("private-provider-message", failed.MetadataJson);
        Assert.Equal("OPEN", (await RequestAsync(newer.Id)).Status);
        Assert.True(LifecycleMetadataMatcher.HasIntProperty((await RequestAsync(newer.Id)).MetadataJson, "FailedAttempts", 1));
        Assert.Empty(read.PlayerSnapshots);
        Assert.Equal(0, (await read.Players.AsNoTracking().SingleAsync(p => p.Id == player.Id)).StoredPetCount);
        roles.DuringRoleRead = null;
        await AttemptAsync(ready, old.Id, newer.Id);
        Assert.Equal("DONE", (await RequestAsync(newer.Id)).Status);
        Assert.Equal("FAILED", (await RequestAsync(old.Id)).Status);
        Assert.Single(read.PlayerSnapshots);
    }

    [Postgres.PostgresFact]
    public async Task Bounded_priority_failure_rechecks_ownership_and_attempt_version_and_rolls_back_on_save_failure()
    {
        await using var cluster = new Postgres.DisposablePostgres();
        await cluster.StartAsync();
        await using var admin = await cluster.OpenAsync();
        await admin.Database.MigrateAsync();
        var player = new Player { Username = "Original", Status = PlayerStatus.ACTIVE };
        var other = new Player { Username = "Canonical", Status = PlayerStatus.ACTIVE };
        admin.AddRange(player, other);
        await admin.SaveChangesAsync();
        var request = new LifecycleEvent
        {
            PlayerId = player.Id, EventType = "PRIORITY_UPDATE_REQUEST",
            CreatedAt = DateTimeOffset.UnixEpoch.AddTicks(1)
        };
        admin.Add(request);
        await admin.SaveChangesAsync();
        var roles = new FakeWiseOldManClient();
        var empty = new PriorityRoster([], (_, _) => Task.FromResult<PlayerStatsDto?>(null));
        Task<LifecycleEvent> SavedAsync() => admin.LifecycleEvents.AsNoTracking().SingleAsync(e => e.Id == request.Id);
        Task ProcessAsync(TrackerDbContext context, ITempleClient source, int id) =>
            new TrackerSyncService(context, source, roles).ProcessPlayerAsync(id, default, [request.Id]);

        await using var slow = await cluster.OpenAsync();
        await slow.LifecycleEvents.LoadAsync(); // earlier worker roster pass
        await ProcessAsync(slow, new PriorityRoster([], async (_, _) =>
        {
            Assert.Null(slow.Database.CurrentTransaction);
            await ProcessAsync(admin, empty, player.Id);
            await ProcessAsync(admin, empty, player.Id);
            return null;
        }), player.Id);
        var prior = await SavedAsync();
        Assert.Equal("OPEN", prior.Status);
        Assert.True(LifecycleMetadataMatcher.HasIntProperty(prior.MetadataJson, "FailedAttempts", 2));
        await using (var interrupted = await cluster.OpenAsync())
        {
            interrupted.SavedChanges += (_, _) => throw new InvalidOperationException("Abort before commit");
            await Assert.ThrowsAsync<InvalidOperationException>(() => ProcessAsync(interrupted, empty, player.Id));
        }
        Assert.Equal("OPEN", (await SavedAsync()).Status);
        Assert.Equal(prior.MetadataJson, (await SavedAsync()).MetadataJson);

        slow.ChangeTracker.Clear();
        await ProcessAsync(slow, new PriorityRoster([], async (_, _) =>
        {
            var transferred = await admin.LifecycleEvents.SingleAsync();
            transferred.PlayerId = other.Id;
            await admin.SaveChangesAsync();
            return null;
        }), player.Id);
        Assert.Equal(other.Id, (await SavedAsync()).PlayerId);
        Assert.Equal("OPEN", (await SavedAsync()).Status);
        Assert.Equal(prior.MetadataJson, (await SavedAsync()).MetadataJson);
        await ProcessAsync(slow, empty, other.Id);
        Assert.Equal("FAILED", (await SavedAsync()).Status);
        Assert.Empty(await admin.PlayerSnapshots.ToListAsync());
    }
}
