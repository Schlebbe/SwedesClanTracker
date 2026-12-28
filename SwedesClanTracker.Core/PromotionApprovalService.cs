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
        Action<PromotionApprovalResult>? recordApproval = null,
        Func<CancellationToken, Task<bool>>? isCurrentDelivery = null);

    Task<bool> DismissAsync(PromotionCandidate candidate, Action recordDismissal, CancellationToken ct,
        Func<CancellationToken, Task<bool>>? isCurrentDelivery = null);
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
        Action<PromotionApprovalResult>? recordApproval = null,
        Func<CancellationToken, Task<bool>>? isCurrentDelivery = null)
    {
        return await WithDecisionLockAsync(candidate, async () =>
        {
            if (isCurrentDelivery is not null && !await isCurrentDelivery(ct))
                return new PromotionApprovalResult(false, false, candidate.CandidateType, ReviewCases.Stale);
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

    // Neither a mismatch action nor an explicit command is approval recovery.
    // The name can still have an open attempt after an ownership transfer.
    public static async Task<bool> HasUnresolvedWomAttemptAsync(
        TrackerDbContext db, int? playerId, string username, CancellationToken ct)
    {
        var pending = await PromotionWomAttempt.FindAsync(db, null, playerId, username, ct);
        return pending.RequiresVerification || pending.Error is not null;
    }

    public Task<bool> DismissAsync(PromotionCandidate candidate, Action recordDismissal, CancellationToken ct,
        Func<CancellationToken, Task<bool>>? isCurrentDelivery = null) =>
        WithDecisionLockAsync(candidate, async () =>
        {
            if (isCurrentDelivery is not null && !await isCurrentDelivery(ct)) return false;
            if (!await IsStillPendingAsync(candidate, ct)) return false;

            // Stale proposals can still be cleaned up without rechecking stats or WOM.
            // A live rename, however, owns both identities until its decision closes.
            var username = await db.Players.AsNoTracking().Where(x => x.Id == candidate.PlayerId)
                .Select(x => x.Username).SingleOrDefaultAsync(ct);
            if (username is null || await MergeReviewPolicy.BlocksPromotionAsync(db, candidate.PlayerId, username, ct))
                return false;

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

    private async Task<string?> CheckEligibilityAsync(
        PromotionCandidate candidate, Player player, CancellationToken ct, bool verifyingWom = false)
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
        latest.PetCount = RankRules.EffectivePetCount(player.StoredPetCount, player.ManualPetOverride);
        if (!RankRules.IsExactKnownClanRankMatch(RankEvaluator.Evaluate(latest).Rank, candidate.NewRank))
            return "The latest stats no longer support this promotion. Refresh the player.";

        if (verifyingWom || candidate.CandidateType != PromotionCandidateType.wom_already_at_new_rank)
        {
            var subject = (await ReviewCases.ReadAsync(db, ct)).WomRoleSubject(player.Username);
            if (subject.Ambiguous || subject.Owner?.Id != player.Id)
                return "Multiple or changed tracker identities match this Wise Old Man name. Verify the player before retrying.";
            if (subject.Reserved) return "Promotion paused while the rename review is open.";
        }

        if (await MergeReviewPolicy.BlocksPromotionAsync(db, player.Id, player.Username, ct))
            return "Promotion paused while the rename review is open.";

        return null;
    }

    private async Task<PromotionApprovalResult> ApplyAsync(
        PromotionCandidate candidate, Player player, string handledBy, string source, CancellationToken ct)
    {
        var womRoleBefore = candidate.WomRoleAtEvaluation;
        // Older proposals recorded a higher WOM rank as needing a role update.
        var candidateType = RankRules.IsWomRankAbove(womRoleBefore, candidate.NewRank)
            ? PromotionCandidateType.wom_already_at_new_rank
            : candidate.CandidateType;

        if (candidateType != RankRules.ClassifyPromotionCandidate(candidate.NewRank, womRoleBefore))
        {
            return new PromotionApprovalResult(false, false, candidateType,
                "The observed Wise Old Man role is inconsistent with this promotion. Review the role separately.");
        }

        // A stored role at or above the target is a local-only decision. Every path
        // that may change WOM (including retries) must first obtain a current role.
        var databaseOnly = candidateType == PromotionCandidateType.wom_already_at_new_rank;
        var pending = await PromotionWomAttempt.FindAsync(db, candidate, player, ct);
        if (pending.Error is not null) return new(false, false, candidateType, pending.Error);
        var storedMatch = databaseOnly && !pending.RequiresVerification;
        LifecycleEvent? write = null;
        WomRoleUpdateResult? womUpdate = null;
        var ignored = await db.LifecycleEvents.AsNoTracking().Where(x => x.PlayerId == player.Id &&
            x.EventType == OutsidePlayers.IgnoredEventType && x.Status == "OPEN").ToListAsync(ct);
        bool IsOutside() => ignored.Any(x => OutsidePlayers.Covers(x, womRoleBefore));
        if (!storedMatch)
        {
            // Share the existing approval budget across the read and possible PUT.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(WomApprovalTimeout);
            var observation = await ReadFreshRoleAsync(player.Username, candidateType, timeout.Token, ct);
            if (observation.Error is not null) return observation.Error;

            var check = observation.Check!;
            womRoleBefore = check.Role;
            candidateType = RankRules.ClassifyPromotionCandidate(candidate.NewRank, womRoleBefore);
            if (!check.CanWrite)
                return new(false, false, candidate.CandidateType,
                    "The current Wise Old Man role is missing or protected. Check the roster before approving.");
            // Only individual decisions may replace Member. Use the fresh
            // observation, not the role stored when the proposal was created.
            if (RankRules.IsWomMember(womRoleBefore))
            {
                if (source is not ("web" or "discord"))
                    return new(false, false, candidate.CandidateType,
                        "Wise Old Man shows Member. Review this player and approve the promotion individually.");
                // Member cannot verify even a Brassican floor, despite both sorting at zero.
                if (pending.RequiresVerification)
                    return new(false, false, candidate.CandidateType,
                        "Member does not verify a previously recorded clan rank. Check the Wise Old Man roster first.");
            }
            if (pending.ObservedFloor is int floor && RankRules.RankOrder(womRoleBefore!) < floor)
                return new(false, false, candidate.CandidateType,
                    "Wise Old Man shows a lower role than the admin verified. Check the roster before using a separate role action.");
            // Normally a higher rank just means there is nothing to write. After an
            // unresolved tracker write it may be that write, so keep the hold.
            if (pending.RequiresVerification && RankRules.IsWomRankAbove(womRoleBefore, candidate.NewRank))
                return new(false, false, candidate.CandidateType,
                    "Wise Old Man shows a higher role after an unresolved role update. Verify that update before approving.");

            // Lifecycle inserts do not require the player's lock. A rename can
            // become actionable while the fresh roster request is in flight.
            var rejection = await CheckEligibilityAsync(candidate, player, ct, pending.RequiresVerification);
            if (rejection is not null) return new(false, false, candidate.CandidateType, rejection);

            ct.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested) return Unavailable(candidate.CandidateType, "The role check timed out.");
            // The next in-game sync would only turn a rank for an outside player back into Member.
            if (candidateType == PromotionCandidateType.needs_wom_rank_update && !IsOutside())
            {
                // A recovery read can invalidate a database-only proposal,
                // never grant permission for a provider write.
                if (databaseOnly)
                    return new(false, false, candidate.CandidateType,
                        "This promotion is database only. Verify the current Wise Old Man role and refresh the proposal.");
                if (pending.BlocksWrite(womRoleBefore))
                    return new(false, false, candidateType, PromotionWomAttempt.Verify);

                var attempt = new PromotionWomAttempt(candidate.Id, player.Id, player.Username,
                    candidate.OldRank, candidate.NewRank, womRoleBefore, handledBy, source, AttemptKey: Guid.NewGuid());
                bool inserting = false, dispatchStarted = false;
                try
                {
                    // Commit evidence outside the approval transaction. Never release
                    // the row locks to persist the intent or reuse their connection.
                    await using var journal = db.CreatePromotionJournal();
                    if (db.Database.IsNpgsql())
                    {
                        if (System.Transactions.Transaction.Current is not null ||
                            ReferenceEquals(db.Database.GetDbConnection(), journal.Database.GetDbConnection()))
                            return Unavailable(candidateType, "An independent role-write record is unavailable.");
                        await journal.Database.OpenConnectionAsync(timeout.Token);
                    }
                    inserting = true;
                    write = await attempt.StartAsync(journal, timeout.Token);
                    rejection = await CheckEligibilityAsync(candidate, player, ct, pending.RequiresVerification);
                    if (rejection is not null || timeout.IsCancellationRequested)
                    {
                        await attempt.RecordAsync(journal, write, null);
                        ct.ThrowIfCancellationRequested();
                        return rejection is null ? Unavailable(candidateType, "The role check timed out. No update was sent.") :
                            new(false, false, candidateType, rejection);
                    }

                    // From here even a timeout while recording the response may
                    // follow an applied PUT. Never compensate it as NotSent.
                    dispatchStarted = true;
                    womUpdate = await check.UpdateAsync(candidate.NewRank, timeout.Token);
                    await attempt.RecordAsync(journal, write, womUpdate);
                    ct.ThrowIfCancellationRequested();
                }
                catch (Exception ex) when (PromotionWomAttempt.IsTimeout(ex))
                {
                    var possibleDispatch = dispatchStarted && womUpdate?.NotSent != true;
                    var closed = !inserting || (!possibleDispatch && await attempt.TryCloseUnsentAsync(db));
                    ct.ThrowIfCancellationRequested();
                    if (possibleDispatch)
                        return Unavailable(candidateType, "Confirmation timed out. Wise Old Man may have changed. Verify the roster first.");
                    return Unavailable(candidateType, "The role-write record timed out. No update was sent." +
                        (closed ? "" : " If a hold remains, check /api/promotions/wom-attempts."));
                }
                if (!womUpdate.Success)
                    return new(false, IsRetryableWomFailure(womUpdate), candidateType,
                        "Wise Old Man did not confirm the role update. The promotion remains pending. Retry to recheck the role.",
                        womUpdate);
            }

            // Resolve legacy unknowns, but keep known evaluation evidence intact.
            // The action event below records what actually determined this decision.
            if (candidate.CandidateType == PromotionCandidateType.unknown_wom_role)
            {
                candidate.WomRoleAtEvaluation = womRoleBefore;
                candidate.CandidateType = candidateType;
            }
        }

        player.CurrentRank = candidate.NewRank;
        // A higher WOM rank still differs from the new standing. Keep the admin's
        // ignore; sync reopens an unignored mismatch with the current ranks.
        var womStaysHigher = RankRules.IsWomRankAbove(womRoleBefore, candidate.NewRank);
        var outside = IsOutside();
        await CloseOpenLifecycleEventsAsync(player.Id, ct, womStaysHigher || outside
            ? ["WOM_RANK_MISMATCH_REQUIRED"]
            : ["WOM_RANK_MISMATCH_REQUIRED", "WOM_RANK_MISMATCH_IGNORED"]);

        var details = womUpdate?.Details ?? (outside
            ? "Marked as outside the in-game clan. Database rank updated; Wise Old Man was left unchanged."
            : womStaysHigher
            ? "Wise Old Man already shows a higher rank. Database rank updated; Wise Old Man was left unchanged."
            : storedMatch
            ? "Wise Old Man already matched the candidate when it was evaluated; database rank updated without a Wise Old Man request."
            : "A fresh Wise Old Man check matched the target. Database rank updated without a role write.");

        // Close only exact attempt matches and observations the tracker has
        // caught up to. The prior actor and outcome remain separate.
        foreach (var previous in pending.Matching) previous.Status = "DONE";
        var applied = write ?? new LifecycleEvent { PlayerId = player.Id };
        if (write is null) db.Add(applied);
        else db.Attach(applied);
        applied.EventType = "WOM_ROLE_UPDATE_APPLIED";
        applied.Status = "DONE";
        applied.CreatedAt = DateTimeOffset.UtcNow;
        applied.MetadataJson = JsonUtil.Serialize(new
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
        });

        candidate.Status = PromotionStatus.APPROVED;
        return new PromotionApprovalResult(
            Approved: true,
            Retryable: false,
            candidateType,
            details,
            womUpdate ?? (pending.RequiresVerification ? null : new WomRoleUpdateResult(true, 0, details, womRoleBefore, null, null)));
    }

    private async Task<(WomRoleCheck? Check, PromotionApprovalResult? Error)> ReadFreshRoleAsync(
        string username, PromotionCandidateType type, CancellationToken timeout, CancellationToken ct)
    {
        try
        {
            return (await wiseOldManClient.CheckRoleForUpdateAsync(username, timeout), null);
        }
        catch (Exception ex) when (PromotionWomAttempt.IsTimeout(ex))
        {
            ct.ThrowIfCancellationRequested();
            return (null, Unavailable(type, "Wise Old Man did not respond in time."));
        }
        catch (WiseOldManRateLimitException)
        {
            return (null, Unavailable(type, "Wise Old Man is rate limited."));
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or NotSupportedException)
        {
            return (null, Unavailable(type, "A fresh Wise Old Man role could not be verified."));
        }
    }

    private static PromotionApprovalResult Unavailable(PromotionCandidateType type, string reason) =>
        new(false, true, type, $"{reason} The promotion remains pending and can be retried.");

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
