using Microsoft.EntityFrameworkCore;

namespace SwedesClanTracker.Core;

public interface IMergeReviewService
{
    Task<MergeActionResult> ConfirmSuggestedAsync(int newPlayerId, string handledBy, string source, CancellationToken ct, string? reviewVersion);
    Task<MergeActionResult> ReassignAsync(int newPlayerId, string previousUsername, string handledBy, string source, CancellationToken ct, string? reviewVersion, string? previousVersion = null);
    Task<MergeActionResult> ManualReassignAsync(int newPlayerId, string previousUsername, string handledBy, string source, CancellationToken ct, string? reviewVersion = null);
    Task<MergeActionResult> AbortAsync(int newPlayerId, string handledBy, string source, CancellationToken ct, string? reviewVersion);
    /// <summary>
    /// Merges a rename whose identity was already checked on Temple. Never writes to
    /// Wise Old Man: removing an old name there stays a separate decision.
    /// </summary>
    Task<MergeActionResult> CompleteVerifiedRenameAsync(int newPlayerId, int previousPlayerId, string handledBy, string source, CancellationToken ct) =>
        throw new NotSupportedException("Verified renames are not supported by this service.");
}

public record MergeActionResult(bool Success, string Message, bool Stale = false)
{
    public static MergeActionResult Changed => new(false, ReviewCases.Stale, true);
}

public class MergeReviewService(TrackerDbContext db, IWiseOldManClient wiseOldManClient) : IMergeReviewService
{
    public Task<MergeActionResult> ConfirmSuggestedAsync(int newPlayerId, string handledBy, string source, CancellationToken ct, string? reviewVersion) =>
        ApplyAsync(newPlayerId, null, "confirm", handledBy, source, ct, reviewVersion);

    public Task<MergeActionResult> ReassignAsync(int newPlayerId, string previousUsername, string handledBy, string source, CancellationToken ct, string? reviewVersion, string? previousVersion = null) =>
        ApplyAsync(newPlayerId, previousUsername, "reassign", handledBy, source, ct, reviewVersion, previousVersion);

    public Task<MergeActionResult> ManualReassignAsync(int newPlayerId, string previousUsername, string handledBy, string source, CancellationToken ct, string? reviewVersion = null) =>
        ApplyAsync(newPlayerId, previousUsername, "manual-reassign", handledBy, source, ct, reviewVersion);

    public Task<MergeActionResult> AbortAsync(int newPlayerId, string handledBy, string source, CancellationToken ct, string? reviewVersion) =>
        ApplyAsync(newPlayerId, null, "abort", handledBy, source, ct, reviewVersion);

    public async Task<MergeActionResult> CompleteVerifiedRenameAsync(int newPlayerId, int previousPlayerId, string handledBy, string source, CancellationToken ct)
    {
        var cases = await ReviewCases.ReadAsync(db, ct);
        if (cases.Get(newPlayerId) is not { MergeRequiredId: not null } review || cases.Get(previousPlayerId) is not { } previous)
            return MergeActionResult.Changed;
        // The stats matcher may have suggested someone else for the same new name.
        var action = review.SuggestedPrevious?.Id == previousPlayerId ? "confirm" : "reassign";
        return await ApplyAsync(newPlayerId, previous.Player.Username, action, handledBy, source, ct,
            review.Version, previous.Version, cleanUpWom: false);
    }

    private async Task<MergeActionResult> ApplyAsync(int newPlayerId, string? previousUsername, string action,
        string handledBy, string source, CancellationToken ct, string? reviewVersion, string? previousVersion = null,
        bool cleanUpWom = true)
    {
        // Resolve IDs only to choose the locks. Never re-target a name after waiting.
        var initial = await ReviewCases.ReadAsync(db, ct);
        var displayed = initial.Get(newPlayerId);
        if (displayed is null || !displayed.Matches(reviewVersion) ||
            (action != "manual-reassign" && !displayed.MergeRequiredId.HasValue))
            return MergeActionResult.Changed;
        var target = displayed.SuggestedPrevious;
        if (action is "reassign" or "manual-reassign")
        {
            if (string.IsNullOrWhiteSpace(previousUsername)) return new(false, "Previous username is required.");
            target = initial.Find(previousUsername);
            if (target is null) return previousVersion is not null ? MergeActionResult.Changed :
                new(false, $"Previous player '{previousUsername}' was not found or is ambiguous.");
        }
        if (target is null && action != "abort") return new(false, "No suggested previous player was found.");
        var ids = new[] { newPlayerId, target?.Id, displayed.SuggestedPrevious?.Id }.OfType<int>().Distinct().ToArray();
        await using var tx = await ReviewCases.LockAsync(db, ct, ids);
        var cases = await ReviewCases.ReadAsync(db, ct);
        var review = cases.Get(newPlayerId);
        if (review is null || !review.Matches(displayed.Version) || cases.IsControlled(review.Player) ||
            review.Player.Status == PlayerStatus.REMOVED_CONFIRMED) return MergeActionResult.Changed;

        var newPlayer = await db.Players.SingleOrDefaultAsync(x => x.Id == newPlayerId, ct);
        if (newPlayer is null || newPlayer.Status != review.Player.Status || newPlayer.Username != review.Player.Username)
            return MergeActionResult.Changed;
        var previous = review.SuggestedPrevious is null ? null :
            await db.Players.SingleOrDefaultAsync(x => x.Id == review.SuggestedPrevious.Id, ct);

        MergeActionResult result;
        if (action == "abort")
        {
            result = await AbortReviewAsync(newPlayer, previous, review, handledBy, source, ct);
        }
        else
        {
            var selected = cases.Get(target!.Id);
            // The explicit typed overrides don't carry a previous version. A fresh
            // picker version alone is not consent to merge a recovered identity.
            if (selected is null || selected.Player != target || target.Id == newPlayerId ||
                cases.Find(target.Username) != target ||
                selected.MergeRequiredId.HasValue || cases.IsControlled(target, newPlayerId) ||
                !selected.Matches(initial.Get(target.Id)?.Version) ||
                (previousVersion is not null && !selected.Matches(previousVersion)) ||
                ((action == "confirm" || previousVersion is not null) && !selected.IsSelectablePrevious))
                return MergeActionResult.Changed;
            var oldPlayer = await db.Players.SingleOrDefaultAsync(x => x.Id == target.Id, ct);
            if (oldPlayer is null || oldPlayer.Status != target.Status || oldPlayer.Username != target.Username)
                return MergeActionResult.Changed;
            result = await MergeIntoPreviousAsync(newPlayer, oldPlayer, previous, review, selected, action, handledBy, source, cleanUpWom, ct);
        }

        if (tx is not null) await tx.CommitAsync(ct);
        if (result.Success && action != "abort" && cleanUpWom) await wiseOldManClient.InvalidateCacheAsync(ct);
        return result;
    }

    private async Task<MergeActionResult> AbortReviewAsync(Player newPlayer, Player? oldPlayer,
        ReviewCase review, string handledBy, string source, CancellationToken ct)
    {
        newPlayer.Status = PlayerStatus.ACTIVE;
        if (oldPlayer is not null && oldPlayer.Status != PlayerStatus.REMOVED_CONFIRMED)
        {
            await EnsureReleasedMissingReviewAsync(oldPlayer, newPlayer.Id, source, ct);
        }

        await CloseOpenLifecycleEventsAsync(review, ct, "NEW_PLAYER", "MERGE_SUGGESTED", "MERGE_ACTION_REQUIRED");
        await DeferredDiscovery.RetireAsync(db, newPlayer.Id, ct);
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = newPlayer.Id,
            EventType = "MERGE_ACTION_APPLIED",
            MetadataJson = JsonUtil.Serialize(new
            {
                Action = "abort",
                NewPlayer = newPlayer.Username,
                HandledBy = handledBy,
                Source = source,
                SuggestedPrevious = oldPlayer?.Username,
                PreviousPlayerId = oldPlayer?.Id,
                RequiredEventId = review.MergeRequiredId,
                ReviewVersion = review.Version
            }),
            Status = "OPEN",
            CreatedAt = DateTimeOffset.UtcNow
        });

        await db.SaveChangesAsync(ct);
        return new(true, "Rename review aborted. New player kept as new identity.");
    }

    private async Task<MergeActionResult> MergeIntoPreviousAsync(
        Player newPlayer,
        Player oldPlayer,
        Player? originalPrevious,
        ReviewCase review,
        ReviewCase selected,
        string action,
        string handledBy,
        string source,
        bool cleanUpWom,
        CancellationToken ct)
    {
        var previousUsername = oldPlayer.Username;
        var finalUsername = UsernameRules.NormalizeUsername(newPlayer.Username);
        var collided = await db.Players.AnyAsync(x => x.Id != oldPlayer.Id && x.Id != newPlayer.Id && x.Username.ToLower() == finalUsername.ToLower(), ct);
        if (collided) return new(false, $"Cannot merge because '{finalUsername}' already exists.");

        var womCleanupSummary = "";
        if (cleanUpWom)
        {
            var (failure, summary) = await CleanUpOldWomNameAsync(previousUsername, review, selected, ct);
            if (failure is not null) return failure;
            womCleanupSummary = summary;
        }

        // LifecycleEvents has no player FK. A sync can append a new decision
        // during provider I/O or while loading the history, despite the player
        // locks. Freeze the transfer set and validate before staging any edits.
        var snapshots = await db.PlayerSnapshots.Where(x => x.PlayerId == newPlayer.Id).ToListAsync(ct);
        var promotions = await db.PromotionCandidates.Where(x => x.PlayerId == newPlayer.Id).ToListAsync(ct);
        var lifecycle = await db.LifecycleEvents.Where(x => x.PlayerId == newPlayer.Id ||
            (x.PlayerId == oldPlayer.Id && x.Status == "OPEN" && selected.EventIds.Contains(x.Id)))
            .ToListAsync(ct);
        if (lifecycle.Any(x => x.PlayerId == newPlayer.Id && ReviewCases.IsOpenDecision(x) &&
                !review.EventIds.Contains(x.Id)) || !await review.IsCurrentAsync(db, ct, selected))
            return new(false, ReviewCases.ChangedDuringRequest, true);
        if (originalPrevious is not null && originalPrevious.Id != oldPlayer.Id)
        {
            await EnsureReleasedMissingReviewAsync(originalPrevious, newPlayer.Id, source, ct);
        }

        oldPlayer.Username = finalUsername;
        oldPlayer.Status = PlayerStatus.ACTIVE;
        oldPlayer.LastSeen = newPlayer.LastSeen > oldPlayer.LastSeen ? newPlayer.LastSeen : oldPlayer.LastSeen;
        if (newPlayer.LastSynced.HasValue && (!oldPlayer.LastSynced.HasValue || newPlayer.LastSynced > oldPlayer.LastSynced))
        {
            oldPlayer.LastSynced = newPlayer.LastSynced;
        }
        if (newPlayer.StoredPetCount > oldPlayer.StoredPetCount) oldPlayer.StoredPetCount = newPlayer.StoredPetCount;
        if (newPlayer.ManualPetOverride.HasValue) oldPlayer.ManualPetOverride = newPlayer.ManualPetOverride;
        oldPlayer.EligibleRank = RankRules.RankOrder(newPlayer.EligibleRank) > RankRules.RankOrder(oldPlayer.EligibleRank)
            ? newPlayer.EligibleRank
            : oldPlayer.EligibleRank;

        foreach (var snapshot in snapshots) snapshot.PlayerId = oldPlayer.Id;

        var transferredPendingCandidateIds = promotions
            .Where(x => x.Status == PromotionStatus.PENDING)
            .Select(x => x.Id)
            .OrderBy(x => x)
            .ToList();
        var dismissedTransferredCandidateIds = new List<int>();
        foreach (var promotion in promotions)
        {
            promotion.PlayerId = oldPlayer.Id;
            if (promotion.Status == PromotionStatus.PENDING &&
                RankRules.RankOrder(promotion.NewRank) <= RankRules.RankOrder(oldPlayer.CurrentRank))
            {
                promotion.Status = PromotionStatus.DISMISSED;
                dismissedTransferredCandidateIds.Add(promotion.Id);
            }
        }

        // A dismissed or superseded proposal might no longer be present.
        // Bind open WOM holds directly to this transfer, not just its cards.
        var transferredWomAttemptIds = lifecycle.Where(e => e.PlayerId == newPlayer.Id &&
            e.EventType == PromotionWomAttempt.EventType && e.Status == "OPEN").Select(e => e.Id).Order().ToArray();
        foreach (var ev in lifecycle)
        {
            var owner = ev.PlayerId == newPlayer.Id ? review : selected;
            if (ev.Status == "OPEN" && owner.EventIds.Contains(ev.Id) &&
                ev.EventType is "NEW_PLAYER" or "MERGE_SUGGESTED" or "MERGE_ACTION_REQUIRED" or
                    "MISSING_IN_ROSTER" or "TEMPLE_MISSING_ACTION_REQUIRED" or "WOM_MISSING_ACTION_REQUIRED")
                ev.Status = "DONE";
            ev.PlayerId = oldPlayer.Id;
        }

        db.Players.Remove(newPlayer);
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = oldPlayer.Id,
            EventType = "MERGE_ACTION_APPLIED",
            MetadataJson = JsonUtil.Serialize(new
            {
                Action = action,
                RequiredEventId = review.MergeRequiredId,
                ReviewVersion = review.Version,
                PreviousPlayer = previousUsername,
                NewPlayer = finalUsername,
                CanonicalPlayer = oldPlayer.Username,
                CanonicalPlayerId = oldPlayer.Id,
                TransferredPlayerId = newPlayer.Id,
                TransferredPlayer = newPlayer.Username,
                TransferredWomAttemptIds = transferredWomAttemptIds,
                TransferredPendingCandidateIds = transferredPendingCandidateIds,
                DismissedTransferredCandidateIds = dismissedTransferredCandidateIds,
                HandledBy = handledBy,
                Source = source,
                WomCacheInvalidated = cleanUpWom
            }),
            Status = "OPEN",
            CreatedAt = DateTimeOffset.UtcNow
        });

        await db.SaveChangesAsync(ct);
        return new(true, $"Rename confirmed: {previousUsername} -> {finalUsername}.{womCleanupSummary}");
    }

    private async Task<(MergeActionResult? Failure, string Summary)> CleanUpOldWomNameAsync(
        string previousUsername, ReviewCase review, ReviewCase selected, CancellationToken ct)
    {
        // Invalidating the cache alone still allows passive reads to fall back
        // to an old role or absence. Neither authorizes a cleanup decision.
        var unavailable = new MergeActionResult(false,
            "Could not verify the old name in Wise Old Man. No rename was saved. Check the roster and retry.");
        if (UsernameRules.NormalizeUsername(previousUsername).Length == 0) return (unavailable, "");
        string? oldWomRole;
        try
        {
            await wiseOldManClient.InvalidateCacheAsync(ct);
            oldWomRole = await wiseOldManClient.GetMemberRoleFreshAsync(previousUsername, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or WiseOldManRateLimitException or
            InvalidOperationException or NotSupportedException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return (unavailable, "");
        }

        // A previous attempt may already have removed the name before a local rollback.
        if (oldWomRole is null) return (null, " WOM cleanup skipped: the old name is already absent.");
        if (string.IsNullOrWhiteSpace(oldWomRole)) return (unavailable, "");
        if (string.Equals(oldWomRole, "member", StringComparison.OrdinalIgnoreCase))
        {
            if (!await review.IsCurrentAsync(db, ct, selected)) return (MergeActionResult.Changed, "");
            var womCleanup = await wiseOldManClient.RemoveMemberAsync(previousUsername, ct);
            if (!womCleanup.Success)
                return (new(false, "Wise Old Man removal could not be confirmed. No rename was saved. Check the roster before retrying."), "");
            return (null, $" WOM cleanup: {womCleanup.Details}");
        }
        return (null, $" WOM cleanup skipped: old name currently has WOM role '{oldWomRole}'. Run /wom-remove {previousUsername} if this is the stale previous name.");
    }

    private async Task EnsureReleasedMissingReviewAsync(
        Player previousPlayer,
        int excludingMergePlayerId,
        string source,
        CancellationToken ct)
    {
        if (previousPlayer.Status != PlayerStatus.MISSING_PENDING_REVIEW) return;

        var cases = await ReviewCases.ReadAsync(db, ct);
        var previous = cases.Get(previousPlayer.Id);
        if (previous is null || previous.Player != new ReviewIdentity(previousPlayer.Id, previousPlayer.Username, previousPlayer.Status) ||
            cases.IsControlled(previous.Player, excludingMergePlayerId))
            return;

        // A WOM-only absence is already actionable. Releasing a rename is not
        // evidence that Temple lost this name. Repair real Temple pairs, including
        // a lone MISSING_IN_ROSTER; keep the legacy suppressed/no-row fallback.
        if (previous.WomRequiredId.HasValue && !cases.HasTempleMissingEvidence(previousPlayer.Id)) return;
        await MissingReviewLifecycle.EnsureOpenPairAsync(db, previousPlayer, source, ct);
    }

    private async Task CloseOpenLifecycleEventsAsync(ReviewCase review, CancellationToken ct, params string[] eventTypes)
    {
        var events = await db.LifecycleEvents
            .Where(x => x.PlayerId == review.Player.Id && x.Status == "OPEN" &&
                review.EventIds.Contains(x.Id) && eventTypes.Contains(x.EventType))
            .ToListAsync(ct);
        foreach (var ev in events) ev.Status = "DONE";
    }
}
