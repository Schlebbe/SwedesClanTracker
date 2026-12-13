using Microsoft.EntityFrameworkCore;

namespace SwedesClanTracker.Core;

public static class PendingPromotionLifecycle
{
    // Stage obsolete-card dismissals and report whether this exact transition is already pending.
    public static async Task<bool> RefreshAsync(
        TrackerDbContext db, Player player, DateTimeOffset now, string source, bool dismissReached, CancellationToken ct)
    {
        var pending = await db.PromotionCandidates
            .Where(x => x.PlayerId == player.Id && x.Status == PromotionStatus.PENDING)
            .ToListAsync(ct);
        var hasCurrentPromotion = false;
        foreach (var candidate in pending)
        {
            var alreadyReached = RankRules.RankOrder(candidate.NewRank) <= RankRules.RankOrder(player.CurrentRank);
            if (alreadyReached && !dismissReached) continue;
            if (!alreadyReached)
            {
                if (!RankRules.IsExactKnownClanRankMatch(candidate.NewRank, player.EligibleRank)) continue;
                if (RankRules.IsExactKnownClanRankMatch(candidate.OldRank, player.CurrentRank))
                {
                    hasCurrentPromotion = true;
                    continue;
                }
                // A stale starting rank must not prevent a new proposal for the same target.
            }

            candidate.Status = PromotionStatus.DISMISSED;
            db.LifecycleEvents.Add(new LifecycleEvent
            {
                PlayerId = player.Id,
                EventType = alreadyReached
                    ? "PROMOTION_CANDIDATE_ALREADY_CURRENT_RANK"
                    : "PROMOTION_CANDIDATE_SUPERSEDED",
                MetadataJson = JsonUtil.Serialize(new
                {
                    CandidateId = candidate.Id,
                    player.Username,
                    CurrentRank = player.CurrentRank,
                    CandidateNewRank = candidate.NewRank,
                    Source = source
                }),
                Status = "DONE",
                CreatedAt = now
            });
        }
        return hasCurrentPromotion;
    }
}
