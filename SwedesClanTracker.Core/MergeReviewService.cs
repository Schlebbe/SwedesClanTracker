using Microsoft.EntityFrameworkCore;

namespace SwedesClanTracker.Core;

public interface IMergeReviewService
{
    Task<MergeActionResult> ConfirmSuggestedAsync(int newPlayerId, string handledBy, string source, CancellationToken ct, string? reviewVersion);
    Task<MergeActionResult> ReassignAsync(int newPlayerId, string previousUsername, string handledBy, string source, CancellationToken ct, string? reviewVersion, string? previousVersion = null);
    Task<MergeActionResult> ManualReassignAsync(int newPlayerId, string previousUsername, string handledBy, string source, CancellationToken ct, string? reviewVersion = null);
    Task<MergeActionResult> AbortAsync(int newPlayerId, string handledBy, string source, CancellationToken ct, string? reviewVersion);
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

    private async Task<MergeActionResult> ApplyAsync(int newPlayerId, string? previousUsername, string action,
        string handledBy, string source, CancellationToken ct, string? reviewVersion, string? previousVersion = null)
    {
        // Resolve IDs only to choose the locks. Never re-target a name after waiting.
        var initial = await ReviewCases.ReadAsync(db, ct);
        var displayed = initial.Get(newPlayerId);
        if (displayed is null) return MergeActionResult.Changed;
        var manual = action == "manual-reassign" && !displayed.MergeRequiredId.HasValue;
        if ((!manual || reviewVersion is not null) && !displayed.Matches(reviewVersion))
            return MergeActionResult.Changed;
        if (!manual && !displayed.MergeRequiredId.HasValue) return MergeActionResult.Changed;
        var target = displayed.SuggestedPrevious;
        if (action is "reassign" or "manual-reassign")
        {
            if (string.IsNullOrWhiteSpace(previousUsername)) return new(false, "Previous username is required.");
            target = initial.Find(previousUsername);
            if (target is null) return new(false, $"Previous player '{previousUsername}' was not found or is ambiguous.");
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
            if (selected is null || selected.Player != target || target.Id == newPlayerId ||
                selected.MergeRequiredId.HasValue || cases.IsControlled(target, newPlayerId) ||
                !selected.Matches(initial.Get(target.Id)?.Version) ||
                (previousVersion is not null && !selected.Matches(previousVersion)) ||
                (action == "confirm" && target.Status is not (PlayerStatus.MISSING_PENDING_REVIEW or PlayerStatus.REMOVED_CONFIRMED)))
                return MergeActionResult.Changed;
            var oldPlayer = await db.Players.SingleOrDefaultAsync(x => x.Id == target.Id, ct);
            if (oldPlayer is null || oldPlayer.Status != target.Status || oldPlayer.Username != target.Username)
                return MergeActionResult.Changed;
            result = await MergeIntoPreviousAsync(newPlayer, oldPlayer, previous, review, action, handledBy, source, ct);
        }

        if (tx is not null) await tx.CommitAsync(ct);
        if (result.Success && action != "abort") await wiseOldManClient.InvalidateCacheAsync(ct);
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

        await CloseOpenLifecycleEventsAsync(newPlayer.Id, ct, "NEW_PLAYER", "MERGE_SUGGESTED", "MERGE_ACTION_REQUIRED");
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
        string action,
        string handledBy,
        string source,
        CancellationToken ct)
    {
        var previousUsername = oldPlayer.Username;
        var finalUsername = UsernameRules.NormalizeUsername(newPlayer.Username);
        var collided = await db.Players.AnyAsync(x => x.Id != oldPlayer.Id && x.Id != newPlayer.Id && x.Username.ToLower() == finalUsername.ToLower(), ct);
        if (collided) return new(false, $"Cannot merge because '{finalUsername}' already exists.");

        var womCleanupSummary = "";
        await wiseOldManClient.InvalidateCacheAsync(ct);
        var oldWomRole = await wiseOldManClient.GetMemberRoleAsync(oldPlayer.Username, ct);
        if (string.IsNullOrWhiteSpace(oldWomRole) ||
            string.Equals(oldWomRole, "member", StringComparison.OrdinalIgnoreCase))
        {
            var womCleanup = await wiseOldManClient.RemoveMemberAsync(oldPlayer.Username, ct);
            womCleanupSummary = womCleanup.Success
                ? $" WOM cleanup: attempted old-name removal ({womCleanup.Details})"
                : $" WOM cleanup warning: attempted old-name removal but failed ({womCleanup.Details})";
        }
        else
        {
            womCleanupSummary = $" WOM cleanup skipped: old name currently has WOM role '{oldWomRole}'. Run /wom-remove {oldPlayer.Username} if this is the stale previous name.";
        }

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

        var snapshots = await db.PlayerSnapshots.Where(x => x.PlayerId == newPlayer.Id).ToListAsync(ct);
        foreach (var snapshot in snapshots) snapshot.PlayerId = oldPlayer.Id;

        var transferredPendingCandidateIds = await db.PromotionCandidates
            .Where(x => x.PlayerId == newPlayer.Id && x.Status == PromotionStatus.PENDING)
            .Select(x => x.Id)
            .OrderBy(x => x)
            .ToListAsync(ct);

        var promotions = await db.PromotionCandidates.Where(x => x.PlayerId == newPlayer.Id).ToListAsync(ct);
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

        var lifecycle = await db.LifecycleEvents.Where(x => x.PlayerId == newPlayer.Id).ToListAsync(ct);
        await CloseOpenLifecycleEventsAsync(oldPlayer.Id, ct,
            "NEW_PLAYER",
            "MERGE_SUGGESTED",
            "MERGE_ACTION_REQUIRED",
            "MISSING_IN_ROSTER",
            "TEMPLE_MISSING_ACTION_REQUIRED",
            "WOM_MISSING_ACTION_REQUIRED");
        foreach (var ev in lifecycle) ev.PlayerId = oldPlayer.Id;
        foreach (var ev in lifecycle.Where(x => x.Status == "OPEN" &&
                                                 (x.EventType == "NEW_PLAYER" ||
                                                  x.EventType == "MERGE_SUGGESTED" ||
                                                  x.EventType == "MERGE_ACTION_REQUIRED" ||
                                                  x.EventType == "MISSING_IN_ROSTER" ||
                                                  x.EventType == "TEMPLE_MISSING_ACTION_REQUIRED" ||
                                                  x.EventType == "WOM_MISSING_ACTION_REQUIRED")))
        {
            ev.Status = "DONE";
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
                TransferredPendingCandidateIds = transferredPendingCandidateIds,
                DismissedTransferredCandidateIds = dismissedTransferredCandidateIds,
                HandledBy = handledBy,
                Source = source,
                WomCacheInvalidated = true
            }),
            Status = "OPEN",
            CreatedAt = DateTimeOffset.UtcNow
        });

        await db.SaveChangesAsync(ct);
        return new(true, $"Rename confirmed: {previousUsername} -> {finalUsername}.{womCleanupSummary}");
    }

    private async Task EnsureReleasedMissingReviewAsync(
        Player previousPlayer,
        int excludingMergePlayerId,
        string source,
        CancellationToken ct)
    {
        if (previousPlayer.Status == PlayerStatus.REMOVED_CONFIRMED ||
            previousPlayer.Status != PlayerStatus.MISSING_PENDING_REVIEW)
        {
            return;
        }

        var openMergeReviews = await MergeReviewPolicy.GetOpenReferencesAsync(db, ct);
        if (MergeReviewPolicy.ControlsPreviousIdentity(
                openMergeReviews,
                previousPlayer.Id,
                previousPlayer.Username,
                excludingMergePlayerId))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        await EnsureOpenEventAsync(previousPlayer.Id, "MISSING_IN_ROSTER", new
        {
            Username = previousPlayer.Username,
            Source = source,
            MissingAt = now
        }, ct);
        await EnsureOpenEventAsync(previousPlayer.Id, "TEMPLE_MISSING_ACTION_REQUIRED", new
        {
            Username = previousPlayer.Username,
            Source = source,
            MissingAt = now
        }, ct);
    }

    private async Task EnsureOpenEventAsync(int playerId, string eventType, object metadata, CancellationToken ct)
    {
        var exists = await db.LifecycleEvents.AnyAsync(x => x.PlayerId == playerId && x.EventType == eventType && x.Status == "OPEN", ct);
        if (!exists)
        {
            db.LifecycleEvents.Add(new LifecycleEvent
            {
                PlayerId = playerId,
                EventType = eventType,
                MetadataJson = JsonUtil.Serialize(metadata),
                Status = "OPEN",
                CreatedAt = DateTimeOffset.UtcNow
            });
        }
    }

    private async Task CloseOpenLifecycleEventsAsync(int playerId, CancellationToken ct, params string[] eventTypes)
    {
        var events = await db.LifecycleEvents
            .Where(x => x.PlayerId == playerId && x.Status == "OPEN" && eventTypes.Contains(x.EventType))
            .ToListAsync(ct);
        foreach (var ev in events) ev.Status = "DONE";
    }
}
