using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SwedesClanTracker.Core;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public class TrackerSyncServiceTests
{
    [Fact]
    public async Task Discovery_keeps_its_first_rename_opportunity_before_the_next_wom_missing_scan()
    {
        await using var db = CreateDbContext();
        var former = new Player { Username = "Former", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var normal = new Player { Username = "Normal", Status = PlayerStatus.ACTIVE };
        db.Players.AddRange(former, normal,
            new Player { Username = "Missing A", Status = PlayerStatus.MISSING_PENDING_REVIEW },
            new Player { Username = "Missing B", Status = PlayerStatus.MISSING_PENDING_REVIEW });
        await db.SaveChangesAsync();
        db.PlayerSnapshots.Add(new PlayerSnapshot
        {
            PlayerId = former.Id, Timestamp = DateTimeOffset.UtcNow.AddHours(-2),
            TotalLevel = 2088, Ehb = 290, Ehp = 627, Collections = 325, PetCount = 4
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var temple = new FakeTempleClient(["Normal", "Missing A", "Missing B", "Renamed"]);
        var wom = new FakeWiseOldManClient(new Dictionary<string, string> { ["Normal"] = "Brassican" });
        var sync = new TrackerSyncService(db, temple, wom);
        var queue = new PlayerUpdateQueue();
        await TrackerWorker.QueueRosterAsync(sync, db, queue, default);
        var renamed = await db.Players.AsNoTracking().SingleAsync(p => p.Username == "Renamed");
        Assert.Equal(PlayerStatus.NEW_PENDING_REVIEW, renamed.Status);

        // Three successful attempts fit before the next default roster check.
        for (var slot = 0; slot < 3; slot++)
        {
            db.ChangeTracker.Clear();
            Assert.True(queue.TryDequeue(out var id));
            var stats = id == renamed.Id
                ? new PlayerStatsDto(2088, 290, 627, 325)
                : new PlayerStatsDto(1500, 10, 20, 50);
            await new TrackerSyncService(db, new FakeTempleClient([], stats, 4), wom)
                .ProcessPlayerAsync(id, default);
        }

        db.ChangeTracker.Clear();
        await TrackerWorker.QueueRosterAsync(sync, db, queue, default);
        db.ChangeTracker.Clear();
        Assert.Equal(PlayerStatus.MERGE_SUGGESTED, (await db.Players.SingleAsync(p => p.Id == renamed.Id)).Status);
        var review = await db.LifecycleEvents.SingleAsync(e => e.PlayerId == renamed.Id &&
            e.EventType == "MERGE_ACTION_REQUIRED" && e.Status == "OPEN");
        using var metadata = JsonDocument.Parse(review.MetadataJson);
        Assert.Equal(former.Id, metadata.RootElement.GetProperty("SuggestedPreviousPlayerId").GetInt32());
        Assert.True(queue.TryDequeue(out var next));
        Assert.Equal(normal.Id, next);
    }

    [Theory]
    [InlineData("immediate", true)]
    [InlineData("wom-recovered", true)]
    [InlineData("interrupted", true)]
    [InlineData("no-evidence", false)]
    [InlineData("changed-name", false)]
    [InlineData("changed-after-recovery", false)]
    [InlineData("migrated-snapshot", false)]
    [InlineData("accepted-while-missing", false)]
    [InlineData("already-active", false)]
    [InlineData("first-nonmatch", false)]
    public async Task Discovery_rename_uses_the_same_first_observation_across_wom_churn(string path, bool shouldMatch)
    {
        await using var db = CreateDbContext();
        var former = new Player { Username = "Former", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var unrelated = new Player { Username = "Unrelated", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        db.AddRange(former, unrelated);
        if (path == "already-active")
            db.Add(new Player { Username = "New Name", Status = PlayerStatus.ACTIVE });
        await db.SaveChangesAsync();
        var now = DateTimeOffset.UtcNow;
        db.AddRange(
            new PlayerSnapshot { PlayerId = former.Id, Timestamp = now.AddHours(-2),
                TotalLevel = 2088, Ehb = 290, Ehp = 627, Collections = 325, PetCount = 4 },
            new PlayerSnapshot { PlayerId = former.Id, Timestamp = now.AddHours(-1),
                TotalLevel = 2088, Ehb = 990, Ehp = 627, Collections = 325, PetCount = 4 },
            new PlayerSnapshot { PlayerId = unrelated.Id, Timestamp = now.AddHours(-1),
                TotalLevel = 1400, Ehb = 2, Ehp = 50, Collections = 10, PetCount = 0 });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var wom = new MutableWiseOldManClient();
        var matching = new PlayerStatsDto(2088, 290, 627, 325);
        string name = "New Name";
        TrackerSyncService Service(PlayerStatsDto? stats = null) =>
            new(db, new FakeTempleClient([name.Replace(' ', '_')], stats, 4), wom);
        if (path is not ("immediate" or "already-active"))
        {
            wom.GetMemberRolesException = new HttpRequestException("WOM unavailable");
            await Assert.ThrowsAsync<HttpRequestException>(() => Service().SyncRosterAndQueueAsync(default));
            wom.GetMemberRolesException = null;
            db.ChangeTracker.Clear();
            if (path == "no-evidence")
            {
                (await db.LifecycleEvents.SingleAsync(e => e.EventType == "NEW_PLAYER")).Status = "DONE";
                await db.SaveChangesAsync();
            }
        }

        if (path is not ("immediate" or "wom-recovered"))
        {
            var subject = Assert.Single(await Service().SyncRosterAndQueueAsync(default));
            db.ChangeTracker.Clear();
            var missing = await db.Players.SingleAsync(p => p.Id == subject);
            Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, missing.Status);
            if (path == "changed-name")
            {
                missing.Username = name = "Changed";
                await db.SaveChangesAsync();
            }
            // No accepted stats while missing is different from a completed observation.
            await Service(path == "accepted-while-missing" ? matching : null).ProcessPlayerAsync(subject, default);
            db.ChangeTracker.Clear();
        }

        wom.Roles = new Dictionary<string, string> { [name] = "Brassican" };
        var id = Assert.Single(await Service().SyncRosterAndQueueAsync(default));
        db.ChangeTracker.Clear();
        if (path is not ("immediate" or "wom-recovered"))
            Assert.Equal(PlayerStatus.ACTIVE, (await db.Players.AsNoTracking().SingleAsync(p => p.Id == id)).Status);
        if (path == "changed-after-recovery")
        {
            (await db.Players.SingleAsync(p => p.Id == id)).Username = "Changed";
            await db.SaveChangesAsync();
        }
        if (path == "migrated-snapshot")
        {
            db.Add(new PlayerSnapshot { PlayerId = id, Timestamp = now,
                TotalLevel = 2088, Ehb = 290, Ehp = 627, Collections = 325, PetCount = 4 });
            await db.SaveChangesAsync();
        }
        // A no-data refresh does not consume the opportunity. The second accepted
        // sample must not create another suggestion, even if it matches perfectly.
        await Service().ProcessPlayerAsync(id, default);
        db.ChangeTracker.Clear();
        await Service(path == "first-nonmatch" ? new(1800, 40, 100, 25) : matching).ProcessPlayerAsync(id, default);
        db.ChangeTracker.Clear();
        await Service(matching).ProcessPlayerAsync(id, default);
        db.ChangeTracker.Clear();
        var expected = shouldMatch ? PlayerStatus.MERGE_SUGGESTED : PlayerStatus.ACTIVE;
        Assert.Equal(expected, (await db.Players.SingleAsync(p => p.Id == id)).Status);
        var reviews = await db.LifecycleEvents.Where(e => e.PlayerId == id && e.EventType == "MERGE_ACTION_REQUIRED").ToListAsync();
        Assert.DoesNotContain(await db.LifecycleEvents.Where(e => e.PlayerId == id && e.Status == "OPEN").ToListAsync(),
            e => e.EventType == RenameReviewEventTypes.RecheckRequested);
        if (!shouldMatch)
        {
            Assert.Empty(reviews);
            return;
        }
        var review = Assert.Single(reviews);
        Assert.Equal("OPEN", review.Status);
        Assert.True(LifecycleMetadataMatcher.HasIntProperty(review.MetadataJson, "SuggestedPreviousPlayerId", former.Id));
        Assert.True(LifecycleMetadataMatcher.HasStringProperty(review.MetadataJson, "Source", "sync-auto-rename"));
        Assert.DoesNotContain(unrelated.Username, review.MetadataJson);
    }

    [Fact]
    public async Task Refilled_new_players_with_no_stats_do_not_extend_discovery_priority()
    {
        await using var db = CreateDbContext();
        var normal = new Player { Username = "Normal", Status = PlayerStatus.ACTIVE };
        var second = new Player { Username = "Other", Status = PlayerStatus.ACTIVE };
        db.Players.AddRange(normal, second);
        await db.SaveChangesAsync();
        var names = Enumerable.Range(1, 50).Select(i => $"New{i:00}")
            .Append(normal.Username).Append(second.Username).ToArray();
        var temple = new FakeTempleClient(names, stats: null);
        var wom = new FakeWiseOldManClient(names.ToDictionary(name => name, _ => "Brassican"));
        var sync = new TrackerSyncService(db, temple, wom);
        var queue = new PlayerUpdateQueue();

        for (var pass = 0; pass < 4; pass++)
        {
            db.ChangeTracker.Clear();
            await TrackerWorker.QueueRosterAsync(sync, db, queue, default);
            for (var slot = 0; slot < 3; slot++)
            {
                Assert.True(queue.TryDequeue(out var id));
                // Two normals keep the backlog nonempty even after one gets its turn.
                if (pass > 0 && slot == 0)
                    Assert.Equal(pass % 2 == 1 ? normal.Id : second.Id, id);
                else
                    Assert.NotEqual(PlayerStatus.ACTIVE, (await db.Players.FindAsync(id))!.Status);
                db.ChangeTracker.Clear();
                await sync.ProcessPlayerAsync(id, default);
            }
        }

        Assert.Equal(50, await db.Players.CountAsync(p => p.Status == PlayerStatus.NEW_PENDING_REVIEW));
        Assert.Equal(50, await db.LifecycleEvents.CountAsync(e => e.EventType == "NEW_PLAYER" && e.Status == "OPEN"));
    }

    [Postgres.PostgresFact]
    public async Task Postgres_discovery_rolls_back_both_players_if_evidence_fails_then_survives_wom_failure()
    {
        await using var cluster = new Postgres.DisposablePostgres();
        await cluster.StartAsync();
        var temple = new FakeTempleClient(["Alpha", "Beta"]);
        var wom = new MutableWiseOldManClient { GetMemberRolesException = new HttpRequestException() };
        await using (var db = await cluster.OpenAsync())
        {
            await db.Database.MigrateAsync();
            // The player insert succeeds; only the second save can trip this check.
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "LifecycleEvents" ADD CONSTRAINT refuse_discovery
                    CHECK ("EventType" <> 'NEW_PLAYER');
                """);
            var sync = new TrackerSyncService(db, temple, wom);
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() => sync.SyncRosterAndQueueAsync(default));
            Assert.Equal("refuse_discovery", Assert.IsType<Npgsql.PostgresException>(failure.InnerException).ConstraintName);
            Assert.Equal(0, wom.GetMemberRolesCalls);
        }

        await using (var retry = await cluster.OpenAsync())
        {
            Assert.Empty(await retry.Players.ToListAsync());
            Assert.Empty(await retry.LifecycleEvents.ToListAsync());
            await retry.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "LifecycleEvents" DROP CONSTRAINT refuse_discovery;
                """);
            var sync = new TrackerSyncService(retry, temple, wom);
            await Assert.ThrowsAsync<HttpRequestException>(() => sync.SyncRosterAndQueueAsync(default));
        }

        await using var read = await cluster.OpenAsync();
        var players = await read.Players.OrderBy(x => x.Username).ToListAsync();
        Assert.Equal(["Alpha", "Beta"], players.Select(x => x.Username));
        var events = await read.LifecycleEvents.ToListAsync();
        Assert.Equal(2, events.Count);
        foreach (var player in players)
        {
            var evidence = Assert.Single(events, e => e.PlayerId == player.Id);
            Assert.Equal("NEW_PLAYER", evidence.EventType);
            Assert.Equal("OPEN", evidence.Status);
            Assert.True(LifecycleMetadataMatcher.HasStringProperty(evidence.MetadataJson, "Username", player.Username));
        }
    }

    [Theory]
    [InlineData("rate-limit")]
    [InlineData("http")]
    [InlineData("timeout")]
    [InlineData("http-timeout")]
    public async Task SyncRosterAndQueueAsync_persists_temple_discovery_before_wom_failure(
        string failureKind)
    {
        await using var db = CreateDbContext();
        var originalLastSeen = DateTimeOffset.UtcNow.AddHours(-1);
        var existingPlayer = new Player
        {
            Id = 217,
            Username = "Muzmatch",
            CurrentRank = "Brassican",
            EligibleRank = "Brassican",
            Status = PlayerStatus.ACTIVE,
            LastSeen = originalLastSeen
        };
        db.Players.Add(existingPlayer);
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = existingPlayer.Id,
            EventType = "WOM_RANK_MISMATCH_REQUIRED",
            MetadataJson = "{\"Username\":\"Muzmatch\",\"ExpectedRank\":\"Brassican\"}",
            Status = "OPEN",
            CreatedAt = originalLastSeen
        });
        await db.SaveChangesAsync();

        var womFailure = CreateWomFetchFailure(failureKind);
        var wom = new FakeWiseOldManClient(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            womFailure);
        var service = new TrackerSyncService(
            db,
            new FakeTempleClient(["Jay Hood"]),
            wom);

        var thrown = await Record.ExceptionAsync(
            () => service.SyncRosterAndQueueAsync(CancellationToken.None));

        Assert.NotNull(thrown);
        Assert.Equal(womFailure.GetType(), thrown!.GetType());
        Assert.Equal(1, wom.GetMemberRolesCalls);

        // The failed sync leaves the DbContext with tracked entities. Clear it
        // and requery so this assertion proves both rows were durably written.
        db.ChangeTracker.Clear();
        var discovered = await db.Players.SingleAsync(x => x.Username == "Jay Hood");
        Assert.Equal(PlayerStatus.NEW_PENDING_REVIEW, discovered.Status);
        var newPlayerEvents = await db.LifecycleEvents
            .Where(x => x.PlayerId == discovered.Id && x.EventType == "NEW_PLAYER")
            .ToListAsync();
        var newPlayerEvent = Assert.Single(newPlayerEvents);
        Assert.Equal("OPEN", newPlayerEvent.Status);

        var unchangedExisting = await db.Players.SingleAsync(x => x.Id == existingPlayer.Id);
        Assert.Equal(PlayerStatus.ACTIVE, unchangedExisting.Status);
        Assert.Equal("Brassican", unchangedExisting.CurrentRank);
        Assert.Equal("Brassican", unchangedExisting.EligibleRank);
        Assert.Equal(originalLastSeen, unchangedExisting.LastSeen);
        var unchangedReview = await db.LifecycleEvents.SingleAsync(x =>
            x.PlayerId == existingPlayer.Id && x.EventType == "WOM_RANK_MISMATCH_REQUIRED");
        Assert.Equal("OPEN", unchangedReview.Status);
        Assert.DoesNotContain(
            await db.LifecycleEvents.Select(x => x.EventType).ToListAsync(),
            x => x is "WOM_MISSING_ACTION_REQUIRED" or "WOM_ONLY_ACTION_REQUIRED");
    }

    [Fact]
    public async Task SyncRosterAndQueueAsync_success_queues_existing_members_before_new_discoveries()
    {
        await using var db = CreateDbContext();
        db.Players.Add(new Player
        {
            Username = "Zed",
            CurrentRank = "Brassican",
            EligibleRank = "Brassican",
            Status = PlayerStatus.ACTIVE,
            LastSeen = DateTimeOffset.UtcNow.AddHours(-1),
            LastSynced = DateTimeOffset.UtcNow.AddHours(-1)
        });
        await db.SaveChangesAsync();

        var service = new TrackerSyncService(
            db,
            new FakeTempleClient(["Zed", "Jay_Hood", " Aaron "]),
            new FakeWiseOldManClient(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Zed"] = "brassican",
                ["Jay Hood"] = "member",
                ["Aaron"] = "member"
            }));

        var queue = await service.SyncRosterAndQueueAsync(CancellationToken.None);

        var queuedNames = queue
            .Select(id => db.Players.Single(x => x.Id == id).Username)
            .ToArray();
        Assert.Equal(["Zed", "Aaron", "Jay Hood"], queuedNames);
        Assert.Equal(2, await db.LifecycleEvents.CountAsync(x => x.EventType == "NEW_PLAYER"));
    }

    [Fact]
    public async Task SyncRosterAndQueueAsync_recovery_queues_persisted_temple_discoveries_without_duplicates()
    {
        await using var db = CreateDbContext();
        var wom = new MutableWiseOldManClient
        {
            GetMemberRolesException = new WiseOldManRateLimitException(
                DateTimeOffset.UtcNow.AddMinutes(1),
                "Wise Old Man is cooling down.")
        };
        var temple = new FakeTempleClient([" Muzmatch ", "Jay_Hood", "Jay Hood", "muzmatch"]);
        var service = new TrackerSyncService(db, temple, wom);

        await Assert.ThrowsAsync<WiseOldManRateLimitException>(
            () => service.SyncRosterAndQueueAsync(CancellationToken.None));

        db.ChangeTracker.Clear();
        var persistedPlayers = await db.Players.OrderBy(x => x.Username).ToListAsync();
        Assert.Equal(["Jay Hood", "Muzmatch"], persistedPlayers.Select(x => x.Username));
        Assert.Equal(2, await db.LifecycleEvents.CountAsync(x => x.EventType == "NEW_PLAYER"));

        wom.GetMemberRolesException = null;
        wom.Roles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Jay Hood"] = "member",
            ["Muzmatch"] = "brassican"
        };

        var queue = await service.SyncRosterAndQueueAsync(CancellationToken.None);

        db.ChangeTracker.Clear();
        var queuedNames = queue
            .Select(id => db.Players.Single(x => x.Id == id).Username)
            .ToArray();
        Assert.Equal(["Jay Hood", "Muzmatch"], queuedNames);
        Assert.Equal(2, await db.Players.CountAsync());
        Assert.Equal(2, await db.LifecycleEvents.CountAsync(x => x.EventType == "NEW_PLAYER"));
        Assert.All(
            await db.LifecycleEvents.Where(x => x.EventType == "NEW_PLAYER").ToListAsync(),
            x => Assert.Equal("OPEN", x.Status));
        Assert.All(
            await db.Players.ToListAsync(),
            x => Assert.Equal(PlayerStatus.NEW_PENDING_REVIEW, x.Status));
    }

    [Fact]
    public async Task SyncRosterAndQueueAsync_propagates_wom_cancellation_after_temple_discovery_is_saved()
    {
        await using var db = CreateDbContext();
        using var cancellation = new CancellationTokenSource();
        var wom = new CancelingWiseOldManClient(cancellation);
        var service = new TrackerSyncService(
            db,
            new FakeTempleClient(["Jay Hood"]),
            wom);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.SyncRosterAndQueueAsync(cancellation.Token));

        db.ChangeTracker.Clear();
        Assert.True(await db.Players.AnyAsync(x => x.Username == "Jay Hood"));
        Assert.True(await db.LifecycleEvents.AnyAsync(x =>
            x.EventType == "NEW_PLAYER" && x.Status == "OPEN"));
        Assert.Equal(1, wom.GetMemberRolesCalls);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task Roster_repairs_merge_companions_once_without_replacing_evidence_or_releasing_the_previous_identity(
        bool suggestion, bool requirement, bool staged)
    {
        await using var db = CreateDbContext();
        // Sort the previous name first: its suppression must not depend on roster processing order.
        var previous = new Player { Username = "Alpha", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var current = new Player { Username = "Zed", Status = PlayerStatus.MERGE_SUGGESTED };
        db.AddRange(previous, current);
        await db.SaveChangesAsync();
        var metadata = JsonUtil.Serialize(new
        {
            NewPlayer = current.Username, SuggestedPrevious = previous.Username, SuggestedPreviousPlayerId = previous.Id
        });
        if (suggestion)
            db.Add(new LifecycleEvent { PlayerId = current.Id, EventType = "MERGE_SUGGESTED", MetadataJson = metadata });
        if (requirement)
            db.Add(new LifecycleEvent { PlayerId = current.Id, EventType = "MERGE_ACTION_REQUIRED", MetadataJson = metadata });
        if (!staged) await db.SaveChangesAsync();

        var service = new TrackerSyncService(db, new FakeTempleClient([current.Username]),
            new FakeWiseOldManClient(new Dictionary<string, string>()));
        string? version = null;
        for (var pass = 0; pass < 2; pass++)
        {
            Assert.Equal([current.Id], await service.SyncRosterAndQueueAsync(default));
            db.ChangeTracker.Clear();
            var events = await db.LifecycleEvents.AsNoTracking().Where(x => x.PlayerId == current.Id).ToArrayAsync();
            Assert.Equal(["MERGE_ACTION_REQUIRED", "MERGE_SUGGESTED"], events.Select(x => x.EventType).Order());
            Assert.All(events, e => Assert.Equal("OPEN", e.Status));
            Assert.Equal(events[0].MetadataJson, events[1].MetadataJson);
            var review = Assert.IsType<ReviewCase>((await ReviewCases.ReadAsync(db, default)).Get(current.Id));
            Assert.Equal(PlayerStatus.MERGE_SUGGESTED, review.Player.Status);
            if (suggestion || requirement)
            {
                Assert.Equal(metadata, review.SuggestionMetadata);
                Assert.Equal(previous.Id, review.SuggestedPrevious?.Id);
                Assert.False(await db.LifecycleEvents.AnyAsync(x => x.PlayerId == previous.Id));
            }
            else Assert.Null(review.SuggestedPrevious);
            version ??= review.Version;
            Assert.Equal(version, review.Version);
        }
    }

    [Theory]
    [InlineData("MERGE_SUGGESTED")]
    [InlineData("MERGE_ACTION_REQUIRED")]
    public async Task Roster_does_not_stage_a_new_companion_for_a_merge_subject_now_missing_from_temple(string existingType)
    {
        await using var db = CreateDbContext();
        var player = new Player { Username = "Gone", Status = PlayerStatus.MERGE_SUGGESTED };
        db.Add(player);
        await db.SaveChangesAsync();
        db.Add(new LifecycleEvent { PlayerId = player.Id, EventType = existingType });
        await db.SaveChangesAsync();
        var service = new TrackerSyncService(db, new FakeTempleClient([]), new FakeWiseOldManClient(new Dictionary<string, string>()));

        await service.SyncRosterAndQueueAsync(default);
        db.ChangeTracker.Clear();

        var old = Assert.Single(await db.LifecycleEvents.Where(x => x.EventType.StartsWith("MERGE_")).ToArrayAsync());
        Assert.Equal(existingType, old.EventType);
        Assert.Equal("DONE", old.Status);
        Assert.True((await ReviewCases.ReadAsync(db, default)).Get(player.Id)?.IsMissing);
    }

    [Fact]
    public async Task SyncRosterAndQueueAsync_keeps_merge_review_open_when_new_name_is_missing_from_wom()
    {
        await using var db = CreateDbContext();
        var player = new Player
        {
            Username = "Wwarden",
            CurrentRank = "Brassican",
            EligibleRank = "Brassican",
            Status = PlayerStatus.MERGE_SUGGESTED,
            LastSeen = DateTimeOffset.UtcNow.AddMinutes(-10)
        };
        db.Players.Add(player);
        await db.SaveChangesAsync();
        db.LifecycleEvents.AddRange(
            new LifecycleEvent
            {
                PlayerId = player.Id,
                EventType = "MERGE_SUGGESTED",
                MetadataJson = JsonUtil.Serialize(new { NewPlayer = "Wwarden", SuggestedPrevious = "Lsk Warden" }),
                Status = "OPEN",
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            },
            new LifecycleEvent
            {
                PlayerId = player.Id,
                EventType = "MERGE_ACTION_REQUIRED",
                MetadataJson = JsonUtil.Serialize(new { NewPlayer = "Wwarden", SuggestedPrevious = "Lsk Warden" }),
                Status = "OPEN",
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            });
        await db.SaveChangesAsync();

        var service = new TrackerSyncService(
            db,
            new FakeTempleClient(["Wwarden"]),
            new FakeWiseOldManClient(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)));

        await service.SyncRosterAndQueueAsync(CancellationToken.None);

        var updatedPlayer = await db.Players.SingleAsync();
        var openEvents = await db.LifecycleEvents
            .Where(x => x.Status == "OPEN")
            .Select(x => x.EventType)
            .OrderBy(x => x)
            .ToListAsync();

        Assert.Equal(PlayerStatus.MERGE_SUGGESTED, updatedPlayer.Status);
        Assert.Contains("MERGE_SUGGESTED", openEvents);
        Assert.Contains("MERGE_ACTION_REQUIRED", openEvents);
        Assert.DoesNotContain("WOM_MISSING_ACTION_REQUIRED", openEvents);
    }

    [Fact]
    public async Task SyncRosterAndQueueAsync_does_not_create_missing_requirements_for_previous_username_while_merge_review_is_open()
    {
        await using var db = CreateDbContext();
        var previousPlayer = new Player
        {
            Username = "Yntg",
            CurrentRank = "Brassican",
            EligibleRank = "Brassican",
            Status = PlayerStatus.MISSING_PENDING_REVIEW,
            LastSeen = DateTimeOffset.UtcNow.AddHours(-1)
        };
        var currentPlayer = new Player
        {
            Username = "Lindal",
            CurrentRank = "Brassican",
            EligibleRank = "Brassican",
            Status = PlayerStatus.MERGE_SUGGESTED,
            LastSeen = DateTimeOffset.UtcNow
        };
        db.Players.AddRange(previousPlayer, currentPlayer);
        await db.SaveChangesAsync();
        db.LifecycleEvents.AddRange(
            new LifecycleEvent
            {
                PlayerId = currentPlayer.Id,
                EventType = "MERGE_SUGGESTED",
                MetadataJson = JsonUtil.Serialize(new { NewPlayer = currentPlayer.Username, SuggestedPrevious = previousPlayer.Username }),
                Status = "OPEN",
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            },
            new LifecycleEvent
            {
                PlayerId = currentPlayer.Id,
                EventType = "MERGE_ACTION_REQUIRED",
                MetadataJson = JsonUtil.Serialize(new { NewPlayer = currentPlayer.Username, SuggestedPrevious = previousPlayer.Username }),
                Status = "OPEN",
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            });
        await db.SaveChangesAsync();

        var service = new TrackerSyncService(
            db,
            new FakeTempleClient([currentPlayer.Username]),
            new FakeWiseOldManClient(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [currentPlayer.Username] = "brassican"
            }));

        for (var i = 0; i < 3; i++)
        {
            await service.SyncRosterAndQueueAsync(CancellationToken.None);
        }

        Assert.Empty(await db.LifecycleEvents
            .Where(x => x.PlayerId == previousPlayer.Id &&
                        (x.EventType == "MISSING_IN_ROSTER" || x.EventType == "TEMPLE_MISSING_ACTION_REQUIRED"))
            .ToListAsync());
        Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, (await db.Players.SingleAsync(x => x.Id == previousPlayer.Id)).Status);
    }

    [Fact]
    public async Task SyncRosterAndQueueAsync_preserves_existing_missing_event_ids_while_merge_review_is_open()
    {
        await using var db = CreateDbContext();
        var previousPlayer = new Player
        {
            Username = "Yntg",
            CurrentRank = "Brassican",
            EligibleRank = "Brassican",
            Status = PlayerStatus.MISSING_PENDING_REVIEW,
            LastSeen = DateTimeOffset.UtcNow.AddHours(-1)
        };
        var currentPlayer = new Player
        {
            Username = "Lindal",
            CurrentRank = "Brassican",
            EligibleRank = "Brassican",
            Status = PlayerStatus.MERGE_SUGGESTED,
            LastSeen = DateTimeOffset.UtcNow
        };
        db.Players.AddRange(previousPlayer, currentPlayer);
        await db.SaveChangesAsync();
        db.LifecycleEvents.AddRange(
            new LifecycleEvent
            {
                PlayerId = previousPlayer.Id,
                EventType = "MISSING_IN_ROSTER",
                MetadataJson = JsonUtil.Serialize(new { Username = previousPlayer.Username, Source = "test" }),
                Status = "OPEN",
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2)
            },
            new LifecycleEvent
            {
                PlayerId = previousPlayer.Id,
                EventType = "TEMPLE_MISSING_ACTION_REQUIRED",
                MetadataJson = JsonUtil.Serialize(new { Username = previousPlayer.Username, Source = "test" }),
                Status = "OPEN",
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2)
            },
            new LifecycleEvent
            {
                PlayerId = currentPlayer.Id,
                EventType = "MERGE_SUGGESTED",
                MetadataJson = JsonUtil.Serialize(new { NewPlayer = currentPlayer.Username, SuggestedPrevious = previousPlayer.Username }),
                Status = "OPEN",
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            },
            new LifecycleEvent
            {
                PlayerId = currentPlayer.Id,
                EventType = "MERGE_ACTION_REQUIRED",
                MetadataJson = JsonUtil.Serialize(new { NewPlayer = currentPlayer.Username, SuggestedPrevious = previousPlayer.Username }),
                Status = "OPEN",
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            });
        await db.SaveChangesAsync();

        var expectedIds = await db.LifecycleEvents
            .Where(x => x.PlayerId == previousPlayer.Id && x.Status == "OPEN")
            .OrderBy(x => x.EventType)
            .Select(x => new { x.EventType, x.Id })
            .ToListAsync();
        var service = new TrackerSyncService(
            db,
            new FakeTempleClient([currentPlayer.Username]),
            new FakeWiseOldManClient(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [currentPlayer.Username] = "brassican"
            }));

        for (var i = 0; i < 3; i++)
        {
            await service.SyncRosterAndQueueAsync(CancellationToken.None);
        }

        var actualIds = await db.LifecycleEvents
            .Where(x => x.PlayerId == previousPlayer.Id &&
                        (x.EventType == "MISSING_IN_ROSTER" || x.EventType == "TEMPLE_MISSING_ACTION_REQUIRED") &&
                        x.Status == "OPEN")
            .OrderBy(x => x.EventType)
            .Select(x => new { x.EventType, x.Id })
            .ToListAsync();

        Assert.Equal(expectedIds, actualIds);
    }

    [Fact]
    public async Task SyncRosterAndQueueAsync_creates_one_missing_event_pair_across_repeated_syncs_without_pending_merge()
    {
        await using var db = CreateDbContext();
        var player = new Player
        {
            Username = "Yntg",
            CurrentRank = "Brassican",
            EligibleRank = "Brassican",
            Status = PlayerStatus.ACTIVE,
            LastSeen = DateTimeOffset.UtcNow.AddHours(-1)
        };
        db.Players.Add(player);
        await db.SaveChangesAsync();

        var service = new TrackerSyncService(
            db,
            new FakeTempleClient([]),
            new FakeWiseOldManClient(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)));

        for (var i = 0; i < 3; i++)
        {
            await service.SyncRosterAndQueueAsync(CancellationToken.None);
        }

        var missingEvents = await db.LifecycleEvents
            .Where(x => x.PlayerId == player.Id &&
                        (x.EventType == "MISSING_IN_ROSTER" || x.EventType == "TEMPLE_MISSING_ACTION_REQUIRED") &&
                        x.Status == "OPEN")
            .OrderBy(x => x.EventType)
            .ToListAsync();

        Assert.Equal(["MISSING_IN_ROSTER", "TEMPLE_MISSING_ACTION_REQUIRED"], missingEvents.Select(x => x.EventType));
        Assert.Equal(2, missingEvents.Select(x => x.Id).Distinct().Count());
    }

    [Fact]
    public async Task SyncRosterAndQueueAsync_ignores_unknown_wom_roles_for_wom_only_and_rank_mismatch_reviews()
    {
        await using var db = CreateDbContext();
        var player = new Player
        {
            Username = "Wwarden",
            CurrentRank = "Brassican",
            EligibleRank = "Brassican",
            Status = PlayerStatus.ACTIVE,
            LastSeen = DateTimeOffset.UtcNow.AddMinutes(-10)
        };
        db.Players.Add(player);
        await db.SaveChangesAsync();
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = player.Id,
            EventType = "WOM_RANK_MISMATCH_REQUIRED",
            MetadataJson = JsonUtil.Serialize(new { player.Username, ExpectedRank = player.CurrentRank, ActualWomRole = "goblin" }),
            Status = "OPEN",
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        });
        await db.SaveChangesAsync();

        var service = new TrackerSyncService(
            db,
            new FakeTempleClient(["Wwarden"]),
            new FakeWiseOldManClient(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Wwarden"] = "goblin",
                ["Untracked"] = "future wom role"
            }));

        await service.SyncRosterAndQueueAsync(CancellationToken.None);

        var events = await db.LifecycleEvents
            .Select(x => new { x.EventType, x.Status })
            .ToListAsync();

        Assert.Contains(events, x => x.EventType == "WOM_RANK_MISMATCH_REQUIRED" && x.Status == "DONE");
        Assert.DoesNotContain(events, x => x.EventType == "WOM_ONLY_ACTION_REQUIRED" && x.Status == "OPEN");
    }

    [Theory]
    [InlineData("""{"error":"Player not found"}""")]
    [InlineData("""{"data":{"Overall_level":2200,"Ehb":null,"Ehp":0}}""")]
    [InlineData("""{"data":{"Overall_level":0,"Ehb":0,"Ehp":0,"Collections":0}}""")]
    [InlineData("""{"error":"Player not found","data":{"Overall_level":2200,"Ehb":0,"Ehp":0,"Collections":0}}""")]
    public async Task Stale_Temple_name_with_unusable_stats_preserves_history_and_pending_reviews(string response)
    {
        await using var db = CreateDbContext();
        var lastGood = DateTimeOffset.UtcNow.AddDays(-1);
        var previous = new Player
        {
            Username = "OldName", Status = PlayerStatus.ACTIVE, CurrentRank = "Commander",
            EligibleRank = "Captain", LastSeen = lastGood, LastSynced = lastGood,
            StoredPetCount = 3, ManualPetOverride = 5
        };
        // A retained level and small EHB/EHP drops can pass the numeric contamination guard.
        var snapshot = new PlayerSnapshot
        {
            Player = previous, Timestamp = lastGood, TotalLevel = 2200,
            Ehb = 80, Ehp = 120, Collections = 800, PetCount = 5
        };
        var promotion = new PromotionCandidate
        {
            Player = previous, OldRank = "Commander", NewRank = "Captain", CreatedAt = lastGood
        };
        db.AddRange(snapshot, promotion);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // WOM changed first. Temple still lists the old name until a manual rename.
        using var handler = new OldNameHandler(response);
        using var http = new HttpClient(handler);
        var sync = new TrackerSyncService(db, new TempleClient(http, NullLogger<TempleClient>.Instance),
            new FakeWiseOldManClient(new Dictionary<string, string> { ["NewName"] = "Commander" }));
        var queue = new PlayerUpdateQueue();
        await TrackerWorker.QueueRosterAsync(sync, db, queue, default);
        Assert.True(queue.TryDequeue(out var id));
        Assert.Equal(previous.Id, id);
        await sync.ProcessPlayerAsync(id, default);
        db.ChangeTracker.Clear();

        var player = await db.Players.SingleAsync();
        Assert.True(handler.RequestedStats);
        Assert.Equal("OldName", player.Username);
        Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, player.Status);
        Assert.Equal(lastGood, player.LastSynced);
        Assert.Equal("Commander", player.CurrentRank);
        Assert.Equal("Captain", player.EligibleRank);
        Assert.Equal(3, player.StoredPetCount);
        Assert.Equal(5, player.ManualPetOverride);
        var retained = await db.PlayerSnapshots.SingleAsync();
        Assert.Equal(snapshot.Id, retained.Id);
        Assert.True(snapshot.HasSameStats(retained));
        var pending = await db.PromotionCandidates.SingleAsync();
        Assert.Equal(promotion.Id, pending.Id);
        Assert.Equal(PromotionStatus.PENDING, pending.Status);
        Assert.Equal("Captain", pending.NewRank);
        var reviews = await db.LifecycleEvents.Where(e => e.Status == "OPEN").ToListAsync();
        Assert.Contains(reviews, e => e.EventType == "WOM_MISSING_ACTION_REQUIRED" && e.PlayerId == id);
        Assert.Contains(reviews, e => e.EventType == "WOM_ONLY_ACTION_REQUIRED" &&
            LifecycleMetadataMatcher.HasStringProperty(e.MetadataJson, "Username", "NewName"));
    }

    [Fact]
    public async Task Accepts_explicit_zero_metrics_in_a_successful_Temple_sample()
    {
        await using var db = CreateDbContext();
        using var http = new HttpClient(new OldNameHandler(
            """{"data":{"Overall_level":2200,"Ehb":0,"Ehp":0,"Collections":0}}"""));
        var sync = new TrackerSyncService(db, new TempleClient(http, NullLogger<TempleClient>.Instance),
            new FakeWiseOldManClient(new Dictionary<string, string> { ["OldName"] = "Brassican" }));
        var queue = new PlayerUpdateQueue();
        await TrackerWorker.QueueRosterAsync(sync, db, queue, default);
        Assert.True(queue.TryDequeue(out var id));
        await sync.ProcessPlayerAsync(id, default);
        db.ChangeTracker.Clear();

        var snapshot = await db.PlayerSnapshots.SingleAsync();
        Assert.Equal(2200, snapshot.TotalLevel);
        Assert.Equal(0, snapshot.Ehb);
        Assert.Equal(0, snapshot.Ehp);
        Assert.Equal(0, snapshot.Collections);
        Assert.Equal(7, snapshot.PetCount);
        var player = await db.Players.SingleAsync();
        Assert.Equal(snapshot.Timestamp, player.LastSynced);
        Assert.Equal("Commander", player.EligibleRank);
    }

    private sealed class OldNameHandler(string stats) : HttpMessageHandler
    {
        public bool RequestedStats { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/api/player_stats.php") RequestedStats = true;
            var json = request.RequestUri.AbsolutePath switch
            {
                "/api/groupmembers.php" => """["OldName"]""",
                "/api/player_stats.php" when request.RequestUri.Query.Contains("player=OldName&") => stats,
                "/api/collection-log/player_collection_log.php" => """{"data":{"total_collections_in_response":7}}""",
                _ => throw new InvalidOperationException("Unexpected Temple request.")
            };
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    [Theory]
    [InlineData(null, 9, 12, 12)]
    [InlineData(7, 9, 12, 12)]
    [InlineData(11, 11, 12, 12)]
    [InlineData(12, 12, null, 12)]
    [InlineData(13, 13, null, 13)]
    public async Task Accepted_sync_clears_the_manual_pet_floor_when_Temple_catches_up(
        int? reported, int stored, int? manual, int effective)
    {
        await using var db = CreateDbContext();
        var player = new Player
        {
            Username = "Synthetic", Status = PlayerStatus.ACTIVE, StoredPetCount = 9, ManualPetOverride = 12
        };
        db.Add(player);
        await db.SaveChangesAsync();
        var sync = new TrackerSyncService(db,
            new FakeTempleClient([], new PlayerStatsDto(2100, 0, 0, 0), reported),
            new FakeWiseOldManClient(new Dictionary<string, string> { [player.Username] = "Brassican" }));

        await sync.ProcessPlayerAsync(player.Id, default);

        db.ChangeTracker.Clear();
        var saved = await db.Players.SingleAsync();
        Assert.Equal(stored, saved.StoredPetCount);
        Assert.Equal(manual, saved.ManualPetOverride);
        Assert.Equal("Captain", saved.EligibleRank);
        Assert.Equal(effective, (await db.PlayerSnapshots.SingleAsync()).PetCount);
    }

    [Fact]
    public async Task ProcessPlayerAsync_persists_only_one_contamination_warning_until_a_clean_sync()
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var lastSync = DateTimeOffset.UtcNow.AddDays(-1);
        var player = new Player
        {
            Username = "GuardTest", Status = PlayerStatus.ACTIVE, CurrentRank = "Brassican",
            EligibleRank = "Commander", LastSeen = lastSync, LastSynced = lastSync,
            StoredPetCount = 3, ManualPetOverride = 5
        };
        var trusted = new PlayerSnapshot
        {
            Player = player, Timestamp = lastSync, TotalLevel = 2200,
            Ehb = 300, Ehp = 350, Collections = 400, PetCount = 5
        };
        var pending = new PromotionCandidate
        {
            Player = player, OldRank = "Brassican", NewRank = "Commander", CreatedAt = lastSync
        };
        await using (var seed = new TrackerDbContext(options))
        {
            seed.AddRange(trusted, pending);
            await seed.SaveChangesAsync();
        }

        // The worker disposes the scope after processing; the caller never saves for it.
        async Task SyncAsync(int level, int pets)
        {
            await using var db = new TrackerDbContext(options);
            var service = new TrackerSyncService(
                db, new FakeTempleClient([], new PlayerStatsDto(level, 301, 351, 401), pets),
                new FakeWiseOldManClient(new Dictionary<string, string> { [player.Username] = "Brassican" }));
            await service.ProcessPlayerAsync(player.Id, CancellationToken.None);
        }

        int? warningId = null;
        foreach (var level in new[] { 1800, 1900 })
        {
            await SyncAsync(level, pets: 15);

            await using var check = new TrackerDbContext(options);
            var warning = await check.LifecycleEvents.SingleAsync();
            warningId ??= warning.Id;
            Assert.Equal(warningId, warning.Id);
            Assert.Equal(player.Id, warning.PlayerId);
            Assert.Equal(PlayerSnapshotContaminationGuard.EventType, warning.EventType);
            Assert.Equal("OPEN", warning.Status);
            using var metadata = JsonDocument.Parse(warning.MetadataJson);
            Assert.Equal(trusted.Id, metadata.RootElement.GetProperty("LatestSnapshotId").GetInt32());
            Assert.Equal(level, metadata.RootElement.GetProperty("NewTotalLevel").GetInt32());
            Assert.Equal("total-level-decreased", metadata.RootElement.GetProperty("Reasons")[0].GetString());

            var unchanged = await check.Players.SingleAsync();
            Assert.Equal(lastSync, unchanged.LastSynced);
            Assert.Equal(lastSync, unchanged.LastSeen);
            Assert.Equal(PlayerStatus.ACTIVE, unchanged.Status);
            Assert.Equal("Brassican", unchanged.CurrentRank);
            Assert.Equal("Commander", unchanged.EligibleRank);
            Assert.Equal(3, unchanged.StoredPetCount);
            Assert.Equal(5, unchanged.ManualPetOverride);
            var snapshot = await check.PlayerSnapshots.SingleAsync();
            Assert.Equal(trusted.Id, snapshot.Id);
            Assert.Equal(lastSync, snapshot.Timestamp);
            Assert.True(trusted.HasSameStats(snapshot));
            var promotion = await check.PromotionCandidates.SingleAsync();
            Assert.Equal(pending.Id, promotion.Id);
            Assert.Equal(PromotionStatus.PENDING, promotion.Status);
            Assert.Equal("Brassican", promotion.OldRank);
            Assert.Equal("Commander", promotion.NewRank);
        }

        await SyncAsync(2201, pets: 6);

        await using var recovered = new TrackerDbContext(options);
        var closed = await recovered.LifecycleEvents.SingleAsync();
        Assert.Equal(warningId, closed.Id);
        Assert.Equal("DONE", closed.Status);
        var refreshed = await recovered.Players.SingleAsync();
        Assert.True(refreshed.LastSynced > lastSync);
        Assert.Equal(6, refreshed.StoredPetCount);
        Assert.Null(refreshed.ManualPetOverride);
        Assert.Equal(2, await recovered.PlayerSnapshots.CountAsync());
        var accepted = await recovered.PlayerSnapshots.SingleAsync(x => x.Id != trusted.Id);
        Assert.Equal(2201, accepted.TotalLevel);
        Assert.Equal(refreshed.LastSynced, accepted.Timestamp);
    }

    [Theory]
    [InlineData("goblin", false)]
    [InlineData(" mEmBeR ", true)]
    [InlineData("Unrecognised", false)]
    [InlineData("iMp", false)]
    [InlineData("Brassican", true)]
    public async Task ProcessPlayerAsync_gates_qualified_commander_promotion_by_wom_role(string womRole, bool expectPromotion)
    {
        await using var db = CreateDbContext();
        var player = new Player
        {
            Username = "Wwarden",
            CurrentRank = "Brassican",
            EligibleRank = "Brassican",
            Status = PlayerStatus.ACTIVE,
            LastSeen = DateTimeOffset.UtcNow
        };
        db.Players.Add(player);
        await db.SaveChangesAsync();

        var service = new TrackerSyncService(
            db,
            new FakeTempleClient([], new PlayerStatsDto(2200, 0, 0, 0)),
            new FakeWiseOldManClient(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Wwarden"] = womRole
            }));

        await service.ProcessPlayerAsync(player.Id, CancellationToken.None);

        db.ChangeTracker.Clear();
        Assert.Equal("Commander", (await db.Players.SingleAsync()).EligibleRank);
        Assert.Equal(expectPromotion, await db.LifecycleEvents.AnyAsync(x => x.EventType == "PROMOTION_CANDIDATE_CREATED"));
        if (!expectPromotion)
        {
            Assert.Empty(await db.PromotionCandidates.ToListAsync());
            return;
        }

        var candidate = await db.PromotionCandidates.SingleAsync();
        Assert.Equal(PromotionStatus.PENDING, candidate.Status);
        Assert.Equal("Brassican", candidate.OldRank);
        Assert.Equal("Commander", candidate.NewRank);
        Assert.Equal(PromotionCandidateType.needs_wom_rank_update, candidate.CandidateType);
        Assert.Equal(womRole.Trim(), candidate.WomRoleAtEvaluation);
    }

    [Fact]
    public async Task ProcessPlayerAsync_keeps_removed_history_without_creating_a_promotion()
    {
        await using var db = CreateDbContext();
        var player = new Player { Username = "Tombstone", Status = PlayerStatus.REMOVED_CONFIRMED };
        db.Players.Add(player);
        await db.SaveChangesAsync();
        var service = new TrackerSyncService(
            db, new FakeTempleClient([], new PlayerStatsDto(2200, 0, 0, 0)),
            new FakeWiseOldManClient(new Dictionary<string, string> { [player.Username] = "Member" }));

        await service.ProcessPlayerAsync(player.Id, CancellationToken.None);

        Assert.Equal(PlayerStatus.REMOVED_CONFIRMED, player.Status);
        Assert.Equal(2200, (await db.PlayerSnapshots.SingleAsync()).TotalLevel);
        Assert.Empty(await db.PromotionCandidates.ToArrayAsync());
        Assert.False(await db.LifecycleEvents.AnyAsync(x => x.EventType == "PROMOTION_CANDIDATE_CREATED"));
    }

    [Fact]
    public async Task ProcessPlayerAsync_reproposes_a_target_after_the_recorded_starting_rank_changes()
    {
        await using var db = CreateDbContext();
        var player = new Player { Username = "Promotable", CurrentRank = "Commander", Status = PlayerStatus.ACTIVE };
        var prior = new PromotionCandidate { Player = player, OldRank = "Brassican", NewRank = "Captain" };
        db.PromotionCandidates.Add(prior);
        await db.SaveChangesAsync();
        var service = new TrackerSyncService(
            db, new FakeTempleClient([], new PlayerStatsDto(2200, 1000, 0, 0)),
            new FakeWiseOldManClient(new Dictionary<string, string> { [player.Username] = "Commander" }));

        await service.ProcessPlayerAsync(player.Id, CancellationToken.None);
        await service.ProcessPlayerAsync(player.Id, CancellationToken.None);

        var current = await db.PromotionCandidates.SingleAsync(x => x.Status == PromotionStatus.PENDING);
        Assert.Equal("Commander", current.OldRank);
        Assert.Equal("Captain", current.NewRank);
        Assert.Equal(PromotionStatus.DISMISSED, prior.Status);
    }

    [Fact]
    public async Task An_ignored_alt_with_a_higher_wom_rank_is_promoted_in_the_database_and_stays_ignored()
    {
        await using var db = CreateDbContext();
        var player = new Player { Username = "Alt", CurrentRank = "Captain", EligibleRank = "Captain", Status = PlayerStatus.ACTIVE };
        db.Players.Add(player);
        await db.SaveChangesAsync();
        db.LifecycleEvents.Add(new LifecycleEvent { PlayerId = player.Id, EventType = "WOM_RANK_MISMATCH_IGNORED" });
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient(new Dictionary<string, string> { [player.Username] = "colonel" });
        var service = new TrackerSyncService(db, new FakeTempleClient([], new PlayerStatsDto(2200, 1250, 0, 0)), wom);

        await service.ProcessPlayerAsync(player.Id, CancellationToken.None);
        var candidate = await db.PromotionCandidates.SingleAsync();
        Assert.Equal("General", candidate.NewRank);
        Assert.Equal(PromotionCandidateType.wom_already_at_new_rank, candidate.CandidateType);

        // Neither a WOM read nor a write is needed for a stored higher rank.
        var approval = await new PromotionApprovalService(db, wom).ApproveAsync(candidate, player, "tester", "discord", default);
        Assert.True(approval.Approved, approval.Details);
        await service.ProcessPlayerAsync(player.Id, CancellationToken.None);

        db.ChangeTracker.Clear();
        Assert.Equal("General", (await db.Players.SingleAsync()).CurrentRank);
        Assert.False(await db.PromotionCandidates.AnyAsync(x => x.Status == PromotionStatus.PENDING));
        Assert.True(await db.LifecycleEvents.AnyAsync(x => x.EventType == "WOM_RANK_MISMATCH_IGNORED" && x.Status == "OPEN"));
        Assert.False(await db.LifecycleEvents.AnyAsync(x => x.EventType == "WOM_RANK_MISMATCH_REQUIRED" && x.Status == "OPEN"));
    }

    [Fact]
    public async Task ProcessPlayerAsync_persists_database_only_promotion_classification()
    {
        await using var db = CreateDbContext();
        var player = new Player
        {
            Username = "Gynofobi",
            CurrentRank = "Brassican",
            EligibleRank = "Brassican",
            Status = PlayerStatus.ACTIVE,
            LastSeen = DateTimeOffset.UtcNow
        };
        db.Players.Add(player);
        await db.SaveChangesAsync();

        var service = new TrackerSyncService(
            db,
            new FakeTempleClient([], new PlayerStatsDto(2200, 0, 0, 0)),
            new FakeWiseOldManClient(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Gynofobi"] = "Commander"
            }));

        await service.ProcessPlayerAsync(player.Id, CancellationToken.None);

        var candidate = await db.PromotionCandidates.SingleAsync();
        Assert.Equal(PromotionCandidateType.wom_already_at_new_rank, candidate.CandidateType);
        Assert.Equal("Commander", candidate.WomRoleAtEvaluation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SyncRosterAndQueueAsync_reports_a_Member_mismatch_unless_ignored(bool ignored)
    {
        await using var db = CreateDbContext();
        var player = new Player
        {
            Username = "Gynofobi",
            CurrentRank = "Brassican",
            EligibleRank = "Brassican",
            Status = PlayerStatus.ACTIVE,
            LastSeen = DateTimeOffset.UtcNow.AddMinutes(-10)
        };
        db.Players.Add(player);
        await db.SaveChangesAsync();

        var service = new TrackerSyncService(
            db,
            new FakeTempleClient(["Gynofobi"]),
            new FakeWiseOldManClient(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Gynofobi"] = "Member"
            }));

        if (ignored)
        {
            db.LifecycleEvents.Add(new LifecycleEvent { PlayerId = player.Id, EventType = "WOM_RANK_MISMATCH_IGNORED" });
            await db.SaveChangesAsync();
        }
        await service.SyncRosterAndQueueAsync(CancellationToken.None);

        Assert.Equal(!ignored, await db.LifecycleEvents.AnyAsync(
            x => x.EventType == "WOM_RANK_MISMATCH_REQUIRED" && x.Status == "OPEN"));
        Assert.Equal(ignored, await db.LifecycleEvents.AnyAsync(
            x => x.EventType == "WOM_RANK_MISMATCH_IGNORED" && x.Status == "OPEN"));
    }

    [Fact]
    public async Task SyncRosterAndQueueAsync_keeps_legacy_recruit_protected_from_member_mismatch()
    {
        await using var db = CreateDbContext();
        var player = new Player
        {
            Username = "LegacyRecruit",
            CurrentRank = "Recruit",
            EligibleRank = "Brassican",
            Status = PlayerStatus.ACTIVE,
            LastSeen = DateTimeOffset.UtcNow.AddMinutes(-10)
        };
        db.Players.Add(player);
        await db.SaveChangesAsync();

        var service = new TrackerSyncService(
            db,
            new FakeTempleClient(["LegacyRecruit"]),
            new FakeWiseOldManClient(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["LegacyRecruit"] = "Member"
            }));

        await service.SyncRosterAndQueueAsync(CancellationToken.None);

        Assert.DoesNotContain(
            await db.LifecycleEvents.ToListAsync(),
            x => x.EventType == "WOM_RANK_MISMATCH_REQUIRED" && x.Status == "OPEN");
    }

    [Fact]
    public async Task ProcessPlayerAsync_keeps_current_colonel_when_sync_eligibility_is_general()
    {
        await using var db = CreateDbContext();
        var player = new Player
        {
            Username = "ColonelMember",
            CurrentRank = "Colonel",
            EligibleRank = "General",
            Status = PlayerStatus.ACTIVE,
            LastSeen = DateTimeOffset.UtcNow
        };
        db.Players.Add(player);
        await db.SaveChangesAsync();

        var service = new TrackerSyncService(
            db,
            new FakeTempleClient([], new PlayerStatsDto(0, 1250, 0, 0), 0),
            new FakeWiseOldManClient(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["ColonelMember"] = "Colonel"
            }));

        await service.ProcessPlayerAsync(player.Id, CancellationToken.None);

        var persisted = await db.Players.SingleAsync();
        Assert.Equal("Colonel", persisted.CurrentRank);
        Assert.Equal("General", persisted.EligibleRank);
        Assert.Empty(await db.PromotionCandidates.ToListAsync());
    }

    [Fact]
    public async Task ProcessPlayerAsync_rechecks_active_player_rename_and_creates_merge_suggestion()
    {
        await using var db = CreateDbContext();
        var previousPlayer = new Player
        {
            Username = "Iron A3x",
            CurrentRank = "Brassican",
            EligibleRank = "Brassican",
            Status = PlayerStatus.MISSING_PENDING_REVIEW,
            LastSeen = DateTimeOffset.UtcNow.AddHours(-1)
        };
        var currentPlayer = new Player
        {
            Username = "Gynofobi",
            CurrentRank = "Brassican",
            EligibleRank = "Brassican",
            Status = PlayerStatus.ACTIVE,
            LastSeen = DateTimeOffset.UtcNow
        };
        db.Players.AddRange(previousPlayer, currentPlayer);
        await db.SaveChangesAsync();
        db.PlayerSnapshots.Add(new PlayerSnapshot
        {
            PlayerId = previousPlayer.Id,
            Timestamp = DateTimeOffset.UtcNow.AddHours(-1),
            TotalLevel = 2088,
            Ehb = 299.0733,
            Ehp = 627.7743,
            Collections = 325,
            PetCount = 4
        });
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = currentPlayer.Id,
            EventType = RenameReviewEventTypes.RecheckRequested,
            MetadataJson = JsonUtil.Serialize(new { currentPlayer.Username, Source = "discord-slash-update" }),
            Status = "OPEN",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var service = new TrackerSyncService(
            db,
            new FakeTempleClient([], new PlayerStatsDto(2088, 287.8573, 627.7743, 325), 4),
            new FakeWiseOldManClient(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)));

        await service.ProcessPlayerAsync(currentPlayer.Id, CancellationToken.None);

        var updatedPlayer = await db.Players.SingleAsync(x => x.Id == currentPlayer.Id);
        var mergeEvent = await db.LifecycleEvents.SingleAsync(x =>
            x.PlayerId == currentPlayer.Id && x.EventType == "MERGE_ACTION_REQUIRED");
        var recheckEvent = await db.LifecycleEvents.SingleAsync(x =>
            x.PlayerId == currentPlayer.Id && x.EventType == RenameReviewEventTypes.RecheckRequested);

        Assert.Equal(PlayerStatus.MERGE_SUGGESTED, updatedPlayer.Status);
        Assert.Equal("OPEN", mergeEvent.Status);
        Assert.Contains("Iron A3x", mergeEvent.MetadataJson);
        Assert.Equal("DONE", recheckEvent.Status);
    }

    [Fact]
    public async Task ProcessPlayerAsync_rechecks_active_player_against_recent_trusted_snapshot_after_ehb_outlier()
    {
        await using var db = CreateDbContext();
        var previousPlayer = new Player
        {
            Username = "Ticsmongo",
            CurrentRank = "Lieutenant",
            EligibleRank = "Lieutenant",
            Status = PlayerStatus.MISSING_PENDING_REVIEW,
            LastSeen = DateTimeOffset.UtcNow.AddDays(-5)
        };
        var currentPlayer = new Player
        {
            Username = "Eljest",
            CurrentRank = "Brassican",
            EligibleRank = "Lieutenant",
            Status = PlayerStatus.ACTIVE,
            LastSeen = DateTimeOffset.UtcNow
        };
        db.Players.AddRange(previousPlayer, currentPlayer);
        await db.SaveChangesAsync();
        var now = DateTimeOffset.UtcNow;
        db.PlayerSnapshots.AddRange(
            new PlayerSnapshot
            {
                PlayerId = previousPlayer.Id,
                Timestamp = now,
                TotalLevel = 2202,
                Ehb = 52.1144,
                Ehp = 1147.9719,
                Collections = 564,
                PetCount = 5
            },
            new PlayerSnapshot
            {
                PlayerId = previousPlayer.Id,
                Timestamp = now.AddMinutes(-1),
                TotalLevel = 2202,
                Ehb = 118.9472,
                Ehp = 1147.9719,
                Collections = 564,
                PetCount = 5
            });
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = currentPlayer.Id,
            EventType = RenameReviewEventTypes.RecheckRequested,
            MetadataJson = JsonUtil.Serialize(new { currentPlayer.Username, Source = "test" }),
            Status = "OPEN",
            CreatedAt = now
        });
        await db.SaveChangesAsync();

        var service = new TrackerSyncService(
            db,
            new FakeTempleClient([], new PlayerStatsDto(2202, 118.9472, 1150.6965, 567), 5),
            new FakeWiseOldManClient(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)));

        await service.ProcessPlayerAsync(currentPlayer.Id, CancellationToken.None);

        var updatedPlayer = await db.Players.SingleAsync(x => x.Id == currentPlayer.Id);
        var mergeEvent = await db.LifecycleEvents.SingleAsync(x =>
            x.PlayerId == currentPlayer.Id && x.EventType == "MERGE_ACTION_REQUIRED");

        Assert.Equal(PlayerStatus.MERGE_SUGGESTED, updatedPlayer.Status);
        Assert.Contains("Ticsmongo", mergeEvent.MetadataJson, StringComparison.Ordinal);
        Assert.Contains("historical-snapshot-after-latest-ehb-outlier", mergeEvent.MetadataJson, StringComparison.Ordinal);
    }

    private static Exception CreateWomFetchFailure(string failureKind) =>
        failureKind switch
        {
            "rate-limit" => new WiseOldManRateLimitException(
                DateTimeOffset.UtcNow.AddMinutes(1),
                "Wise Old Man is cooling down."),
            "http" => new HttpRequestException("Wise Old Man is unavailable."),
            "timeout" => new TimeoutException("Wise Old Man timed out."),
            "http-timeout" => new TaskCanceledException(
                "Wise Old Man HTTP request timed out.",
                new TimeoutException("Wise Old Man request timed out.")),
            _ => throw new ArgumentOutOfRangeException(nameof(failureKind), failureKind, "Unknown WOM failure kind.")
        };

    private static TrackerDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        return new TrackerDbContext(options);
    }

    private sealed class FakeTempleClient(IReadOnlyList<string> roster, PlayerStatsDto? stats = null, int? pets = null) : ITempleClient
    {
        public Task<IReadOnlyList<string>> GetRosterAsync(CancellationToken ct) => Task.FromResult(roster);

        public Task<PlayerStatsDto?> GetPlayerStatsAsync(string username, CancellationToken ct) =>
            Task.FromResult(stats);

        public Task<int?> GetPetsAsync(string username, CancellationToken ct) =>
            Task.FromResult(pets);
    }

    private sealed class FakeWiseOldManClient(
        IReadOnlyDictionary<string, string> roles,
        Exception? getMemberRolesException = null) : IWiseOldManClient
    {
        public int GetMemberRolesCalls { get; private set; }

        public Task<string?> GetMemberRoleAsync(string username, CancellationToken ct) =>
            Task.FromResult(roles.TryGetValue(username, out var role) ? role : null);

        public Task<IReadOnlyDictionary<string, string>> GetMemberRolesAsync(CancellationToken ct)
        {
            GetMemberRolesCalls++;
            return getMemberRolesException is null
                ? Task.FromResult(roles)
                : Task.FromException<IReadOnlyDictionary<string, string>>(getMemberRolesException);
        }

        public Task<bool> IsImpAccountAsync(string username, CancellationToken ct) =>
            Task.FromResult(false);

        public Task<WomRoleUpdateResult> UpdateMemberRoleAsync(string username, string role, CancellationToken ct, bool invalidateCache = true) =>
            Task.FromResult(new WomRoleUpdateResult(true, 200, "ok", role, null, username));

        public Task<(bool Success, string Details)> RemoveMemberAsync(string username, CancellationToken ct) =>
            Task.FromResult((true, "ok"));

        public Task InvalidateCacheAsync(CancellationToken ct) =>
            Task.CompletedTask;
    }

    private sealed class MutableWiseOldManClient : IWiseOldManClient
    {
        public IReadOnlyDictionary<string, string> Roles { get; set; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public Exception? GetMemberRolesException { get; set; }
        public int GetMemberRolesCalls { get; private set; }

        public Task<string?> GetMemberRoleAsync(string username, CancellationToken ct) =>
            Task.FromResult(Roles.TryGetValue(username, out var role) ? role : null);

        public Task<IReadOnlyDictionary<string, string>> GetMemberRolesAsync(CancellationToken ct)
        {
            GetMemberRolesCalls++;
            return GetMemberRolesException is null
                ? Task.FromResult(Roles)
                : Task.FromException<IReadOnlyDictionary<string, string>>(GetMemberRolesException);
        }

        public Task<bool> IsImpAccountAsync(string username, CancellationToken ct) =>
            Task.FromResult(false);

        public Task<WomRoleUpdateResult> UpdateMemberRoleAsync(
            string username,
            string role,
            CancellationToken ct,
            bool invalidateCache = true) =>
            Task.FromResult(new WomRoleUpdateResult(true, 200, "ok", role, null, username));

        public Task<(bool Success, string Details)> RemoveMemberAsync(string username, CancellationToken ct) =>
            Task.FromResult((true, "ok"));

        public Task InvalidateCacheAsync(CancellationToken ct) =>
            Task.CompletedTask;
    }

    private sealed class CancelingWiseOldManClient(CancellationTokenSource cancellation) : IWiseOldManClient
    {
        public int GetMemberRolesCalls { get; private set; }

        public Task<string?> GetMemberRoleAsync(string username, CancellationToken ct) =>
            Task.FromResult<string?>(null);

        public Task<IReadOnlyDictionary<string, string>> GetMemberRolesAsync(CancellationToken ct)
        {
            GetMemberRolesCalls++;
            cancellation.Cancel();
            return Task.FromCanceled<IReadOnlyDictionary<string, string>>(cancellation.Token);
        }

        public Task<bool> IsImpAccountAsync(string username, CancellationToken ct) =>
            Task.FromResult(false);

        public Task<WomRoleUpdateResult> UpdateMemberRoleAsync(
            string username,
            string role,
            CancellationToken ct,
            bool invalidateCache = true) =>
            Task.FromResult(new WomRoleUpdateResult(true, 200, "ok", role, null, username));

        public Task<(bool Success, string Details)> RemoveMemberAsync(string username, CancellationToken ct) =>
            Task.FromResult((true, "ok"));

        public Task InvalidateCacheAsync(CancellationToken ct) =>
            Task.CompletedTask;
    }
}
