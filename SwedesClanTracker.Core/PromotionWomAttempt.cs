using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace SwedesClanTracker.Core;

// Only an actual response from WOM can acknowledge an attempt. A later roster
// read can reconcile the tracker, never establish who changed the external role.
internal sealed record PromotionWomAttempt(
    int CandidateId, int PlayerId, string Player, string OldRank, string RequestedRole,
    string? PreviousWomRole, string HandledBy, string Source,
    string Outcome = "Unknown", int? HttpStatus = null)
{
    internal const string EventType = "PROMOTION_WOM_WRITE_ATTEMPT";
    internal const string Verify =
        "A previous promotion may already have changed Wise Old Man. No further write was sent. " +
        "Verify the player and role in Wise Old Man and resolve any discrepancy manually before retrying.";

    internal sealed record Pending(int? HighestTarget, List<LifecycleEvent> Matching, string? Error = null)
    {
        internal bool RequiresVerification => HighestTarget.HasValue;
        internal bool BlocksWrite(string? observed) =>
            HighestTarget is int rank && RankRules.RankOrder(observed ?? "") < rank;
    }

    internal static Task<Pending> FindAsync(TrackerDbContext db, PromotionCandidate candidate, Player player, CancellationToken ct) =>
        FindAsync(db, candidate, player.Id, player.Username, ct);

    internal static async Task<Pending> FindAsync(
        TrackerDbContext db, PromotionCandidate? candidate, int? playerId, string username, CancellationToken ct)
    {
        var matching = new List<LifecycleEvent>();
        int? highestTarget = null;
        // A transferred candidate may no longer be under its original owner.
        // Open attempts are exceptional; read only those, not applied history.
        var attempts = await db.LifecycleEvents.Where(e =>
            e.EventType == EventType && e.Status == "OPEN").ToListAsync(ct);
        foreach (var row in attempts)
        {
            PromotionWomAttempt? previous;
            try { previous = JsonSerializer.Deserialize<PromotionWomAttempt>(row.MetadataJson); }
            catch (JsonException) { previous = null; }
            var sameName = previous is not null && UsernameRules.SameWomRoleSubject(previous.Player, username);
            var sameCandidate = candidate is not null && previous?.CandidateId == candidate.Id;
            var samePlayer = playerId is not null && (row.PlayerId == playerId || previous?.PlayerId == playerId);
            if (!samePlayer && !sameName && !sameCandidate) continue;
            if (previous is null || previous.CandidateId <= 0 || previous.PlayerId <= 0 ||
                string.IsNullOrWhiteSpace(previous.Player) || !RankRules.IsKnownClanRank(previous.OldRank) ||
                !RankRules.IsKnownClanRank(previous.RequestedRole))
                return new(null, [], "An earlier Wise Old Man attempt has incomplete evidence. Verify it manually.");

            // Merge transfers both candidates and events. Never resume the
            // original request with a different owner, name or transition.
            var sameOwner = row.PlayerId == playerId && previous.PlayerId == playerId && previous.Player == username;
            if (sameCandidate && candidate is not null &&
                (!sameOwner || previous.OldRank != candidate.OldRank || previous.RequestedRole != candidate.NewRank))
                return new(null, [], "The promotion changed after a Wise Old Man attempt. Verify the player and replace the stale proposal.");

            // Changing eligibility or replacing a card must not turn a lagging
            // read into a downgrade. Require a fresh role at least as high as
            // every unresolved write before permitting a strictly higher PUT.
            highestTarget = Math.Max(highestTarget ?? 0, RankRules.RankOrder(previous.RequestedRole));
            if (sameOwner && candidate is not null && RankRules.IsExactKnownClanRankMatch(previous.RequestedRole, candidate.NewRank))
                matching.Add(row);
        }
        return new(highestTarget, matching);
    }

    internal async Task<LifecycleEvent> StartAsync(TrackerDbContext journal, CancellationToken ct)
    {
        var row = new LifecycleEvent
        {
            PlayerId = PlayerId, EventType = EventType, MetadataJson = JsonUtil.Serialize(this),
            Status = "OPEN", CreatedAt = DateTimeOffset.UtcNow
        };
        journal.Add(row);
        await journal.SaveChangesAsync(ct);
        return row;
    }

    internal async Task RecordAsync(TrackerDbContext journal, LifecycleEvent row, WomRoleUpdateResult? result)
    {
        // A crash before dispatch and a lost response both leave the durable
        // Unknown marker. Keep it even if the request has been cancelled.
        var outcome = result switch
        {
            null or { NotSent: true } => "NotSent",
            { Success: true } => "Acknowledged",
            { HttpStatus: >= 400 and < 500 and not 408 } => "Rejected",
            _ => "Unknown"
        };
        row.MetadataJson = JsonUtil.Serialize(this with { Outcome = outcome, HttpStatus = result?.HttpStatus });
        if (outcome is "NotSent" or "Rejected") row.Status = "DONE";
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await journal.SaveChangesAsync(budget.Token);
    }
}
