using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Core;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public sealed partial class DiscordMissingActionBehaviorTests
{
    [Theory]
    [InlineData("automatic", true)]
    [InlineData("overlap", false)]
    [InlineData("legacy", false)]
    [InlineData("reinstate", false)]
    [InlineData("abort", false)]
    [InlineData("abort-during-fetch", false)]
    [InlineData("abort-with-update", true)]
    public async Task Discord_recovers_discovery_only_for_automatic_live_recovery_or_a_deliberate_update(
        string path, bool shouldMatch)
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        await using var db = new TrackerDbContext(options);
        var former = new Player { Username = "Former", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        db.Add(former);
        if (path == "legacy") db.Add(new Player { Username = "New Name", Status = PlayerStatus.ACTIVE });
        await db.SaveChangesAsync();
        db.Add(new PlayerSnapshot
        {
            PlayerId = former.Id, Timestamp = DateTimeOffset.UtcNow.AddHours(-2),
            TotalLevel = 2088, Ehb = 290, Ehp = 627, Collections = 325, PetCount = 1
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var temple = new PriorityRoster(["New Name"], (_, _) => Task.FromResult<PlayerStatsDto?>(null));
        var sync = new TrackerSyncService(db, temple, new FakeWiseOldManClient());
        var id = Assert.Single(await sync.SyncRosterAndQueueAsync(default));
        await sync.ProcessPlayerAsync(id, default); // No accepted stats before the next WOM-missing scan.
        db.ChangeTracker.Clear();
        Assert.Equal(id, Assert.Single(await sync.SyncRosterAndQueueAsync(default)));
        db.ChangeTracker.Clear();
        var missing = await db.Players.AsNoTracking().SingleAsync(p => p.Id == id);
        Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, missing.Status);
        Assert.Null(missing.LastSynced);
        if (path == "overlap")
        {
            await MissingReviewLifecycle.EnsureOpenPairAsync(db, missing, "test", default);
            await db.SaveChangesAsync();
        }

        var wom = new FakeWiseOldManClient(new Dictionary<string, string?> { ["New Name"] = "Brassican" });
        var state = new FakeMessageState();
        var channel = CreateFakeMessageChannel(state, 321UL, 900UL);
        await using var provider = BuildProvider(db, wom);
        using var worker = CreateWorker(provider, new RecordingHttpClientFactory(["New Name"]), new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel),
            UpdateComponentMessageAsync = (_, _) => Task.CompletedTask
        });
        SetWorkerDiscordState(worker, 321UL);
        async Task SelectAndAbortAsync()
        {
            await InvokePrivateAsync(worker, "CreateManualMissingRenameReviewAsync", db, former.Id, id,
                await VersionAsync(db, former.Id), await VersionAsync(db, id), "Tester", 123UL, CancellationToken.None);
            db.ChangeTracker.Clear();
            Assert.Equal(PlayerStatus.MERGE_SUGGESTED, (await db.Players.AsNoTracking().SingleAsync(p => p.Id == id)).Status);
            var result = await new MergeReviewService(db, wom).AbortAsync(id, "Tester", "test", default, await VersionAsync(db, id));
            Assert.True(result.Success, result.Message);
        }

        if (path is "abort" or "abort-with-update" or "abort-during-fetch")
        {
            // The roster recovers first; an operator chooses the recent ACTIVE
            // name for a manual review, then aborts before any stats arrive.
            Assert.Equal(id, Assert.Single(await new TrackerSyncService(db, temple, wom).SyncRosterAndQueueAsync(default)));
            db.ChangeTracker.Clear();
            Assert.Single(await db.LifecycleEvents.Where(e => e.PlayerId == id &&
                e.EventType == RenameReviewEventTypes.RecheckRequested && e.Status == "OPEN").ToListAsync());
            if (path == "abort-with-update")
                await InvokePrivateAsync(worker, "QueuePriorityUpdateAsync", "New Name", "Tester");
            if (path != "abort-during-fetch") await SelectAndAbortAsync();
        }
        else if (path == "reinstate")
            await InvokeHandlerAsync(worker, "HandleMissingWomButtonAsync", CreateComponent(),
                ["wommissing", "reinstate", id.ToString(), await VersionAsync(db, id)]);
        else
            await InvokePrivateAsync(worker, "PostWomMissingActionMessages", CancellationToken.None);

        db.ChangeTracker.Clear();
        Assert.Equal(PlayerStatus.ACTIVE, (await db.Players.AsNoTracking().SingleAsync(p => p.Id == id)).Status);
        Assert.Equal(0, state.SendCalls);
        Assert.Equal("DONE", (await db.LifecycleEvents.SingleAsync(e => e.PlayerId == id &&
            e.EventType == "WOM_MISSING_ACTION_REQUIRED")).Status);
        var pending = await db.LifecycleEvents.Where(e => e.PlayerId == id &&
            e.EventType == RenameReviewEventTypes.RecheckRequested && e.Status == "OPEN").ToListAsync();
        if (path == "abort-with-update")
            Assert.True(LifecycleMetadataMatcher.HasStringProperty(Assert.Single(pending).MetadataJson, "Source", "discord-slash-update"));

        // No intervening roster pass: only an eligible recovery or an explicit
        // recheck may create a suggestion on the first accepted observation.
        db.ChangeTracker.Clear();
        var stats = new PriorityRoster(["New Name"], async (_, _) =>
        {
            if (path == "abort-during-fetch") await SelectAndAbortAsync();
            return new(2088, 290, 627, 325);
        });
        await using var processing = new TrackerDbContext(options);
        await new TrackerSyncService(processing, stats, wom).ProcessPlayerAsync(id, default);
        db.ChangeTracker.Clear();
        Assert.Equal(shouldMatch ? PlayerStatus.MERGE_SUGGESTED : PlayerStatus.ACTIVE,
            (await db.Players.SingleAsync(p => p.Id == id)).Status);
        Assert.False(await db.LifecycleEvents.AnyAsync(e => e.PlayerId == id &&
            e.EventType == RenameReviewEventTypes.RecheckRequested && e.Status == "OPEN"));
        Assert.Equal(shouldMatch || path == "abort-during-fetch" ? 1 : 0, pending.Count);
        var suggestions = await db.LifecycleEvents.Where(e => e.PlayerId == id && e.EventType == "MERGE_ACTION_REQUIRED" &&
            e.Status == "OPEN").ToListAsync();
        if (shouldMatch)
            Assert.True(LifecycleMetadataMatcher.HasIntProperty(Assert.Single(suggestions).MetadataJson, "SuggestedPreviousPlayerId", former.Id));
        else
            Assert.Empty(suggestions);
    }
}
