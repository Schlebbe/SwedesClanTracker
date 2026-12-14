using Microsoft.EntityFrameworkCore;

namespace SwedesClanTracker.Core;

// Compare the actual open rows, including incomplete reviews for which no
// operator version can be issued. Reopening an identical case changes its IDs.
internal sealed class SyncEvidence
{
    private static readonly string[] Types =
    [
        .. ReviewCases.DecisionTypes, "WOM_RANK_MISMATCH_REQUIRED", "WOM_RANK_MISMATCH_IGNORED",
        "WOM_ONLY_ACTION_REQUIRED", "WOM_ONLY_IGNORED", PlayerSnapshotContaminationGuard.EventType
    ];

    private sealed record Row(int Id, int PlayerId, string EventType, string MetadataJson);
    private readonly ILookup<int, Row> rows;

    private SyncEvidence(IEnumerable<Row> open) => rows = open.ToLookup(r => r.PlayerId);

    public static async Task<SyncEvidence> ReadAsync(TrackerDbContext db, CancellationToken ct, int? playerId = null)
    {
        var query = db.LifecycleEvents.AsNoTracking().Where(e => e.Status == "OPEN" && Types.Contains(e.EventType));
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
    public async Task<HashSet<int>> DiscardSupersededAsync(TrackerDbContext db,
        IReadOnlyDictionary<int, Player> observed, IReadOnlyList<Player> discovered, CancellationToken ct)
    {
        var players = db.ChangeTracker.Entries<Player>().Where(e => e.State == EntityState.Modified).ToList();
        var events = db.ChangeTracker.Entries<LifecycleEvent>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified).ToList();
        var ids = players.Select(p => p.Entity.Id).Concat(events.Select(e => e.Entity.PlayerId))
            .Concat(discovered.Select(p => p.Id)).Distinct().ToArray();
        if (ids.Length == 0) return [];

        var query = db.Database.IsNpgsql()
            ? db.Players.FromSqlInterpolated($"""
                SELECT * FROM "Players" WHERE "Id" = ANY ({ids}) ORDER BY "Id" FOR UPDATE SKIP LOCKED
                """)
            : db.Players.Where(p => ids.Contains(p.Id));
        var live = await query.AsNoTracking().ToDictionaryAsync(p => p.Id, ct);
        if (db.Database.IsNpgsql())
        {
            // Preserve the decision lock order used by manual review and by
            // deferred recovery; never wait on rows of a skipped player.
            var locked = live.Keys.ToArray();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT "Id" FROM "LifecycleEvents" WHERE "PlayerId" = ANY ({locked})
                AND "Status" = 'OPEN' AND "EventType" = ANY ({Types}) ORDER BY "Id" FOR UPDATE
                """, ct);
        }
        var current = await ReadAsync(db, ct);
        var added = discovered.ToDictionary(p => p.Id);
        var stale = ids.Where(id =>
        {
            if (!live.TryGetValue(id, out var player)) return true;
            if (added.TryGetValue(id, out var discovery))
                return player.Username != discovery.Username || player.Status != PlayerStatus.NEW_PENDING_REVIEW ||
                    player.LastSynced is not null;
            return !observed.TryGetValue(id, out var prior) || !SamePlayer(prior, player) ||
                prior.LastSeen != player.LastSeen || prior.LastSynced != player.LastSynced || !Matches(current, id);
        }).ToHashSet();

        if (stale.Count == 0) return stale;
        foreach (var player in players.Where(p => stale.Contains(p.Entity.Id))) player.State = EntityState.Detached;
        // WOM-only rows are anchored on an arbitrary player, not the subject.
        // Leave that cross-player reconciliation for the next consistent pass.
        foreach (var entry in events.Where(e => stale.Contains(e.Entity.PlayerId) ||
                     e.Entity.EventType is "WOM_ONLY_ACTION_REQUIRED" or "WOM_ONLY_IGNORED"))
            entry.State = EntityState.Detached;
        return stale;
    }
}
