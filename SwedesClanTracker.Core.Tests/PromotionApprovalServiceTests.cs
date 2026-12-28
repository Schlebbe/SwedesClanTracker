using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Core.Tests;

public sealed class PromotionApprovalServiceTests
{
    [Theory]
    [InlineData("Captain", "Captain", "Brassican", "Commander", PlayerStatus.ACTIVE)]
    [InlineData("Commander", "Commander", "Commander", "Commander", PlayerStatus.ACTIVE)]
    [InlineData("Commander", "Captain", "Brassican", "Captain", PlayerStatus.ACTIVE)]
    [InlineData("Brassican", "Captain", "Brassican", "Commander", PlayerStatus.ACTIVE)]
    [InlineData("Brassican", "Commander", "Brassican", "Captain", PlayerStatus.ACTIVE)]
    [InlineData("Brassican", "Commander", "Brassican", "Commander", PlayerStatus.REMOVED_CONFIRMED)]
    [InlineData("Brassican", "Commander", "Brassican", "Commander", PlayerStatus.MISSING_PENDING_REVIEW)]
    [InlineData("Brassican", "Commander", "Brassican", "Commander", PlayerStatus.MERGE_SUGGESTED)]
    [InlineData("Brassican", "Commander", "Brassican", "Commander", PlayerStatus.NEW_PENDING_REVIEW)]
    [InlineData("Recruit", "Commander", "Recruit", "Commander", PlayerStatus.ACTIVE)]
    [InlineData("Brassican", "Officer", "Brassican", "Officer", PlayerStatus.ACTIVE)]
    public async Task Invalid_transition_never_resolves_or_updates_wom_or_closes_mismatch(
        string standing, string eligible, string from, string to, PlayerStatus status)
    {
        await using var db = CreateDbContext();
        var (player, candidate) = AddPromotion(db, PromotionCandidateType.unknown_wom_role, null);
        player.CurrentRank = standing;
        player.EligibleRank = eligible;
        player.Status = status;
        candidate.OldRank = from;
        candidate.NewRank = to;
        player.Snapshots.Single().Ehb = eligible == "Captain" ? 1000 : 0;
        db.LifecycleEvents.Add(new LifecycleEvent { PlayerId = player.Id, EventType = "WOM_RANK_MISMATCH_REQUIRED" });
        await db.SaveChangesAsync();

        var wom = new FakeWiseOldManClient { Role = "Member" };
        var service = new PromotionApprovalService(db, wom);
        var result = await service.ApproveAsync(candidate, player, "tester", "discord", CancellationToken.None);

        Assert.False(result.Approved);
        Assert.False(result.Retryable);
        Assert.Equal(0, wom.GetMemberRoleCalls);
        Assert.Equal(0, wom.UpdateMemberRoleCalls);
        Assert.False(db.ChangeTracker.HasChanges());
        db.ChangeTracker.Clear();
        Assert.Equal(standing, (await db.Players.SingleAsync()).CurrentRank);
        Assert.Equal(PromotionStatus.PENDING, (await db.PromotionCandidates.SingleAsync()).Status);
        Assert.Equal("OPEN", (await db.LifecycleEvents.SingleAsync()).Status);
    }

    [Theory]
    [InlineData(9, false)]
    [InlineData(10, true)]
    [InlineData(15, false)]
    public async Task Checks_latest_snapshot_with_current_manual_pets_without_rewriting_history(int pets, bool expected)
    {
        await using var db = CreateDbContext();
        var (player, candidate) = AddPromotion(db, PromotionCandidateType.needs_wom_rank_update, "Member");
        player.EligibleRank = candidate.NewRank = "Captain";
        player.ManualPetOverride = pets;
        player.Snapshots.Single().Ehb = 1250;
        player.Snapshots.Add(new PlayerSnapshot { Timestamp = DateTimeOffset.UtcNow, PetCount = 10 });
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient();
        var service = new PromotionApprovalService(db, wom);

        var result = await service.ApproveAsync(candidate, player, "tester", "web", CancellationToken.None);

        Assert.Equal(expected, result.Approved);
        Assert.Equal(expected ? 1 : 0, wom.UpdateMemberRoleCalls);
        Assert.Equal(expected ? "Captain" : "Brassican", player.CurrentRank);
        Assert.Equal(10, player.Snapshots.MaxBy(x => x.Timestamp)!.PetCount);
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("dismissed")]
    [InlineData("transferred")]
    [InlineData("renamed")]
    [InlineData("target-changed")]
    [InlineData("open-merge")]
    [InlineData("snapshot-deleted")]
    public async Task Rereads_persisted_state_even_when_the_caller_already_loaded_both_rows(string change)
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new TrackerDbContext(options);
        var (player, candidate) = AddPromotion(db, PromotionCandidateType.needs_wom_rank_update, "Member");
        await using (var other = new TrackerDbContext(options))
        {
            var current = await other.Players.SingleAsync();
            var pending = await other.PromotionCandidates.SingleAsync();
            switch (change)
            {
                case "removed": current.Status = PlayerStatus.REMOVED_CONFIRMED; break;
                case "dismissed": pending.Status = PromotionStatus.DISMISSED; break;
                case "transferred": pending.Player = new Player { Username = "Other", Status = PlayerStatus.ACTIVE }; break;
                case "renamed": current.Username = "Other"; break;
                case "target-changed": pending.NewRank = "General"; break;
                case "snapshot-deleted": other.PlayerSnapshots.Remove(await other.PlayerSnapshots.SingleAsync()); break;
                case "open-merge":
                    other.LifecycleEvents.Add(new LifecycleEvent
                    {
                        PlayerId = 99,
                        EventType = "MERGE_ACTION_REQUIRED",
                        MetadataJson = JsonUtil.Serialize(new { SuggestedPreviousPlayerId = current.Id })
                    });
                    break;
            }
            await other.SaveChangesAsync();
        }
        var wom = new FakeWiseOldManClient();
        var service = new PromotionApprovalService(db, wom);

        var result = await service.ApproveAsync(candidate, player, "tester", "discord", CancellationToken.None);

        Assert.False(result.Approved);
        Assert.False(result.Retryable);
        Assert.Equal(0, wom.UpdateMemberRoleCalls);
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.False(await db.LifecycleEvents.AnyAsync(x => x.EventType == "WOM_ROLE_UPDATE_APPLIED"));
    }

    // needs_wom_rank_update with a higher role is how such cards were stored before.
    [Theory]
    [InlineData(PromotionCandidateType.needs_wom_rank_update, "colonel", "Captain", "web", 0)]
    [InlineData(PromotionCandidateType.wom_already_at_new_rank, "colonel", "Captain", "discord", 0)]
    [InlineData(PromotionCandidateType.wom_already_at_new_rank, "colonel", "Captain", "web-approve-all", 0)]
    [InlineData(PromotionCandidateType.needs_wom_rank_update, "Brassican", "Colonel", "discord", 1)]
    [InlineData(PromotionCandidateType.needs_wom_rank_update, "Member", "Colonel", "web-approve-all", 1)]
    [InlineData(PromotionCandidateType.unknown_wom_role, null, "Colonel", "web", 1)]
    public async Task A_higher_wom_rank_approves_the_database_only_and_keeps_the_mismatch_ignored(
        PromotionCandidateType type, string? stored, string current, string source, int reads)
    {
        await using var db = CreateDbContext();
        var (player, candidate) = AddPromotion(db, type, stored);
        var ignored = new LifecycleEvent { PlayerId = player.Id, EventType = "WOM_RANK_MISMATCH_IGNORED" };
        var required = new LifecycleEvent { PlayerId = player.Id, EventType = "WOM_RANK_MISMATCH_REQUIRED" };
        db.AddRange(ignored, required);
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient { Role = current };

        var result = await new PromotionApprovalService(db, wom).ApproveAsync(candidate, player, "tester", source, default);

        Assert.True(result.Approved, result.Details);
        Assert.Contains("left unchanged", result.Details);
        Assert.Equal(PromotionCandidateType.wom_already_at_new_rank, result.CandidateType);
        Assert.Equal(reads, wom.GetMemberRoleCalls);
        Assert.Equal(0, wom.UpdateMemberRoleCalls);
        db.ChangeTracker.Clear();
        Assert.Equal("Commander", (await db.Players.SingleAsync()).CurrentRank);
        Assert.Equal(PromotionStatus.APPROVED, (await db.PromotionCandidates.SingleAsync()).Status);
        var events = await db.LifecycleEvents.ToListAsync();
        Assert.Equal("OPEN", events.Single(x => x.Id == ignored.Id).Status);
        Assert.Equal("DONE", events.Single(x => x.Id == required.Id).Status);
        Assert.DoesNotContain(events, x => x.EventType == "PROMOTION_WOM_WRITE_ATTEMPT");
        var applied = events.Single(x => x.EventType == "WOM_ROLE_UPDATE_APPLIED");
        Assert.Contains("\"Skipped\":true", applied.MetadataJson);
        Assert.True(LifecycleMetadataMatcher.HasStringProperty(applied.MetadataJson, "PreviousWomRole", reads == 0 ? stored! : current));
    }

    // The approval trusts the stored higher role, so an unresolved write must
    // still force a fresh read, and that read must never turn into a PUT.
    [Theory]
    [InlineData("Colonel")]
    [InlineData("Brassican")]
    public async Task A_higher_stored_rank_cannot_bypass_an_unresolved_wom_write(string current)
    {
        await using var db = CreateDbContext();
        var (player, candidate) = AddPromotion(db, PromotionCandidateType.needs_wom_rank_update, "Colonel");
        db.Add(new LifecycleEvent
        {
            PlayerId = player.Id, EventType = "PROMOTION_WOM_WRITE_ATTEMPT",
            MetadataJson = JsonUtil.Serialize(new
            {
                CandidateId = candidate.Id + 1, PlayerId = player.Id, Player = player.Username,
                OldRank = "Brassican", RequestedRole = "Brassican"
            })
        });
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient { Role = current };

        var result = await new PromotionApprovalService(db, wom).ApproveAsync(candidate, player, "tester", "web", default);

        Assert.False(result.Approved);
        Assert.Equal(1, wom.GetMemberRoleCalls);
        Assert.Equal(0, wom.UpdateMemberRoleCalls);
        Assert.Equal("Brassican", player.CurrentRank);
        Assert.Equal("OPEN", (await db.LifecycleEvents.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task Does_not_send_a_put_over_a_protected_observed_role()
    {
        await using var db = CreateDbContext();
        var (player, candidate) = AddPromotion(db, PromotionCandidateType.needs_wom_rank_update, "Recruit");
        var wom = new FakeWiseOldManClient { Role = "General" };
        var service = new PromotionApprovalService(db, wom);

        var result = await service.ApproveAsync(candidate, player, "tester", "web", CancellationToken.None);

        Assert.False(result.Approved);
        Assert.Equal(0, wom.GetMemberRoleCalls);
        Assert.Equal(0, wom.UpdateMemberRoleCalls);
        Assert.Equal("Brassican", player.CurrentRank);
        Assert.Equal(PromotionStatus.PENDING, candidate.Status);
        Assert.False(db.ChangeTracker.HasChanges());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Late_sync_cannot_delete_or_dismiss_a_completed_approval(bool delete)
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var sync = new TrackerDbContext(options);
        var (_, stale) = AddPromotion(sync, PromotionCandidateType.wom_already_at_new_rank, "Commander");
        if (delete) sync.PromotionCandidates.Remove(stale);
        else stale.Status = PromotionStatus.DISMISSED;

        await using var web = new TrackerDbContext(options);
        var service = new PromotionApprovalService(web, new FakeWiseOldManClient());
        var result = await service.ApproveAsync(
            await web.PromotionCandidates.SingleAsync(), await web.Players.SingleAsync(), "tester", "web", CancellationToken.None);

        Assert.True(result.Approved);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => sync.SaveChangesAsync());
        sync.ChangeTracker.Clear();
        Assert.Equal(PromotionStatus.APPROVED, (await sync.PromotionCandidates.SingleAsync()).Status);
        Assert.Equal("Commander", (await sync.Players.SingleAsync()).CurrentRank);
    }

    [Fact]
    public async Task Database_only_approval_does_not_call_wom()
    {
        await using var db = CreateDbContext();
        var (player, candidate) = AddPromotion(db, PromotionCandidateType.wom_already_at_new_rank, "Commander");
        var wom = new FakeWiseOldManClient();
        var service = new PromotionApprovalService(db, wom);

        var result = await service.ApproveAsync(candidate, player, "tester", "test", CancellationToken.None);

        Assert.True(result.Approved);
        Assert.Equal(0, wom.GetMemberRoleCalls);
        Assert.Equal(0, wom.UpdateMemberRoleCalls);
        Assert.Equal(PromotionStatus.APPROVED, candidate.Status);
        Assert.Equal("Commander", player.CurrentRank);
        await db.SaveChangesAsync();
        Assert.Contains(db.LifecycleEvents, x =>
            x.EventType == "WOM_ROLE_UPDATE_APPLIED" &&
            x.MetadataJson.Contains("\"Skipped\":true", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Member", "brassican")]
    [InlineData(null, "Brassican")]
    public async Task Approval_checks_a_fresh_lower_role_once_and_audits_the_actual_pre_write_role(
        string? stored, string current)
    {
        await using var db = CreateDbContext();
        var (player, candidate) = AddPromotion(db, RankRules.ClassifyPromotionCandidate("Commander", stored), stored);
        var wom = new FakeWiseOldManClient { Role = current };
        var service = new PromotionApprovalService(db, wom);

        var result = await service.ApproveAsync(candidate, player, "tester", "test", default);

        Assert.True(result.Approved);
        Assert.Equal(1, wom.GetMemberRoleCalls);
        Assert.Equal(1, wom.UpdateMemberRoleCalls);
        Assert.Equal(PromotionStatus.APPROVED, candidate.Status);
        Assert.Equal("Commander", player.CurrentRank);
        Assert.Equal(stored ?? current, candidate.WomRoleAtEvaluation);
        var applied = await db.LifecycleEvents.AsNoTracking().SingleAsync();
        Assert.True(LifecycleMetadataMatcher.HasStringProperty(applied.MetadataJson, "PreviousWomRole", current));
        Assert.Contains("\"Skipped\":false", applied.MetadataJson);
    }

    [Theory]
    [InlineData("web", "Brassican")]
    [InlineData("discord", "Member")]
    [InlineData("discord", null)]
    public async Task Fresh_Member_requires_individual_approval_regardless_of_the_original_observation(
        string individual, string? stored)
    {
        await using var db = CreateDbContext();
        var (player, candidate) = AddPromotion(db, RankRules.ClassifyPromotionCandidate("Commander", stored), stored);
        var wom = new FakeWiseOldManClient { Role = " mEmBeR " };
        var service = new PromotionApprovalService(db, wom);

        var bulk = await service.ApproveAsync(candidate, player, "tester", "web-approve-all", default,
            _ => Assert.Fail("Bulk approval cannot handle a Member card."));

        Assert.False(bulk.Approved);
        Assert.False(bulk.Retryable);
        Assert.Contains("individually", bulk.Details);
        Assert.Equal(1, wom.GetMemberRoleCalls);
        Assert.Equal(0, wom.UpdateMemberRoleCalls);
        Assert.Equal(PromotionStatus.PENDING, candidate.Status);
        Assert.Equal("Brassican", player.CurrentRank);
        Assert.Empty(await db.LifecycleEvents.ToArrayAsync());
        Assert.False(db.ChangeTracker.HasChanges());

        var result = await service.ApproveAsync(candidate, player, "tester", individual, default);

        Assert.True(result.Approved);
        Assert.Equal(2, wom.GetMemberRoleCalls);
        Assert.Equal(1, wom.UpdateMemberRoleCalls);
        Assert.Equal(PromotionStatus.APPROVED, candidate.Status);
        Assert.Equal("Commander", player.CurrentRank);
        var applied = await db.LifecycleEvents.AsNoTracking().SingleAsync();
        Assert.Equal("WOM_ROLE_UPDATE_APPLIED", applied.EventType);
        Assert.True(LifecycleMetadataMatcher.HasStringProperty(applied.MetadataJson, "PreviousWomRole", "mEmBeR"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Member_cannot_verify_even_a_legacy_Brassican_hold(bool reconciled)
    {
        await using var db = CreateDbContext();
        var (player, candidate) = AddPromotion(db, PromotionCandidateType.needs_wom_rank_update, "Member");
        db.Add(new LifecycleEvent
        {
            PlayerId = player.Id,
            EventType = reconciled ? PromotionWomRecovery.ReconciledEvent : "PROMOTION_WOM_WRITE_ATTEMPT",
            MetadataJson = JsonUtil.Serialize(new
            {
                CandidateId = candidate.Id + 1, PlayerId = player.Id, Player = player.Username,
                OldRank = "Commander", RequestedRole = "Brassican", ObservedRole = "Brassican"
            })
        });
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient { Role = "Member" };

        var result = await new PromotionApprovalService(db, wom).ApproveAsync(candidate, player, "tester", "web", default);

        Assert.False(result.Approved);
        Assert.False(result.Retryable);
        Assert.Equal(1, wom.GetMemberRoleCalls);
        Assert.Equal(0, wom.UpdateMemberRoleCalls);
        Assert.Equal(PromotionStatus.PENDING, candidate.Status);
        Assert.Equal("OPEN", (await db.LifecycleEvents.AsNoTracking().SingleAsync()).Status);
    }

    [Theory]
    [InlineData("Recruit", false)]
    [InlineData("Imp", true)]
    [InlineData("Imp", false)]
    [InlineData("unrecognized", false)]
    [InlineData(" ", false)]
    [InlineData(null, false)]
    public async Task Fresh_special_or_absent_role_blocks_the_put_even_for_an_ignored_mismatch(
        string? current, bool ignored)
    {
        await using var db = CreateDbContext();
        var (player, candidate) = AddPromotion(db, PromotionCandidateType.needs_wom_rank_update, "Member");
        var mismatch = new LifecycleEvent
        {
            PlayerId = player.Id,
            EventType = ignored ? "WOM_RANK_MISMATCH_IGNORED" : "WOM_RANK_MISMATCH_REQUIRED"
        };
        db.Add(mismatch);
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient { Role = current };
        var service = new PromotionApprovalService(db, wom);

        var result = await service.ApproveAsync(candidate, player, "tester", "discord", default,
            _ => Assert.Fail("A blocked promotion must not mark the Discord card handled."));

        Assert.False(result.Approved);
        Assert.False(result.Retryable);
        Assert.Equal(1, wom.GetMemberRoleCalls);
        Assert.Equal(0, wom.UpdateMemberRoleCalls);
        Assert.False(db.ChangeTracker.HasChanges());
        db.ChangeTracker.Clear();
        var pending = await db.PromotionCandidates.SingleAsync();
        Assert.Equal(PromotionStatus.PENDING, pending.Status);
        Assert.Equal("Member", pending.WomRoleAtEvaluation);
        Assert.Equal("Brassican", (await db.Players.SingleAsync()).CurrentRank);
        Assert.Equal("OPEN", (await db.LifecycleEvents.SingleAsync()).Status);
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("invalidated")]
    [InlineData("unsupported")]
    public async Task Failed_fresh_read_is_not_authorization_to_use_the_stored_lower_role(string failure)
    {
        await using var db = CreateDbContext();
        var (player, candidate) = AddPromotion(db, PromotionCandidateType.needs_wom_rank_update, "Brassican");
        var wom = new FakeWiseOldManClient
        {
            GetMemberRoleException = failure switch
            {
                "timeout" => new TaskCanceledException(),
                "invalidated" => new InvalidOperationException(),
                _ => new NotSupportedException()
            }
        };
        var service = new PromotionApprovalService(db, wom);
        var result = await service.ApproveAsync(candidate, player, "tester", "web", default);

        Assert.False(result.Approved);
        Assert.True(result.Retryable);
        Assert.Equal(1, wom.GetMemberRoleCalls);
        Assert.Equal(0, wom.UpdateMemberRoleCalls);
        Assert.Equal(PromotionStatus.PENDING, candidate.Status);
        Assert.Equal("Brassican", player.CurrentRank);
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Empty(await db.LifecycleEvents.ToArrayAsync());
    }

    [Fact]
    public async Task Caller_cancellation_during_a_role_read_is_not_a_retryable_provider_failure()
    {
        await using var db = CreateDbContext();
        var (player, candidate) = AddPromotion(db, PromotionCandidateType.needs_wom_rank_update, "Member");
        using var request = new CancellationTokenSource();
        var wom = new FakeWiseOldManClient
        {
            OnFreshRead = request.Cancel,
            GetMemberRoleException = new OperationCanceledException(request.Token)
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new PromotionApprovalService(db, wom).ApproveAsync(candidate, player, "tester", "web", request.Token));

        Assert.Equal(0, wom.UpdateMemberRoleCalls);
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Empty(await db.LifecycleEvents.ToArrayAsync());
    }

    [Fact]
    public async Task A_new_rename_review_during_the_fresh_read_blocks_the_role_write()
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new TrackerDbContext(options);
        var (player, candidate) = AddPromotion(db, PromotionCandidateType.needs_wom_rank_update, "Member");
        var wom = new FakeWiseOldManClient
        {
            OnFreshRead = () =>
            {
                using var other = new TrackerDbContext(options);
                other.Add(new LifecycleEvent { PlayerId = player.Id, EventType = "MERGE_ACTION_REQUIRED" });
                other.SaveChanges();
            }
        };
        var result = await new PromotionApprovalService(db, wom).ApproveAsync(candidate, player, "tester", "web", default);

        Assert.False(result.Approved);
        Assert.Contains("rename review", result.Details);
        Assert.Equal(0, wom.UpdateMemberRoleCalls);
        Assert.Equal(PromotionStatus.PENDING, candidate.Status);
        Assert.Equal("Brassican", player.CurrentRank);
        Assert.Equal("MERGE_ACTION_REQUIRED", (await db.LifecycleEvents.SingleAsync()).EventType);
    }

    [Fact]
    public async Task Unknown_candidate_is_classified_lazily_as_database_only()
    {
        await using var db = CreateDbContext();
        var (player, candidate) = AddPromotion(db, PromotionCandidateType.unknown_wom_role, null);
        var wom = new FakeWiseOldManClient { Role = "Commander" };
        var service = new PromotionApprovalService(db, wom);

        var result = await service.ApproveAsync(candidate, player, "tester", "test", CancellationToken.None);

        Assert.True(result.Approved);
        Assert.Equal(1, wom.GetMemberRoleCalls);
        Assert.Equal(0, wom.UpdateMemberRoleCalls);
        Assert.Equal(PromotionCandidateType.wom_already_at_new_rank, candidate.CandidateType);
        Assert.Equal("Commander", candidate.WomRoleAtEvaluation);
    }

    [Fact]
    public async Task Failed_wom_update_leaves_candidate_and_database_rank_unchanged()
    {
        await using var db = CreateDbContext();
        var (player, candidate) = AddPromotion(db, PromotionCandidateType.needs_wom_rank_update, "Member");
        var wom = new FakeWiseOldManClient
        {
            UpdateResult = new WomRoleUpdateResult(false, 0, "timeout", null, null, null)
        };
        var service = new PromotionApprovalService(db, wom);

        var result = await service.ApproveAsync(candidate, player, "tester", "test", CancellationToken.None);

        Assert.False(result.Approved);
        Assert.True(result.Retryable);
        Assert.Equal(1, wom.GetMemberRoleCalls);
        Assert.Equal(1, wom.UpdateMemberRoleCalls);
        Assert.Equal(PromotionStatus.PENDING, candidate.Status);
        Assert.Equal("Brassican", player.CurrentRank);
        var attempt = await db.LifecycleEvents.SingleAsync();
        Assert.Equal("PROMOTION_WOM_WRITE_ATTEMPT", attempt.EventType);
        Assert.Equal("OPEN", attempt.Status);
        Assert.True(LifecycleMetadataMatcher.HasStringProperty(attempt.MetadataJson, "Outcome", "Unknown"));

        // The timed-out PUT may have succeeded externally. A retry must not repeat it.
        wom.Role = "Commander";
        var retry = await service.ApproveAsync(candidate, player, "tester", "test", default);
        Assert.True(retry.Approved);
        Assert.Equal(PromotionCandidateType.wom_already_at_new_rank, retry.CandidateType);
        Assert.Equal(2, wom.GetMemberRoleCalls);
        Assert.Equal(1, wom.UpdateMemberRoleCalls);
        Assert.Equal("Commander", player.CurrentRank);
        Assert.Equal("Member", candidate.WomRoleAtEvaluation);
        Assert.Equal("DONE", attempt.Status);
        Assert.True(LifecycleMetadataMatcher.HasStringProperty(attempt.MetadataJson, "Outcome", "Unknown"));
        Assert.Null(retry.WomUpdate);
        var applied = await db.LifecycleEvents.AsNoTracking().SingleAsync(x => x.EventType == "WOM_ROLE_UPDATE_APPLIED");
        Assert.True(LifecycleMetadataMatcher.HasStringProperty(applied.MetadataJson, "PreviousWomRole", "Commander"));
        Assert.Contains("\"Skipped\":true", applied.MetadataJson);
        Assert.DoesNotContain("without a Wise Old Man request", retry.Details);
    }

    [Fact]
    public async Task Successful_approval_closes_obsolete_open_rank_mismatch_events()
    {
        await using var db = CreateDbContext();
        var (player, candidate) = AddPromotion(db, PromotionCandidateType.wom_already_at_new_rank, "Commander");
        var mismatch = new LifecycleEvent
        {
            PlayerId = player.Id,
            EventType = "WOM_RANK_MISMATCH_REQUIRED",
            MetadataJson = "{\"ExpectedRank\":\"Brassican\",\"ActualWomRole\":\"Commander\"}",
            Status = "OPEN",
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        db.LifecycleEvents.Add(mismatch);
        await db.SaveChangesAsync();

        var service = new PromotionApprovalService(db, new FakeWiseOldManClient());

        var result = await service.ApproveAsync(candidate, player, "tester", "test", CancellationToken.None);

        Assert.True(result.Approved);
        Assert.Equal("DONE", mismatch.Status);
    }

    [Fact]
    public async Task Unknown_special_wom_role_stays_pending_without_role_update()
    {
        await using var db = CreateDbContext();
        var (player, candidate) = AddPromotion(db, PromotionCandidateType.unknown_wom_role, null);
        var wom = new FakeWiseOldManClient { Role = "Wily" };
        var service = new PromotionApprovalService(db, wom);

        var result = await service.ApproveAsync(candidate, player, "tester", "test", CancellationToken.None);

        Assert.False(result.Approved);
        Assert.False(result.Retryable);
        Assert.Equal(1, wom.GetMemberRoleCalls);
        Assert.Equal(0, wom.UpdateMemberRoleCalls);
        Assert.Equal(PromotionStatus.PENDING, candidate.Status);
        Assert.Equal(PromotionCandidateType.unknown_wom_role, candidate.CandidateType);
    }

    [Fact]
    public async Task Unknown_candidate_rate_limit_stays_pending_without_rank_or_wom_update()
    {
        await using var db = CreateDbContext();
        var (player, candidate) = AddPromotion(db, PromotionCandidateType.unknown_wom_role, null);
        var wom = new FakeWiseOldManClient
        {
            GetMemberRoleException = new WiseOldManRateLimitException(
                DateTimeOffset.UtcNow.AddMinutes(1),
                "rate limited")
        };
        var service = new PromotionApprovalService(db, wom);

        var result = await service.ApproveAsync(candidate, player, "tester", "test", CancellationToken.None);

        Assert.False(result.Approved);
        Assert.True(result.Retryable);
        Assert.Equal(PromotionCandidateType.unknown_wom_role, result.CandidateType);
        Assert.Contains("rate limited", result.Details, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(PromotionStatus.PENDING, candidate.Status);
        Assert.Equal(PromotionCandidateType.unknown_wom_role, candidate.CandidateType);
        Assert.Null(candidate.WomRoleAtEvaluation);
        Assert.Equal("Brassican", player.CurrentRank);
        Assert.Equal(1, wom.GetMemberRoleCalls);
        Assert.Equal(0, wom.UpdateMemberRoleCalls);

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var persistedCandidate = await db.PromotionCandidates.SingleAsync(x => x.Id == candidate.Id);
        var persistedPlayer = await db.Players.SingleAsync(x => x.Id == player.Id);
        Assert.Equal(PromotionStatus.PENDING, persistedCandidate.Status);
        Assert.Equal("Brassican", persistedPlayer.CurrentRank);
        Assert.DoesNotContain(
            await db.LifecycleEvents.ToListAsync(),
            x => x.EventType == "WOM_ROLE_UPDATE_APPLIED");
    }

    [Theory]
    [InlineData(true, "member", "member", 0)]
    [InlineData(true, "captain", "Captain", 0)] // Marked while WOM still showed an earlier rank.
    [InlineData(true, "member", "Captain", 1)] // Any other rank came from an in-game sync, so they are in the clan again.
    [InlineData(false, "member", "Member", 1)] // Ignored, but not marked as outside.
    public async Task Outside_player_is_promoted_in_the_database_only(bool marked, string markedWith, string womRole, int writes)
    {
        await using var db = CreateDbContext();
        var (player, candidate) = AddPromotion(db, PromotionCandidateType.needs_wom_rank_update, womRole);
        var target = "Commander";
        if (womRole == "Captain")
        {
            // Captain is above Commander, so promote to whatever these stats give.
            player.Snapshots.Single().Ehb = 5000;
            player.Snapshots.Single().Ehp = 5000;
            target = RankEvaluator.Evaluate(player.Snapshots.Single()).Rank;
            Assert.True(RankRules.RankOrder(target) > RankRules.RankOrder("Captain"), target);
        }
        player.EligibleRank = candidate.NewRank = target;
        var ignore = new LifecycleEvent { PlayerId = player.Id, EventType = "WOM_RANK_MISMATCH_IGNORED", MetadataJson = $$"""{"ActualWomRole":"{{markedWith}}"}""" };
        if (marked) OutsidePlayers.Mark(ignore, markedWith);
        db.LifecycleEvents.Add(ignore);
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient { Role = womRole };

        var result = await new PromotionApprovalService(db, wom).ApproveAsync(candidate, player, "tester", "discord", CancellationToken.None);

        Assert.True(result.Approved, result.Details);
        Assert.Equal(target, player.CurrentRank);
        Assert.Equal(writes, wom.UpdateMemberRoleCalls);
        Assert.Equal(writes == 0 ? "OPEN" : "DONE", ignore.Status);
        // The history must not say that WOM was updated when nothing was sent.
        var applied = await db.LifecycleEvents.SingleAsync(x => x.EventType == "WOM_ROLE_UPDATE_APPLIED");
        Assert.Contains(writes == 0 ? "\"Skipped\":true" : "\"Skipped\":false", applied.MetadataJson);
    }

    private static (Player Player, PromotionCandidate Candidate) AddPromotion(
        TrackerDbContext db,
        PromotionCandidateType candidateType,
        string? womRole)
    {
        var player = new Player
        {
            Username = "Gynofobi",
            CurrentRank = "Brassican",
            EligibleRank = "Commander",
            Status = PlayerStatus.ACTIVE,
            LastSeen = DateTimeOffset.UtcNow
        };
        var candidate = new PromotionCandidate
        {
            Player = player,
            PlayerId = player.Id,
            OldRank = "Brassican",
            NewRank = "Commander",
            Reason = "Commander via: Total level >= 2200",
            CandidateType = candidateType,
            WomRoleAtEvaluation = womRole,
            Status = PromotionStatus.PENDING,
            CreatedAt = DateTimeOffset.UtcNow
        };
        player.Snapshots.Add(new PlayerSnapshot { TotalLevel = 2200, Timestamp = DateTimeOffset.UtcNow.AddMinutes(-1) });
        db.Players.Add(player);
        db.PromotionCandidates.Add(candidate);
        db.SaveChanges();
        return (player, candidate);
    }

    private static TrackerDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new TrackerDbContext(options);
    }

    private sealed class FakeWiseOldManClient : IWiseOldManClient
    {
        public string? Role { get; set; } = "Brassican";
        public Action? OnFreshRead { get; init; }
        public Exception? GetMemberRoleException { get; init; }
        public WomRoleUpdateResult? UpdateResult { get; init; }
        public int GetMemberRoleCalls { get; private set; }
        public int UpdateMemberRoleCalls { get; private set; }

        public Task<string?> GetMemberRoleAsync(string username, CancellationToken ct)
        {
            GetMemberRoleCalls++;
            return Task.FromResult<string?>("Member"); // A passive lookup can return a stale lower role.
        }

        public Task<string?> GetMemberRoleFreshAsync(string username, CancellationToken ct)
        {
            GetMemberRoleCalls++;
            OnFreshRead?.Invoke();
            if (GetMemberRoleException is not null)
            {
                return Task.FromException<string?>(GetMemberRoleException);
            }

            return Task.FromResult(Role);
        }

        public Task<IReadOnlyDictionary<string, string>> GetMemberRolesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());

        public Task<bool> IsImpAccountAsync(string username, CancellationToken ct) =>
            Task.FromResult(false);

        public Task<WomRoleUpdateResult> UpdateMemberRoleAsync(
            string username,
            string role,
            CancellationToken ct,
            bool invalidateCache = true)
        {
            UpdateMemberRoleCalls++;
            return Task.FromResult(UpdateResult ?? new WomRoleUpdateResult(true, 200, "updated", role, null, null));
        }

        public Task<(bool Success, string Details)> RemoveMemberAsync(string username, CancellationToken ct) =>
            Task.FromResult((true, "ok"));

        public Task InvalidateCacheAsync(CancellationToken ct) =>
            Task.CompletedTask;
    }
}
