using Microsoft.EntityFrameworkCore;

namespace SwedesClanTracker.Core;

// Compare the actual open rows, including incomplete reviews for which no
// operator version can be issued. Reopening an identical case changes its IDs.
internal sealed class SyncEvidence(List<LifecycleEvent> open, List<LifecycleEvent> posts)
{
    private sealed record Row(int Id, int PlayerId, string EventType, string MetadataJson)
    {
        public static Row From(LifecycleEvent e) => new(e.Id, e.PlayerId, e.EventType, e.MetadataJson);
    }

    private sealed record Reservation(Row Claim, Row? Post, int? Id, string? Name);
    private readonly ILookup<int, Row> rows = open.Select(Row.From).ToLookup(r => r.PlayerId);
    private readonly Reservation[] reservations = GetReservations(open, posts).ToArray();

    // Discovery's first save may also persist a caller-staged merge companion.
    // Accept only those exact generated IDs, never a fresh provider-time baseline.
    public SyncEvidence IncludingSavedCompanions(LifecycleEvent[] saved) =>
        new(open.Concat(saved).OrderBy(e => e.Id).ToList(), posts);

    public static async Task<SyncEvidence> ReadAsync(TrackerDbContext db, CancellationToken ct, int? playerId = null)
    {
        var query = db.LifecycleEvents.AsNoTracking().Where(e => e.Status == "OPEN" && ReviewCases.SyncTypes.Contains(e.EventType));
        if (playerId.HasValue)
            query = query.Where(e => (e.PlayerId == playerId &&
                e.EventType != "WOM_ONLY_ACTION_REQUIRED" && e.EventType != "WOM_ONLY_IGNORED") ||
                e.EventType == "MERGE_SUGGESTED" || e.EventType == "MERGE_ACTION_REQUIRED" ||
                e.EventType == TempleNameChangeReviewEventTypes.Required);
        var open = await query.OrderBy(e => e.Id).ToListAsync(ct);
        var owners = open.Where(e => e.EventType == "MERGE_ACTION_REQUIRED").Select(e => e.PlayerId).Distinct().ToArray();
        var posts = owners.Length == 0 ? [] : await db.LifecycleEvents.AsNoTracking()
            .Where(e => e.EventType == "MERGE_DISCORD_POSTED" && owners.Contains(e.PlayerId))
            .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id).ToListAsync(ct);
        return new SyncEvidence(open, posts);
    }

    // A rename's decision rows are stored on its owner, not necessarily
    // this player. Compare exact references even when both scans say "held".
    private static IEnumerable<Reservation> GetReservations(List<LifecycleEvent> open, List<LifecycleEvent> posts)
    {
        foreach (var e in open)
        {
            if (e.EventType is "MERGE_SUGGESTED" or "MERGE_ACTION_REQUIRED")
            {
                var (reference, post) = MergeReviewPolicy.ResolveSyncReference(e, posts);
                if (reference is not null)
                    yield return new(Row.From(e), post is null ? null : Row.From(post),
                        reference.SuggestedPreviousPlayerId, reference.SuggestedPreviousUsername);
            }
            else if (e.EventType == TempleNameChangeReviewEventTypes.Required)
            {
                foreach (var side in new[] { "Previous", "New" })
                {
                    var hasId = LifecycleMetadataMatcher.TryGetIntProperty(e.MetadataJson, side + "PlayerId", out var id);
                    LifecycleMetadataMatcher.TryGetStringProperty(e.MetadataJson, side + "Username", out var name);
                    yield return new(Row.From(e), null, hasId ? id : null, MergeReviewPolicy.Normalize(name));
                }
            }
        }
    }

    private IEnumerable<Reservation> Incoming(Player player)
    {
        var name = MergeReviewPolicy.Normalize(player.Username);
        return reservations.Where(r => r.Claim.PlayerId != player.Id && (r.Id == player.Id ||
            (name.Length > 0 && string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase))));
    }

    public bool Matches(SyncEvidence current, Player player) =>
        rows[player.Id].SequenceEqual(current.rows[player.Id]) && Incoming(player).SequenceEqual(current.Incoming(player));

    public bool IsUncontested(Player player) => !Incoming(player).Any() &&
        !rows[player.Id].Any(row => ReviewCases.DecisionTypes.Contains(row.EventType));

    public async Task<LifecycleEvent?> MatchAutomaticRecoveryAsync(TrackerDbContext db, SyncEvidence current,
        Player player, int[] existingChecks, CancellationToken ct)
    {
        var prior = rows[player.Id].ToArray();
        if (prior.Where(r => ReviewCases.DecisionTypes.Contains(r.EventType)).ToArray()
                is not [{ EventType: "WOM_MISSING_ACTION_REQUIRED" } source] ||
            Incoming(player).Any() || current.Incoming(player).Any() ||
            !prior.Where(r => r.Id != source.Id).SequenceEqual(current.rows[player.Id]))
            return null;

        // Only this exact deferred absence may turn into one newly issued
        // recheck. An older open marker does not prove automatic recovery.
        var resolved = await db.LifecycleEvents.AsNoTracking().SingleOrDefaultAsync(e =>
            e.Id == source.Id && e.PlayerId == player.Id && e.MetadataJson == source.MetadataJson, ct);
        if (resolved is null || !DeferredDiscovery.CanRestore(player, resolved)) return null;
        var issued = await db.LifecycleEvents.Where(e => e.PlayerId == player.Id && e.Status == "OPEN" &&
            e.EventType == RenameReviewEventTypes.RecheckRequested && e.MetadataJson == source.MetadataJson &&
            e.Id > source.Id && !existingChecks.Contains(e.Id)).Take(2).ToListAsync(ct);
        return issued is [var copy] ? copy : null;
    }

    public static bool SamePlayer(Player prior, Player current) =>
        prior.Username == current.Username && prior.Status == current.Status && prior.CurrentRank == current.CurrentRank &&
        prior.LastSynced.HasValue == current.LastSynced.HasValue;

    // Reconciliation stages all changes before the one final save. Lock only
    // the write set then, in player order. In particular a long-running manual
    // decision should not stall heartbeats and reviews for the rest of the clan.
    public async Task<(HashSet<int> Discarded, HashSet<int> Busy)> DiscardSupersededAsync(TrackerDbContext db,
        IReadOnlyDictionary<int, Player> observed, IReadOnlyList<Player> discovered, CancellationToken ct)
    {
        var players = db.ChangeTracker.Entries<Player>().Where(e => e.State == EntityState.Modified).ToList();
        var events = db.ChangeTracker.Entries<LifecycleEvent>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified).ToList();
        var ids = players.Select(p => p.Entity.Id).Concat(events.Select(e => e.Entity.PlayerId))
            .Concat(discovered.Select(p => p.Id)).Distinct().ToArray();
        if (ids.Length == 0) return ([], []);

        var live = await ReviewCases.LockAvailableForSyncAsync(db, ids, ct);
        var current = await ReadAsync(db, ct);
        var added = discovered.ToDictionary(p => p.Id);
        bool Unchanged(Player player)
        {
            if (added.TryGetValue(player.Id, out var discovery))
                return player.Username == discovery.Username && player.Status == PlayerStatus.NEW_PENDING_REVIEW &&
                    player.LastSynced is null && Incoming(player).SequenceEqual(current.Incoming(player));
            return observed.TryGetValue(player.Id, out var prior) && SamePlayer(prior, player) &&
                prior.LastSeen == player.LastSeen && prior.LastSynced == player.LastSynced && Matches(current, player);
        }

        var discarded = ids.Where(id => !live.TryGetValue(id, out var p) || !Unchanged(p)).ToHashSet();
        if (discarded.Count == 0) return (discarded, []);
        // SKIP LOCKED also omits deleted rows. A non-locking read can prove a
        // still-visible unchanged episode, but never authorizes a write to it.
        var skipped = ids.Except(live.Keys).ToArray();
        HashSet<int> busy = [];
        if (db.Database.IsNpgsql() && skipped.Length > 0)
        {
            var visible = await db.Players.AsNoTracking().Where(p => skipped.Contains(p.Id)).ToListAsync(ct);
            busy = visible.Where(Unchanged).Select(p => p.Id).ToHashSet();
        }

        foreach (var player in players.Where(p => discarded.Contains(p.Entity.Id))) player.State = EntityState.Detached;
        // A committed supersession can change the subject of arbitrarily
        // anchored WOM-only rows. Pure contention does not change ownership.
        var superseded = discarded.Count != busy.Count;
        foreach (var entry in events.Where(e => discarded.Contains(e.Entity.PlayerId) ||
                     superseded && e.Entity.EventType is "WOM_ONLY_ACTION_REQUIRED" or "WOM_ONLY_IGNORED"))
            entry.State = EntityState.Detached;
        return (discarded, busy);
    }
}
