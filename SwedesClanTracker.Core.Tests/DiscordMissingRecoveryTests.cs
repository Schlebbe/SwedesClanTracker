using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SwedesClanTracker.Core;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public sealed partial class DiscordMissingActionBehaviorTests
{
    [Theory]
    [InlineData("removed")]
    [InlineData("controlled")]
    [InlineData("replaced")]
    [InlineData("self-heal")]
    [InlineData("returned")]
    [InlineData("missing-temple")]
    public async Task Ordinary_WOM_recovery_is_bound_to_the_observed_episode(string scenario)
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var admin = new TrackerDbContext(options);
        await using var bot = new TrackerDbContext(options);
        await ExerciseOrdinaryRecoveryAsync(scenario, admin, bot);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Missing_self_heal_only_repairs_the_same_pending_review(bool temple, bool removedDuringLookup)
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var admin = new TrackerDbContext(options);
        await using var bot = new TrackerDbContext(options);
        var player = new Player { Username = "No card", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        admin.Add(player);
        await admin.SaveChangesAsync();

        var http = new RecordingHttpClientFactory(temple ? [] : [player.Username])
        {
            DuringRequest = async () =>
            {
                if (!removedDuringLookup) return;
                player.Status = PlayerStatus.REMOVED_CONFIRMED;
                await admin.SaveChangesAsync();
            }
        };
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?> { [player.Username] = null });
        var card = new FakeMessageState();
        var channel = CreateFakeMessageChannel(card, 321UL, 900UL);
        await using var provider = BuildProvider(bot, wom);
        using var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel)
        });
        SetWorkerDiscordState(worker, 321UL);
        await InvokePrivateAsync(worker, temple ? "PostTempleMissingActionMessages" : "PostWomMissingActionMessages",
            CancellationToken.None);

        Assert.Equal(2, http.RequestCount); // A cached hint and fresh verification.
        var type = temple ? "TEMPLE_MISSING_ACTION_REQUIRED" : "WOM_MISSING_ACTION_REQUIRED";
        Assert.Equal(removedDuringLookup ? 0 : 1, await admin.LifecycleEvents.CountAsync(e => e.EventType == type && e.Status == "OPEN"));
        Assert.Equal(removedDuringLookup ? 0 : 1, card.SendCalls);
    }

    [Theory]
    [InlineData("new-episode")]
    [InlineData("duplicate")]
    [InlineData("cached-temple")]
    [InlineData("cached-wom")]
    [InlineData("control")]
    public async Task WOM_scan_uses_one_fresh_batch_for_only_the_original_unambiguous_episodes(string scenario)
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var admin = new TrackerDbContext(options);
        var first = new Player { Username = "Test Player", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var next = new Player { Username = "Second", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        admin.AddRange(first, next);
        await admin.SaveChangesAsync();
        LifecycleEvent Signal(Player player) => new()
        {
            PlayerId = player.Id, EventType = "WOM_MISSING_ACTION_REQUIRED", MetadataJson = JsonUtil.Serialize(new { player.Username })
        };
        var original = Signal(first);
        admin.AddRange(original, Signal(next));
        await admin.SaveChangesAsync();

        var wom = new FakeWiseOldManClient(new Dictionary<string, string?>
        {
            [first.Username] = "member", [next.Username] = "member"
        });
        var lookups = 0;
        wom.DuringRoleRead = async name =>
        {
            if (name != first.Username || ++lookups != 1) return;
            if (scenario == "new-episode")
            {
                original.Status = "DONE";
                admin.Add(Signal(first));
            }
            if (scenario == "duplicate") admin.Add(new Player { Username = "TEST-PLAYER", Status = PlayerStatus.ACTIVE });
            await admin.SaveChangesAsync();
        };
        var freshReads = 0;
        wom.FreshRolesRead = async () =>
        {
            freshReads++;
            return scenario == "cached-wom" ? new Dictionary<string, string> { [next.Username] = "member" }
                : await wom.GetMemberRolesAsync(default);
        };
        var http = new RecordingHttpClientFactory([first.Username, next.Username]);
        var channel = CreateFakeMessageChannel(new FakeMessageState(), 321UL, 900UL);
        var contexts = 0;
        await using var provider = new ServiceCollection()
            .AddScoped(_ => { contexts++; return new TrackerDbContext(options); })
            .AddSingleton<IWiseOldManClient>(wom).BuildServiceProvider();
        using var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel)
        });
        SetWorkerDiscordState(worker, 321UL);
        await InvokePrivateAsync(worker, "IsPlayerInTempleGroupAsync", first.Username, 449, CancellationToken.None, false);
        if (scenario == "cached-temple") http.RosterJson = """["Second"]""";
        await InvokePrivateAsync(worker, "PostWomMissingActionMessages", CancellationToken.None);

        Assert.Equal(PlayerStatus.ACTIVE, (await admin.Players.AsNoTracking().SingleAsync(p => p.Id == next.Id)).Status);
        Assert.Equal(scenario == "control" ? PlayerStatus.ACTIVE : PlayerStatus.MISSING_PENDING_REVIEW,
            (await admin.Players.AsNoTracking().SingleAsync(p => p.Id == first.Id)).Status);
        var stillOpen = await admin.LifecycleEvents.AsNoTracking().SingleOrDefaultAsync(e =>
            e.PlayerId == first.Id && e.EventType == original.EventType && e.Status == "OPEN");
        if (scenario is "new-episode" or "duplicate" or "cached-wom") Assert.NotNull(stillOpen);
        if (scenario == "new-episode") Assert.NotEqual(original.Id, stillOpen!.Id);
        Assert.True(contexts >= 2); // Posting and at least one independent recovery.
        Assert.Equal(1, freshReads);
        Assert.Equal(2, http.RequestCount); // One warm-up, one fresh batch.
    }

    [Theory]
    [InlineData(true, "new-sighting")]
    [InlineData(true, "duplicate")]
    [InlineData(false, "duplicate")]
    public async Task Self_heal_rejects_a_newer_sighting_or_ambiguous_owner(bool temple, string scenario)
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var admin = new TrackerDbContext(options);
        await using var bot = new TrackerDbContext(options);
        var player = new Player { Username = "Test Player", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        admin.Add(player);
        await admin.SaveChangesAsync();
        var http = new RecordingHttpClientFactory(temple ? [] : [player.Username])
        {
            DuringRequest = async () =>
            {
                if (scenario == "new-sighting") player.LastSeen = DateTimeOffset.UtcNow;
                else if (await admin.Players.CountAsync() == 1) admin.Add(new Player { Username = "TEST-PLAYER" });
                await admin.SaveChangesAsync();
            }
        };
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?> { [player.Username] = null });
        var card = new FakeMessageState();
        var channel = CreateFakeMessageChannel(card, 321UL, 900UL);
        await using var provider = BuildProvider(bot, wom);
        using var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel)
        });
        SetWorkerDiscordState(worker, 321UL);
        await InvokePrivateAsync(worker, temple ? "PostTempleMissingActionMessages" : "PostWomMissingActionMessages",
            CancellationToken.None);
        Assert.False(await admin.LifecycleEvents.AnyAsync(e => e.EventType.EndsWith("_MISSING_ACTION_REQUIRED")));
        Assert.Equal(0, card.SendCalls);
    }

    [Postgres.PostgresFact]
    public async Task Postgres_WOM_recovery_allows_decisions_during_IO_and_locks_the_review_through_save()
    {
        await using var cluster = new Postgres.DisposablePostgres();
        await cluster.StartAsync();
        await using var admin = await cluster.OpenAsync();
        await admin.Database.MigrateAsync();
        await using var bot = await cluster.OpenAsync();

        await ExerciseOrdinaryRecoveryAsync("removed", admin, bot);
        bot.ChangeTracker.Clear();
        var locked = false;
        bot.SavingChanges += (_, _) =>
        {
            var player = bot.ChangeTracker.Entries<Player>().SingleOrDefault(e =>
                e.Property(p => p.Status).IsModified && e.Entity.Status == PlayerStatus.ACTIVE)?.Entity;
            if (player is null) return;
            var error = Assert.Throws<Npgsql.PostgresException>(() =>
                admin.Database.ExecuteSqlInterpolated($"""SELECT "Id" FROM "Players" WHERE "Id" = {player.Id} FOR UPDATE NOWAIT"""));
            Assert.Equal(Npgsql.PostgresErrorCodes.LockNotAvailable, error.SqlState);
            locked = true;
        };
        await ExerciseOrdinaryRecoveryAsync("returned", admin, bot);
        Assert.True(locked);
    }

    private static async Task ExerciseOrdinaryRecoveryAsync(string scenario, TrackerDbContext admin, TrackerDbContext bot)
    {
        var player = new Player { Username = scenario, Status = PlayerStatus.MISSING_PENDING_REVIEW };
        admin.Add(player);
        await admin.SaveChangesAsync();
        LifecycleEvent Signal(string type) => new()
        {
            PlayerId = player.Id, EventType = type, MetadataJson = JsonUtil.Serialize(new { player.Username }),
            CreatedAt = DateTimeOffset.UtcNow
        };
        var womRequired = Signal("WOM_MISSING_ACTION_REQUIRED");
        var temple = Signal("TEMPLE_MISSING_ACTION_REQUIRED");
        var missing = Signal("MISSING_IN_ROSTER");
        var unrelated = Signal("DISCORD_MARK_RENAME_SUSPECT");
        admin.AddRange(womRequired, temple, missing, unrelated);
        await admin.SaveChangesAsync();

        var reads = 0;
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?>
        {
            [player.Username] = scenario == "self-heal" ? null : "member"
        });
        wom.DuringRoleRead = async _ =>
        {
            Assert.Null(bot.Database.CurrentTransaction);
            // The first pass self-heals; the second owns the open requirement.
            if (++reads != (scenario is "self-heal" or "missing-temple" ? 1 : 2)) return;
            switch (scenario)
            {
                case "removed":
                case "self-heal":
                    await using (var tx = await ReviewCases.LockAsync(admin, default, player.Id))
                    {
                        player.Status = PlayerStatus.REMOVED_CONFIRMED;
                        womRequired.Status = temple.Status = missing.Status = unrelated.Status = "DONE";
                        await admin.SaveChangesAsync();
                        if (tx is not null) await tx.CommitAsync();
                    }
                    break;
                case "controlled":
                    admin.Add(CreateMergeEvent(99, "MERGE_ACTION_REQUIRED", player.Username, player.Id));
                    await admin.SaveChangesAsync();
                    break;
                case "replaced":
                    womRequired.Status = "DONE";
                    admin.Add(Signal(womRequired.EventType));
                    await admin.SaveChangesAsync();
                    break;
            }
        };
        var card = new FakeMessageState();
        var channel = CreateFakeMessageChannel(card, 321UL, 900UL);
        var http = new RecordingHttpClientFactory(scenario == "missing-temple" ? [] : [player.Username]);
        await using var provider = BuildProvider(bot, wom);
        using var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel)
        });
        SetWorkerDiscordState(worker, 321UL);
        await InvokePrivateAsync(worker, "PostWomMissingActionMessages", CancellationToken.None);

        Assert.Equal(scenario is "self-heal" or "missing-temple" ? 1 : 2, reads);
        Assert.Equal(0, card.SendCalls);
        var removed = scenario is "removed" or "self-heal";
        var recovered = scenario is "returned" or "missing-temple";
        var saved = await admin.Players.AsNoTracking().SingleAsync(p => p.Id == player.Id);
        Assert.Equal(removed ? PlayerStatus.REMOVED_CONFIRMED :
            scenario == "returned" ? PlayerStatus.ACTIVE : PlayerStatus.MISSING_PENDING_REVIEW, saved.Status);
        var events = await admin.LifecycleEvents.AsNoTracking().Where(e => e.PlayerId == player.Id).ToListAsync();
        Assert.Equal(recovered ? 1 : 0, events.Count(e => e.EventType == "WOM_MISSING_SUPPRESSED_BY_LIVE_CHECK"));
        Assert.DoesNotContain(events, e => e.EventType == RenameReviewEventTypes.RecheckRequested);
        var open = events.Where(e => e.Status == "OPEN").ToList();
        if (removed) { Assert.Empty(open); return; }
        Assert.Contains(open, e => e.Id == unrelated.Id);
        Assert.Equal(scenario != "returned", open.Any(e => e.Id == temple.Id));
        Assert.Equal(scenario != "returned", open.Any(e => e.Id == missing.Id));
        var activeRequirement = open.SingleOrDefault(e => e.EventType == womRequired.EventType);
        if (recovered) Assert.Null(activeRequirement);
        else
        {
            Assert.NotNull(activeRequirement);
            Assert.Equal(scenario == "replaced", activeRequirement.Id != womRequired.Id);
        }
    }
}
