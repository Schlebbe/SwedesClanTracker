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

    public static void Restore(TrackerDbContext db, Player player, LifecycleEvent resolved, DateTimeOffset now)
    {
        if (player.Status != PlayerStatus.ACTIVE || player.LastSynced is not null ||
            resolved.EventType != "WOM_MISSING_ACTION_REQUIRED" || resolved.Status != "DONE" ||
            !Matches(resolved, player)) return;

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
