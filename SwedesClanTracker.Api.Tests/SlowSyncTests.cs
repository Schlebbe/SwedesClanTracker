using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SwedesClanTracker.Api.Controllers;
using SwedesClanTracker.Core;
using SwedesClanTracker.Core.Tests.Postgres;

namespace SwedesClanTracker.Api.Tests;

public sealed class SlowSyncTests
{
    [PostgresFact]
    public Task Busy_player_does_not_block_reconciliation_for_an_unrelated_player() =>
        WithDatabaseAsync(async (admin, sync) =>
        {
            var busy = new Player { Username = "Busy", Status = PlayerStatus.MISSING_PENDING_REVIEW };
            var free = new Player { Username = "Free", Status = PlayerStatus.MISSING_PENDING_REVIEW };
            admin.AddRange(busy, free);
            await admin.SaveChangesAsync();
            var clients = new Providers(sync) { Names = [busy.Username, free.Username] };
            await using var held = await ReviewCases.LockAsync(admin, default, busy.Id);
            var service = new TrackerSyncService(sync, clients, clients);
            Assert.Equal([free.Id], await service.SyncRosterAndQueueAsync(default));
            var saved = await admin.Players.AsNoTracking().ToDictionaryAsync(p => p.Id);
            Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, saved[busy.Id].Status);
            Assert.Equal(PlayerStatus.ACTIVE, saved[free.Id].Status);
        });

    [Fact]
    public async Task Earlier_tracked_missing_entity_is_not_authoritative_for_a_later_roster()
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var admin = new TrackerDbContext(options);
        await using var sync = new TrackerDbContext(options);
        var player = new Player { Username = "Original", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        admin.Add(player);
        await admin.SaveChangesAsync();
        await sync.Players.LoadAsync();
        player.Status = PlayerStatus.REMOVED_CONFIRMED;
        await admin.SaveChangesAsync();
        var clients = new Providers(sync) { Names = [player.Username] };
        await new TrackerSyncService(sync, clients, clients).SyncRosterAndQueueAsync(default);
        Assert.Equal(PlayerStatus.REMOVED_CONFIRMED, (await admin.Players.AsNoTracking().SingleAsync()).Status);
    }

    [PostgresFact]
    public Task Slow_roster_does_not_restore_removed_or_close_replaced_cases() =>
        WithDatabaseAsync(RosterAsync);

    [Fact]
    public async Task Run_once_discards_changed_cases_and_keeps_other_players()
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var admin = new TrackerDbContext(options);
        await using var sync = new TrackerDbContext(options);
        await RosterAsync(admin, sync);
    }

    private static async Task RosterAsync(TrackerDbContext admin, TrackerDbContext sync)
    {
        var removed = new Player { Username = "Removed", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var changed = new Player { Username = "Reopened", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var stable = new Player { Username = "Stable", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        admin.AddRange(removed, changed, stable);
        await admin.SaveChangesAsync();
        foreach (var player in new[] { removed, changed, stable })
            await MissingReviewLifecycle.EnsureOpenPairAsync(admin, player, "seed", default);
        await admin.SaveChangesAsync();
        var clients = new Providers(sync) { Names = [removed.Username, changed.Username, stable.Username] };
        var run = new TrackerController(sync, new TrackerSyncService(sync, clients, clients));
        var version = (await ReviewCases.ReadAsync(admin, default)).Get(removed.Id)!.Version;
        string? replacement = null;
        clients.DuringRoster = async () =>
        {
            // The admin sees a newer Temple roster while sync still holds the old three names.
            using var fresh = new ReviewControllerTests.FakeHttp { TempleJson = "[]" };
            Assert.IsType<OkObjectResult>(await Reviews(admin, fresh).RemoveFromDb(removed.Id, default, version));
            Assert.Equal("?id=449", fresh.TempleReadQuery);
            Assert.Equal(1, fresh.Calls);
            Assert.Empty(fresh.WomMethods);

            // Same player, name, status and payload, but a different missing episode.
            foreach (var row in await admin.LifecycleEvents.Where(e => e.PlayerId == changed.Id).ToListAsync())
            {
                row.Status = "DONE";
                admin.Add(new LifecycleEvent { PlayerId = changed.Id, EventType = row.EventType, MetadataJson = row.MetadataJson });
            }
            await admin.SaveChangesAsync();
            replacement = (await ReviewCases.ReadAsync(admin, default)).Get(changed.Id)!.Version;
        };

        if (sync.Database.IsNpgsql())
            sync.SavingChanges += (_, _) =>
            {
                var blocked = Assert.Throws<Npgsql.PostgresException>(() =>
                    admin.Database.ExecuteSqlInterpolated($"""SELECT "Id" FROM "Players" WHERE "Id" = {stable.Id} FOR UPDATE NOWAIT"""));
                Assert.Equal(Npgsql.PostgresErrorCodes.LockNotAvailable, blocked.SqlState);
            };
        var response = Assert.IsType<OkObjectResult>(await run.RunSync(default));
        admin.ChangeTracker.Clear();
        var saved = await admin.Players.ToDictionaryAsync(p => p.Id);
        Assert.Equal(PlayerStatus.REMOVED_CONFIRMED, saved[removed.Id].Status);
        Assert.Equal(default, saved[removed.Id].LastSeen);
        Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, saved[changed.Id].Status);
        Assert.NotNull(replacement);
        Assert.Equal(replacement, (await ReviewCases.ReadAsync(admin, default)).Get(changed.Id)!.Version);
        Assert.Equal(PlayerStatus.ACTIVE, saved[stable.Id].Status);
        Assert.NotEqual(default, saved[stable.Id].LastSeen);
        Assert.Equal(1, JsonSerializer.SerializeToElement(response.Value).GetProperty("queued").GetInt32());
    }

    [PostgresFact]
    public Task Higher_old_name_stats_cannot_follow_a_confirmed_merge() =>
        WithDatabaseAsync((admin, sync) => SampleAsync(admin, sync, "rename"));

    [PostgresFact]
    public Task Old_name_contamination_cannot_follow_a_confirmed_merge() =>
        WithDatabaseAsync((admin, sync) => SampleAsync(admin, sync, "warning"));

    [PostgresFact]
    public Task Manual_pet_floor_during_fetch_wins_and_a_fresh_retry_succeeds() =>
        WithDatabaseAsync((admin, sync) => SampleAsync(admin, sync, "pets"));

    [PostgresFact]
    public Task New_player_selected_for_manual_review_during_role_read_stays_in_review() =>
        WithDatabaseAsync((admin, sync) => SampleAsync(admin, sync, "new"));

    [PostgresFact]
    public Task A_newer_snapshot_alone_supersedes_a_late_result() =>
        WithDatabaseAsync((admin, sync) => SampleAsync(admin, sync, "snapshot"));

    [Theory]
    [InlineData("rename")]
    [InlineData("warning")]
    [InlineData("pets")]
    [InlineData("new")]
    [InlineData("snapshot")]
    [InlineData("proposal")]
    public async Task Superseded_samples_never_acknowledge_priority_work(string change)
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var admin = new TrackerDbContext(options);
        await using var sync = new TrackerDbContext(options);
        await SampleAsync(admin, sync, change);
    }

    private static async Task SampleAsync(TrackerDbContext admin, TrackerDbContext sync, string change)
    {
        var rename = change is "rename" or "warning";
        var before = DateTimeOffset.UnixEpoch;
        var player = new Player
        {
            Username = "Original", Status = rename ? PlayerStatus.MISSING_PENDING_REVIEW :
                change == "new" ? PlayerStatus.NEW_PENDING_REVIEW : PlayerStatus.ACTIVE,
            LastSynced = change == "new" ? null : before, StoredPetCount = 2, ManualPetOverride = 5
        };
        if (change != "new") player.Snapshots.Add(new PlayerSnapshot { Timestamp = before, TotalLevel = 1800 });
        admin.Add(player);
        await admin.SaveChangesAsync();
        var request = new LifecycleEvent { PlayerId = player.Id, EventType = "PRIORITY_UPDATE_REQUEST" };
        admin.Add(request);
        if (change == "proposal")
            admin.Add(new PromotionCandidate { PlayerId = player.Id, OldRank = "Brassican", NewRank = "Commander" });
        await admin.SaveChangesAsync();
        var clients = new Providers(sync) { Level = change == "warning" ? 100 : 2250 };
        var service = new TrackerSyncService(sync, clients, clients);
        var edited = false;
        async Task EditAsync()
        {
            var review = (await ReviewCases.ReadAsync(admin, default)).Get(player.Id)!;
            if (rename)
            {
                var next = new Player { Username = "Renamed", Status = PlayerStatus.ACTIVE };
                admin.Add(next);
                await admin.SaveChangesAsync();
                var version = (await ReviewCases.ReadAsync(admin, default)).Get(next.Id)!.Version;
                var result = await new MergeReviewService(admin, clients)
                    .ManualReassignAsync(next.Id, player.Username, "admin", "test", default, version);
                Assert.True(result.Success, result.Message);
            }
            else if (change == "new")
                Assert.IsType<OkResult>(await Reviews(admin).SetStatus(player.Id,
                    new(PlayerStatus.MERGE_SUGGESTED), default, review.Version));
            else if (change == "proposal")
            {
                var dismissed = await new PromotionApprovalService(admin, clients)
                    .DismissAsync(await admin.PromotionCandidates.SingleAsync(), () => { }, default);
                Assert.True(dismissed);
            }
            else if (change == "pets")
                Assert.IsType<OkResult>(await new TrackerController(admin, null!).SetManualPets(player.Id, new(15), default));
            else
            {
                admin.Add(new PlayerSnapshot { Timestamp = DateTimeOffset.UtcNow, PlayerId = player.Id, TotalLevel = 2100 });
                await admin.SaveChangesAsync();
            }
            edited = true;
        }

        if (change == "new") clients.DuringRole = EditAsync;
        else clients.DuringStats = EditAsync;
        await service.ProcessPlayerAsync(player.Id, default, [request.Id]);
        Assert.True(edited);
        var saved = await admin.Players.AsNoTracking().SingleAsync();
        Assert.Equal(rename ? "Renamed" : "Original", saved.Username);
        Assert.Equal(change == "new" ? PlayerStatus.MERGE_SUGGESTED : PlayerStatus.ACTIVE, saved.Status);
        Assert.Equal(change == "pets" ? 15 : 5, saved.ManualPetOverride);
        Assert.Equal(2, saved.StoredPetCount);
        Assert.Equal("Brassican", saved.EligibleRank);
        Assert.Equal(change == "new" ? null : before, saved.LastSynced);
        int[] levels = change == "new" ? [] : change == "snapshot" ? [1800, 2100] : [1800];
        Assert.Equal(levels, await admin.PlayerSnapshots.OrderBy(s => s.Id).Select(s => s.TotalLevel).ToArrayAsync());
        Assert.False(await admin.LifecycleEvents.AnyAsync(e => e.EventType == PlayerSnapshotContaminationGuard.EventType));
        if (change == "proposal")
            Assert.Equal(PromotionStatus.DISMISSED, (await admin.PromotionCandidates.AsNoTracking().SingleAsync()).Status);
        else Assert.False(await admin.PromotionCandidates.AnyAsync());
        Assert.Equal("OPEN", (await admin.LifecycleEvents.AsNoTracking().SingleAsync(e => e.Id == request.Id)).Status);
        if (change == "new")
            Assert.NotNull((await ReviewCases.ReadAsync(admin, default)).Get(player.Id)?.MergeRequiredId);
        if (change != "pets") return;

        clients.DuringStats = null;
        await service.ProcessPlayerAsync(player.Id, default, [request.Id]);
        Assert.Equal(15, (await admin.PlayerSnapshots.AsNoTracking().OrderByDescending(s => s.Timestamp).FirstAsync()).PetCount);
        Assert.Equal("DONE", (await admin.LifecycleEvents.AsNoTracking().SingleAsync(e => e.Id == request.Id)).Status);
    }

    [PostgresFact]
    public Task Postgres_incoming_rename_owns_the_previous_player_before_a_late_roster() =>
        WithDatabaseAsync((admin, sync) => IncomingAsync(admin, sync, "pair", true));

    [PostgresFact]
    public Task Postgres_incoming_rename_owns_the_previous_player_before_late_stats() =>
        WithDatabaseAsync((admin, sync) => IncomingAsync(admin, sync, "pair", false));

    [Theory]
    [InlineData("suggestion", true)]
    [InlineData("suggestion", false)]
    [InlineData("posted", true)]
    [InlineData("posted", false)]
    [InlineData("temple", true)]
    [InlineData("temple", false)]
    public async Task Incoming_reservations_cannot_be_overwritten_by_earlier_provider_results(string kind, bool roster)
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var admin = new TrackerDbContext(options);
        await using var sync = new TrackerDbContext(options);
        await IncomingAsync(admin, sync, kind, roster);
    }

    private static async Task IncomingAsync(TrackerDbContext admin, TrackerDbContext sync, string kind, bool roster)
    {
        var target = new Player { Username = "Original", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var owner = new Player { Username = "Another", Status = PlayerStatus.ACTIVE };
        var free = new Player { Username = "Free", Status = PlayerStatus.ACTIVE };
        admin.AddRange(target, owner, free);
        await admin.SaveChangesAsync();
        await MissingReviewLifecycle.EnsureOpenPairAsync(admin, target, "seed", default);
        var request = new LifecycleEvent { PlayerId = target.Id, EventType = "PRIORITY_UPDATE_REQUEST" };
        admin.Add(request);
        await admin.SaveChangesAsync();
        var version = (await ReviewCases.ReadAsync(admin, default)).Get(target.Id)!.Version;
        var clients = new Providers(sync) { Names = [target.Username, owner.Username, free.Username], Level = 2250 };
        async Task ReserveAsync()
        {
            await using var tx = await ReviewCases.LockAsync(admin, default, target.Id, owner.Id);
            void Add(string type, object metadata, string status = "OPEN") =>
                admin.Add(new LifecycleEvent { PlayerId = owner.Id, EventType = type,
                    MetadataJson = JsonUtil.Serialize(metadata), Status = status });

            if (kind == "temple")
                Add(TempleNameChangeReviewEventTypes.Required, new { PreviousUsername = owner.Username, NewUsername = target.Username });
            else
            {
                owner.Status = PlayerStatus.MERGE_SUGGESTED;
                var pair = new { NewPlayer = owner.Username, SuggestedPreviousPlayerId = target.Id };
                if (kind == "posted")
                {
                    Add("MERGE_ACTION_REQUIRED", new { NewPlayer = owner.Username });
                    Add("MERGE_DISCORD_POSTED", new { PreviousPlayer = target.Username }, "DONE");
                }
                else
                {
                    Add("MERGE_SUGGESTED", pair);
                    if (kind == "pair") Add("MERGE_ACTION_REQUIRED", pair);
                }
            }
            await admin.SaveChangesAsync();
            if (tx is not null) await tx.CommitAsync();
        }

        var service = new TrackerSyncService(sync, clients, clients);
        if (roster)
        {
            clients.DuringRoster = ReserveAsync;
            var queue = await service.SyncRosterAndQueueAsync(default);
            Assert.Contains(free.Id, queue);
            Assert.DoesNotContain(target.Id, queue);
        }
        else
        {
            clients.DuringStats = ReserveAsync;
            await service.ProcessPlayerAsync(target.Id, default, [request.Id]);
        }
        var saved = await admin.Players.AsNoTracking().SingleAsync(p => p.Id == target.Id);
        Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, saved.Status);
        Assert.Equal(default, saved.LastSeen);
        Assert.Null(saved.LastSynced);
        Assert.Equal(version, (await ReviewCases.ReadAsync(admin, default)).Get(target.Id)!.Version);
        Assert.Equal("OPEN", (await admin.LifecycleEvents.AsNoTracking().SingleAsync(e => e.Id == request.Id)).Status);
        Assert.False(await admin.PlayerSnapshots.AnyAsync());
        Assert.False(await admin.PromotionCandidates.AnyAsync());
    }

    [PostgresFact]
    public Task Old_recheck_cannot_authorize_manual_reactivation_during_first_missing_fetch() =>
        WithDatabaseAsync(async (admin, sync) =>
        {
            var player = new Player { Username = "Original", Status = PlayerStatus.MISSING_PENDING_REVIEW };
            admin.Add(player);
            await admin.SaveChangesAsync();
            var metadata = JsonUtil.Serialize(new { player.Username, DiscoveredPlayerId = player.Id, Source = "sync-deferred-discovery" });
            // Deliberately use an identical payload. Only a new marker from this episode is valid.
            var old = new LifecycleEvent { PlayerId = player.Id, EventType = RenameReviewEventTypes.RecheckRequested, MetadataJson = metadata };
            var request = new LifecycleEvent { PlayerId = player.Id, EventType = "PRIORITY_UPDATE_REQUEST" };
            admin.AddRange(old, request);
            await admin.SaveChangesAsync();
            admin.Add(new LifecycleEvent { PlayerId = player.Id, EventType = "WOM_MISSING_ACTION_REQUIRED", MetadataJson = metadata });
            await admin.SaveChangesAsync();
            var version = (await ReviewCases.ReadAsync(admin, default)).Get(player.Id)!.Version;
            var clients = new Providers(sync)
            {
                Level = 2250,
                DuringStats = async () => Assert.IsType<OkResult>(await Reviews(admin).SetStatus(
                    player.Id, new(PlayerStatus.ACTIVE), default, version))
            };
            await new TrackerSyncService(sync, clients, clients).ProcessPlayerAsync(player.Id, default, [request.Id]);
            var saved = await admin.Players.AsNoTracking().SingleAsync();
            Assert.Equal(PlayerStatus.ACTIVE, saved.Status);
            Assert.Null(saved.LastSynced);
            Assert.False(await admin.PlayerSnapshots.AnyAsync());
            Assert.Equal(2, await admin.LifecycleEvents.CountAsync(e =>
                (e.Id == old.Id || e.Id == request.Id) && e.Status == "OPEN"));
        });

    private static ReviewController Reviews(TrackerDbContext db, ReviewControllerTests.FakeHttp? http = null) =>
        new(db, new ConfigurationBuilder().Build(), http ?? new ReviewControllerTests.FakeHttp(), null!)
    {
        ControllerContext = new() { HttpContext = new DefaultHttpContext() }
    };

    private static async Task WithDatabaseAsync(Func<TrackerDbContext, TrackerDbContext, Task> test)
    {
        await using var cluster = new DisposablePostgres();
        await cluster.StartAsync();
        await using var admin = await cluster.OpenAsync();
        await admin.Database.MigrateAsync();
        await using var sync = await cluster.OpenAsync();
        await test(admin, sync);
    }

    // These gates do not release the provider result until the other session has committed.
    private sealed class Providers(TrackerDbContext sync) : ITempleClient, IWiseOldManClient
    {
        public string[] Names { get; init; } = [];
        public int Level { get; init; }
        public Func<Task>? DuringRoster, DuringStats, DuringRole;

        public Task<IReadOnlyList<string>> GetRosterAsync(CancellationToken ct)
        {
            Assert.Null(sync.Database.CurrentTransaction);
            return Task.FromResult<IReadOnlyList<string>>(Names);
        }

        public async Task<IReadOnlyDictionary<string, string>> GetMemberRolesAsync(CancellationToken ct)
        {
            Assert.Null(sync.Database.CurrentTransaction);
            if (DuringRoster is not null) await DuringRoster();
            return Names.ToDictionary(n => n, _ => "Brassican");
        }

        public async Task<PlayerStatsDto?> GetPlayerStatsAsync(string username, CancellationToken ct)
        {
            Assert.Equal("Original", username);
            Assert.Null(sync.Database.CurrentTransaction);
            if (DuringStats is not null) await DuringStats();
            return new(Level, 0, 0, 0);
        }

        public async Task<string?> GetMemberRoleAsync(string username, CancellationToken ct)
        {
            Assert.Null(sync.Database.CurrentTransaction);
            if (DuringRole is not null) await DuringRole();
            return "Brassican";
        }

        public Task<int?> GetPetsAsync(string username, CancellationToken ct)
        {
            Assert.Null(sync.Database.CurrentTransaction);
            return Task.FromResult<int?>(7);
        }
        public Task<string?> GetMemberRoleFreshAsync(string username, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task InvalidateCacheAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<bool> IsImpAccountAsync(string username, CancellationToken ct) => throw new NotSupportedException();
        public Task<WomRoleUpdateResult> UpdateMemberRoleAsync(string username, string role, CancellationToken ct, bool invalidateCache = true) => throw new NotSupportedException();
        public Task<(bool Success, string Details)> RemoveMemberAsync(string username, CancellationToken ct) => throw new NotSupportedException();
    }
}
