using Microsoft.EntityFrameworkCore;

namespace SwedesClanTracker.Core;

public static class MissingReviewLifecycle
{
    public const string RemovalBlocked =
        "The original absence is not confirmed. No removal was attempted. Check the rosters and refresh the review.";

    public const string Busy = "Another decision is in progress. No removal was attempted. Refresh the review.";

    // A provider operates on a normalized name, not a local ID. An alias or a
    // reservation on another player does not change this player's version.
    public static bool HasSingleOwner(ReviewCases cases, ReviewCase review)
    {
        var subject = cases.WomRoleSubject(review.Player.Username);
        return subject.Owner == review.Player && !subject.Ambiguous && !subject.Reserved &&
            !cases.IsControlled(review.Player);
    }

    public static bool? WomMembership(IReadOnlyDictionary<string, string> roles, string username)
    {
        if (UsernameRules.WomRoleKey(username).Length == 0) return null;
        var matches = roles.Where(row => UsernameRules.SameWomRoleSubject(row.Key, username)).Take(2).ToArray();
        if (matches.Length == 0) return false;
        return matches.Length == 1 && !string.IsNullOrWhiteSpace(matches[0].Value) ? true : null;
    }

    public static Task<DateTimeOffset> LastSightingAsync(TrackerDbContext db, int id, CancellationToken ct) =>
        db.Players.AsNoTracking().Where(p => p.Id == id).Select(p => p.LastSeen).FirstOrDefaultAsync(ct);

    // Check LastSeen only when acting on Temple absence, from just before
    // the roster read. Ordinary Temple heartbeats do not expire WOM cards.
    public static async Task<bool> IsObservationCurrentAsync(
        TrackerDbContext db, ReviewCase review, CancellationToken ct, DateTimeOffset? templeSighting = null)
    {
        var current = await ReviewCases.ReadAsync(db, ct);
        return review.Player.Status == PlayerStatus.MISSING_PENDING_REVIEW && HasSingleOwner(current, review) &&
            review.Matches(current.Get(review.Player.Id)?.Version) &&
            (!templeSighting.HasValue || await LastSightingAsync(db, review.Player.Id, ct) == templeSighting);
    }

    private static readonly string[] PairEventTypes =
    [
        "MISSING_IN_ROSTER",
        "TEMPLE_MISSING_ACTION_REQUIRED"
    ];

    public static async Task EnsureOpenPairAsync(
        TrackerDbContext db,
        Player player,
        string source,
        CancellationToken ct)
    {
        var existing = await db.LifecycleEvents.AsNoTracking()
            .Where(x => x.PlayerId == player.Id &&
                        x.Status == "OPEN" &&
                        (PairEventTypes.Contains(x.EventType) || x.EventType == TempleNameChangeReviewEventTypes.Required))
            .ToListAsync(ct);

        // Both /update and a queued priority request can observe the old
        // name missing while Temple is changing it. Keep any genuine later
        // evidence intact, but do not manufacture a fresh episode here.
        if (ReviewCases.AwaitingTempleHandoff(existing, player.Id, player.Username)) return;

        var trackedOpenTypes = db.ChangeTracker
            .Entries<LifecycleEvent>()
            .Where(x => x.State != EntityState.Deleted &&
                        x.Entity.PlayerId == player.Id &&
                        x.Entity.Status == "OPEN" &&
                        PairEventTypes.Contains(x.Entity.EventType))
            .Select(x => x.Entity.EventType)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var openTypes = existing
            .Select(x => x.EventType)
            .Concat(trackedOpenTypes)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var now = DateTimeOffset.UtcNow;

        if (!openTypes.Contains("MISSING_IN_ROSTER"))
        {
            db.LifecycleEvents.Add(new LifecycleEvent
            {
                PlayerId = player.Id,
                EventType = "MISSING_IN_ROSTER",
                MetadataJson = JsonUtil.Serialize(new { player.Username, MissingAt = now, Source = source }),
                Status = "OPEN",
                CreatedAt = now
            });
        }

        if (!openTypes.Contains("TEMPLE_MISSING_ACTION_REQUIRED"))
        {
            db.LifecycleEvents.Add(new LifecycleEvent
            {
                PlayerId = player.Id,
                EventType = "TEMPLE_MISSING_ACTION_REQUIRED",
                MetadataJson = JsonUtil.Serialize(new { player.Username, MissingAt = now, Source = source }),
                Status = "OPEN",
                CreatedAt = now
            });
        }
    }
}
