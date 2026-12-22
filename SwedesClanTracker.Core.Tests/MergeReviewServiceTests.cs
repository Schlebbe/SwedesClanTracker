using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Core.Tests;

public class MergeReviewServiceTests
{
    [Fact]
    public async Task AbortAsync_restores_one_missing_review_pair_for_suggested_previous_player()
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
            CreateMergeEvent(currentPlayer.Id, "MERGE_SUGGESTED", previousPlayer.Username),
            CreateMergeEvent(currentPlayer.Id, "MERGE_ACTION_REQUIRED", previousPlayer.Username));
        await db.SaveChangesAsync();

        var service = new MergeReviewService(db, new FakeWiseOldManClient());

        var result = await service.AbortAsync(
            currentPlayer.Id,
            "tester",
            "test",
            CancellationToken.None, await VersionAsync(db, currentPlayer.Id));

        Assert.True(result.Success);
        db.ChangeTracker.Clear();

        var persistedPrevious = await db.Players.SingleAsync(x => x.Id == previousPlayer.Id);
        var persistedCurrent = await db.Players.SingleAsync(x => x.Id == currentPlayer.Id);
        Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, persistedPrevious.Status);
        Assert.Equal(PlayerStatus.ACTIVE, persistedCurrent.Status);

        var restoredEvents = await db.LifecycleEvents
            .Where(x => x.PlayerId == previousPlayer.Id && x.Status == "OPEN")
            .OrderBy(x => x.EventType)
            .ToListAsync();
        Assert.Equal(["MISSING_IN_ROSTER", "TEMPLE_MISSING_ACTION_REQUIRED"], restoredEvents.Select(x => x.EventType));

        Assert.DoesNotContain(
            await db.LifecycleEvents.Where(x => x.PlayerId == currentPlayer.Id).ToListAsync(),
            x => x.Status == "OPEN" && x.EventType is "MERGE_SUGGESTED" or "MERGE_ACTION_REQUIRED");
        var applied = await db.LifecycleEvents.SingleAsync(x =>
            x.PlayerId == currentPlayer.Id && x.EventType == "MERGE_ACTION_APPLIED");
        Assert.Equal("OPEN", applied.Status);
        Assert.Contains("\"Action\":\"abort\"", applied.MetadataJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReassignAsync_releases_original_suggested_previous_player_with_one_missing_review_pair()
    {
        await using var db = CreateDbContext();
        var suggestedPrevious = new Player
        {
            Username = "Yntg",
            CurrentRank = "Brassican",
            EligibleRank = "Brassican",
            Status = PlayerStatus.MISSING_PENDING_REVIEW,
            LastSeen = DateTimeOffset.UtcNow.AddHours(-1)
        };
        var selectedPrevious = new Player
        {
            Username = "Other Old",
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
        db.Players.AddRange(suggestedPrevious, selectedPrevious, currentPlayer);
        await db.SaveChangesAsync();
        db.LifecycleEvents.AddRange(
            CreateMergeEvent(currentPlayer.Id, "MERGE_SUGGESTED", suggestedPrevious.Username),
            CreateMergeEvent(currentPlayer.Id, "MERGE_ACTION_REQUIRED", suggestedPrevious.Username));
        await db.SaveChangesAsync();

        var service = new MergeReviewService(db, new FakeWiseOldManClient());

        var result = await service.ReassignAsync(
            currentPlayer.Id,
            selectedPrevious.Username,
            "tester",
            "test",
            CancellationToken.None, await VersionAsync(db, currentPlayer.Id));

        Assert.True(result.Success);
        db.ChangeTracker.Clear();

        Assert.DoesNotContain(await db.Players.ToListAsync(), x => x.Id == currentPlayer.Id);
        var canonicalPlayer = await db.Players.SingleAsync(x => x.Id == selectedPrevious.Id);
        Assert.Equal("Lindal", canonicalPlayer.Username);
        Assert.Equal(PlayerStatus.ACTIVE, canonicalPlayer.Status);

        var releasedPlayer = await db.Players.SingleAsync(x => x.Id == suggestedPrevious.Id);
        Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, releasedPlayer.Status);
        var releasedEvents = await db.LifecycleEvents
            .Where(x => x.PlayerId == releasedPlayer.Id && x.Status == "OPEN")
            .OrderBy(x => x.EventType)
            .ToListAsync();
        Assert.Equal(["MISSING_IN_ROSTER", "TEMPLE_MISSING_ACTION_REQUIRED"], releasedEvents.Select(x => x.EventType));

        var transferredMergeEvents = await db.LifecycleEvents
            .Where(x => x.PlayerId == canonicalPlayer.Id &&
                        (x.EventType == "MERGE_SUGGESTED" || x.EventType == "MERGE_ACTION_REQUIRED"))
            .ToListAsync();
        Assert.NotEmpty(transferredMergeEvents);
        Assert.All(transferredMergeEvents, x => Assert.Equal("DONE", x.Status));
        var openReferences = await MergeReviewPolicy.GetOpenReferencesAsync(db, CancellationToken.None);
        Assert.DoesNotContain(openReferences, x =>
            x.SuggestedPreviousPlayerId == releasedPlayer.Id ||
            string.Equals(x.SuggestedPreviousUsername, releasedPlayer.Username, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "MISSING_IN_ROSTER")]
    [InlineData(true, "TEMPLE_MISSING_ACTION_REQUIRED")]
    [InlineData(false, "both")]
    [InlineData(true, "both")]
    public async Task Releasing_a_merge_preserves_WOM_evidence_and_repairs_only_genuine_Temple_pairs(
        bool reassign, string? templeEvidence)
    {
        await using var db = CreateDbContext();
        var original = new Player { Username = "Yntg", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var current = new Player { Username = "Lindal", Status = PlayerStatus.MERGE_SUGGESTED };
        var alternate = new Player { Username = "Other Old", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        db.AddRange(original, current, alternate);
        await db.SaveChangesAsync();

        LifecycleEvent Evidence(string type, string status = "OPEN") => new()
        {
            PlayerId = original.Id, EventType = type, Status = status, CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            MetadataJson = JsonUtil.Serialize(new { original.Username, Source = "existing-" + type })
        };
        var wom = Evidence("WOM_MISSING_ACTION_REQUIRED");
        var historical = Evidence("TEMPLE_MISSING_ACTION_REQUIRED", "DONE");
        db.AddRange(wom, historical,
            CreateMergeEvent(current.Id, "MERGE_SUGGESTED", original.Username, original.Id),
            CreateMergeEvent(current.Id, "MERGE_ACTION_REQUIRED", original.Username, original.Id));
        if (templeEvidence is "MISSING_IN_ROSTER" or "both") db.Add(Evidence("MISSING_IN_ROSTER"));
        if (templeEvidence is "TEMPLE_MISSING_ACTION_REQUIRED" or "both") db.Add(Evidence("TEMPLE_MISSING_ACTION_REQUIRED"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var before = await db.LifecycleEvents.AsNoTracking().Where(e => e.PlayerId == original.Id).ToArrayAsync();
        var version = await VersionAsync(db, current.Id);
        var originalVersion = await VersionAsync(db, original.Id);
        var service = new MergeReviewService(db, new FakeWiseOldManClient());
        var result = reassign
            ? await service.ReassignAsync(current.Id, alternate.Username, "tester", "test", default,
                version, await VersionAsync(db, alternate.Id))
            : await service.AbortAsync(current.Id, "tester", "test", default, version);
        Assert.True(result.Success, result.Message);
        db.ChangeTracker.Clear();

        var cases = await ReviewCases.ReadAsync(db, default);
        var released = Assert.IsType<ReviewCase>(cases.Get(original.Id));
        Assert.False(cases.IsControlled(released.Player));
        Assert.True(released.IsMissing);
        Assert.Equal(wom.Id, released.WomRequiredId);
        Assert.Equal(templeEvidence is not null, released.TempleRequiredId.HasValue);
        var after = await db.LifecycleEvents.AsNoTracking().Where(e => e.PlayerId == original.Id).ToArrayAsync();
        Assert.Equal(templeEvidence is null ? 2 : 4, after.Length);
        Assert.All(before, prior =>
        {
            var persisted = Assert.Single(after, e => e.Id == prior.Id);
            Assert.Equal((prior.Status, prior.EventType, prior.MetadataJson, prior.CreatedAt),
                (persisted.Status, persisted.EventType, persisted.MetadataJson, persisted.CreatedAt));
        });
        if (templeEvidence is null or "both") Assert.Equal(originalVersion, released.Version);
        Assert.True((await service.AbortAsync(current.Id, "tester", "test", default, version)).Stale);
    }

    [Fact]
    public async Task ManualReassignAsync_merges_non_suggested_new_player_using_explicit_previous_username()
    {
        await using var db = CreateDbContext();
        var previousPlayer = new Player
        {
            Username = "Ticsmongo",
            Status = PlayerStatus.MISSING_PENDING_REVIEW,
            LastSeen = DateTimeOffset.UtcNow.AddDays(-5)
        };
        var currentPlayer = new Player
        {
            Username = "Eljest",
            Status = PlayerStatus.ACTIVE,
            LastSeen = DateTimeOffset.UtcNow
        };
        db.Players.AddRange(previousPlayer, currentPlayer);
        await db.SaveChangesAsync();
        db.PlayerSnapshots.AddRange(
            new PlayerSnapshot
            {
                PlayerId = previousPlayer.Id,
                Timestamp = DateTimeOffset.UtcNow.AddDays(-5),
                TotalLevel = 2202,
                Ehb = 118.9472,
                Ehp = 1147.9719,
                Collections = 564,
                PetCount = 5
            },
            new PlayerSnapshot
            {
                PlayerId = currentPlayer.Id,
                Timestamp = DateTimeOffset.UtcNow,
                TotalLevel = 2202,
                Ehb = 118.9472,
                Ehp = 1150.6965,
                Collections = 567,
                PetCount = 5
            });
        await db.SaveChangesAsync();

        var result = await new MergeReviewService(db, new FakeWiseOldManClient())
            .ManualReassignAsync(currentPlayer.Id, "Ticsmongo", "tester", "test-manual", CancellationToken.None, await VersionAsync(db, currentPlayer.Id));

        Assert.True(result.Success);
        db.ChangeTracker.Clear();
        Assert.DoesNotContain(await db.Players.ToListAsync(), x => x.Id == currentPlayer.Id);
        var canonicalPlayer = await db.Players.SingleAsync(x => x.Id == previousPlayer.Id);
        Assert.Equal("Eljest", canonicalPlayer.Username);
        Assert.Equal(PlayerStatus.ACTIVE, canonicalPlayer.Status);
        Assert.Equal(2, await db.PlayerSnapshots.CountAsync(x => x.PlayerId == canonicalPlayer.Id));
        var applied = await db.LifecycleEvents.SingleAsync(x =>
            x.PlayerId == canonicalPlayer.Id && x.EventType == "MERGE_ACTION_APPLIED");
        Assert.Contains("\"Action\":\"manual-reassign\"", applied.MetadataJson, StringComparison.Ordinal);
        Assert.Contains("\"PreviousPlayer\":\"Ticsmongo\"", applied.MetadataJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManualReassignAsync_rejects_unknown_previous_without_mutating_new_player()
    {
        await using var db = CreateDbContext();
        var currentPlayer = new Player
        {
            Username = "Eljest",
            Status = PlayerStatus.ACTIVE,
            LastSeen = DateTimeOffset.UtcNow
        };
        db.Players.Add(currentPlayer);
        await db.SaveChangesAsync();

        var result = await new MergeReviewService(db, new FakeWiseOldManClient())
            .ManualReassignAsync(currentPlayer.Id, "UnknownOldName", "tester", "test-manual", CancellationToken.None, await VersionAsync(db, currentPlayer.Id));

        Assert.False(result.Success);
        Assert.Contains("was not found", result.Message, StringComparison.Ordinal);
        db.ChangeTracker.Clear();
        var persisted = await db.Players.SingleAsync();
        Assert.Equal("Eljest", persisted.Username);
        Assert.Equal(PlayerStatus.ACTIVE, persisted.Status);
    }

    [Fact]
    public async Task ConfirmSuggestedAsync_closes_transferred_requirements_and_preserves_existing_missing_event_ids()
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
                MetadataJson = JsonUtil.Serialize(new { previousPlayer.Username }),
                Status = "OPEN",
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-3)
            },
            new LifecycleEvent
            {
                PlayerId = previousPlayer.Id,
                EventType = "TEMPLE_MISSING_ACTION_REQUIRED",
                MetadataJson = JsonUtil.Serialize(new { previousPlayer.Username }),
                Status = "OPEN",
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-3)
            },
            CreateMergeEvent(currentPlayer.Id, "MERGE_SUGGESTED", previousPlayer.Username, previousPlayer.Id),
            CreateMergeEvent(currentPlayer.Id, "MERGE_ACTION_REQUIRED", previousPlayer.Username, previousPlayer.Id));
        await db.SaveChangesAsync();
        var expectedMissingIds = await db.LifecycleEvents
            .Where(x => x.PlayerId == previousPlayer.Id &&
                        (x.EventType == "MISSING_IN_ROSTER" || x.EventType == "TEMPLE_MISSING_ACTION_REQUIRED"))
            .OrderBy(x => x.EventType)
            .Select(x => new { x.EventType, x.Id })
            .ToListAsync();

        var result = await new MergeReviewService(db, new FakeWiseOldManClient())
            .ConfirmSuggestedAsync(currentPlayer.Id, "tester", "test", CancellationToken.None, await VersionAsync(db, currentPlayer.Id));

        Assert.True(result.Success);
        db.ChangeTracker.Clear();
        var canonicalPlayer = await db.Players.SingleAsync(x => x.Id == previousPlayer.Id);
        Assert.Equal("Lindal", canonicalPlayer.Username);
        Assert.Equal(PlayerStatus.ACTIVE, canonicalPlayer.Status);
        var actualMissingIds = await db.LifecycleEvents
            .Where(x => x.PlayerId == canonicalPlayer.Id &&
                        (x.EventType == "MISSING_IN_ROSTER" || x.EventType == "TEMPLE_MISSING_ACTION_REQUIRED"))
            .OrderBy(x => x.EventType)
            .Select(x => new { x.EventType, x.Id })
            .ToListAsync();
        Assert.Equal(expectedMissingIds, actualMissingIds);
        Assert.False(await db.LifecycleEvents.AnyAsync(x => x.PlayerId == canonicalPlayer.Id &&
            x.Status == "OPEN" && (x.EventType == "MISSING_IN_ROSTER" || x.EventType == "TEMPLE_MISSING_ACTION_REQUIRED")));
        Assert.All(
            await db.LifecycleEvents
                .Where(x => x.PlayerId == canonicalPlayer.Id &&
                            (x.EventType == "MERGE_SUGGESTED" || x.EventType == "MERGE_ACTION_REQUIRED"))
                .ToListAsync(),
            x => Assert.Equal("DONE", x.Status));
        Assert.Empty(await MergeReviewPolicy.GetOpenReferencesAsync(db, CancellationToken.None));
    }

    [Fact]
    public async Task AbortAsync_keeps_an_active_previous_identity_active_without_missing_review()
    {
        await using var db = CreateDbContext();
        var previousPlayer = new Player { Username = "Yntg", Status = PlayerStatus.ACTIVE };
        var currentPlayer = new Player { Username = "Lindal", Status = PlayerStatus.MERGE_SUGGESTED };
        db.Players.AddRange(previousPlayer, currentPlayer);
        await db.SaveChangesAsync();
        db.LifecycleEvents.AddRange(
            CreateMergeEvent(currentPlayer.Id, "MERGE_SUGGESTED", previousPlayer.Username),
            CreateMergeEvent(currentPlayer.Id, "MERGE_ACTION_REQUIRED", previousPlayer.Username));
        await db.SaveChangesAsync();

        var result = await new MergeReviewService(db, new FakeWiseOldManClient())
            .AbortAsync(currentPlayer.Id, "tester", "test", CancellationToken.None, await VersionAsync(db, currentPlayer.Id));

        Assert.True(result.Success);
        db.ChangeTracker.Clear();
        Assert.Equal(PlayerStatus.ACTIVE, (await db.Players.SingleAsync(x => x.Id == previousPlayer.Id)).Status);
        Assert.Empty(await db.LifecycleEvents
            .Where(x => x.PlayerId == previousPlayer.Id && x.Status == "OPEN" &&
                        (x.EventType == "MISSING_IN_ROSTER" || x.EventType == "TEMPLE_MISSING_ACTION_REQUIRED"))
            .ToListAsync());
    }

    [Fact]
    public async Task AbortAsync_keeps_a_removed_previous_identity_removed_without_missing_review()
    {
        await using var db = CreateDbContext();
        var previousPlayer = new Player { Username = "Yntg", Status = PlayerStatus.REMOVED_CONFIRMED };
        var currentPlayer = new Player { Username = "Lindal", Status = PlayerStatus.MERGE_SUGGESTED };
        db.Players.AddRange(previousPlayer, currentPlayer);
        await db.SaveChangesAsync();
        db.LifecycleEvents.AddRange(
            CreateMergeEvent(currentPlayer.Id, "MERGE_SUGGESTED", previousPlayer.Username),
            CreateMergeEvent(currentPlayer.Id, "MERGE_ACTION_REQUIRED", previousPlayer.Username));
        await db.SaveChangesAsync();

        var result = await new MergeReviewService(db, new FakeWiseOldManClient())
            .AbortAsync(currentPlayer.Id, "tester", "test", CancellationToken.None, await VersionAsync(db, currentPlayer.Id));

        Assert.True(result.Success);
        db.ChangeTracker.Clear();
        Assert.Equal(PlayerStatus.REMOVED_CONFIRMED, (await db.Players.SingleAsync(x => x.Id == previousPlayer.Id)).Status);
        Assert.Empty(await db.LifecycleEvents
            .Where(x => x.PlayerId == previousPlayer.Id && x.Status == "OPEN" &&
                        (x.EventType == "MISSING_IN_ROSTER" || x.EventType == "TEMPLE_MISSING_ACTION_REQUIRED"))
            .ToListAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AbortAsync_does_not_restore_missing_review_when_another_merge_controls_the_previous_identity(bool paired)
    {
        await using var db = CreateDbContext();
        var previousPlayer = new Player { Username = "Yntg", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var currentPlayer = new Player { Username = "Lindal", Status = PlayerStatus.MERGE_SUGGESTED };
        var otherMergePlayer = new Player { Username = "OtherNew", Status = PlayerStatus.MERGE_SUGGESTED };
        db.Players.AddRange(previousPlayer, currentPlayer, otherMergePlayer);
        await db.SaveChangesAsync();
        db.LifecycleEvents.AddRange(
            CreateMergeEvent(currentPlayer.Id, "MERGE_SUGGESTED", previousPlayer.Username, previousPlayer.Id),
            CreateMergeEvent(currentPlayer.Id, "MERGE_ACTION_REQUIRED", previousPlayer.Username, previousPlayer.Id));
        var metadata = JsonUtil.Serialize(new
        {
            NewPlayer = otherMergePlayer.Username, SuggestedPrevious = previousPlayer.Username, PreviousPlayerId = previousPlayer.Id
        });
        db.Add(new LifecycleEvent { PlayerId = otherMergePlayer.Id, EventType = "MERGE_SUGGESTED", MetadataJson = metadata });
        if (paired)
            db.Add(new LifecycleEvent { PlayerId = otherMergePlayer.Id, EventType = "MERGE_ACTION_REQUIRED", MetadataJson = metadata });
        await db.SaveChangesAsync();

        var result = await new MergeReviewService(db, new FakeWiseOldManClient())
            .AbortAsync(currentPlayer.Id, "tester", "test", CancellationToken.None, await VersionAsync(db, currentPlayer.Id));

        Assert.True(result.Success);
        db.ChangeTracker.Clear();
        Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, (await db.Players.SingleAsync(x => x.Id == previousPlayer.Id)).Status);
        Assert.Empty(await db.LifecycleEvents
            .Where(x => x.PlayerId == previousPlayer.Id && x.Status == "OPEN" &&
                        (x.EventType == "MISSING_IN_ROSTER" || x.EventType == "TEMPLE_MISSING_ACTION_REQUIRED"))
            .ToListAsync());
    }

    [Fact]
    public async Task EnsureOpenPairAsync_is_idempotent_for_unsaved_tracked_entities()
    {
        await using var db = CreateDbContext();
        var player = new Player { Username = "Yntg", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        db.Players.Add(player);
        await db.SaveChangesAsync();

        await MissingReviewLifecycle.EnsureOpenPairAsync(db, player, "test", CancellationToken.None);
        await MissingReviewLifecycle.EnsureOpenPairAsync(db, player, "test", CancellationToken.None);

        var pending = db.ChangeTracker.Entries<LifecycleEvent>()
            .Where(x => x.Entity.PlayerId == player.Id && x.Entity.Status == "OPEN")
            .Select(x => x.Entity.EventType)
            .OrderBy(x => x)
            .ToArray();
        Assert.Equal(["MISSING_IN_ROSTER", "TEMPLE_MISSING_ACTION_REQUIRED"], pending);

        await db.SaveChangesAsync();
        Assert.Equal(2, await db.LifecycleEvents.CountAsync(x => x.PlayerId == player.Id && x.Status == "OPEN"));
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("consumed")]
    [InlineData("replaced")]
    [InlineData("edited-pair")]
    [InlineData("diverged")]
    [InlineData("recycled")]
    [InlineData("renamed")]
    [InlineData("restored")]
    [InlineData("duplicate")]
    [InlineData("different-id")]
    public async Task Changed_review_is_rejected_before_provider_or_local_mutations(string kind)
    {
        await using var db = CreateDbContext();
        var previous = new Player { Username = "Old", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var alternate = new Player { Username = "Other", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var current = new Player { Username = "Lindal", Status = PlayerStatus.MERGE_SUGGESTED };
        db.AddRange(previous, alternate, current);
        await db.SaveChangesAsync();
        var suggestion = CreateMergeEvent(current.Id, "MERGE_SUGGESTED", previous.Username, previous.Id);
        var required = CreateMergeEvent(current.Id, "MERGE_ACTION_REQUIRED", previous.Username, previous.Id);
        db.AddRange(suggestion, required);
        await db.SaveChangesAsync();
        string? version = await VersionAsync(db, current.Id);
        switch (kind)
        {
            case "legacy": version = null; break;
            case "consumed": required.Status = "DONE"; break;
            case "replaced":
                required.Status = "DONE";
                db.Add(CreateMergeEvent(current.Id, required.EventType, previous.Username, previous.Id));
                break;
            case "edited-pair":
                required.MetadataJson = suggestion.MetadataJson =
                    CreateMergeEvent(current.Id, required.EventType, alternate.Username, alternate.Id).MetadataJson;
                break;
            case "diverged":
                required.MetadataJson = CreateMergeEvent(current.Id, required.EventType, alternate.Username, alternate.Id).MetadataJson;
                break;
            case "recycled": previous.Username = "Renamed"; alternate.Username = "Old"; break;
            case "renamed": current.Username = "Changed"; break;
            case "restored": previous.Status = PlayerStatus.ACTIVE; break;
            case "duplicate": db.Add(CreateMergeEvent(current.Id, required.EventType, alternate.Username, alternate.Id)); break;
            case "different-id":
                required.MetadataJson = suggestion.MetadataJson =
                    CreateMergeEvent(current.Id, required.EventType, previous.Username, alternate.Id).MetadataJson;
                break;
        }
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient();
        var service = new MergeReviewService(db, wom);
        Assert.True((await service.ConfirmSuggestedAsync(current.Id, "test", "web", default, version)).Stale);
        Assert.True((await service.ReassignAsync(current.Id, alternate.Username, "test", "discord", default, version)).Stale);
        Assert.True((await service.AbortAsync(current.Id, "test", "discord", default, version)).Stale);
        Assert.True((await service.ManualReassignAsync(current.Id, alternate.Username, "test", "web", default, version)).Stale);
        Assert.Equal(0, wom.Calls);
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Equal(3, await db.Players.CountAsync());
        Assert.False(await db.LifecycleEvents.AnyAsync(x => x.EventType == "MERGE_ACTION_APPLIED"));
    }

    [Theory]
    [InlineData("current-as-previous")]
    [InlineData("previous-as-current")]
    [InlineData("previous-as-previous")]
    public async Task Manual_pair_must_not_consume_an_identity_owned_by_another_review(string collision)
    {
        await using var db = CreateDbContext();
        var old = new Player { Username = "Old", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var current = new Player { Username = "Now", Status = PlayerStatus.ACTIVE };
        var other = new Player { Username = "Lindal", Status = PlayerStatus.MERGE_SUGGESTED };
        db.AddRange(old, current, other);
        await db.SaveChangesAsync();
        var subject = collision == "previous-as-current" ? old : other;
        var target = collision == "current-as-previous" ? current : collision == "previous-as-current" ? other : old;
        subject.Status = PlayerStatus.MERGE_SUGGESTED;
        var metadata = JsonUtil.Serialize(new { NewPlayer = subject.Username, SuggestedPrevious = target.Username, PreviousPlayerId = target.Id });
        db.AddRange(new LifecycleEvent { PlayerId = subject.Id, EventType = "MERGE_ACTION_REQUIRED", MetadataJson = metadata },
            new LifecycleEvent { PlayerId = subject.Id, EventType = "MERGE_SUGGESTED", MetadataJson = metadata });
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient();
        var result = await new MergeReviewService(db, wom).ManualReassignAsync(current.Id, old.Username, "test", "web", default, await VersionAsync(db, current.Id));
        Assert.True(result.Stale);
        Assert.Equal(0, wom.Calls);
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Equal(2, await db.LifecycleEvents.CountAsync(x => x.Status == "OPEN"));
    }

    [Theory]
    [InlineData("web")]
    [InlineData("normalizer")]
    [InlineData("inline")]
    [InlineData("temple")]
    [InlineData("name-only")]
    public async Task Current_version_accepts_real_producer_shapes_and_preserves_exact_target(string producer)
    {
        await using var db = CreateDbContext();
        var old = new Player { Username = "Old Alias", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var current = new Player { Username = "Current", Status = PlayerStatus.MERGE_SUGGESTED };
        db.AddRange(old, current);
        await db.SaveChangesAsync();
        var metadata = producer switch
        {
            "web" => JsonUtil.Serialize(new { current.Username, Source = "web" }),
            "normalizer" => JsonUtil.Serialize(new { NewPlayer = current.Username, Source = "status-normalizer" }),
            "name-only" => JsonUtil.Serialize(new { NewPlayer = current.Username, SuggestedPrevious = "Old_Alias" }),
            _ => JsonUtil.Serialize(new
            {
                NewPlayer = current.Username, NewPlayerId = current.Id, SuggestedPrevious = old.Username,
                PreviousPlayerId = old.Id, Source = producer == "inline" ? "discord-promotion-rename-selector" : "temple-name-change-live-verification"
            })
        };
        var required = new LifecycleEvent { PlayerId = current.Id, EventType = "MERGE_ACTION_REQUIRED", MetadataJson = metadata };
        db.AddRange(required, new LifecycleEvent { PlayerId = current.Id, EventType = "MERGE_SUGGESTED", MetadataJson = metadata });
        await db.SaveChangesAsync();
        var version = await VersionAsync(db, current.Id);
        var wom = new FakeWiseOldManClient();
        var service = new MergeReviewService(db, wom);
        var result = producer is "web" or "normalizer"
            ? await service.ReassignAsync(current.Id, old.Username, "test", "web", default, version)
            : await service.ConfirmSuggestedAsync(current.Id, "test", "discord", default, version);
        Assert.True(result.Success, result.Message);
        Assert.Equal(old.Id, (await db.Players.SingleAsync()).Id);
        Assert.Equal("Current", old.Username);
        var applied = await db.LifecycleEvents.SingleAsync(x => x.EventType == "MERGE_ACTION_APPLIED");
        Assert.True(LifecycleMetadataMatcher.HasIntProperty(applied.MetadataJson, "RequiredEventId", required.Id));
        Assert.True(LifecycleMetadataMatcher.HasStringProperty(applied.MetadataJson, "ReviewVersion", version));
        var calls = wom.Calls;
        Assert.True(calls > 0);
        Assert.True((await service.ConfirmSuggestedAsync(current.Id, "test", "discord", default, version)).Stale);
        Assert.Equal(calls, wom.Calls);
    }

    [Fact]
    public async Task Identical_duplicate_companion_changes_version_but_refreshed_case_can_still_be_aborted()
    {
        await using var db = CreateDbContext();
        var old = new Player { Username = "Old", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var current = new Player { Username = "Lindal", Status = PlayerStatus.MERGE_SUGGESTED };
        db.AddRange(old, current);
        await db.SaveChangesAsync();
        db.AddRange(CreateMergeEvent(current.Id, "MERGE_SUGGESTED", old.Username, old.Id),
            CreateMergeEvent(current.Id, "MERGE_ACTION_REQUIRED", old.Username, old.Id));
        await db.SaveChangesAsync();
        var original = await VersionAsync(db, current.Id);
        db.Add(CreateMergeEvent(current.Id, "MERGE_ACTION_REQUIRED", old.Username, old.Id));
        await db.SaveChangesAsync();
        var service = new MergeReviewService(db, new FakeWiseOldManClient());
        Assert.True((await service.AbortAsync(current.Id, "test", "web", default, original)).Stale);
        var refreshed = await VersionAsync(db, current.Id);
        Assert.NotEqual(original, refreshed);
        Assert.True((await service.AbortAsync(current.Id, "test", "web", default, refreshed)).Success);
        Assert.All(await db.LifecycleEvents.Where(x => x.PlayerId == current.Id && x.EventType == "MERGE_ACTION_REQUIRED").ToListAsync(),
            x => Assert.Equal("DONE", x.Status));
    }

    [Fact]
    public async Task Reassignment_picker_cannot_follow_a_recycled_alternate_name()
    {
        await using var db = CreateDbContext();
        var old = new Player { Username = "Old", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var current = new Player { Username = "Lindal", Status = PlayerStatus.MERGE_SUGGESTED };
        var alternate = new Player { Username = "Choice", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        db.AddRange(old, current, alternate);
        await db.SaveChangesAsync();
        db.AddRange(CreateMergeEvent(current.Id, "MERGE_SUGGESTED", old.Username, old.Id),
            CreateMergeEvent(current.Id, "MERGE_ACTION_REQUIRED", old.Username, old.Id));
        await db.SaveChangesAsync();
        var version = await VersionAsync(db, current.Id);
        var selectedVersion = await VersionAsync(db, alternate.Id);
        alternate.Username = "Changed";
        db.Add(new Player { Username = "Choice", Status = PlayerStatus.MISSING_PENDING_REVIEW });
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient();
        var service = new MergeReviewService(db, wom);
        Assert.True((await service.ReassignAsync(current.Id, "Choice", "test", "discord", default, version, selectedVersion)).Stale);
        Assert.Equal(0, wom.Calls);
        Assert.False(db.ChangeTracker.HasChanges());
    }

    [Fact]
    public async Task Manual_authoring_requires_the_current_subject_even_without_a_merge_suggestion()
    {
        await using var db = CreateDbContext();
        var old = new Player { Username = "Previous", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var current = new Player { Username = "Displayed", Status = PlayerStatus.ACTIVE };
        db.AddRange(old, current);
        await db.SaveChangesAsync();
        var version = await VersionAsync(db, current.Id);
        current.Username = "Different";
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient();
        var service = new MergeReviewService(db, wom);
        Assert.True((await service.ManualReassignAsync(current.Id, old.Username, "test", "web", default, null)).Stale);
        Assert.True((await service.ManualReassignAsync(current.Id, old.Username, "test", "web", default, version)).Stale);
        Assert.Equal(0, wom.Calls);
        Assert.Equal(2, await db.Players.CountAsync());
    }

    [Theory]
    [InlineData("source")]
    [InlineData("selected")]
    [InlineData("history")]
    public async Task Merge_only_consumes_reviewed_decisions_even_when_an_event_arrives_while_loading_history(string scenario)
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new TrackerDbContext(options);
        var previous = new Player { Username = "Old", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var current = new Player { Username = "Lindal", Status = PlayerStatus.MERGE_SUGGESTED };
        db.AddRange(previous, current);
        await db.SaveChangesAsync();
        db.AddRange(
            CreateMergeEvent(current.Id, "MERGE_SUGGESTED", previous.Username, previous.Id),
            CreateMergeEvent(current.Id, "MERGE_ACTION_REQUIRED", previous.Username, previous.Id),
            new PlayerSnapshot { PlayerId = current.Id, TotalLevel = 1900 });
        await db.SaveChangesAsync();
        var version = await VersionAsync(db, current.Id);
        db.ChangeTracker.Clear();

        var owner = scenario == "selected" ? previous : current;
        var late = new LifecycleEvent
        {
            PlayerId = owner.Id,
            EventType = scenario == "history" ? "WOM_ONLY_ACTION_REQUIRED" : "TEMPLE_MISSING_ACTION_REQUIRED",
            MetadataJson = JsonUtil.Serialize(new { Username = scenario == "history" ? "Unrelated" : owner.Username })
        };
        // A lifecycle insert does not require the player's row lock. Inject it
        // after WOM cleanup, as the merge loads the records to transfer.
        db.ChangeTracker.Tracked += (_, e) =>
        {
            if (e.Entry.Entity is not PlayerSnapshot) return;
            using var concurrent = new TrackerDbContext(options);
            concurrent.Add(late);
            concurrent.SaveChanges();
        };
        var wom = new FakeWiseOldManClient();
        var result = await new MergeReviewService(db, wom)
            .ConfirmSuggestedAsync(current.Id, "tester", "web", default, version);
        Assert.True(late.Id > 0);
        Assert.True(wom.Calls > 0);
        Assert.False(db.ChangeTracker.HasChanges());

        await using var check = new TrackerDbContext(options);
        var persisted = await check.LifecycleEvents.SingleAsync(x => x.Id == late.Id);
        Assert.Equal(late.MetadataJson, persisted.MetadataJson);
        Assert.Equal("OPEN", persisted.Status);
        if (scenario == "history")
        {
            Assert.True(result.Success, result.Message);
            Assert.Equal(previous.Id, persisted.PlayerId);
            Assert.Equal(previous.Id, (await check.PlayerSnapshots.SingleAsync()).PlayerId);
            Assert.Equal(previous.Id, (await check.Players.SingleAsync()).Id);
            return;
        }

        Assert.True(result.Stale);
        Assert.Equal(ReviewCases.ChangedDuringRequest, result.Message);
        Assert.Equal(owner.Id, persisted.PlayerId);
        Assert.Equal(current.Id, (await check.PlayerSnapshots.SingleAsync()).PlayerId);
        Assert.Equal("Old", (await check.Players.SingleAsync(x => x.Id == previous.Id)).Username);
        Assert.Equal(PlayerStatus.MERGE_SUGGESTED, (await check.Players.SingleAsync(x => x.Id == current.Id)).Status);
        Assert.Equal(3, await check.LifecycleEvents.CountAsync(x => x.Status == "OPEN"));
        Assert.False(await check.LifecycleEvents.AnyAsync(x => x.EventType == "MERGE_ACTION_APPLIED"));
    }

    private static async Task<string> VersionAsync(TrackerDbContext db, int id) =>
        (await ReviewCases.ReadAsync(db, CancellationToken.None)).Get(id)!.Version;

    private static LifecycleEvent CreateMergeEvent(int playerId, string eventType, string suggestedPrevious, int? suggestedPreviousPlayerId = null) => new()
    {
        PlayerId = playerId,
        EventType = eventType,
        MetadataJson = JsonUtil.Serialize(new { NewPlayer = "Lindal", SuggestedPrevious = suggestedPrevious, SuggestedPreviousPlayerId = suggestedPreviousPlayerId }),
        Status = "OPEN",
        CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
    };

    private static TrackerDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        return new TrackerDbContext(options);
    }

    private sealed class FakeWiseOldManClient : IWiseOldManClient
    {
        public int Calls { get; private set; }

        public Task<string?> GetMemberRoleAsync(string username, CancellationToken ct) =>
            throw new InvalidDataException("Merge decisions must not use a passive WOM lookup.");

        public Task<string?> GetMemberRoleFreshAsync(string username, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult<string?>(null);
        }

        public Task<IReadOnlyDictionary<string, string>> GetMemberRolesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

        public Task<bool> IsImpAccountAsync(string username, CancellationToken ct) =>
            Task.FromResult(false);

        public Task<WomRoleUpdateResult> UpdateMemberRoleAsync(
            string username,
            string role,
            CancellationToken ct,
            bool invalidateCache = true) =>
            Task.FromResult(new WomRoleUpdateResult(true, 200, "ok", role, null, username));

        public Task<(bool Success, string Details)> RemoveMemberAsync(string username, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult((true, "ok"));
        }

        public Task InvalidateCacheAsync(CancellationToken ct)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }
}
