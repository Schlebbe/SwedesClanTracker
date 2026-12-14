using Microsoft.EntityFrameworkCore;

namespace SwedesClanTracker.Core;

// Compare the actual open rows, including incomplete reviews for which no
// operator version can be issued. Reopening an identical case changes its IDs.
internal sealed class SyncEvidence
{
    private sealed record Row(int Id, int PlayerId, string EventType, string MetadataJson);
    private readonly ILookup<int, Row> rows;

    private SyncEvidence(IEnumerable<Row> open) => rows = open.ToLookup(r => r.PlayerId);

    public static async Task<SyncEvidence> ReadAsync(TrackerDbContext db, CancellationToken ct, int? playerId = null)
    {
        var query = db.LifecycleEvents.AsNoTracking().Where(e => e.Status == "OPEN" && ReviewCases.SyncTypes.Contains(e.EventType));
        if (playerId.HasValue)
            query = query.Where(e => e.PlayerId == playerId &&
                e.EventType != "WOM_ONLY_ACTION_REQUIRED" && e.EventType != "WOM_ONLY_IGNORED");
        return new SyncEvidence(await query.OrderBy(e => e.Id)
            .Select(e => new Row(e.Id, e.PlayerId, e.EventType, e.MetadataJson)).ToListAsync(ct));
    }

    public bool Matches(SyncEvidence current, int id) => rows[id].SequenceEqual(current.rows[id]);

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
                    player.LastSynced is null;
            return observed.TryGetValue(player.Id, out var prior) && SamePlayer(prior, player) &&
                prior.LastSeen == player.LastSeen && prior.LastSynced == player.LastSynced && Matches(current, player.Id);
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
