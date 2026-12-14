using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SwedesClanTracker.Api.Contracts;
using SwedesClanTracker.Api.Controllers;
using SwedesClanTracker.Api.Services;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Api.Tests;

public sealed class ReadOnlyConsoleQueryServiceTests
{
    [Fact]
    public async Task Roster_supports_search_filter_sort_and_fifty_row_paging()
    {
        await using var db = CreateDatabase();
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < 56; index++)
        {
            db.Players.Add(new Player
            {
                Username = index == 55 ? "Åskväder" : $"Member{index:00}",
                CurrentRank = index % 2 == 0 ? "Captain" : "Recruit",
                EligibleRank = "General",
                Status = index == 55 ? PlayerStatus.MISSING_PENDING_REVIEW : PlayerStatus.ACTIVE,
                LastSeen = now,
                LastSynced = now
            });
        }
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var firstPage = await service.GetRosterAsync(null, null, null, null, "username", 1, 50, CancellationToken.None);
        var filtered = await service.GetRosterAsync("Åsk", "MISSING_PENDING_REVIEW", null, null, "username", 1, 50, CancellationToken.None);

        Assert.Equal(56, firstPage.TotalCount);
        Assert.Equal(50, firstPage.Items.Count);
        Assert.Equal(2, firstPage.TotalPages);
        Assert.Single(filtered.Items);
        Assert.Equal("Åskväder", filtered.Items[0].Username);
    }

    [Fact]
    public async Task Profile_defaults_to_ninety_days_and_exposes_supported_snapshot_ranges()
    {
        await using var db = CreateDatabase();
        var now = DateTimeOffset.UtcNow;
        var player = new Player { Username = "Thorgrim", LastSeen = now, LastSynced = now, Status = PlayerStatus.ACTIVE };
        db.Players.Add(player);
        await db.SaveChangesAsync();
        db.PlayerSnapshots.AddRange(
            Snapshot(player.Id, now.AddDays(-100), 2000),
            Snapshot(player.Id, now.AddDays(-40), 2050),
            Snapshot(player.Id, now.AddDays(-10), 2100));
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var ninety = await service.GetProfileAsync(player.Id, null, CancellationToken.None);
        var thirty = await service.GetProfileAsync(player.Id, "30d", CancellationToken.None);
        var all = await service.GetProfileAsync(player.Id, "all", CancellationToken.None);

        Assert.NotNull(ninety);
        Assert.Equal("90d", ninety!.TrendRange);
        Assert.Equal(2, ninety.Trend.Count);
        Assert.Single(thirty!.Trend);
        Assert.Equal(3, all!.Trend.Count);
        Assert.Equal(2100, ninety.LatestSnapshot!.TotalLevel);
    }

    [Fact]
    public async Task Review_projection_is_typed_factual_and_non_interactive()
    {
        await using var db = CreateDatabase();
        var now = DateTimeOffset.UtcNow;
        var player = new Player { Username = "Velkora", CurrentRank = "Captain", EligibleRank = "Captain", LastSeen = now, LastSynced = now, Status = PlayerStatus.MISSING_PENDING_REVIEW };
        db.Players.Add(player);
        await db.SaveChangesAsync();
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = player.Id,
            EventType = "TEMPLE_MISSING_ACTION_REQUIRED",
            MetadataJson = JsonUtil.Serialize(new { player.Username, InTemple = false, InWom = true, ObservedAt = now, Source = "Discord" }),
            Status = "OPEN",
            CreatedAt = now
        });
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var queue = await service.GetReviewQueueAsync("temple-missing", null, null, 1, 50, CancellationToken.None);
        var detail = await service.GetReviewDetailAsync(queue.Items.Single().CaseId, CancellationToken.None);

        Assert.Single(queue.Items);
        Assert.Equal("temple-missing", queue.Items[0].Family);
        Assert.NotNull(detail);
        Assert.Contains(detail!.Case.Actions, action => action.Label == "Add back to Temple and ensure WOM membership");
        Assert.All(detail.Case.Actions, action => Assert.False(action.Interactive));
        Assert.Null(detail.Case.CaseVersion);
        Assert.False(detail.CanExecute);
        Assert.Contains(detail.Case.Evidence, evidence => evidence.Label == "Temple membership" && evidence.Value == "False");
    }

    [Theory]
    [InlineData("MERGE_ACTION_REQUIRED", """{"SuggestedPrevious":"old_name","CandidatePreviousPlayers":["Other"]}""")]
    [InlineData("MERGE_ACTION_REQUIRED", """{"SuggestedPreviousPlayerId":1}""")]
    [InlineData("MERGE_ACTION_REQUIRED", "{}")]
    [InlineData("MERGE_SUGGESTED", """{"PreviousPlayer":"Old Name"}""")]
    public async Task Rename_reservations_pause_both_promotions_but_not_an_unrelated_candidate(string eventType, string metadata)
    {
        await using var db = CreateDatabase();
        var now = DateTimeOffset.UtcNow;
        foreach (var (id, name) in new[] { (1, "Old Name"), (2, "New Name"), (3, "Other") })
            db.PromotionCandidates.Add(new PromotionCandidate
            {
                Id = id, Player = new Player { Id = id, Username = name, LastSeen = now, Status = PlayerStatus.ACTIVE },
                OldRank = "Brassican", NewRank = "Commander", CreatedAt = now, Status = PromotionStatus.PENDING
            });
        var merge = new LifecycleEvent
        {
            Id = 20, PlayerId = 2, EventType = eventType, Status = "OPEN", CreatedAt = now, MetadataJson = metadata
        };
        db.LifecycleEvents.Add(merge);
        if (metadata == "{}")
        {
            // Only the card for this requirement reserves a previous identity.
            db.LifecycleEvents.AddRange(
                new LifecycleEvent { Id = 21, PlayerId = 2, EventType = "MERGE_DISCORD_POSTED", CreatedAt = now,
                    MetadataJson = """{"RequiredEventId":20,"PreviousPlayer":"Old Name"}""" },
                new LifecycleEvent { Id = 22, PlayerId = 2, EventType = "MERGE_DISCORD_POSTED", CreatedAt = now.AddSeconds(1),
                    MetadataJson = """{"RequiredEventId":19,"PreviousPlayer":"Other"}""" });
        }
        await db.SaveChangesAsync();

        var console = new ReadOnlyConsoleController(CreateService(db));
        var queue = await console.GetReviews("promotion", null, null);
        Assert.Equal(3, queue.TotalCount);
        Assert.Equal(1, Assert.Single(queue.Lanes).Count);
        async Task<ConsoleReviewDetailResponse> Detail(string caseId) =>
            Assert.IsType<ConsoleReviewDetailResponse>(Assert.IsType<OkObjectResult>(
                (await console.GetReviewDetail(caseId, default)).Result).Value);

        var unrelated = await Detail(Assert.Single(queue.Items, x => x.State == "open").CaseId);
        Assert.Equal("Other", unrelated.Case.Subject);
        Assert.Equal("open", unrelated.Case.State);
        Assert.Contains(unrelated.Case.Actions, x => x.ActionId == "approve");
        Assert.Empty(unrelated.Case.RelatedCases);
        Assert.Empty(unrelated.SuppressedSignals);
        var controlling = eventType == "MERGE_ACTION_REQUIRED" ? await Detail("rename-merge:20") : null;
        if (controlling != null)
        {
            Assert.Equal("open", controlling.Case.State);
            Assert.Equal(2, controlling.Case.SupersededCases.Count);
            Assert.Equal(2, controlling.SuppressedSignals.Count);
        }
        var overview = await console.GetOverview(default);
        Assert.Equal(1, overview.RosterAttention.Single(x => x.Kind == "promotion").Count);
        Assert.Equal(1, overview.OpenWork.Single(x => x.Lane == "promotion").Count);
        var roster = await console.GetRoster(null, null, null, "promotion", null);
        Assert.Equal("Other", Assert.Single(roster.Items).Username);

        var app = new AppController(db, new ConfigurationBuilder().Build());
        var legacy = Assert.IsAssignableFrom<IEnumerable<AdminQueueCaseListItemDto>>(
            Assert.IsType<OkObjectResult>(await app.GetAdminQueue(default)).Value);
        Assert.Equal("Other", Assert.Single(legacy, x => x.RecommendedAction == "Approve promotion").Player);
        foreach (var id in new[] { 1, 2 })
        {
            var item = Assert.Single(queue.Items, x => x.PlayerId == id);
            Assert.Equal("superseded", item.State);
            Assert.Contains("paused", item.Summary, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(item.Actions);
            var paused = await Detail(item.CaseId);
            Assert.Empty(paused.SuppressedSignals);
            Assert.Empty(paused.Case.SupersededCases);
            if (controlling != null)
            {
                var parent = Assert.Single(paused.Case.RelatedCases);
                Assert.Equal("controlling", parent.Relationship);
                Assert.Equal(controlling.Case.CaseId, parent.CaseId);
                Assert.Equal(parent, Assert.Single(item.RelatedCases));
                var child = Assert.Single(controlling.Case.SupersededCases, x => x.CaseId == item.CaseId);
                Assert.Equal("superseded", child.Relationship);
                Assert.Contains($"Promotion for {item.Subject} is paused by this rename review.", controlling.SuppressedSignals);
            }
            else
                Assert.Empty(paused.Case.RelatedCases);
            var profile = await CreateService(db).GetProfileAsync(id, null, default);
            Assert.DoesNotContain(profile!.OpenCases, x => x.Family == "promotion");
            var detail = Assert.IsType<AdminQueueCaseDetailDto>(
                Assert.IsType<OkObjectResult>(await app.GetAdminQueueCase(item.CaseId, default)).Value);
            Assert.Contains("rename", detail.RecommendedAction, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(detail.Alternatives);
        }
        Assert.False(db.ChangeTracker.HasChanges());

        merge.Status = "DONE";
        await db.SaveChangesAsync();
        Assert.Equal(3, (await console.GetReviews("promotion", "open", null)).TotalCount);
        Assert.All(await db.PromotionCandidates.AsNoTracking().ToListAsync(), x => Assert.Equal(PromotionStatus.PENDING, x.Status));
    }

    [Theory]
    [InlineData("MERGE_ACTION_REQUIRED", "rename-merge")]
    [InlineData("TEMPLE_NAME_CHANGE_REQUIRED", "temple-name-change")]
    public async Task Review_projection_derives_rename_precedence_and_suppression(string eventType, string family)
    {
        await using var db = CreateDatabase();
        var now = DateTimeOffset.UtcNow;
        var player = new Player { Username = "Stonehall", LastSeen = now, LastSynced = now, Status = PlayerStatus.MERGE_SUGGESTED };
        db.Players.Add(player);
        await db.SaveChangesAsync();
        db.LifecycleEvents.AddRange(
            new LifecycleEvent { PlayerId = player.Id, EventType = eventType, MetadataJson = JsonUtil.Serialize(new { player.Username, SuggestedPrevious = "Ironhold" }), Status = "OPEN", CreatedAt = now },
            new LifecycleEvent { PlayerId = player.Id, EventType = "TEMPLE_MISSING_ACTION_REQUIRED", MetadataJson = JsonUtil.Serialize(new { player.Username, InTemple = false }), Status = "OPEN", CreatedAt = now.AddMinutes(-2) });
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var queue = await service.GetReviewQueueAsync(null, null, null, 1, 50, CancellationToken.None);
        var merge = Assert.Single(queue.Items, x => x.Family == family);
        var temple = Assert.Single(queue.Items, x => x.Family == "temple-missing");

        Assert.Equal("open", merge.State);
        Assert.Equal("superseded", temple.State);
        Assert.Contains(merge.SupersededCases, related => related.CaseId == temple.CaseId && related.Relationship == "superseded");
        Assert.Contains(temple.RelatedCases, related => related.CaseId == merge.CaseId && related.Relationship == "controlling");
        Assert.Empty((await service.GetReviewDetailAsync(temple.CaseId, default))!.SuppressedSignals);
    }

    [Fact]
    public async Task Name_only_merge_supersedes_only_the_matching_untracked_wom_subject()
    {
        await using var db = CreateDatabase();
        var now = DateTimeOffset.UtcNow;
        var current = new Player { Username = "Stonehall", LastSeen = now, LastSynced = now, Status = PlayerStatus.MERGE_SUGGESTED };
        db.Players.Add(current);
        await db.SaveChangesAsync();
        db.LifecycleEvents.AddRange(
            new LifecycleEvent
            {
                PlayerId = current.Id,
                EventType = "MERGE_ACTION_REQUIRED",
                MetadataJson = JsonUtil.Serialize(new { current.Username, SuggestedPrevious = "Iron_Hold" }),
                Status = "OPEN",
                CreatedAt = now
            },
            new LifecycleEvent
            {
                PlayerId = current.Id,
                EventType = "WOM_ONLY_ACTION_REQUIRED",
                MetadataJson = JsonUtil.Serialize(new { Username = "iron hold", ActualWomRole = "Member" }),
                Status = "OPEN",
                CreatedAt = now.AddMinutes(-1)
            },
            new LifecycleEvent
            {
                PlayerId = current.Id,
                EventType = "WOM_ONLY_ACTION_REQUIRED",
                MetadataJson = JsonUtil.Serialize(new { Username = "Unrelated", ActualWomRole = "Member" }),
                Status = "OPEN",
                CreatedAt = now.AddMinutes(-2)
            });
        await db.SaveChangesAsync();

        var console = new ReadOnlyConsoleController(CreateService(db));
        var queue = await console.GetReviews(null, null, null);

        Assert.Equal(3, queue.TotalCount);
        var merge = Assert.Single(queue.Items, x => x.Family == "rename-merge");
        var womOnly = Assert.Single(queue.Items, x => x.Subject == "iron hold");
        var unrelated = Assert.Single(queue.Items, x => x.Subject == "Unrelated");
        Assert.Null(womOnly.PlayerId);
        Assert.Null(unrelated.PlayerId);
        Assert.Equal("open", merge.State);
        Assert.Equal("superseded", womOnly.State);
        Assert.Empty(womOnly.Actions);
        Assert.Contains(womOnly.Warnings, warning => warning.Contains("WOM-only", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("open", unrelated.State);
        Assert.Equal(womOnly.CaseId, Assert.Single(merge.SupersededCases).CaseId);
        Assert.Equal(1, Assert.Single(queue.Lanes, x => x.Family == "wom-only").Count);

        var open = await console.GetReviews("wom-only", "open", null);
        Assert.Equal(1, open.TotalCount);
        Assert.Equal(unrelated.CaseId, Assert.Single(open.Items).CaseId);
        var result = await console.GetReviewDetail(unrelated.CaseId, CancellationToken.None);
        var detail = Assert.IsType<ConsoleReviewDetailResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal("open", detail.Case.State);
        Assert.Empty(detail.SuppressedSignals);
        Assert.Equal(new[] { "add-temple", "ignore" }, detail.Case.Actions.Select(x => x.ActionId));
        Assert.False(detail.CanExecute);
        Assert.Equal(3, await db.LifecycleEvents.CountAsync(x => x.Status == "OPEN"));
    }

    [Fact]
    public async Task Blank_normalized_suggestion_needs_a_posted_name_to_supersede_a_wom_subject()
    {
        await using var db = CreateDatabase();
        var now = DateTimeOffset.UtcNow;
        var current = new Player { Username = "Stonehall", Status = PlayerStatus.MERGE_SUGGESTED, LastSeen = now };
        db.Players.Add(current);
        await db.SaveChangesAsync();
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = current.Id,
            EventType = "MERGE_ACTION_REQUIRED",
            MetadataJson = JsonUtil.Serialize(new { current.Username, SuggestedPrevious = "__" }),
            Status = "OPEN",
            CreatedAt = now
        });
        foreach (var username in new[] { "_", "Iron Hold" })
        {
            db.LifecycleEvents.Add(new LifecycleEvent
            {
                PlayerId = current.Id,
                EventType = "WOM_ONLY_ACTION_REQUIRED",
                MetadataJson = JsonUtil.Serialize(new { Username = username, ActualWomRole = "Member" }),
                Status = "OPEN",
                CreatedAt = now
            });
        }
        await db.SaveChangesAsync();

        var console = new ReadOnlyConsoleController(CreateService(db));
        var before = await console.GetReviews("wom-only", null, null);
        Assert.Equal(2, before.TotalCount);
        Assert.All(before.Items, item => Assert.Equal("open", item.State));

        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = current.Id,
            EventType = "MERGE_DISCORD_POSTED",
            MetadataJson = JsonUtil.Serialize(new { current.Username, SuggestedPrevious = "iron_hold" }),
            Status = "DONE",
            CreatedAt = now.AddSeconds(1)
        });
        await db.SaveChangesAsync();

        var after = await console.GetReviews("wom-only", null, null);
        Assert.Equal("open", Assert.Single(after.Items, x => x.Subject == "_").State);
        Assert.Equal("superseded", Assert.Single(after.Items, x => x.Subject == "Iron Hold").State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Review_projection_suppresses_previous_identity_actions_but_retains_evidence(bool includeName)
    {
        await using var db = CreateDatabase();
        var now = DateTimeOffset.UtcNow;
        var previous = new Player
        {
            Username = "Ironhold",
            CurrentRank = "Captain",
            EligibleRank = "Captain",
            LastSeen = now.AddHours(-1),
            Status = PlayerStatus.MISSING_PENDING_REVIEW
        };
        var current = new Player
        {
            Username = "Stonehall",
            CurrentRank = "Captain",
            EligibleRank = "Captain",
            LastSeen = now,
            Status = PlayerStatus.MERGE_SUGGESTED
        };
        db.Players.AddRange(previous, current);
        await db.SaveChangesAsync();
        db.LifecycleEvents.AddRange(
            new LifecycleEvent
            {
                PlayerId = current.Id,
                EventType = "MERGE_ACTION_REQUIRED",
                MetadataJson = JsonUtil.Serialize(new
                {
                    current.Username,
                    SuggestedPrevious = includeName ? previous.Username : "",
                    SuggestedPreviousPlayerId = previous.Id
                }),
                Status = "OPEN",
                CreatedAt = now
            },
            new LifecycleEvent
            {
                PlayerId = previous.Id,
                EventType = "TEMPLE_MISSING_ACTION_REQUIRED",
                MetadataJson = JsonUtil.Serialize(new { previous.Username, InTemple = false }),
                Status = "OPEN",
                CreatedAt = now.AddMinutes(-1)
            });
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var queue = await service.GetReviewQueueAsync(null, null, null, 1, 50, CancellationToken.None);
        var suppressed = Assert.Single(queue.Items, x => x.Subject == previous.Username);

        Assert.Equal("superseded", suppressed.State);
        Assert.Empty(suppressed.Actions);
        Assert.Contains(suppressed.Warnings, warning => warning.Contains("suppressed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Review_projection_uses_posted_merge_fallback_for_previous_identity_precedence()
    {
        await using var db = CreateDatabase();
        var now = DateTimeOffset.UtcNow;
        var previous = new Player
        {
            Username = "Ironhold",
            Status = PlayerStatus.MISSING_PENDING_REVIEW,
            LastSeen = now.AddHours(-1)
        };
        var current = new Player
        {
            Username = "Stonehall",
            Status = PlayerStatus.MERGE_SUGGESTED,
            LastSeen = now
        };
        var unrelated = new Player
        {
            Username = "Unrelated",
            Status = PlayerStatus.MISSING_PENDING_REVIEW,
            LastSeen = now.AddHours(-2)
        };
        db.Players.AddRange(previous, current, unrelated);
        await db.SaveChangesAsync();
        db.LifecycleEvents.AddRange(
            new LifecycleEvent
            {
                PlayerId = current.Id,
                EventType = "MERGE_ACTION_REQUIRED",
                MetadataJson = JsonUtil.Serialize(new { NewPlayer = current.Username }),
                Status = "OPEN",
                CreatedAt = now
            },
            new LifecycleEvent
            {
                PlayerId = current.Id,
                EventType = "MERGE_DISCORD_POSTED",
                MetadataJson = JsonUtil.Serialize(new
                {
                    NewPlayer = current.Username,
                    SuggestedPrevious = previous.Username,
                    SuggestedPreviousPlayerId = previous.Id
                }),
                Status = "DONE",
                CreatedAt = now.AddSeconds(-1)
            },
            new LifecycleEvent
            {
                PlayerId = previous.Id,
                EventType = "TEMPLE_MISSING_ACTION_REQUIRED",
                MetadataJson = JsonUtil.Serialize(new { previous.Username, InTemple = false }),
                Status = "OPEN",
                CreatedAt = now.AddMinutes(-1)
            },
            new LifecycleEvent
            {
                PlayerId = unrelated.Id,
                EventType = "TEMPLE_MISSING_ACTION_REQUIRED",
                MetadataJson = JsonUtil.Serialize(new { unrelated.Username, InTemple = false }),
                Status = "OPEN",
                CreatedAt = now.AddMinutes(-2)
            });
        await db.SaveChangesAsync();

        var queue = await CreateService(db).GetReviewQueueAsync(null, null, null, 1, 50, CancellationToken.None);

        var suppressed = Assert.Single(queue.Items, x => x.Subject == previous.Username);
        Assert.Equal("superseded", suppressed.State);
        Assert.Empty(suppressed.Actions);
        var unrelatedCase = Assert.Single(queue.Items, x => x.Subject == unrelated.Username);
        Assert.Equal("open", unrelatedCase.State);
        Assert.NotEmpty(unrelatedCase.Actions);
    }

    [Fact]
    public async Task Overview_health_readiness_and_work_lanes_are_factual()
    {
        await using var db = CreateDatabase();
        var now = DateTimeOffset.UtcNow;
        var player = new Player { Username = "Thorgrim", LastSeen = now, LastSynced = now, Status = PlayerStatus.ACTIVE };
        db.Players.Add(player);
        await db.SaveChangesAsync();
        db.PromotionCandidates.Add(new PromotionCandidate { PlayerId = player.Id, Player = player, OldRank = "Captain", NewRank = "General", Reason = "Snapshot fact", Status = PromotionStatus.PENDING, CreatedAt = now });
        await db.SaveChangesAsync();
        var service = CreateService(db, new Dictionary<string, string?>
        {
            ["TempleOsrs:ApiKey"] = "configured-only-in-test",
            ["TempleOsrs:GroupId"] = "449",
            ["WiseOldMan:VerificationCode"] = "configured-only-in-test",
            ["WiseOldMan:GroupId"] = "7173"
        });

        var overview = await service.GetOverviewAsync(CancellationToken.None);

        Assert.Equal("configured", overview.Health.Readiness.State);
        Assert.Contains(overview.OpenWork, lane => lane.Lane == "promotion" && lane.Count == 1);
        Assert.DoesNotContain(overview.RecentChanges, change => change.Detail.Contains("secret", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Activity_projection_exposes_discord_actor_and_action_outcome()
    {
        await using var db = CreateDatabase();
        var now = DateTimeOffset.UtcNow;
        var player = new Player
        {
            Username = "Stonehall",
            CurrentRank = "Captain",
            EligibleRank = "General",
            Status = PlayerStatus.ACTIVE,
            LastSeen = now
        };
        db.Players.Add(player);
        await db.SaveChangesAsync();

        var candidate = new PromotionCandidate
        {
            PlayerId = player.Id,
            Player = player,
            OldRank = "Captain",
            NewRank = "General",
            Reason = "test",
            Status = PromotionStatus.PENDING,
            CreatedAt = now
        };
        db.PromotionCandidates.Add(candidate);
        await db.SaveChangesAsync();
        db.LifecycleEvents.AddRange(
            new LifecycleEvent
            {
                PlayerId = player.Id,
                EventType = "MERGE_ACTION_APPLIED",
                MetadataJson = JsonUtil.Serialize(new
                {
                    PreviousPlayer = "Ironhold",
                    NewPlayer = "Stonehall",
                    CanonicalPlayer = "Stonehall",
                    Action = "merge",
                    HandledBy = "OfficerOne",
                    Source = "discord"
                }),
                Status = "DONE",
                CreatedAt = now
            },
            new LifecycleEvent
            {
                PlayerId = player.Id,
                EventType = "PROMOTION_DISCORD_ACTION_APPLIED",
                MetadataJson = JsonUtil.Serialize(new
                {
                    CandidateId = candidate.Id,
                    Action = "approve",
                    HandledBy = "OfficerTwo",
                    Source = "discord"
                }),
                Status = "OPEN",
                CreatedAt = now.AddMinutes(1)
            });
        await db.SaveChangesAsync();

        var activity = await CreateService(db).GetActivityAsync(null, null, null, null, null, null, null, 20, CancellationToken.None);
        var rename = Assert.Single(activity.Items, x => x.EventType == "MERGE_ACTION_APPLIED");
        var promotion = Assert.Single(activity.Items, x => x.EventType == "PROMOTION_DISCORD_ACTION_APPLIED");

        Assert.Equal("OfficerOne", rename.Actor);
        Assert.Contains(rename.Evidence, x => x.Label == "Previous name" && x.Value == "Ironhold");
        Assert.Contains(rename.Evidence, x => x.Label == "New name" && x.Value == "Stonehall");
        Assert.Contains(rename.Evidence, x => x.Label == "Handled by" && x.Value == "OfficerOne");
        Assert.Equal("OfficerTwo", promotion.Actor);
        Assert.Contains("rank unknown", promotion.Label);
        Assert.DoesNotContain(promotion.Evidence, x => x.Label == "Accepted rank");
        Assert.Contains(promotion.Evidence, x => x.Label == "Handled by" && x.Value == "OfficerTwo");
        Assert.Contains(activity.Items, x => x.EventType == "MERGE_ACTION_APPLIED" && x.Evidence.Any(e => e.Label == "Observation" && e.Value!.Contains("Ironhold -> Stonehall", StringComparison.Ordinal)));
    }

    private static PlayerSnapshot Snapshot(int playerId, DateTimeOffset timestamp, int totalLevel) => new()
    {
        PlayerId = playerId,
        Timestamp = timestamp,
        TotalLevel = totalLevel,
        Ehb = 500,
        Ehp = 600,
        Collections = 100,
        PetCount = 2
    };

    private static TrackerDbContext CreateDatabase()
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new TrackerDbContext(options);
    }

    private static ReadOnlyConsoleQueryService CreateService(TrackerDbContext db, IReadOnlyDictionary<string, string?>? values = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values ?? new Dictionary<string, string?>()).Build();
        return new ReadOnlyConsoleQueryService(db, configuration);
    }
}

public sealed class AuthSessionControllerTests
{
    [Fact]
    public void Unauthenticated_session_returns_401()
    {
        var controller = new AuthSessionController
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity()) } }
        };

        var result = controller.GetSession();

        Assert.IsType<UnauthorizedResult>(result.Result);
    }

    [Fact]
    public void Authenticated_session_returns_username_roles_and_admin_capability()
    {
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "admin"), new Claim(ClaimTypes.Role, "Admin")],
            "Cookies");
        var controller = new AuthSessionController
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } }
        };

        var result = controller.GetSession();
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var session = Assert.IsType<AuthSessionResponse>(ok.Value);
        Assert.Equal("admin", session.Username);
        Assert.Contains("Admin", session.Roles);
        Assert.True(session.IsAdmin);
    }
}

public sealed class ReadOnlyApiBoundaryTests
{
    [Fact]
    public void Read_only_console_controller_exposes_only_get_endpoints()
    {
        var methods = typeof(ReadOnlyConsoleController).GetMethods().Where(method => method.DeclaringType == typeof(ReadOnlyConsoleController));
        Assert.NotEmpty(methods);
        Assert.All(methods, method => Assert.NotNull(method.GetCustomAttributes(typeof(HttpGetAttribute), inherit: true).SingleOrDefault()));
        Assert.DoesNotContain(methods, method => method.GetCustomAttributes(true).Any(attribute => attribute is HttpPostAttribute or HttpPutAttribute or HttpDeleteAttribute or HttpPatchAttribute));
    }

    [Fact]
    public void Legacy_app_controller_keeps_its_existing_route_shape()
    {
        var route = typeof(AppController).GetCustomAttributes(typeof(RouteAttribute), true).Single();
        Assert.Equal("api/app", ((RouteAttribute)route).Template);
        Assert.Contains(typeof(AppController).GetMethods(), method => method.GetCustomAttributes(typeof(HttpGetAttribute), true).Any(attribute => ((HttpGetAttribute)attribute).Template == "home"));
    }
}
