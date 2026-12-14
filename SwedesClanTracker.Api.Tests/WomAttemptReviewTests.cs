using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Core;
using SwedesClanTracker.Core.Tests.Postgres;

namespace SwedesClanTracker.Api.Tests;

public sealed partial class PromotionWomRecoveryTests
{
    [PostgresFact]
    public async Task Reconciled_floor_survives_a_canonical_rename_and_blocks_old_and_replacement_bulk_replays()
    {
        await using var cluster = new DisposablePostgres();
        await cluster.StartAsync();
        await using var db = await cluster.OpenAsync();
        await db.Database.MigrateAsync();
        var (wom, review) = await OpenHoldAsync(db);
        wom.Role = "Captain";
        Assert.True((await new PromotionWomRecovery(db, wom).ReconcileAsync(
            review.AttemptId, review.ReviewVersion!, "operator", default)).Reconciled);
        var incoming = new Player { Username = "Different", Status = PlayerStatus.ACTIVE };
        db.Add(incoming);
        await db.SaveChangesAsync();
        var version = (await ReviewCases.ReadAsync(db, default)).Get(incoming.Id)!.Version;
        var merge = await new MergeReviewService(db, wom).ManualReassignAsync(
            incoming.Id, review.AttemptedName!, "operator", "web-manual", default, version);
        Assert.True(merge.Success, merge.Message);

        await using var next = await cluster.OpenAsync();
        var owner = await next.Players.SingleAsync();
        Assert.Equal(review.OwnerId, owner.Id);
        Assert.Equal("Different", owner.Username);
        var web = Web(next, wom);
        wom.Role = "Brassican";
        wom.OnRead = name => { Assert.Equal("Different", name); return Task.CompletedTask; };
        async Task AssertBlocked(int id)
        {
            Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await web.Approve(id, default)).StatusCode);
            var bulk = Assert.IsType<OkObjectResult>(await web.ApproveAll(default));
            Assert.Equal(0, System.Text.Json.JsonSerializer.SerializeToElement(bulk.Value).GetProperty("approved").GetInt32());
            Assert.Equal(1, wom.Writes); // Only the original lost-response PUT.
            Assert.Equal("Brassican", owner.CurrentRank);
        }
        await AssertBlocked(review.CandidateId!.Value);
        Assert.IsType<OkResult>(await web.Dismiss(review.CandidateId.Value, default));
        var replacement = new PromotionCandidate
        {
            PlayerId = owner.Id, OldRank = "Brassican", NewRank = "Commander",
            CandidateType = PromotionCandidateType.needs_wom_rank_update, WomRoleAtEvaluation = "Brassican"
        };
        next.Add(replacement);
        await next.SaveChangesAsync();
        await AssertBlocked(replacement.Id);

        owner.ManualPetOverride = 10;
        owner.EligibleRank = "Captain";
        var earned = new PromotionCandidate
        {
            PlayerId = owner.Id, OldRank = "Brassican", NewRank = "Captain",
            CandidateType = PromotionCandidateType.needs_wom_rank_update, WomRoleAtEvaluation = "Brassican"
        };
        next.Add(earned);
        await next.SaveChangesAsync();
        await AssertBlocked(earned.Id);
        wom.Role = "Captain";
        Assert.IsType<OkObjectResult>(await web.Approve(earned.Id, default));
        Assert.Equal("Captain", owner.CurrentRank);
        Assert.Equal(1, wom.Writes);
        Assert.Equal("DONE", (await next.LifecycleEvents.AsNoTracking().SingleAsync(e =>
            e.EventType == PromotionWomRecovery.ReconciledEvent)).Status);
    }

    [Theory]
    [InlineData("transfer")]
    [InlineData("name")]
    [InlineData("target")]
    [InlineData("start")]
    public async Task Closed_intent_still_binds_the_original_proposal_after_manual_retirement(string change)
    {
        await using var db = Memory();
        var (wom, review) = await OpenHoldAsync(db, captain: change == "start");
        wom.Role = "Captain";
        Assert.True((await new PromotionWomRecovery(db, wom).ReconcileAsync(
            review.AttemptId, review.ReviewVersion!, "operator", default)).Reconciled);
        if (change == "transfer")
        {
            var previous = new Player { Username = "Previous", Status = PlayerStatus.MISSING_PENDING_REVIEW };
            db.Add(previous);
            await db.SaveChangesAsync();
            var version = (await ReviewCases.ReadAsync(db, default)).Get(review.OwnerId)!.Version;
            var moved = await new MergeReviewService(db, wom).ManualReassignAsync(
                review.OwnerId, previous.Username, "operator", "web-manual", default, version);
            Assert.True(moved.Success, moved.Message);
        }
        var owner = await db.Players.SingleAsync();
        var card = await db.PromotionCandidates.SingleAsync();
        if (change == "name") owner.Username = "Different";
        if (change == "start") owner.CurrentRank = card.OldRank = "Commander";
        if (change == "target")
        {
            owner.ManualPetOverride = 10;
            owner.EligibleRank = card.NewRank = "Captain";
        }
        await db.SaveChangesAsync();
        Assert.True(await PromotionWomRecovery.RetireObservationsAsync(db, owner.Id, owner.Username, null, default));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        wom.Role = "Brassican";
        var before = wom.Reads;
        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await Web(db, wom).Approve(card.Id, default)).StatusCode);
        Assert.Equal(before, wom.Reads);
        Assert.Equal(1, wom.Writes);

        // Retired proof is specific to the old candidate, not a name blacklist.
        Assert.IsType<OkResult>(await Web(db, wom).Dismiss(card.Id, default));
        var replacement = new PromotionCandidate
        {
            PlayerId = owner.Id, OldRank = owner.CurrentRank, NewRank = owner.EligibleRank,
            CandidateType = PromotionCandidateType.needs_wom_rank_update, WomRoleAtEvaluation = "Brassican"
        };
        db.Add(replacement);
        await db.SaveChangesAsync();
        Assert.IsType<OkObjectResult>(await Web(db, wom).Approve(replacement.Id, default));
        Assert.Equal(2, wom.Writes);
    }

    [Theory]
    [InlineData("Commander")]
    [InlineData("Captain")]
    public async Task A_lagging_role_cannot_replay_a_reconciled_attempt_even_from_a_new_card(string observed)
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new TrackerDbContext(options);
        var (wom, review) = await OpenHoldAsync(db);
        wom.Role = observed;
        var resolved = await new PromotionWomRecovery(db, wom).ReconcileAsync(
            review.AttemptId, review.ReviewVersion!, "operator", default);
        Assert.True(resolved.Reconciled);
        await using var restarted = new TrackerDbContext(options);
        var web = Web(restarted, wom);
        wom.Role = "Brassican";
        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await web.Approve(review.CandidateId!.Value, default)).StatusCode);
        Assert.IsType<OkResult>(await web.Dismiss(review.CandidateId.Value, default));
        var replacement = new PromotionCandidate
        {
            PlayerId = review.OwnerId, OldRank = "Brassican", NewRank = "Commander",
            CandidateType = PromotionCandidateType.needs_wom_rank_update, WomRoleAtEvaluation = "Brassican"
        };
        restarted.Add(replacement);
        await restarted.SaveChangesAsync();
        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await web.Approve(replacement.Id, default)).StatusCode);
        if (observed == "Captain")
        {
            wom.Role = "Commander"; // Even an exact, but lower, replacement cannot consume this observation.
            Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await web.Approve(replacement.Id, default)).StatusCode);
        }
        var player = await restarted.Players.SingleAsync();
        Assert.Equal("Brassican", player.CurrentRank);
        player.ManualPetOverride = 10;
        await restarted.SaveChangesAsync();
        wom.PassiveRole = "Brassican";
        await new TrackerSyncService(restarted, new Stats(), wom).ProcessPlayerAsync(player.Id, default);
        var next = await restarted.PromotionCandidates.SingleAsync(c => c.NewRank == "Captain");
        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await web.Approve(next.Id, default)).StatusCode);
        Assert.Equal(1, wom.Writes);
        Assert.True(await restarted.LifecycleEvents.AnyAsync(e =>
            e.EventType == PromotionWomRecovery.ReconciledEvent && e.Status == "OPEN"));
        wom.Role = observed;
        Assert.IsType<OkObjectResult>(await web.Approve(next.Id, default));
        Assert.Equal(observed == "Captain" ? 1 : 2, wom.Writes);
        Assert.Equal("Captain", player.CurrentRank);
        Assert.False(await restarted.LifecycleEvents.AnyAsync(e =>
            e.EventType == PromotionWomRecovery.ReconciledEvent && e.Status == "OPEN"));
    }

    [Fact]
    public async Task Confirming_one_observation_cannot_erase_a_second_unresolved_attempt()
    {
        await using var db = Memory();
        var (wom, first) = await OpenHoldAsync(db);
        var other = new LifecycleEvent
        {
            PlayerId = first.OwnerId, EventType = Attempt, MetadataJson = JsonUtil.Serialize(new
            {
                CandidateId = 55, PlayerId = first.OwnerId, Player = first.AttemptedName, OldRank = "Brassican",
                RequestedRole = "Captain", Outcome = "Acknowledged", HttpStatus = 200
            })
        };
        db.Add(other);
        await db.SaveChangesAsync();
        var recovery = new PromotionWomRecovery(db, wom);
        wom.Role = "Commander";
        Assert.False((await recovery.ReconcileAsync(other.Id, first.ReviewVersion!, "wrong", default)).Reconciled);
        Assert.True((await recovery.ReconcileAsync(first.AttemptId, first.ReviewVersion!, "operator", default)).Reconciled);
        Assert.True(await PromotionApprovalService.HasUnresolvedWomAttemptAsync(db, first.OwnerId, "Test Player", default));
        var outstanding = Assert.Single(await recovery.ListAsync(default));
        Assert.Equal(other.Id, outstanding.AttemptId);
        Assert.False((await recovery.ReconcileAsync(other.Id, outstanding.ReviewVersion!, "operator", default)).Reconciled);
        wom.Role = "Captain";
        Assert.True((await recovery.ReconcileAsync(other.Id, outstanding.ReviewVersion!, "operator", default)).Reconciled);
        Assert.False(await PromotionApprovalService.HasUnresolvedWomAttemptAsync(db, first.OwnerId, "Test Player", default));
        Assert.Equal(1, wom.Writes);
    }

    [Theory]
    [InlineData("Brassican")]
    [InlineData("Member")]
    [InlineData("Imp")]
    [InlineData("Short_Green_Guy")]
    [InlineData("unknown")]
    [InlineData(null)]
    public async Task An_orphan_needs_a_fresh_unambiguous_role_at_or_above_target(string? role)
    {
        await using var db = Memory();
        var (wom, review) = await OpenHoldAsync(db);
        var recovery = new PromotionWomRecovery(db, wom);
        db.Remove(await db.PromotionCandidates.SingleAsync());
        await db.SaveChangesAsync();
        wom.Role = role;
        Assert.False((await recovery.ReconcileAsync(review.AttemptId, review.ReviewVersion!, "operator", default)).Reconciled);
        Assert.True(await PromotionApprovalService.HasUnresolvedWomAttemptAsync(db, review.OwnerId, "Test-Player", default));
        Assert.Equal("OPEN", (await db.LifecycleEvents.AsNoTracking().SingleAsync()).Status);
        wom.Role = "Commander";
        wom.OnRead = name => { Assert.Equal("Test_Player", name); return Task.CompletedTask; };
        Assert.True((await recovery.ReconcileAsync(review.AttemptId, review.ReviewVersion!, "operator", default)).Reconciled);
        Assert.False(await PromotionApprovalService.HasUnresolvedWomAttemptAsync(db, review.OwnerId, "Test-Player", default));
        Assert.Equal(1, wom.Writes);
        Assert.Empty(await db.PromotionCandidates.ToArrayAsync());
        Assert.Equal("Brassican", (await db.Players.AsNoTracking().SingleAsync()).CurrentRank);
    }

    [Theory]
    [InlineData("collision")]
    [InlineData("reserved")]
    [InlineData("changed-name")]
    [InlineData("changed-evidence")]
    [InlineData("transfer")]
    public async Task Changed_evidence_during_verification_cannot_release_an_attempt(string change)
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new TrackerDbContext(options);
        await using var concurrent = new TrackerDbContext(options);
        var (wom, review) = await OpenHoldAsync(db);
        var recovery = new PromotionWomRecovery(db, wom);
        wom.OnRead = async _ =>
        {
            var player = await concurrent.Players.SingleAsync();
            var attempt = await concurrent.LifecycleEvents.SingleAsync();
            if (change == "collision") concurrent.Add(new Player { Username = "test-player" });
            if (change == "reserved") concurrent.Add(new LifecycleEvent
            {
                PlayerId = 99, EventType = "MERGE_SUGGESTED", MetadataJson = """{"SuggestedPrevious":"test-player"}"""
            });
            if (change == "changed-name") player.Username = "Different";
            if (change == "changed-evidence") attempt.MetadataJson = attempt.MetadataJson.Replace("Commander", "Captain");
            if (change == "transfer")
            {
                player.Username = "Different";
                var other = new Player { Username = "Test_Player", Status = PlayerStatus.ACTIVE };
                concurrent.Add(other);
                await concurrent.SaveChangesAsync();
                attempt.PlayerId = other.Id;
            }
            await concurrent.SaveChangesAsync();
        };

        wom.Role = "General";
        Assert.False((await recovery.ReconcileAsync(review.AttemptId, review.ReviewVersion!, "operator", default)).Reconciled);
        Assert.Equal(1, wom.Writes);
        var current = Assert.Single(await recovery.ListAsync(default));
        if (change == "changed-evidence") Assert.NotEqual(review.ReviewVersion, current.ReviewVersion);
        else Assert.Null(current.ReviewVersion);
        Assert.False(await db.LifecycleEvents.AnyAsync(e => e.EventType == PromotionWomRecovery.ReconciledEvent));
    }

    [PostgresFact]
    public async Task Transfer_needs_the_entire_receipt_chain_for_this_attempt_and_does_not_depend_on_the_card()
    {
        await using var cluster = new DisposablePostgres();
        await cluster.StartAsync();
        await using var db = await cluster.OpenAsync();
        await db.Database.MigrateAsync();
        var (wom, displayed) = await OpenHoldAsync(db);
        var recovery = new PromotionWomRecovery(db, wom);
        var raw = (await db.LifecycleEvents.AsNoTracking().SingleAsync()).MetadataJson;
        var candidate = await db.PromotionCandidates.SingleAsync();
        var merge = new MergeReviewService(db, wom);
        foreach (var name in new[] { "Older", "Oldest" })
        {
            var previous = new Player { Username = name, Status = PlayerStatus.MISSING_PENDING_REVIEW };
            db.Add(previous);
            await db.SaveChangesAsync();
            var version = (await ReviewCases.ReadAsync(db, default)).Get(displayed.OwnerId)!.Version;
            var transferred = await merge.ManualReassignAsync(displayed.OwnerId, name, "operator", "web", default, version);
            Assert.True(transferred.Success, transferred.Message);
            Assert.False((await recovery.ReconcileAsync(displayed.AttemptId, displayed.ReviewVersion!, "stale", default)).Reconciled);
            displayed = Assert.Single(await recovery.ListAsync(default));
            Assert.Equal(previous.Id, displayed.OwnerId);
            Assert.NotNull(displayed.ReviewVersion);
            if (name == "Older")
            {
                // A transferred card must not write or reconcile for its old owner.
                Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await Web(db, wom).Approve(candidate.Id, default)).StatusCode);
                Assert.IsType<OkResult>(await Web(db, wom).Dismiss(candidate.Id, default));
                db.Remove(candidate);
                await db.SaveChangesAsync();
            }
        }
        Assert.Equal(2, displayed.TransferReceiptIds.Length);
        var first = await db.LifecycleEvents.SingleAsync(e => e.Id == displayed.TransferReceiptIds[0]);
        var receipt = first.MetadataJson;
        var broken = JsonNode.Parse(receipt)!;
        broken["TransferredWomAttemptIds"] = new JsonArray(displayed.AttemptId + 999);
        first.MetadataJson = broken.ToJsonString();
        await db.SaveChangesAsync();
        Assert.Null(Assert.Single(await recovery.ListAsync(default)).ReviewVersion);
        broken = JsonNode.Parse(receipt)!;
        broken["TransferredPlayerId"] = displayed.OwnerId;
        first.MetadataJson = broken.ToJsonString();
        await db.SaveChangesAsync();
        Assert.Null(Assert.Single(await recovery.ListAsync(default)).ReviewVersion);
        first.MetadataJson = receipt;
        await db.SaveChangesAsync();

        await using var restarted = await cluster.OpenAsync();
        wom.Role = "Commander";
        wom.OnRead = name => { Assert.Equal("Test_Player", name); return Task.CompletedTask; };
        var accepted = await new PromotionWomRecovery(restarted, wom).ReconcileAsync(
            displayed.AttemptId, displayed.ReviewVersion!, "verifier", default);
        Assert.True(accepted.Reconciled, accepted.Details);
        Assert.Equal(1, wom.Writes);
        Assert.False(await PromotionApprovalService.HasUnresolvedWomAttemptAsync(db, displayed.OwnerId, "test-player", default));
        var original = await db.LifecycleEvents.AsNoTracking().SingleAsync(e => e.Id == displayed.AttemptId);
        Assert.Equal(raw, original.MetadataJson);
        Assert.Equal("DONE", original.Status);
        Assert.Single(await db.LifecycleEvents.Where(e => e.EventType == PromotionWomRecovery.ReconciledEvent).ToArrayAsync());
    }

    [PostgresFact]
    public async Task Concurrent_reconciliation_after_a_restart_checks_again_under_the_player_lock()
    {
        await using var cluster = new DisposablePostgres();
        await cluster.StartAsync();
        await using var db = await cluster.OpenAsync();
        await db.Database.MigrateAsync();
        var (wom, review) = await OpenHoldAsync(db);
        await using var second = await cluster.OpenAsync();
        await using var observer = await cluster.OpenAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        wom.Role = "Commander";
        wom.OnRead = _ => { entered.TrySetResult(); return release.Task.WaitAsync(limit.Token); };
        Task<WomReconciliationResult> Confirm(TrackerDbContext session) =>
            new PromotionWomRecovery(session, wom).ReconcileAsync(review.AttemptId, review.ReviewVersion!, "operator", limit.Token);
        var firstResult = Confirm(db);
        await entered.Task.WaitAsync(limit.Token);
        var secondResult = Confirm(second);
        try
        {
            var firstPid = ((Npgsql.NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
            var secondPid = ((Npgsql.NpgsqlConnection)second.Database.GetDbConnection()).ProcessID;
            while (!await observer.Database.SqlQuery<bool>(
                       $"SELECT {firstPid} = ANY(pg_blocking_pids({secondPid})) AS \"Value\"").SingleAsync(limit.Token))
            {
                Assert.False(secondResult.IsCompleted);
                await Task.Delay(20, limit.Token);
            }
        }
        finally { release.TrySetResult(); }
        Assert.True((await firstResult).Reconciled);
        Assert.False((await secondResult).Reconciled);
        Assert.Equal(2, wom.Reads); // Initial approval plus just one reconciliation.
        Assert.Equal(1, wom.Writes);
        Assert.Equal(1, await observer.LifecycleEvents.CountAsync(e => e.EventType == PromotionWomRecovery.ReconciledEvent));
    }

    private static async Task<(Wom, WomAttemptReview)> OpenHoldAsync(TrackerDbContext db, bool captain = false)
    {
        var id = await SeedAsync(db, "Test_Player");
        if (captain)
        {
            var player = await db.Players.SingleAsync();
            player.ManualPetOverride = 10;
            player.EligibleRank = (await db.PromotionCandidates.SingleAsync()).NewRank = "Captain";
            await db.SaveChangesAsync();
        }
        var wom = new Wom { Timeout = true };
        Assert.Equal(503, Assert.IsAssignableFrom<ObjectResult>(await Web(db, wom).Approve(id, default)).StatusCode);
        wom.Timeout = false;
        db.ChangeTracker.Clear();
        var review = Assert.Single(await new PromotionWomRecovery(db, wom).ListAsync(default));
        Assert.Equal("Unknown", review.Outcome);
        Assert.NotNull(review.ReviewVersion);
        return (wom, review);
    }
}
