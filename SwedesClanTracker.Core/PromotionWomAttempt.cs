using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace SwedesClanTracker.Core;

// Only an actual response from WOM can acknowledge an attempt. A later roster
// read can reconcile the tracker, never establish who changed the external role.
internal sealed record PromotionWomAttempt(
    int CandidateId, int PlayerId, string Player, string OldRank, string RequestedRole,
    string? PreviousWomRole, string HandledBy, string Source,
    string Outcome = "Unknown", int? HttpStatus = null, Guid? AttemptKey = null)
{
    internal const string EventType = "PROMOTION_WOM_WRITE_ATTEMPT";
    internal static readonly JsonSerializerOptions EvidenceJson = new() { AllowDuplicateProperties = false };
    internal const string Verify =
        "A previous promotion may already have changed Wise Old Man. No further write was sent. " +
        "Verify the player and role. An admin can review outstanding holds at /api/promotions/wom-attempts.";

    internal sealed record Pending(int? HighestTarget, List<LifecycleEvent> Matching, string? Error = null,
        int? ObservedFloor = null)
    {
        internal bool RequiresVerification => HighestTarget.HasValue || ObservedFloor.HasValue;
        internal bool BlocksWrite(string? observed) =>
            HighestTarget is int rank && RankRules.RankOrder(observed ?? "") < rank;
    }

    internal static Task<Pending> FindAsync(TrackerDbContext db, PromotionCandidate candidate, Player player, CancellationToken ct) =>
        FindAsync(db, candidate, player.Id, player.Username, ct);

    internal static async Task<Pending> FindAsync(
        TrackerDbContext db, PromotionCandidate? candidate, int? playerId, string username, CancellationToken ct)
    {
        var matching = new List<LifecycleEvent>();
        int? highestTarget = null, observedFloor = null;
        var approving = candidate is not null;
        // A candidate can move with or without its original owner. Filter
        // exceptional closed intents by the numeric ID as a coarse hint only;
        // the parsed CandidateId below, never a substring, proves provenance.
        var candidateDigits = candidate?.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
        var attempts = await db.LifecycleEvents.Where(e =>
            (e.EventType == EventType && (e.Status == "OPEN" ||
                (approving && e.Status == "DONE" && e.MetadataJson.Contains(candidateDigits)))) ||
            (approving && e.EventType == PromotionWomRecovery.ReconciledEvent &&
                e.Status == "OPEN" && e.PlayerId == playerId)).ToListAsync(ct);
        foreach (var row in attempts)
        {
            if (row.EventType == PromotionWomRecovery.ReconciledEvent)
            {
                // The canonical tracker owner retains this restriction across
                // a rename. The old name is neither authority for a write nor
                // a reason to penalize a different player who later reuses it.
                if (!LifecycleMetadataMatcher.TryGetStringProperty(row.MetadataJson, "ObservedRole", out var role) ||
                    !RankRules.IsKnownClanRank(role))
                    return new(null, [], "The previous role observation is incomplete. Verify the roster.");
                observedFloor = Math.Max(observedFloor ?? 0, RankRules.RankOrder(role));
                matching.Add(row);
                continue;
            }
            var previous = Read(row);
            // Closing a hold or retiring an observation does not change which
            // exact player, name and transition the original card concerned.
            var sameOwner = row.PlayerId == playerId && previous?.PlayerId == playerId && previous?.Player == username;
            if (candidate is not null && (previous?.CandidateId == candidate.Id ||
                    (previous is null && LifecycleMetadataMatcher.HasIntProperty(row.MetadataJson, "CandidateId", candidate.Id))) &&
                (!sameOwner || previous is null || previous.OldRank != candidate.OldRank || previous.RequestedRole != candidate.NewRank))
                return new(null, [], "The promotion changed after a Wise Old Man attempt. Verify the player and replace the stale proposal.");
            if (row.Status != "OPEN") continue;
            var sameName = previous is not null && UsernameRules.SameWomRoleSubject(previous.Player, username);
            var samePlayer = playerId is not null && (row.PlayerId == playerId || previous?.PlayerId == playerId);
            if (!samePlayer && !sameName) continue;
            if (previous is null || previous.CandidateId <= 0 || previous.PlayerId <= 0 ||
                string.IsNullOrWhiteSpace(previous.Player) || !RankRules.IsKnownClanRank(previous.OldRank) ||
                !RankRules.IsKnownClanRank(previous.RequestedRole))
                return new(null, [], "An earlier Wise Old Man attempt has incomplete evidence. Verify it manually.");

            // Merge transfers both candidates and events. Never resume the
            // original request with a different owner, name or transition.
            if (candidate is not null && !sameOwner) return new(null, [], Verify);

            // Changing eligibility or replacing a card must not turn a lagging
            // read into a downgrade. Require a fresh role at least as high as
            // every unresolved write before permitting a strictly higher PUT.
            highestTarget = Math.Max(highestTarget ?? 0, RankRules.RankOrder(previous.RequestedRole));
            if (sameOwner && candidate is not null && RankRules.IsExactKnownClanRankMatch(previous.RequestedRole, candidate.NewRank))
                matching.Add(row);
        }
        return new(highestTarget, matching, ObservedFloor: observedFloor);
    }

    internal static PromotionWomAttempt? Read(LifecycleEvent row)
    {
        try { return JsonSerializer.Deserialize<PromotionWomAttempt>(row.MetadataJson, EvidenceJson); }
        catch (JsonException) { return null; }
    }

    internal static bool IsTimeout(Exception ex)
    {
        // EF may wrap a provider cancellation or a command/connection deadline.
        for (Exception? cause = ex; cause is not null; cause = cause.InnerException)
            if (cause is OperationCanceledException or TimeoutException or
                Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.QueryCanceled }) return true;
        return false;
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

    // Called only on the stack that created this nonce and knows that there
    // was no dispatch. A cancelled INSERT can already have committed. Never infer
    // a non-send from the candidate, player, timestamp or a subsequent roster.
    internal async Task<bool> TryCloseUnsentAsync(TrackerDbContext db)
    {
        if (AttemptKey is null) return false;
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await using var cleanup = db.CreatePromotionJournal();
            if (cleanup.Database.IsNpgsql()) await cleanup.Database.OpenConnectionAsync(budget.Token);
            var exact = JsonUtil.Serialize(this);
            var row = await cleanup.LifecycleEvents.SingleOrDefaultAsync(e =>
                e.EventType == EventType && e.PlayerId == PlayerId && e.Status == "OPEN" &&
                e.MetadataJson == exact, budget.Token);
            if (row is null) return false;
            row.MetadataJson = JsonUtil.Serialize(this with { Outcome = "NotSent" });
            row.Status = "DONE";
            await cleanup.SaveChangesAsync(budget.Token);
            return true;
        }
        catch (Exception ex) when (IsTimeout(ex) || ex is System.Data.Common.DbException or DbUpdateException)
        {
            // If cleanup is inconclusive, the durable hold still wins on retry.
            return false;
        }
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
