using Microsoft.EntityFrameworkCore;

namespace SwedesClanTracker.Core;

// Only an automatic recovery of a single, uncontested WOM absence can restore
// a verified discovery. Ordinary ACTIVE players do not get a rename recheck.
public static class DeferredDiscovery
{
    internal const string Source = "sync-deferred-discovery";

    public static bool IsMarker(LifecycleEvent row) =>
        LifecycleMetadataMatcher.HasStringProperty(row.MetadataJson, "Source", Source);

    private static bool Matches(LifecycleEvent row, Player player) =>
        row.PlayerId == player.Id && IsMarker(row) &&
        LifecycleMetadataMatcher.HasIntProperty(row.MetadataJson, "DiscoveredPlayerId", player.Id) &&
        LifecycleMetadataMatcher.HasStringProperty(row.MetadataJson, "Username", player.Username);

    internal static bool CanRestore(Player player, LifecycleEvent resolved) =>
        player.Status == PlayerStatus.ACTIVE && player.LastSynced is null &&
        resolved.EventType == "WOM_MISSING_ACTION_REQUIRED" && resolved.Status == "DONE" &&
        Matches(resolved, player);

    // Caller holds the same player locks as manual decisions. Reject a stale
    // batch before saving anything, rather than replaying a consumed requirement.
    internal static async Task RestoreRosterAsync(TrackerDbContext db,
        IReadOnlyList<(Player Player, LifecycleEvent Requirement)> recoveries, DateTimeOffset now, CancellationToken ct)
    {
        var current = await ReviewCases.ReadAsync(db, ct);
        var ids = recoveries.Select(x => x.Requirement.Id).ToArray();
        var rows = await (
            from e in db.LifecycleEvents.AsNoTracking()
            join p in db.Players.AsNoTracking() on e.PlayerId equals p.Id
            where ids.Contains(e.Id) && e.EventType == "WOM_MISSING_ACTION_REQUIRED" &&
                e.Status == "OPEN" && p.Status == PlayerStatus.MISSING_PENDING_REVIEW
            select new { e.Id, e.PlayerId, e.MetadataJson, p.Username, p.LastSynced })
            .ToDictionaryAsync(e => e.Id, ct);
        foreach (var (player, requirement) in recoveries)
        {
            if (!rows.TryGetValue(requirement.Id, out var row) || row.PlayerId != player.Id ||
                row.Username != player.Username || row.MetadataJson != requirement.MetadataJson)
                throw new DbUpdateConcurrencyException("WOM discovery changed during roster recovery. Retry the roster.");

            // Ambiguous or overlapping evidence is not a transient race. Keep
            // normal reconciliation moving, without granting an automatic check.
            var review = current.Get(player.Id);
            if (row.LastSynced is null && review?.WomRequiredId == requirement.Id &&
                review.EventIds.Length == 1 && !current.IsControlled(review.Player))
                Restore(db, player, requirement, now);
        }
    }

    public static void Restore(TrackerDbContext db, Player player, LifecycleEvent resolved, DateTimeOffset now)
    {
        if (!CanRestore(player, resolved)) return;

        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = player.Id,
            EventType = RenameReviewEventTypes.RecheckRequested,
            MetadataJson = resolved.MetadataJson,
            CreatedAt = now
        });
    }

    internal static async Task<bool> IsPendingAsync(TrackerDbContext db, Player player,
        IEnumerable<LifecycleEvent> checks, CancellationToken ct)
    {
        if (checks.FirstOrDefault(e => Matches(e, player)) is not { } marker) return false;

        // A selection/abort may have superseded the tracked marker while stats
        // were in flight. Check persisted state, not the pre-fetch instance.
        return await db.LifecycleEvents.AnyAsync(e => e.Id == marker.Id && e.PlayerId == player.Id &&
            e.Status == "OPEN" && db.Players.Any(p => p.Id == e.PlayerId && p.Status == PlayerStatus.ACTIVE &&
                p.Username == player.Username && p.LastSynced == null), ct);
    }

    internal static async Task RetireAsync(TrackerDbContext db, int playerId, CancellationToken ct)
    {
        // An operator's abort supersedes the automatic first check, not /update.
        var checks = await db.LifecycleEvents.Where(e => e.PlayerId == playerId &&
            e.EventType == RenameReviewEventTypes.RecheckRequested && e.Status == "OPEN").ToListAsync(ct);
        foreach (var check in checks.Where(IsMarker)) check.Status = "DONE";
    }
}
