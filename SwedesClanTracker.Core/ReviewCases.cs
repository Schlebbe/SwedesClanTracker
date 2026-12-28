using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace SwedesClanTracker.Core;

public sealed record ReviewIdentity(int Id, string Username, PlayerStatus Status);

public sealed record ReviewCase(
    ReviewIdentity Player,
    string Version,
    int? TempleRequiredId,
    int? WomRequiredId,
    int? MergeRequiredId,
    ReviewIdentity? SuggestedPrevious,
    string? SuggestionMetadata,
    int[] EventIds,
    bool HasMissingEvidence)
{
    public bool Matches(string? version) => string.Equals(Version, version, StringComparison.Ordinal);

    public bool IsSelectablePrevious => Player.Status is PlayerStatus.MISSING_PENDING_REVIEW or PlayerStatus.REMOVED_CONFIRMED;

    public async Task<bool> IsCurrentAsync(TrackerDbContext db, CancellationToken ct, ReviewCase? selected = null)
    {
        var current = await ReviewCases.ReadAsync(db, ct);
        if (!Matches(current.Get(Player.Id)?.Version) || current.IsControlled(Player)) return false;
        return selected is null ||
            (selected.Matches(current.Get(selected.Player.Id)?.Version) &&
             current.Find(selected.Player.Username) == selected.Player && !current.IsControlled(selected.Player, Player.Id));
    }

    // A requeue is delayed work. Bind the exact posted rows as well as the
    // case: a replacement can have the same version but a new message ID.
    public sealed record PostedCards(string Version, LifecycleEvent[] Posts)
    {
        public required IReadOnlyDictionary<int, string> PostVersions { get; init; }
    }

    public async Task<PostedCards> CapturePostsAsync(TrackerDbContext db, CancellationToken ct)
    {
        var related = await db.LifecycleEvents.AsNoTracking().Where(x => x.PlayerId == Player.Id &&
            (x.EventType == "WOM_RANK_MISMATCH_REQUIRED" || x.EventType == "WOM_ONLY_ACTION_REQUIRED") &&
            x.Status == "OPEN").ToListAsync(ct);
        var ids = related.Where(x => x.EventType != "WOM_ONLY_ACTION_REQUIRED" ||
            LifecycleMetadataMatcher.HasStringProperty(x.MetadataJson, "Username", Player.Username))
            .Select(x => x.Id).Concat(EventIds).ToHashSet();
        var rows = await db.LifecycleEvents.AsNoTracking().Where(x => x.PlayerId == Player.Id &&
            (x.EventType == "TEMPLE_MISSING_DISCORD_POSTED" || x.EventType == "WOM_MISSING_DISCORD_POSTED" ||
             x.EventType == "WOM_ONLY_DISCORD_POSTED" || x.EventType == "WOM_RANK_MISMATCH_DISCORD_POSTED" ||
             x.EventType == "MERGE_DISCORD_POSTED"))
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).ToListAsync(ct);
        var posts = rows.Where(x =>
            LifecycleMetadataMatcher.TryGetIntProperty(x.MetadataJson, "RequiredEventId", out var id) && ids.Contains(id))
            .DistinctBy(x => x.EventType).ToArray();
        var requirements = related.Where(x => ids.Contains(x.Id)).OrderBy(x => x.Id)
            .Select(x => new { x.Id, x.MetadataJson }).ToArray();
        // Keep the original aggregate token for initial requests. A partial retry
        // must survive a completed sibling's repost, never a changed case or card.
        string Fingerprint(IEnumerable<LifecycleEvent> selection) => ReviewCases.Fingerprint(new
        {
            Version,
            Related = requirements,
            Posts = selection.Select(x => new { x.Id, x.EventType, x.MetadataJson })
        });
        return new(Fingerprint(posts), posts)
        {
            PostVersions = posts.ToDictionary(x => x.Id, x => Fingerprint([x]))
        };
    }

    public bool IsMissing => Player.Status == PlayerStatus.MISSING_PENDING_REVIEW &&
        (TempleRequiredId.HasValue || WomRequiredId.HasValue);
}

/// <summary>
/// A short-lived snapshot, not an authorization credential. Neither an RSN, a player ID
/// nor a requirement ID is a version: names can be reused, cases reopened, and both
/// merge companion rows edited in place. Bind only decision evidence, not heartbeats,
/// LastSeen, post delivery or other incidental writes.
/// </summary>
public sealed class ReviewCases
{
    public const string Stale = "This review changed or is no longer actionable. Refresh the queue or use the latest Discord card after the next scan. If no current review appears, check for conflicting evidence.";
    public const string ChangedDuringRequest = "The review changed during a provider request. No decision was saved. Check provider membership and reopen the review.";
    // A WOM-only requirement is stored under an arbitrary tracker anchor.
    // Count aliases as competing evidence, never as proof of the subject.
    public static bool ReferencesWomOnlySubject(LifecycleEvent row, string username) =>
        row.EventType is "WOM_ONLY_ACTION_REQUIRED" or "WOM_ONLY_IGNORED" &&
        LifecycleMetadataMatcher.TryGetStringProperty(row.MetadataJson, "Username", out var value) &&
        UsernameRules.SameWomRoleSubject(value, username);

    public const string ReplacedCard = "DISCORD_REVIEW_CARD_REPLACED";
    internal static readonly string[] DecisionTypes =
    [
        "NEW_PLAYER", "DISCORD_MARK_RENAME_SUSPECT", "MISSING_IN_ROSTER", "TEMPLE_MISSING_ACTION_REQUIRED",
        "WOM_MISSING_ACTION_REQUIRED", "MERGE_SUGGESTED", "MERGE_ACTION_REQUIRED",
        TempleNameChangeReviewEventTypes.Required
    ];
    internal static readonly string[] SyncTypes =
    [
        .. DecisionTypes, "WOM_RANK_MISMATCH_REQUIRED", "WOM_RANK_MISMATCH_IGNORED",
        "WOM_ONLY_ACTION_REQUIRED", "WOM_ONLY_IGNORED", PlayerSnapshotContaminationGuard.EventType
    ];
    private readonly Dictionary<int, ReviewIdentity> players;
    private readonly ILookup<string, ReviewIdentity> byName;
    private readonly ILookup<int, LifecycleEvent> events;
    private readonly ILookup<int, LifecycleEvent> replacedCards;
    private readonly IReadOnlyList<OpenMergeReviewReference> references;
    private readonly HashSet<int> templeRenames;
    private readonly IReadOnlyList<LifecycleEvent> openDecisions;
    private readonly IReadOnlyList<OpenMergeReviewReference> womReservations;

    private ReviewCases(List<ReviewIdentity> players, List<LifecycleEvent> open, IEnumerable<LifecycleEvent> replacements,
        IReadOnlyList<OpenMergeReviewReference> references, IReadOnlyList<OpenMergeReviewReference> womReservations)
    {
        this.womReservations = womReservations;
        openDecisions = open;
        this.players = players.ToDictionary(x => x.Id);
        byName = players.ToLookup(x => Normalize(x.Username), StringComparer.OrdinalIgnoreCase);
        events = open.Where(x => x.EventType != TempleNameChangeReviewEventTypes.Required)
            .OrderBy(x => x.Id).ToLookup(x => x.PlayerId);
        // A forced replacement can leave old controls (including private
        // modals) alive. Rotate only the affected decision version. Do not
        // treat delivery metadata as an open requirement or sync evidence.
        var openIds = open.Select(x => (x.PlayerId, x.Id)).ToHashSet();
        replacedCards = replacements.Where(x =>
            LifecycleMetadataMatcher.TryGetIntProperty(x.MetadataJson, "RequiredEventId", out var id) &&
            openIds.Contains((x.PlayerId, id))).OrderBy(x => x.Id).ToLookup(x => x.PlayerId);
        templeRenames = open.Where(x => x.EventType == TempleNameChangeReviewEventTypes.Required)
            .Select(x => x.PlayerId).ToHashSet();
        // Keep the existing posted-metadata fallback, and also protect a suggestion
        // while a temporarily missing required companion is being repaired.
        this.references = references.Concat(open.Where(x => x.EventType == "MERGE_SUGGESTED")
            .Select(x =>
            {
                var metadata = Read(x);
                return new OpenMergeReviewReference(x.PlayerId,
                    metadata?.SuggestedPreviousPlayerId ?? metadata?.PreviousPlayerId,
                    Normalize(metadata?.SuggestedPrevious ?? metadata?.PreviousPlayer));
            })).ToArray();
    }

    public static async Task<ReviewCases> ReadAsync(TrackerDbContext db, CancellationToken ct)
    {
        var players = await db.Players.AsNoTracking()
            .Select(x => new ReviewIdentity(x.Id, x.Username, x.Status)).ToListAsync(ct);
        var rows = await db.LifecycleEvents.AsNoTracking()
            .Where(x => (x.Status == "OPEN" && DecisionTypes.Contains(x.EventType)) ||
                (x.Status == "DONE" && x.EventType == ReplacedCard))
            .ToListAsync(ct);
        var open = rows.Where(x => x.Status == "OPEN").ToList();
        var merges = open.Where(x => x.EventType == "MERGE_ACTION_REQUIRED").ToList();
        var references = await MergeReviewPolicy.GetCaseReferencesAsync(db, merges, ct);
        return new ReviewCases(players, open, rows.Where(x => x.EventType == ReplacedCard),
            references.ByOwner, references.ByRequirement);
    }

    // A confirmed handoff consumes the old requirements but deliberately keeps
    // the historical player MISSING until Temple shows the new name. Recreating
    // those rows would look exactly like a subsequent missing episode.
    public static bool AwaitingTempleHandoff(IEnumerable<LifecycleEvent> open, int playerId, string username) =>
        open.Any(x => x.EventType == TempleNameChangeReviewEventTypes.Required && x.Status == "OPEN" &&
            x.PlayerId == playerId && LifecycleMetadataMatcher.HasIntProperty(x.MetadataJson, "PreviousPlayerId", playerId) &&
            LifecycleMetadataMatcher.TryGetStringProperty(x.MetadataJson, "PreviousUsername", out var previous) &&
            MatchesName(username, previous) &&
            LifecycleMetadataMatcher.TryGetStringProperty(x.MetadataJson, "NewUsername", out var next) &&
            !string.IsNullOrWhiteSpace(next) && !MatchesName(username, next) &&
            LifecycleMetadataMatcher.TryGetStringProperty(x.MetadataJson, "ConfirmedAt", out var confirmed) &&
            !string.IsNullOrWhiteSpace(confirmed));

    // A free name can be taken by somebody else, who may even join the clan with it.
    // WOM recorded where our player went, and one account can't have both names, so
    // the old name coming back is not our player coming back.
    public static bool OldNameIsSomebodyElse(
        IEnumerable<LifecycleEvent> open, int playerId, string username, IEnumerable<string> womNames) =>
        open.Any(x => x.EventType == TempleNameChangeReviewEventTypes.Required && x.Status == "OPEN" && x.PlayerId == playerId &&
            LifecycleMetadataMatcher.HasStringProperty(x.MetadataJson, "Source", TempleNameChangeReviewEventTypes.RecordedByWom) &&
            LifecycleMetadataMatcher.TryGetStringProperty(x.MetadataJson, "PreviousUsername", out var previous) &&
            WomNameChanges.SameName(username, previous) &&
            LifecycleMetadataMatcher.TryGetStringProperty(x.MetadataJson, "NewUsername", out var next) &&
            !WomNameChanges.SameName(username, next) && WomNameChanges.FindName(womNames, next) is not null);

    private static readonly string[] WomReservationFields =
        ["PreviousUsername", "NewUsername", "SuggestedPrevious", "PreviousPlayer", "NewPlayer", "Username", "Player"];

    public (ReviewIdentity? Owner, bool Ambiguous, bool Reserved) WomRoleSubject(string username)
    {
        var key = UsernameRules.WomRoleKey(username);
        bool Matches(string? name) => string.Equals(UsernameRules.WomRoleKey(name), key, StringComparison.OrdinalIgnoreCase);
        var matches = players.Values.Where(x => Matches(x.Username)).Take(2).ToArray();
        if (key.Length == 0 || matches.Length > 1) return (null, true, false);
        var owner = matches.SingleOrDefault();

        // The destination in a Temple handoff may exist only on WOM. It
        // belongs to the review even when no Player row owns that name yet.
        var reserved = openDecisions.Any(e =>
            (e.EventType is TempleNameChangeReviewEventTypes.Required or "MERGE_SUGGESTED" or "MERGE_ACTION_REQUIRED") &&
            (e.PlayerId == owner?.Id || WomReservationFields.Any(field =>
                LifecycleMetadataMatcher.TryGetStringProperty(e.MetadataJson, field, out var value) && Matches(value))));
        reserved |= womReservations.Any(r => Matches(r.SuggestedPreviousUsername) ||
            (owner is not null && r.SuggestedPreviousPlayerId == owner.Id));
        return (owner, false, reserved);
    }

    public bool IsAmbiguous(string name) => byName[Normalize(name)].Skip(1).Any();

    public ReviewIdentity? Find(string? username)
    {
        var matches = byName[Normalize(username)].Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    public bool IsControlledByTemple(int playerId) => templeRenames.Contains(playerId);

    // Priority recovery is not a manual decision. Even incomplete legacy
    // cases may receive a stats turn, but only for the same owner and rows.
    public bool HasSameSyncEvidence(ReviewCases before, ReviewIdentity player) =>
        players.GetValueOrDefault(player.Id) == player && before.players.GetValueOrDefault(player.Id) == player &&
        IsControlledByMerge(player) == before.IsControlledByMerge(player) &&
        IsControlledByTemple(player.Id) == before.IsControlledByTemple(player.Id) &&
        events[player.Id].Select(e => (e.Id, e.EventType, e.MetadataJson))
            .SequenceEqual(before.events[player.Id].Select(e => (e.Id, e.EventType, e.MetadataJson)));

    public bool IsControlled(ReviewIdentity player, int? exceptMergeId = null) =>
        IsControlledByTemple(player.Id) || IsControlledByMerge(player, exceptMergeId);

    // Temple decisions must ignore their own reservation, not the competing
    // suggestion whose required companion has not been repaired yet.
    public bool IsControlledByMerge(ReviewIdentity player, int? exceptMergeId = null) =>
        MergeReviewPolicy.ControlsPreviousIdentity(references, player.Id, player.Username, exceptMergeId);

    internal bool HasTempleMissingEvidence(int playerId) =>
        events[playerId].Any(e => e.EventType is "MISSING_IN_ROSTER" or "TEMPLE_MISSING_ACTION_REQUIRED");

    internal static bool IsOpenDecision(LifecycleEvent row) =>
        row.Status == "OPEN" && DecisionTypes.Contains(row.EventType);

    public ReviewCase? Get(int id)
    {
        if (!players.TryGetValue(id, out var player)) return null;
        var evidence = events[id].ToArray();
        // A legacy sync can insert byte-identical companion rows in one pass.
        // Include ALL their IDs in the version, but only offer one card. Never
        // choose between conflicting suggestions or different required payloads.
        var suggestions = evidence.Where(x => x.EventType == "MERGE_SUGGESTED").DistinctBy(x => x.MetadataJson).ToArray();
        var requirements = evidence.Where(x => x.EventType == "MERGE_ACTION_REQUIRED").DistinctBy(x => x.MetadataJson).ToArray();
        ReviewIdentity? previous = null;
        if (player.Status == PlayerStatus.MERGE_SUGGESTED || suggestions.Length + requirements.Length != 0)
        {
            if (player.Status != PlayerStatus.MERGE_SUGGESTED ||
                suggestions.Length != 1 || requirements.Length != 1 ||
                !TryResolve(player, suggestions[0], out previous) ||
                !TryResolve(player, requirements[0], out var requiredPrevious) ||
                previous != requiredPrevious)
                return null;
        }

        // If a row survived a rename, never mint a fresh token for stale evidence.
        var missing = evidence.Where(x => x.EventType is "TEMPLE_MISSING_ACTION_REQUIRED" or
            "WOM_MISSING_ACTION_REQUIRED" or "MISSING_IN_ROSTER").ToArray();
        if (missing.GroupBy(x => x.EventType).Any(g => g.Count() > 1) ||
            missing.Any(x => !MatchesName(player.Username, Read(x)?.Username)))
            return null;

        var version = Fingerprint(new
        {
            Player = player,
            Evidence = Evidence(id),
            Previous = previous,
            PreviousEvidence = previous is null ? null : Evidence(previous.Id)
        });
        return new ReviewCase(player, version,
            missing.SingleOrDefault(x => x.EventType == "TEMPLE_MISSING_ACTION_REQUIRED")?.Id,
            missing.SingleOrDefault(x => x.EventType == "WOM_MISSING_ACTION_REQUIRED")?.Id,
            requirements.SingleOrDefault()?.Id, previous, suggestions.SingleOrDefault()?.MetadataJson,
            evidence.Select(x => x.Id).ToArray(), missing.Length > 0);
    }

    private object Evidence(int id) => events[id].Concat(replacedCards[id])
        .Select(x => new { x.Id, x.EventType, x.MetadataJson });

    private bool TryResolve(ReviewIdentity player, LifecycleEvent ev, out ReviewIdentity? previous)
    {
        previous = null;
        var m = Read(ev);
        if (m is null || !MatchesName(player.Username, m.NewPlayer ?? m.Username) ||
            (m.NewPlayerId.HasValue && m.NewPlayerId != player.Id)) return false;
        var name = m.SuggestedPrevious ?? m.PreviousPlayer;
        if (string.IsNullOrWhiteSpace(name))
            return !m.SuggestedPreviousPlayerId.HasValue && !m.PreviousPlayerId.HasValue; // manual review
        previous = Find(name);
        return previous is not null && previous.Id != player.Id &&
            (!m.PreviousPlayerId.HasValue || previous.Id == m.PreviousPlayerId) &&
            (!m.SuggestedPreviousPlayerId.HasValue || previous.Id == m.SuggestedPreviousPlayerId) &&
            (m.PreviousPlayer is null || MatchesName(previous.Username, m.PreviousPlayer));
    }

    private static bool MatchesName(string actual, string? expected) =>
        !string.IsNullOrWhiteSpace(expected) &&
        string.Equals(Normalize(actual), Normalize(expected), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string? name) => UsernameRules.NormalizeUsername(name ?? "");

    private sealed record Metadata(string? Username, string? NewPlayer, int? NewPlayerId,
        string? SuggestedPrevious, int? SuggestedPreviousPlayerId, string? PreviousPlayer, int? PreviousPlayerId);

    private static readonly JsonSerializerOptions MetadataOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    private static Metadata? Read(LifecycleEvent ev)
    {
        try { return JsonSerializer.Deserialize<Metadata>(ev.MetadataJson, MetadataOptions); }
        catch (JsonException) { return null; }
    }

    // 128 bits leaves room for action + IDs in Discord's 100-character custom IDs.
    public static string Fingerprint(object evidence) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(evidence)).AsSpan(0, 16));

    // Sync never waits behind a manual review's provider call. The caller
    // must keep its short transaction through the outcome save. Acquire player
    // rows in the decision order, then skip owners with a busy case row too.
    public static async Task<Dictionary<int, Player>> LockAvailableForSyncAsync(
        TrackerDbContext db, int[] ids, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql())
            return await db.Players.AsNoTracking().Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Sync locks require an active transaction.");

        var live = await db.Players.FromSqlInterpolated($"""
            SELECT * FROM "Players" WHERE "Id" = ANY ({ids}) ORDER BY "Id" FOR UPDATE SKIP LOCKED
            """).AsNoTracking().ToDictionaryAsync(p => p.Id, ct);
        var locked = live.Keys.ToArray();
        var busyOwners = await db.Database.SqlQuery<int>($"""
            WITH available AS (
                SELECT "Id" FROM "LifecycleEvents" WHERE "PlayerId" = ANY ({locked})
                AND "Status" = 'OPEN' AND "EventType" = ANY ({SyncTypes}) ORDER BY "Id" FOR UPDATE SKIP LOCKED
            )
            SELECT DISTINCT "PlayerId" AS "Value" FROM "LifecycleEvents" WHERE "PlayerId" = ANY ({locked})
            AND "Status" = 'OPEN' AND "EventType" = ANY ({SyncTypes}) AND "Id" NOT IN (SELECT "Id" FROM available)
            """).ToListAsync(ct);
        foreach (var id in busyOwners) live.Remove(id);
        return live;
    }

    // Serialize competing API and Discord decisions on these players only. Callers
    // must read the authoritative case AFTER acquiring the locks, before any provider
    // write. Disposing an uncommitted transaction leaves the case retryable.
    public static async Task<IDbContextTransaction?> LockAsync(
        TrackerDbContext db, CancellationToken ct, params int[] playerIds)
    {
        if (!db.Database.IsNpgsql()) return null;
        var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT "Id" FROM "Players" WHERE "Id" = ANY ({playerIds}) ORDER BY "Id" FOR UPDATE""", ct);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT "Id" FROM "LifecycleEvents" WHERE "PlayerId" = ANY ({playerIds}) AND "Status" = 'OPEN' AND "EventType" = ANY ({DecisionTypes}) ORDER BY "Id" FOR UPDATE""", ct);
            return tx;
        }
        catch
        {
            await tx.DisposeAsync();
            throw;
        }
    }

    // Do not queue an already observed absence or recovery behind an operator's
    // provider write. The operator might succeed remotely and roll back locally.
    public static async Task<(bool Acquired, IDbContextTransaction? Transaction)> LockMissingAsync(
        TrackerDbContext db, int id, CancellationToken ct, bool wait = false)
    {
        if (wait || !db.Database.IsNpgsql()) return (true, await LockAsync(db, ct, id));
        var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT "Id" FROM "Players" WHERE "Id" = {id} FOR UPDATE NOWAIT;
                SELECT "Id" FROM "LifecycleEvents" WHERE "PlayerId" = {id}
                    AND "Status" = 'OPEN' AND "EventType" = ANY ({DecisionTypes}) ORDER BY "Id" FOR UPDATE NOWAIT
                """, ct);
            return (true, tx);
        }
        catch (Exception ex)
        {
            await tx.DisposeAsync();
            if (ex is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.LockNotAvailable })
                return (false, null);
            throw;
        }
    }
}
