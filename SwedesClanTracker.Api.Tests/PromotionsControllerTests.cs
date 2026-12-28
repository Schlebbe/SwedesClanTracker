using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Api.Controllers;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Api.Tests;

public sealed class PromotionsControllerTests
{
    [Fact]
    public async Task Get_returns_persisted_candidate_classification_without_live_role_enrichment()
    {
        await using var db = CreateDbContext();
        var player = new Player
        {
            Username = "Gynofobi",
            CurrentRank = "Brassican",
            EligibleRank = "Commander",
            Status = PlayerStatus.ACTIVE,
            LastSeen = DateTimeOffset.UtcNow
        };
        db.Players.Add(player);
        await db.SaveChangesAsync();
        db.PromotionCandidates.Add(new PromotionCandidate
        {
            PlayerId = player.Id,
            OldRank = "Brassican",
            NewRank = "Commander",
            Reason = "Commander via: Total level >= 2200",
            CandidateType = PromotionCandidateType.wom_already_at_new_rank,
            WomRoleAtEvaluation = "Commander",
            Status = PromotionStatus.PENDING,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var controller = new PromotionsController(db, new ThrowingPromotionApprovalService());
        var response = Assert.IsType<OkObjectResult>(await controller.Get(CancellationToken.None));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(
            response.Value,
            new JsonSerializerOptions
            {
                Converters = { new JsonStringEnumConverter() }
            }));
        var row = Assert.Single(json.RootElement.EnumerateArray());

        Assert.Equal("wom_already_at_new_rank", row.GetProperty("CandidateType").GetString());
        Assert.Equal("Commander", row.GetProperty("WomRoleAtEvaluation").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bulk_approves_only_the_current_target_in_either_order(bool higherFirst)
    {
        await using var db = CreateDbContext();
        var (controller, player, lower, higher, wom) = await SeedCompetingPromotionsAsync(db, higherFirst);

        var response = Assert.IsType<OkObjectResult>(await controller.ApproveAll(CancellationToken.None));

        var json = JsonSerializer.SerializeToElement(response.Value);
        Assert.Equal(1, json.GetProperty("approved").GetInt32());
        var updates = json.GetProperty("womUpdates").EnumerateArray().ToArray();
        Assert.Equal(2, updates.Length);
        Assert.False(updates.Single(x => x.GetProperty("Id").GetInt32() == lower.Id).GetProperty("Success").GetBoolean());
        Assert.True(updates.Single(x => x.GetProperty("Id").GetInt32() == higher.Id).GetProperty("Success").GetBoolean());
        Assert.Equal(["Captain"], wom.Updates);
        await AssertOnlyHigherApprovedAsync(db, player.Id, lower.Id, higher.Id);
    }

    [Theory]
    [InlineData(12, 8, true)]
    [InlineData(12, 12, true)]
    [InlineData(8, 12, true)]
    [InlineData(12, null, true)]
    [InlineData(8, null, false)]
    [InlineData(8, 9, false)]
    [InlineData(15, 12, false)] // The current target would be General, not Captain.
    public async Task Approval_uses_the_effective_pet_count_after_a_manual_edit(int stored, int? manual, bool qualifies)
    {
        await using var db = CreateDbContext();
        var (promotions, player, _, captain, wom) = await SeedCompetingPromotionsAsync(db, higherFirst: true);
        player.StoredPetCount = stored;
        player.ManualPetOverride = 13;
        var accepted = player.Snapshots.Single();
        accepted.Ehb = 0; // Only pets can qualify this player for Captain.
        accepted.PetCount = 13;
        await db.SaveChangesAsync();

        var tracker = new TrackerController(db, new TrackerSyncService(db, new RunSyncContractTests.Rosters(), wom));
        Assert.IsType<OkResult>(await tracker.SetManualPets(player.Id, new SetManualPetRequest(manual), default));
        db.ChangeTracker.Clear();
        var result = Assert.IsAssignableFrom<ObjectResult>(await promotions.Approve(captain.Id, default));

        Assert.Equal(qualifies ? 200 : 409, result.StatusCode);
        Assert.Equal(qualifies ? 1 : 0, wom.Reads);
        if (qualifies) Assert.Equal("Captain", Assert.Single(wom.Updates));
        else Assert.Empty(wom.Updates);
        db.ChangeTracker.Clear();
        var current = await db.Players.SingleAsync();
        Assert.Equal(qualifies ? "Captain" : "Brassican", current.CurrentRank);
        Assert.Equal(stored, current.StoredPetCount);
        Assert.Equal(manual, current.ManualPetOverride);
        Assert.Equal(13, (await db.PlayerSnapshots.SingleAsync()).PetCount);
    }

    [Fact]
    public async Task Higher_approval_then_older_card_and_late_dismissal_cannot_rewrite_standing_or_audit()
    {
        await using var db = CreateDbContext();
        var (controller, player, lower, higher, wom) = await SeedCompetingPromotionsAsync(db, higherFirst: false);

        Assert.IsType<OkObjectResult>(await controller.Approve(higher.Id, CancellationToken.None));
        var error = Assert.IsAssignableFrom<ObjectResult>(await controller.Approve(lower.Id, CancellationToken.None));
        Assert.Equal(409, error.StatusCode);
        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await controller.Dismiss(higher.Id, CancellationToken.None)).StatusCode);

        Assert.Equal(["Captain"], wom.Updates);
        await AssertOnlyHigherApprovedAsync(db, player.Id, lower.Id, higher.Id);
    }

    [Fact]
    public async Task An_operator_can_still_dismiss_a_stale_pending_candidate_once()
    {
        await using var db = CreateDbContext();
        var (controller, player, lower, _, wom) = await SeedCompetingPromotionsAsync(db, higherFirst: true);

        Assert.IsType<OkResult>(await controller.Dismiss(lower.Id, CancellationToken.None));
        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await controller.Dismiss(lower.Id, CancellationToken.None)).StatusCode);

        Assert.Empty(wom.Updates);
        Assert.Equal("Brassican", player.CurrentRank);
        Assert.Equal(PromotionStatus.DISMISSED, lower.Status);
        var action = await db.LifecycleEvents.SingleAsync();
        Assert.Equal("PROMOTION_DISCORD_ACTION_APPLIED", action.EventType);
        using var metadata = JsonDocument.Parse(action.MetadataJson);
        Assert.Equal("dismiss", metadata.RootElement.GetProperty("Action").GetString());
        Assert.Equal(JsonValueKind.Null, metadata.RootElement.GetProperty("AcceptedRank").ValueKind);
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("previous-id")]
    [InlineData("suggested-id")]
    [InlineData("previous-name")]
    [InlineData("posted")]
    [InlineData("new-id")]
    [InlineData("new-name")]
    [InlineData("suggestion-owner")]
    [InlineData("suggestion-id")]
    [InlineData("suggestion-name")]
    public async Task Related_open_merge_pauses_dismiss_and_approval_until_closed(string relation)
    {
        await using var db = CreateDbContext();
        var (controller, player, lower, higher, wom) = await SeedCompetingPromotionsAsync(db, higherFirst: true);
        player.Username = "Synthetic One";
        var merge = new LifecycleEvent
        {
            PlayerId = relation is "owner" or "suggestion-owner" ? player.Id : 90,
            EventType = relation.StartsWith("suggestion-") ? "MERGE_SUGGESTED" : "MERGE_ACTION_REQUIRED",
            MetadataJson = relation switch
            {
                "previous-id" => JsonUtil.Serialize(new { PreviousPlayerId = player.Id }),
                "suggested-id" or "suggestion-id" => JsonUtil.Serialize(new { SuggestedPreviousPlayerId = player.Id }),
                "previous-name" or "suggestion-name" => JsonUtil.Serialize(new { SuggestedPrevious = "synthetic_one" }),
                "new-id" => JsonUtil.Serialize(new { NewPlayerId = player.Id }),
                "new-name" => JsonUtil.Serialize(new { NewPlayer = "synthetic_one" }),
                _ => "{}"
            }
        };
        if (relation == "posted")
            db.Add(new LifecycleEvent
            {
                PlayerId = merge.PlayerId, EventType = "MERGE_DISCORD_POSTED", Status = "DONE",
                MetadataJson = JsonUtil.Serialize(new { PreviousPlayer = player.Username })
            });
        db.AddRange(merge, new LifecycleEvent
        {
            PlayerId = 91, EventType = merge.EventType,
            MetadataJson = JsonUtil.Serialize(new
            {
                SuggestedPrevious = "Synthetic Other",
                CandidatePreviousPlayers = new[] { new { PreviousPlayer = player.Username } }
            })
        });
        await db.SaveChangesAsync();

        Assert.IsType<ConflictObjectResult>(await controller.Dismiss(lower.Id, default));
        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await controller.Approve(higher.Id, default)).StatusCode);
        var bulk = Assert.IsType<OkObjectResult>(await controller.ApproveAll(default));
        Assert.Equal(0, JsonSerializer.SerializeToElement(bulk.Value).GetProperty("approved").GetInt32());
        Assert.All(await db.PromotionCandidates.AsNoTracking().ToListAsync(), x => Assert.Equal(PromotionStatus.PENDING, x.Status));
        Assert.False(await db.LifecycleEvents.AnyAsync(x => x.EventType == "PROMOTION_DISCORD_ACTION_APPLIED"));
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Equal(0, wom.Reads);
        Assert.Empty(wom.Updates);

        merge.Status = "DONE";
        await db.SaveChangesAsync();
        Assert.IsType<OkResult>(await controller.Dismiss(lower.Id, default));
        Assert.Equal(0, wom.Reads);
        Assert.IsType<OkObjectResult>(await controller.Approve(higher.Id, default));
        Assert.Equal(["Captain"], wom.Updates);
        Assert.Equal(PromotionStatus.DISMISSED, lower.Status);
        Assert.Equal(PromotionStatus.APPROVED, higher.Status);
        Assert.Equal(2, await db.LifecycleEvents.CountAsync(x => x.EventType == "PROMOTION_DISCORD_ACTION_APPLIED"));
    }

    [Theory]
    [InlineData("exact-first", true)]
    [InlineData("exact-other", false)]
    [InlineData("legacy", true)]
    [InlineData("other-requirement", false)]
    [InlineData("other-owner", false)]
    [InlineData("invalid-id", false)]
    public async Task Promotion_posted_fallback_only_reserves_the_previous_identity_for_this_requirement(
        string scenario, bool reserved)
    {
        await using var db = CreateDbContext();
        var (controller, player, lower, higher, wom) = await SeedCompetingPromotionsAsync(db, higherFirst: true);
        var merge = new LifecycleEvent { PlayerId = 90, EventType = "MERGE_ACTION_REQUIRED" };
        db.Add(merge);
        await db.SaveChangesAsync();

        void Post(int owner, object metadata, int minutes) => db.Add(new LifecycleEvent
        {
            PlayerId = owner, EventType = "MERGE_DISCORD_POSTED", Status = "DONE",
            MetadataJson = JsonUtil.Serialize(metadata), CreatedAt = DateTimeOffset.UtcNow.AddMinutes(minutes)
        });
        if (scenario is "exact-first" or "exact-other")
            Post(90, new { RequiredEventId = merge.Id.ToString(), PreviousPlayerId = scenario == "exact-first" ? player.Id : 80 }, -3);
        if (scenario is "legacy" or "exact-first" or "exact-other")
            Post(90, new { PreviousPlayer = scenario == "exact-first" ? "Other" : player.Username }, -2);
        if (scenario == "other-owner") Post(91, new { RequiredEventId = merge.Id, PreviousPlayerId = player.Id }, -1);
        if (scenario == "invalid-id") Post(90, new { RequiredEventId = "bad-id", PreviousPlayerId = player.Id }, -1);
        Post(90, new { RequiredEventId = merge.Id + 1, PreviousPlayerId = scenario == "exact-first" ? 80 : player.Id }, 0);
        await db.SaveChangesAsync();

        var dismissal = await controller.Dismiss(lower.Id, default);
        var approval = await controller.Approve(higher.Id, default);
        if (reserved)
        {
            Assert.IsType<ConflictObjectResult>(dismissal);
            Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(approval).StatusCode);
            Assert.Equal(0, wom.Reads);
            Assert.Equal(PromotionStatus.PENDING, lower.Status);
            Assert.Equal(PromotionStatus.PENDING, higher.Status);
        }
        else
        {
            Assert.IsType<OkResult>(dismissal);
            Assert.IsType<OkObjectResult>(approval);
            Assert.Equal(["Captain"], wom.Updates);
        }
    }

    [Fact]
    public async Task Dismiss_rechecks_persisted_name_and_merge_pair_not_the_tracked_preflight()
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new TrackerDbContext(options);
        var (controller, player, lower, _, wom) = await SeedCompetingPromotionsAsync(db, higherFirst: true);
        db.Add(new LifecycleEvent { PlayerId = 90, EventType = "MERGE_ACTION_REQUIRED", MetadataJson = "{}" });
        await db.SaveChangesAsync();

        await using var other = new TrackerDbContext(options);
        (await other.Players.SingleAsync()).Username = "New Name";
        var merge = await other.LifecycleEvents.SingleAsync();
        merge.MetadataJson = JsonUtil.Serialize(new { SuggestedPrevious = "new_name" });
        await other.SaveChangesAsync();

        Assert.Equal("Synthetic", player.Username);
        Assert.IsType<ConflictObjectResult>(await controller.Dismiss(lower.Id, default));
        Assert.Equal(PromotionStatus.PENDING, lower.Status);
        Assert.False(db.ChangeTracker.HasChanges());

        merge.MetadataJson = JsonUtil.Serialize(new { SuggestedPrevious = "Unrelated" });
        await other.SaveChangesAsync();
        Assert.IsType<OkResult>(await controller.Dismiss(lower.Id, default));
        Assert.Equal(PromotionStatus.DISMISSED, lower.Status);
        Assert.Equal(0, wom.Reads);
        Assert.Empty(wom.Updates);
    }

    [Fact]
    public async Task Removed_player_is_a_conflict_but_provider_timeout_remains_retryable()
    {
        await using var db = CreateDbContext();
        var (controller, player, _, higher, wom) = await SeedCompetingPromotionsAsync(db, higherFirst: true);
        player.Status = PlayerStatus.REMOVED_CONFIRMED;
        await db.SaveChangesAsync();

        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await controller.Approve(higher.Id, CancellationToken.None)).StatusCode);
        Assert.Empty(wom.Updates);
        player.Status = PlayerStatus.ACTIVE;
        await db.SaveChangesAsync();
        wom.Timeout = true;
        Assert.Equal(503, Assert.IsAssignableFrom<ObjectResult>(await controller.Approve(higher.Id, CancellationToken.None)).StatusCode);
        Assert.Equal(["Captain"], wom.Updates);
        Assert.Equal(PromotionStatus.PENDING, higher.Status);
        Assert.Equal("Brassican", player.CurrentRank);
        var attempt = await db.LifecycleEvents.SingleAsync();
        Assert.Equal("PROMOTION_WOM_WRITE_ATTEMPT", attempt.EventType);
        Assert.Equal("OPEN", attempt.Status);
    }

    [Fact]
    public async Task Bulk_skips_a_new_Member_role_and_the_individual_endpoint_can_approve_it()
    {
        await using var db = CreateDbContext();
        var (controller, player, lower, higher, wom) = await SeedCompetingPromotionsAsync(db, higherFirst: true);
        higher.WomRoleAtEvaluation = "Brassican";
        await db.SaveChangesAsync();
        wom.Role = " mEmber ";

        var bulk = Assert.IsType<OkObjectResult>(await controller.ApproveAll(default));
        var summary = JsonSerializer.SerializeToElement(bulk.Value);
        Assert.Equal(0, summary.GetProperty("approved").GetInt32());
        var item = summary.GetProperty("womUpdates").EnumerateArray().Single(x => x.GetProperty("Id").GetInt32() == higher.Id);
        Assert.False(item.GetProperty("Success").GetBoolean());
        Assert.False(item.GetProperty("Retryable").GetBoolean());
        Assert.Contains("individually", item.GetProperty("Details").GetString());
        Assert.Empty(wom.Updates);
        Assert.Empty(await db.LifecycleEvents.ToArrayAsync());
        Assert.Equal(PromotionStatus.PENDING, higher.Status);
        Assert.Equal("Brassican", player.CurrentRank);

        Assert.IsType<OkObjectResult>(await controller.Approve(higher.Id, default));
        Assert.Equal(2, wom.Reads);
        Assert.Equal(["Captain"], wom.Updates);
        await AssertOnlyHigherApprovedAsync(db, player.Id, lower.Id, higher.Id);
    }

    [Theory]
    [InlineData("Imp")]
    [InlineData("short_green_guy")]
    public async Task Protected_role_blocks_single_and_bulk_approval_on_an_existing_card(string current)
    {
        await using var db = CreateDbContext();
        var (controller, player, _, higher, wom) = await SeedCompetingPromotionsAsync(db, higherFirst: true);
        higher.WomRoleAtEvaluation = "Brassican";
        await db.SaveChangesAsync();
        wom.Role = current;

        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await controller.Approve(higher.Id, default)).StatusCode);
        var bulk = Assert.IsType<OkObjectResult>(await controller.ApproveAll(default));
        Assert.Equal(0, JsonSerializer.SerializeToElement(bulk.Value).GetProperty("approved").GetInt32());
        Assert.Empty(wom.Updates);
        Assert.Equal("Brassican", player.CurrentRank);
        Assert.All(await db.PromotionCandidates.AsNoTracking().ToListAsync(), x => Assert.Equal(PromotionStatus.PENDING, x.Status));
        Assert.Empty(await db.LifecycleEvents.ToArrayAsync());
    }

    [Fact]
    public async Task Failed_prefetch_and_bulk_role_drift_do_not_mark_a_promotion_handled()
    {
        await using var db = CreateDbContext();
        var (controller, player, _, higher, wom) = await SeedCompetingPromotionsAsync(db, higherFirst: true);

        wom.ReadUnavailable = true;
        Assert.Equal(503, Assert.IsAssignableFrom<ObjectResult>(await controller.Approve(higher.Id, default)).StatusCode);
        wom.ReadUnavailable = false;
        wom.Role = "Imp";
        var bulk = Assert.IsType<OkObjectResult>(await controller.ApproveAll(default));
        Assert.Equal(0, JsonSerializer.SerializeToElement(bulk.Value).GetProperty("approved").GetInt32());
        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await controller.Approve(higher.Id, default)).StatusCode);

        Assert.Empty(wom.Updates);
        Assert.Equal("Brassican", player.CurrentRank);
        Assert.Equal(PromotionStatus.PENDING, higher.Status);
        Assert.Empty(await db.LifecycleEvents.ToArrayAsync());

        // Drift to a rank above the target is approved in the database only.
        wom.Role = "General";
        bulk = Assert.IsType<OkObjectResult>(await controller.ApproveAll(default));
        Assert.Equal(1, JsonSerializer.SerializeToElement(bulk.Value).GetProperty("approved").GetInt32());
        Assert.Equal("Captain", player.CurrentRank);
        Assert.Equal(PromotionStatus.APPROVED, higher.Status);
        Assert.Empty(wom.Updates);
        Assert.Equal(2, await db.LifecycleEvents.CountAsync());
    }

    private static async Task AssertOnlyHigherApprovedAsync(TrackerDbContext db, int playerId, int lowerId, int higherId)
    {
        db.ChangeTracker.Clear();
        Assert.Equal("Captain", (await db.Players.SingleAsync(x => x.Id == playerId)).CurrentRank);
        Assert.Equal(PromotionStatus.APPROVED, (await db.PromotionCandidates.SingleAsync(x => x.Id == higherId)).Status);
        Assert.NotEqual(PromotionStatus.APPROVED, (await db.PromotionCandidates.SingleAsync(x => x.Id == lowerId)).Status);
        var events = await db.LifecycleEvents.OrderBy(x => x.EventType).ToArrayAsync();
        Assert.Equal(["PROMOTION_DISCORD_ACTION_APPLIED", "WOM_ROLE_UPDATE_APPLIED"], events.Select(x => x.EventType));
        Assert.All(events, ev =>
        {
            using var metadata = JsonDocument.Parse(ev.MetadataJson);
            Assert.Equal(higherId, metadata.RootElement.GetProperty("CandidateId").GetInt32());
            if (ev.EventType == "PROMOTION_DISCORD_ACTION_APPLIED")
                Assert.Equal("Captain", metadata.RootElement.GetProperty("AcceptedRank").GetString());
        });
    }

    private static async Task<(PromotionsController, Player, PromotionCandidate, PromotionCandidate, RecordingWomClient)>
        SeedCompetingPromotionsAsync(TrackerDbContext db, bool higherFirst)
    {
        var player = new Player { Username = "Synthetic", Status = PlayerStatus.ACTIVE, EligibleRank = "Captain" };
        player.Snapshots.Add(new PlayerSnapshot { Ehb = 1000, TotalLevel = 2200, Timestamp = DateTimeOffset.UtcNow });
        var lower = new PromotionCandidate
        {
            Player = player, OldRank = "Brassican", NewRank = "Commander",
            CandidateType = PromotionCandidateType.needs_wom_rank_update, WomRoleAtEvaluation = "Member",
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5)
        };
        var higher = new PromotionCandidate
        {
            Player = player, OldRank = "Brassican", NewRank = "Captain",
            CandidateType = PromotionCandidateType.needs_wom_rank_update, WomRoleAtEvaluation = "Member",
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.PromotionCandidates.AddRange(higherFirst ? higher : lower, higherFirst ? lower : higher);
        await db.SaveChangesAsync();
        var wom = new RecordingWomClient();
        var controller = new PromotionsController(db, new PromotionApprovalService(db, wom))
        {
            ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
        };
        return (controller, player, lower, higher, wom);
    }

    private sealed class RecordingWomClient : IWiseOldManClient
    {
        public List<string> Updates { get; } = [];
        public bool Timeout { get; set; }
        public string Role { get; set; } = "Brassican";
        public bool ReadUnavailable { get; set; }
        public int Reads { get; private set; }
        public Task<string?> GetMemberRoleFreshAsync(string username, CancellationToken ct)
        {
            Reads++;
            return ReadUnavailable ? throw new HttpRequestException() : Task.FromResult<string?>(Role);
        }

        public Task<WomRoleUpdateResult> UpdateMemberRoleAsync(string username, string role, CancellationToken ct, bool invalidateCache = true)
        {
            Updates.Add(role);
            return Task.FromResult(Timeout
                ? new WomRoleUpdateResult(false, 0, "timeout", null, null, null)
                : new WomRoleUpdateResult(true, 200, "ok", role, null, null));
        }

        public Task<string?> GetMemberRoleAsync(string username, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, string>> GetMemberRolesAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> IsImpAccountAsync(string username, CancellationToken ct) => throw new NotSupportedException();
        public Task<(bool Success, string Details)> RemoveMemberAsync(string username, CancellationToken ct) => throw new NotSupportedException();
        public Task InvalidateCacheAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    private static TrackerDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new TrackerDbContext(options);
    }

    private sealed class ThrowingPromotionApprovalService : IPromotionApprovalService
    {
        public Task<PromotionApprovalResult> ApproveAsync(
            PromotionCandidate candidate,
            Player player,
            string handledBy,
            string source,
            CancellationToken ct,
            Action<PromotionApprovalResult>? recordApproval = null,
            Func<CancellationToken, Task<bool>>? isCurrentDelivery = null) =>
            throw new InvalidOperationException("GET must not call the approval service.");

        public Task<bool> DismissAsync(PromotionCandidate candidate, Action recordDismissal, CancellationToken ct,
            Func<CancellationToken, Task<bool>>? isCurrentDelivery = null) =>
            throw new InvalidOperationException("GET must not dismiss promotions.");
    }
}
