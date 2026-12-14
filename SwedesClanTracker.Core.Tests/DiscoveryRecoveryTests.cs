using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Core;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public sealed partial class DiscordMissingActionBehaviorTests
{
    [Theory]
    [InlineData("automatic", true)]
    [InlineData("automatic-preloaded", true)]
    [InlineData("automatic-during-fetch", true)]
    [InlineData("overlap", false)]
    [InlineData("legacy", false)]
    [InlineData("reinstate", false)]
    [InlineData("abort", false)]
    [InlineData("abort-during-fetch", false)]
    [InlineData("abort-during-wom", false)]
    [InlineData("later-player", false)]
    [InlineData("abort-with-update", true)]
    public async Task Discord_recovers_discovery_only_for_automatic_live_recovery_or_a_deliberate_update(
        string path, bool shouldMatch)
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        await using var db = new TrackerDbContext(options);
        await using var processing = new TrackerDbContext(options);
        await ExerciseRecoveryAsync(path, shouldMatch, db, processing);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Deferred_roster_recovery_rejects_a_consumed_requirement_but_not_stable_overlap(bool competing)
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var admin = new TrackerDbContext(options);
        var discover = new TrackerSyncService(admin, new FakeTempleRoster(["New Name"]), new FakeWiseOldManClient());
        var id = Assert.Single(await discover.SyncRosterAndQueueAsync(default));
        admin.ChangeTracker.Clear();
        await discover.SyncRosterAndQueueAsync(default);
        admin.ChangeTracker.Clear();
        var player = await admin.Players.SingleAsync();
        var required = await admin.LifecycleEvents.SingleAsync(e => e.EventType == "WOM_MISSING_ACTION_REQUIRED");
        var previousSeen = DateTimeOffset.UtcNow.AddDays(-1);
        var ordinary = new Player { Username = "Normal", Status = PlayerStatus.ACTIVE, LastSeen = previousSeen };
        admin.Add(ordinary);
        if (!competing)
            admin.Add(new LifecycleEvent { PlayerId = id, EventType = "DISCORD_MARK_RENAME_SUSPECT" });
        await admin.SaveChangesAsync();

        await using var roster = new TrackerDbContext(options);
        var sync = new TrackerSyncService(roster, new FakeTempleRoster(["New Name", "Normal"]),
            new FakeWiseOldManClient(new Dictionary<string, string?> { ["New Name"] = "Brassican", ["Normal"] = "Brassican" }));
        if (competing)
        {
            // Complete the decision after the roster reads the original evidence
            // but before its one final save. No ordinary heartbeat may leak out.
            roster.ChangeTracker.Tracked += (_, e) =>
            {
                if (e.Entry.Entity is not LifecycleEvent row || row.Id != required.Id) return;
                required.Status = "DONE";
                player.Status = PlayerStatus.ACTIVE;
                admin.SaveChanges();
            };
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => sync.SyncRosterAndQueueAsync(default));
        }
        else
        {
            await sync.SyncRosterAndQueueAsync(default);
        }

        admin.ChangeTracker.Clear();
        Assert.Equal(PlayerStatus.ACTIVE, (await admin.Players.SingleAsync(p => p.Id == id)).Status);
        Assert.Equal(competing, previousSeen == (await admin.Players.SingleAsync(p => p.Id == ordinary.Id)).LastSeen);
        Assert.False(await admin.LifecycleEvents.AnyAsync(e => e.EventType == RenameReviewEventTypes.RecheckRequested));
    }

    [Fact]
    public async Task Discovery_flushes_only_the_expected_staged_companion_without_losing_its_repair()
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new TrackerDbContext(options);
        var owner = new Player { Username = "Owner", Status = PlayerStatus.MERGE_SUGGESTED };
        var old = new Player { Username = "Old", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        db.AddRange(owner, old);
        await db.SaveChangesAsync();
        var metadata = JsonUtil.Serialize(new { NewPlayer = owner.Username, SuggestedPreviousPlayerId = old.Id });
        db.Add(new LifecycleEvent { PlayerId = owner.Id, EventType = "MERGE_SUGGESTED", MetadataJson = metadata });
        var service = new TrackerSyncService(db, new FakeTempleRoster(["Owner", "Discovered"]), new FakeWiseOldManClient());
        Assert.Contains(owner.Id, await service.SyncRosterAndQueueAsync(default));
        db.ChangeTracker.Clear();
        var rows = await db.LifecycleEvents.Where(e => e.PlayerId == owner.Id && e.Status == "OPEN").ToListAsync();
        Assert.Equal(["MERGE_ACTION_REQUIRED", "MERGE_SUGGESTED"], rows.Select(e => e.EventType).Order());
        Assert.All(rows, e => Assert.Equal(metadata, e.MetadataJson));
        Assert.False(await db.LifecycleEvents.AnyAsync(e => e.PlayerId == old.Id));
    }

    [Postgres.PostgresFact]
    public async Task Postgres_busy_deferred_discovery_preserves_requirement_and_allows_unrelated_recovery()
    {
        await using var cluster = new Postgres.DisposablePostgres();
        await cluster.StartAsync();
        await using var admin = await cluster.OpenAsync();
        await admin.Database.MigrateAsync();
        var discovery = new TrackerSyncService(admin, new FakeTempleRoster(["New Name"]), new FakeWiseOldManClient());
        var id = Assert.Single(await discovery.SyncRosterAndQueueAsync(default));
        admin.ChangeTracker.Clear();
        await discovery.SyncRosterAndQueueAsync(default); // Defer this genuine discovery while WOM is missing.
        admin.ChangeTracker.Clear();
        var before = await admin.Players.AsNoTracking().SingleAsync();
        var required = await admin.LifecycleEvents.AsNoTracking().SingleAsync(e =>
            e.PlayerId == id && e.EventType == "WOM_MISSING_ACTION_REQUIRED" && e.Status == "OPEN");
        Assert.True(DeferredDiscovery.IsMarker(required));
        var free = new Player { Username = "Normal", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        admin.Add(free);
        await admin.SaveChangesAsync();

        await using var roster = await cluster.OpenAsync();
        var service = new TrackerSyncService(roster, new FakeTempleRoster(["New Name", "Normal"]),
            new FakeWiseOldManClient(new Dictionary<string, string?> { ["New Name"] = "Brassican", ["Normal"] = "Brassican" }));
        await using (var held = await ReviewCases.LockAsync(admin, default, id))
        {
            Assert.NotNull(held);
            Assert.Equal([free.Id], await service.SyncRosterAndQueueAsync(default));
            var saved = await admin.Players.AsNoTracking().ToDictionaryAsync(p => p.Id);
            Assert.Equal(PlayerStatus.ACTIVE, saved[free.Id].Status);
            Assert.NotEqual(default, saved[free.Id].LastSeen);
            Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, saved[id].Status);
            Assert.Equal(before.LastSeen, saved[id].LastSeen);
            var open = await admin.LifecycleEvents.AsNoTracking().SingleAsync(e => e.PlayerId == id && e.Status == "OPEN");
            Assert.Equal(required.Id, open.Id);
            Assert.Equal(required.MetadataJson, open.MetadataJson);
        }

        // A later unlocked pass must consume that same requirement exactly once.
        roster.ChangeTracker.Clear();
        Assert.Contains(id, await service.SyncRosterAndQueueAsync(default));
        Assert.Equal("DONE", (await admin.LifecycleEvents.AsNoTracking().SingleAsync(e => e.Id == required.Id)).Status);
        var recheck = await admin.LifecycleEvents.AsNoTracking().SingleAsync(e => e.PlayerId == id &&
            e.EventType == RenameReviewEventTypes.RecheckRequested && e.Status == "OPEN");
        Assert.Equal(required.MetadataJson, recheck.MetadataJson);
    }

    [Postgres.PostgresFact]
    public async Task Postgres_discovery_abort_during_last_WOM_read_wins_and_player_is_locked_through_save()
    {
        await using var cluster = new Postgres.DisposablePostgres();
        await cluster.StartAsync();
        await using var admin = await cluster.OpenAsync();
        await admin.Database.MigrateAsync();
        await using var processing = await cluster.OpenAsync();
        // Another session must be able to act during WOM I/O but must not be
        // able to take the same player lock while the outcome is being saved.
        var locked = false;
        processing.SavingChanges += (_, _) =>
        {
            var id = processing.Players.Local.Single(p => p.Username == "New Name").Id;
            try
            {
                admin.Database.ExecuteSqlInterpolated($"""SELECT "Id" FROM "Players" WHERE "Id" = {id} FOR UPDATE NOWAIT""");
            }
            catch (Npgsql.PostgresException ex) when (ex.SqlState == Npgsql.PostgresErrorCodes.LockNotAvailable)
            {
                locked = true;
            }
        };
        await ExerciseRecoveryAsync("abort-during-wom", false, admin, processing);
        Assert.True(locked);
    }

    [Postgres.PostgresFact]
    public async Task Postgres_discovery_recovers_during_the_first_missing_fetch_without_consuming_a_later_update()
    {
        await using var cluster = new Postgres.DisposablePostgres();
        await cluster.StartAsync();
        await using var discord = await cluster.OpenAsync();
        await discord.Database.MigrateAsync();
        await using var processing = await cluster.OpenAsync();
        await ExerciseRecoveryAsync("automatic-during-fetch", true, discord, processing);
    }

    private static async Task ExerciseRecoveryAsync(
        string path, bool shouldMatch, TrackerDbContext db, TrackerDbContext processing)
    {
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
        // The worker shares a context between roster reconciliation and its
        // first dequeue. Keep the actual tracked MISSING row across Discord I/O.
        var sharedRoster = path is "automatic-preloaded" or "automatic-during-fetch" or "legacy";
        var roster = sharedRoster ? new TrackerSyncService(processing, temple, new FakeWiseOldManClient()) : sync;
        Assert.Equal(id, Assert.Single(await roster.SyncRosterAndQueueAsync(default)));
        if (sharedRoster)
            Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, processing.Players.Local.Single(p => p.Id == id).Status);
        db.ChangeTracker.Clear();
        var missing = await db.Players.AsNoTracking().SingleAsync(p => p.Id == id);
        Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, missing.Status);
        Assert.Null(missing.LastSynced);
        if (path == "overlap")
        {
            await MissingReviewLifecycle.EnsureOpenPairAsync(db, missing, "test", default);
            await db.SaveChangesAsync();
        }

        if (path == "later-player")
        {
            var second = new Player { Username = "Second", Status = PlayerStatus.MISSING_PENDING_REVIEW };
            db.Add(second);
            await db.SaveChangesAsync();
            db.Add(new LifecycleEvent
            {
                PlayerId = second.Id, EventType = "WOM_MISSING_ACTION_REQUIRED",
                MetadataJson = JsonUtil.Serialize(new { second.Username }),
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(1)
            });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?> { ["New Name"] = "Brassican" });
        var state = new FakeMessageState();
        var channel = CreateFakeMessageChannel(state, 321UL, 900UL);
        await using var provider = BuildProvider(db, wom);
        using var worker = CreateWorker(provider, new RecordingHttpClientFactory(["New Name", "Second"]), new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel),
            UpdateComponentMessageAsync = (_, _) => Task.CompletedTask
        });
        SetWorkerDiscordState(worker, 321UL);
        async Task SelectAndAbortAsync(TrackerDbContext admin)
        {
            await InvokePrivateAsync(worker, "CreateManualMissingRenameReviewAsync", admin, former.Id, id,
                await VersionAsync(admin, former.Id), await VersionAsync(admin, id), "Tester", 123UL, CancellationToken.None);
            admin.ChangeTracker.Clear();
            Assert.Equal(PlayerStatus.MERGE_SUGGESTED, (await admin.Players.AsNoTracking().SingleAsync(p => p.Id == id)).Status);
            var result = await new MergeReviewService(admin, wom).AbortAsync(id, "Tester", "test", default, await VersionAsync(admin, id));
            Assert.True(result.Success, result.Message);
        }

        var secondLookups = 0;
        if (path == "later-player")
            wom.DuringRoleRead = async name =>
            {
                // First lookup is the self-heal scan. During the second lookup,
                // the previous player's resolution must already be durable.
                if (name != "Second" || ++secondLookups != 2) return;
                Assert.Equal(PlayerStatus.ACTIVE, (await processing.Players.AsNoTracking().SingleAsync(p => p.Id == id)).Status);
                await SelectAndAbortAsync(processing);
            };
        if (path is "abort" or "abort-with-update" or "abort-during-fetch" or "abort-during-wom")
        {
            // The roster recovers first; an operator chooses the recent ACTIVE
            // name for a manual review, then aborts before any stats arrive.
            Assert.Equal(id, Assert.Single(await new TrackerSyncService(db, temple, wom).SyncRosterAndQueueAsync(default)));
            db.ChangeTracker.Clear();
            Assert.Single(await db.LifecycleEvents.Where(e => e.PlayerId == id &&
                e.EventType == RenameReviewEventTypes.RecheckRequested && e.Status == "OPEN").ToListAsync());
            if (path == "abort-with-update")
                await InvokePrivateAsync(worker, "QueuePriorityUpdateAsync", "New Name", "Tester");
            if (path is "abort" or "abort-with-update") await SelectAndAbortAsync(db);
        }
        else if (path == "reinstate")
            await InvokeHandlerAsync(worker, "HandleMissingWomButtonAsync", CreateComponent(),
                ["wommissing", "reinstate", id.ToString(), await VersionAsync(db, id)]);
        else if (path != "automatic-during-fetch")
            await InvokePrivateAsync(worker, "PostWomMissingActionMessages", CancellationToken.None);

        async Task AssertRecoveredAsync()
        {
            db.ChangeTracker.Clear();
            Assert.Equal(PlayerStatus.ACTIVE, (await db.Players.AsNoTracking().SingleAsync(p => p.Id == id)).Status);
            Assert.Equal(0, state.SendCalls);
            if (path == "later-player") Assert.Equal(2, secondLookups);
            Assert.Equal("DONE", (await db.LifecycleEvents.SingleAsync(e => e.PlayerId == id &&
                e.EventType == "WOM_MISSING_ACTION_REQUIRED")).Status);
            var pending = await db.LifecycleEvents.Where(e => e.PlayerId == id &&
                e.EventType == RenameReviewEventTypes.RecheckRequested && e.Status == "OPEN").ToListAsync();
            if (path == "abort-with-update")
                Assert.True(LifecycleMetadataMatcher.HasStringProperty(Assert.Single(pending).MetadataJson, "Source", "discord-slash-update"));
            Assert.Equal(shouldMatch || path is "abort-during-fetch" or "abort-during-wom" ? 1 : 0, pending.Count);
            db.ChangeTracker.Clear();
        }
        if (path != "automatic-during-fetch") await AssertRecoveredAsync();

        // No intervening roster pass: only an eligible recovery or an explicit
        // recheck may create a suggestion on the first accepted observation.
        int[]? requestIds = null;
        if (path == "automatic-during-fetch")
        {
            await InvokePrivateAsync(worker, "QueuePriorityUpdateAsync", "New Name", "Tester");
            requestIds = [await db.LifecycleEvents.Where(e => e.PlayerId == id &&
                e.EventType == "PRIORITY_UPDATE_REQUEST").Select(e => e.Id).SingleAsync()];
            db.ChangeTracker.Clear();
        }
        var stats = new PriorityRoster(["New Name"], async (_, _) =>
        {
            if (path == "abort-during-fetch") await SelectAndAbortAsync(db);
            if (path == "automatic-during-fetch")
            {
                Assert.Null(processing.Database.CurrentTransaction);
                await InvokePrivateAsync(worker, "PostWomMissingActionMessages", CancellationToken.None);
                await AssertRecoveredAsync();
                await InvokePrivateAsync(worker, "QueuePriorityUpdateAsync", "New Name", "Tester");
            }
            return new(2088, 290, 627, 325);
        });
        if (path == "abort-during-wom")
            wom.DuringRoleRead = async _ =>
            {
                Assert.Null(processing.Database.CurrentTransaction);
                wom.DuringRoleRead = null;
                await SelectAndAbortAsync(db);
            };
        if (!sharedRoster) processing.ChangeTracker.Clear();
        await new TrackerSyncService(processing, stats, wom).ProcessPlayerAsync(id, default, requestIds);
        Assert.Single(await processing.PlayerSnapshots.AsNoTracking().Where(p => p.PlayerId == id).ToListAsync());
        db.ChangeTracker.Clear();
        Assert.Equal(shouldMatch ? PlayerStatus.MERGE_SUGGESTED : PlayerStatus.ACTIVE,
            (await db.Players.SingleAsync(p => p.Id == id)).Status);
        var remaining = await db.LifecycleEvents.Where(e => e.PlayerId == id &&
            e.EventType == RenameReviewEventTypes.RecheckRequested && e.Status == "OPEN").ToListAsync();
        if (path == "automatic-during-fetch")
        {
            Assert.True(LifecycleMetadataMatcher.HasStringProperty(Assert.Single(remaining).MetadataJson, "Source", "discord-slash-update"));
            var requests = await db.LifecycleEvents.Where(e => e.PlayerId == id &&
                e.EventType == "PRIORITY_UPDATE_REQUEST").OrderBy(e => e.Id).ToListAsync();
            Assert.Equal(new[] { "DONE", "OPEN" }, requests.Select(e => e.Status).ToArray());
        }
        else
            Assert.Empty(remaining);
        var suggestions = await db.LifecycleEvents.Where(e => e.PlayerId == id && e.EventType == "MERGE_ACTION_REQUIRED" &&
            e.Status == "OPEN").ToListAsync();
        if (shouldMatch)
            Assert.True(LifecycleMetadataMatcher.HasIntProperty(Assert.Single(suggestions).MetadataJson, "SuggestedPreviousPlayerId", former.Id));
        else
            Assert.Empty(suggestions);
    }
}
