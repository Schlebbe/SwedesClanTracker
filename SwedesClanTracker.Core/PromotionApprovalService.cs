using Microsoft.EntityFrameworkCore;

namespace SwedesClanTracker.Core;

public interface IPromotionApprovalService
{
    Task<PromotionApprovalResult> ApproveAsync(
        PromotionCandidate candidate,
        Player player,
        string handledBy,
        string source,
        CancellationToken ct,
        Action<PromotionApprovalResult>? recordApproval = null);

    Task<bool> DismissAsync(PromotionCandidate candidate, Action recordDismissal, CancellationToken ct);
}

public sealed record PromotionApprovalResult(
    bool Approved,
    bool Retryable,
    PromotionCandidateType CandidateType,
    string Details,
    WomRoleUpdateResult? WomUpdate = null);

public sealed class PromotionApprovalService(
    TrackerDbContext db,
    IWiseOldManClient wiseOldManClient) : IPromotionApprovalService
{
    private static readonly TimeSpan WomApprovalTimeout = TimeSpan.FromSeconds(10);

    public async Task<PromotionApprovalResult> ApproveAsync(
        PromotionCandidate candidate,
        Player player,
        string handledBy,
        string source,
        CancellationToken ct,
        Action<PromotionApprovalResult>? recordApproval = null)
    {
        return await WithDecisionLockAsync(candidate, async () =>
        {
            var rejection = await CheckEligibilityAsync(candidate, player, ct);
            if (rejection is not null)
            {
                return new PromotionApprovalResult(false, false, candidate.CandidateType, rejection);
            }

            var result = await ApplyAsync(candidate, player, handledBy, source, ct);
            if (result.Approved)
            {
                // Both adapters stage their own audit/card update in the same commit.
                recordApproval?.Invoke(result);
                await db.SaveChangesAsync(ct);
            }
            return result;
        }, ct);
    }

    public Task<bool> DismissAsync(PromotionCandidate candidate, Action recordDismissal, CancellationToken ct) =>
        WithDecisionLockAsync(candidate, async () =>
        {
            if (!await IsStillPendingAsync(candidate, ct)) return false;

            candidate.Status = PromotionStatus.DISMISSED;
            recordDismissal();
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);

    private async Task<T> WithDecisionLockAsync<T>(
        PromotionCandidate candidate, Func<Task<T>> decide, CancellationToken ct)
    {
        // API and Discord run in different processes. Serialize per player, even for
        // different cards, before re-reading the decision and making a bounded WOM call.
        if (!db.Database.IsNpgsql()) return await decide();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"""
            SELECT 1 FROM "Players" WHERE "Id" = {candidate.PlayerId} FOR UPDATE;
            SELECT 1 FROM "PromotionCandidates" WHERE "Id" = {candidate.Id} FOR UPDATE;
            """, ct);
        var result = await decide();
        await transaction.CommitAsync(ct);
        return result;
    }

    private async Task<bool> IsStillPendingAsync(PromotionCandidate candidate, CancellationToken ct) =>
        candidate.Status == PromotionStatus.PENDING && db.Entry(candidate).State == EntityState.Unchanged &&
        await db.PromotionCandidates.AnyAsync(x =>
            x.Id == candidate.Id && x.Status == PromotionStatus.PENDING &&
            x.PlayerId == candidate.PlayerId && x.OldRank == candidate.OldRank && x.NewRank == candidate.NewRank &&
            x.CandidateType == candidate.CandidateType && x.WomRoleAtEvaluation == candidate.WomRoleAtEvaluation, ct);

    private async Task<string?> CheckEligibilityAsync(PromotionCandidate candidate, Player player, CancellationToken ct)
    {
        if (candidate.PlayerId != player.Id || db.Entry(player).State != EntityState.Unchanged ||
            !await IsStillPendingAsync(candidate, ct))
            return "This promotion changed or was already handled. Refresh the queue.";

        // Approve-all and a Discord interaction can both hold tracked rows from
        // before another decision. Do not rely on EF identity resolution here.
        var username = player.Username;
        await db.Entry(player).ReloadAsync(ct);
        if (db.Entry(player).State == EntityState.Detached || player.Username != username ||
            player.Status != PlayerStatus.ACTIVE)
            return "The player changed or is not active. Refresh the queue.";

        if (!RankRules.IsExactKnownClanRankMatch(candidate.OldRank, player.CurrentRank) ||
            !RankRules.IsExactKnownClanRankMatch(candidate.NewRank, player.EligibleRank) ||
            RankRules.RankOrder(candidate.NewRank) <= RankRules.RankOrder(player.CurrentRank))
            return "The proposed rank change is no longer a current upward promotion. Refresh the player.";

        var latest = await db.PlayerSnapshots.AsNoTracking()
            .Where(x => x.PlayerId == player.Id)
            .OrderByDescending(x => x.Timestamp)
            .ThenByDescending(x => x.Id)
            .FirstOrDefaultAsync(ct);
        if (latest is null) return "No accepted snapshot is available. Refresh the player.";

        // Web manual-pet edits can precede the next sync. Never mutate the accepted snapshot.
        latest.PetCount = player.ManualPetOverride ?? player.StoredPetCount;
        if (!RankRules.IsExactKnownClanRankMatch(RankEvaluator.Evaluate(latest).Rank, candidate.NewRank))
            return "The latest stats no longer support this promotion. Refresh the player.";

        if (await db.LifecycleEvents.AnyAsync(x =>
                x.Status == "OPEN" && x.EventType == "MERGE_ACTION_REQUIRED", ct))
        {
            var references = await MergeReviewPolicy.GetOpenReferencesAsync(db, ct);
            if (MergeReviewPolicy.ControlsPreviousIdentity(references, player.Id, player.Username) ||
                await db.LifecycleEvents.AnyAsync(x => x.PlayerId == player.Id &&
                    x.Status == "OPEN" && x.EventType == "MERGE_ACTION_REQUIRED", ct))
                return "Promotion paused while the rename review is open.";
        }

        return null;
    }

    private async Task<PromotionApprovalResult> ApplyAsync(
        PromotionCandidate candidate, Player player, string handledBy, string source, CancellationToken ct)
    {
        var candidateType = candidate.CandidateType;
        var womRoleBefore = candidate.WomRoleAtEvaluation;

        if (candidateType == PromotionCandidateType.unknown_wom_role)
        {
            var resolution = await ResolveUnknownCandidateAsync(candidate, player, ct);
            if (!resolution.Success)
            {
                return resolution.Result!;
            }

            candidateType = candidate.CandidateType;
            womRoleBefore = candidate.WomRoleAtEvaluation;
        }

        if (candidateType != RankRules.ClassifyPromotionCandidate(candidate.NewRank, womRoleBefore) ||
            RankRules.RankOrder(womRoleBefore ?? "") > RankRules.RankOrder(candidate.NewRank))
        {
            return new PromotionApprovalResult(false, false, candidateType,
                "The observed Wise Old Man role is higher or inconsistent with this promotion. Review the role separately.");
        }

        WomRoleUpdateResult? womUpdate = null;
        if (candidateType == PromotionCandidateType.needs_wom_rank_update)
        {
            womUpdate = await UpdateWomRoleAsync(player.Username, candidate.NewRank, ct);
            if (!womUpdate.Success)
            {
                await db.SaveChangesAsync(ct);
                return new PromotionApprovalResult(
                    Approved: false,
                    Retryable: IsRetryableWomFailure(womUpdate),
                    candidateType,
                    "Wise Old Man did not accept the required role update. The promotion remains pending and can be retried.",
                    womUpdate);
            }
        }

        player.CurrentRank = candidate.NewRank;
        await CloseOpenLifecycleEventsAsync(
            player.Id,
            ct,
            "WOM_RANK_MISMATCH_REQUIRED",
            "WOM_RANK_MISMATCH_IGNORED");

        var details = candidateType == PromotionCandidateType.wom_already_at_new_rank
            ? "Wise Old Man already matched the candidate when it was evaluated; database rank updated without a Wise Old Man request."
            : womUpdate?.Details ?? "Wise Old Man role update completed.";

        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = player.Id,
            EventType = "WOM_ROLE_UPDATE_APPLIED",
            MetadataJson = JsonUtil.Serialize(new
            {
                CandidateId = candidate.Id,
                Player = player.Username,
                RequestedRole = candidate.NewRank,
                PreviousWomRole = womRoleBefore,
                UpdatedRole = womUpdate?.UpdatedRole ?? womRoleBefore,
                Success = true,
                Skipped = candidateType == PromotionCandidateType.wom_already_at_new_rank,
                CandidateType = candidateType,
                HttpStatus = womUpdate?.HttpStatus ?? 0,
                WiseOldManPlayerId = womUpdate?.WomPlayerId,
                WiseOldManDisplayName = womUpdate?.DisplayName,
                Details = details,
                HandledBy = handledBy,
                Source = $"promotion-approval-{source}"
            }),
            Status = "DONE",
            CreatedAt = DateTimeOffset.UtcNow
        });

        candidate.Status = PromotionStatus.APPROVED;
        return new PromotionApprovalResult(
            Approved: true,
            Retryable: false,
            candidateType,
            details,
            womUpdate ?? new WomRoleUpdateResult(true, 0, details, womRoleBefore, null, null));
    }

    private async Task<(bool Success, PromotionApprovalResult? Result)> ResolveUnknownCandidateAsync(
        PromotionCandidate candidate,
        Player player,
        CancellationToken ct)
    {
        try
        {
            using var timeout = CreateWomTimeout(ct);
            var womRole = await wiseOldManClient.GetMemberRoleAsync(player.Username, timeout.Token);
            if (RankRules.RankOrder(womRole ?? "") > RankRules.RankOrder(candidate.NewRank))
            {
                return (false, new PromotionApprovalResult(false, false, candidate.CandidateType,
                    "The observed Wise Old Man role is higher than this promotion. Review the role separately."));
            }

            candidate.WomRoleAtEvaluation = NormalizeObservedRole(womRole);
            candidate.CandidateType = RankRules.ClassifyPromotionCandidate(candidate.NewRank, womRole);

            if (candidate.CandidateType == PromotionCandidateType.unknown_wom_role)
            {
                await db.SaveChangesAsync(ct);
                return (false, new PromotionApprovalResult(
                    Approved: false,
                    Retryable: false,
                    candidate.CandidateType,
                    "Wise Old Man returned no recognized clan role for this candidate. The promotion remains pending for review."));
            }

            return (true, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, new PromotionApprovalResult(
                Approved: false,
                Retryable: true,
                candidate.CandidateType,
                "Wise Old Man did not respond in time. The promotion remains pending and can be retried."));
        }
        catch (WiseOldManRateLimitException)
        {
            return (false, new PromotionApprovalResult(
                Approved: false,
                Retryable: true,
                candidate.CandidateType,
                "Wise Old Man is rate limited. The promotion remains pending and can be retried."));
        }
        catch (HttpRequestException)
        {
            return (false, new PromotionApprovalResult(
                Approved: false,
                Retryable: true,
                candidate.CandidateType,
                "Wise Old Man is currently unavailable. The promotion remains pending and can be retried."));
        }
    }

    private async Task<WomRoleUpdateResult> UpdateWomRoleAsync(
        string username,
        string role,
        CancellationToken ct)
    {
        using var timeout = CreateWomTimeout(ct);
        return await wiseOldManClient.UpdateMemberRoleAsync(username, role, timeout.Token);
    }

    private static CancellationTokenSource CreateWomTimeout(CancellationToken ct)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(WomApprovalTimeout);
        return timeout;
    }

    private static string? NormalizeObservedRole(string? role) =>
        string.IsNullOrWhiteSpace(role) ? null : RankRules.NormalizeRankName(role);

    private static bool IsRetryableWomFailure(WomRoleUpdateResult result) =>
        result.HttpStatus == 0 ||
        result.HttpStatus == 408 ||
        result.HttpStatus == 429 ||
        result.HttpStatus >= 500;

    private async Task CloseOpenLifecycleEventsAsync(int playerId, CancellationToken ct, params string[] eventTypes)
    {
        var events = await db.LifecycleEvents
            .Where(x => x.PlayerId == playerId && x.Status == "OPEN" && eventTypes.Contains(x.EventType))
            .ToListAsync(ct);
        foreach (var ev in events)
        {
            ev.Status = "DONE";
        }
    }
}
