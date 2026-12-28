using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Worker;

// Asks Wise Old Man what became of a tracked name that left a roster. Only a name
// that the cached roster read already shows as gone costs a request, and WOM is
// asked again a few times because it can learn of a rename hours or days later.
internal static class WomRenameLookup
{
    public const string EventType = "WOM_NAME_CHANGE_LOOKUP";
    private const int MaxLookupsPerPass = 2;
    // A bad sync can empty the group. Those names did not all change.
    private const int MaxNewNamesPerPass = 15;
    private const int MaxRenamesInARow = 3;
    private static readonly TimeSpan NewestEpisode = TimeSpan.FromDays(4);
    private static readonly TimeSpan RecheckGoneName = TimeSpan.FromHours(6);
    // A name can be reused, so an old record says nothing about today's owner.
    private static readonly TimeSpan OldestRecord = TimeSpan.FromDays(14);
    private static readonly TimeSpan[] RetryAfter =
    [
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(50), TimeSpan.FromHours(5),
        TimeSpan.FromHours(18), TimeSpan.FromDays(1), TimeSpan.FromDays(1)
    ];
    private static readonly string[] MissingTypes =
        ["WOM_MISSING_ACTION_REQUIRED", "TEMPLE_MISSING_ACTION_REQUIRED", "MISSING_IN_ROSTER"];

    public sealed record State(string Username, int EpisodeEventId, DateTimeOffset MissingAt)
    {
        public int Attempts { get; init; }
        public DateTimeOffset? NextAttemptAt { get; init; }
        public DateTimeOffset? CheckedAt { get; init; }
        public long? RecordId { get; init; }
        public string? NewUsername { get; init; }
        public DateTimeOffset? RecordAt { get; init; }
        // WOM's latest record can also say that this name is itself the new one.
        public string? RenamedFrom { get; init; }
        public DateTimeOffset? RenamedFromAt { get; init; }
        public string? PendingNewUsername { get; init; }
    }

    public static State? Read(LifecycleEvent row)
    {
        try { return row.EventType == EventType ? JsonSerializer.Deserialize<State>(row.MetadataJson) : null; }
        catch (JsonException) { return null; }
    }

    /// <summary>The latest lookup for this player's current name, whether finished or not.</summary>
    public static async Task<State?> LatestAsync(TrackerDbContext db, int playerId, string username, CancellationToken ct)
    {
        var rows = await db.LifecycleEvents.AsNoTracking().Where(x => x.PlayerId == playerId && x.EventType == EventType)
            .OrderByDescending(x => x.Id).Take(5).ToListAsync(ct);
        return rows.Select(Read).FirstOrDefault(x => x is not null && WomNameChanges.SameName(x.Username, username));
    }

    public static async Task RunAsync(TrackerDbContext db, IWomNameChangeClient wom, IReadOnlyCollection<string> knownNames,
        ILogger logger, DateTimeOffset now, CancellationToken ct)
    {
        await QueueNewEpisodesAsync(db, knownNames, logger, now, ct);

        var open = await db.LifecycleEvents.Where(x => x.EventType == EventType && x.Status == "OPEN").ToListAsync(ct);
        if (open.Count == 0) return;
        var ids = open.Select(x => x.PlayerId).Distinct().ToArray();
        var players = await db.Players.AsNoTracking().Where(x => ids.Contains(x.Id))
            .Select(x => new { x.Id, x.Username, x.Status }).ToDictionaryAsync(x => x.Id, ct);

        var due = new List<(LifecycleEvent Row, State State)>();
        foreach (var row in open)
        {
            // Someone who was removed too early can still turn out to be renamed.
            if (Read(row) is not { } state || !players.TryGetValue(row.PlayerId, out var player) ||
                player.Status is not (PlayerStatus.MISSING_PENDING_REVIEW or PlayerStatus.REMOVED_CONFIRMED) ||
                !WomNameChanges.SameName(player.Username, state.Username))
                row.Status = "DONE";
            else if (state.NextAttemptAt is null || state.NextAttemptAt <= now)
                due.Add((row, state));
        }

        foreach (var (row, state) in due.OrderBy(x => x.State.NextAttemptAt ?? DateTimeOffset.MinValue).Take(MaxLookupsPerPass))
        {
            try
            {
                var next = await LookUpAsync(wom, state, knownNames, now, ct);
                row.MetadataJson = JsonUtil.Serialize(next);
                if (next.RecordId.HasValue || next.NextAttemptAt is null) row.Status = "DONE";
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or
                WiseOldManRateLimitException or OperationCanceledException)
            {
                // No answer is not an attempt. Leave every other name for later too.
                var retryAt = ex is WiseOldManRateLimitException limit && limit.RetryAfterUtc > now.AddMinutes(2)
                    ? limit.RetryAfterUtc : now.AddMinutes(2);
                row.MetadataJson = JsonUtil.Serialize(state with { NextAttemptAt = retryAt });
                logger.LogWarning("Wise Old Man name lookup unavailable ({Reason}). Next attempt after {RetryAt:O}.",
                    ex.GetType().Name, retryAt);
                break;
            }
            await db.SaveChangesAsync(ct);
        }
        await db.SaveChangesAsync(ct);
    }

    private static async Task QueueNewEpisodesAsync(TrackerDbContext db, IReadOnlyCollection<string> knownNames,
        ILogger logger, DateTimeOffset now, CancellationToken ct)
    {
        var cutoff = now - NewestEpisode;
        var missing = await (from row in db.LifecycleEvents.AsNoTracking()
            join player in db.Players on row.PlayerId equals player.Id
            where row.Status == "OPEN" && MissingTypes.Contains(row.EventType) && row.CreatedAt >= cutoff &&
                player.Status == PlayerStatus.MISSING_PENDING_REVIEW
            select new { row.Id, row.PlayerId, row.CreatedAt, player.Username }).ToListAsync(ct);
        if (missing.Count == 0) return;

        var ids = missing.Select(x => x.PlayerId).Distinct().ToArray();
        var known = (await db.LifecycleEvents.AsNoTracking()
                .Where(x => x.EventType == EventType && ids.Contains(x.PlayerId)).ToListAsync(ct))
            .Select(x => (x.PlayerId, x.Status, State: Read(x))).ToList();
        var added = new List<LifecycleEvent>();
        foreach (var episode in missing.GroupBy(x => x.PlayerId))
        {
            // A second roster can lose the same name later. That is still one episode.
            var first = episode.MinBy(x => x.Id)!;
            if (known.Any(x => x.PlayerId == episode.Key && (x.Status == "OPEN" ||
                    x.State is { } state && WomNameChanges.SameName(state.Username, first.Username) &&
                    episode.Any(row => row.Id == state.EpisodeEventId || row.CreatedAt <= state.CheckedAt) &&
                    !HasMovedOn(state)))) continue;
            added.Add(new LifecycleEvent
            {
                PlayerId = episode.Key, EventType = EventType, Status = "OPEN", CreatedAt = now,
                MetadataJson = JsonUtil.Serialize(new State(first.Username, first.Id, episode.Min(x => x.CreatedAt)))
            });
        }
        // The new name left the rosters as well, so they may have changed name again.
        bool HasMovedOn(State state) => state.NewUsername is not null && state.CheckedAt < now - RecheckGoneName &&
            knownNames.Count > 0 && WomNameChanges.FindName(knownNames, state.NewUsername) is null;

        if (added.Count > MaxNewNamesPerPass)
        {
            logger.LogWarning("{Count} names disappeared at once. Not looking them up on Wise Old Man.", added.Count);
            return;
        }
        db.LifecycleEvents.AddRange(added);
        await db.SaveChangesAsync(ct);
    }

    private static async Task<State> LookUpAsync(IWomNameChangeClient wom, State state,
        IReadOnlyCollection<string> knownNames, DateTimeOffset now, CancellationToken ct)
    {
        var changes = await wom.FindNameChangesAsync(state.Username, ct);
        // If more than one account has left this name lately, ours is the one still in the clan.
        var record = WomNameChanges.Away(changes, state.Username).Where(x => x.At >= state.MissingAt - OldestRecord)
            .OrderByDescending(x => WomNameChanges.FindName(knownNames, x.NewName) is not null).FirstOrDefault();
        var attempts = state.Attempts + 1;
        var next = state with
        {
            Attempts = attempts,
            CheckedAt = now,
            NextAttemptAt = attempts <= RetryAfter.Length ? now + RetryAfter[attempts - 1] : null,
            PendingNewUsername = changes.FirstOrDefault(x => x.IsPending && x.ChangesName &&
                WomNameChanges.SameName(x.OldName, state.Username))?.NewName,
            RenamedFrom = null,
            RenamedFromAt = null
        };
        if (record is null)
            return WomNameChanges.Into(changes, state.Username) is { } into
                ? next with { RenamedFrom = into.OldName, RenamedFromAt = into.At } : next;

        // Two quick renames leave the middle name on neither roster.
        for (var step = 1; step < MaxRenamesInARow && WomNameChanges.FindName(knownNames, record.NewName) is null; step++)
        {
            var later = WomNameChanges.Away(await wom.FindNameChangesAsync(record.NewName, ct), record.NewName)
                .FirstOrDefault(x => x.At >= record.At && WomNameChanges.SameAccount(x, record));
            if (later is null) break;
            record = later;
        }
        if (WomNameChanges.SameName(record.NewName, state.Username)) return next;
        return next with { RecordId = record.Id, NewUsername = record.NewName, RecordAt = record.At, NextAttemptAt = null };
    }
}
