using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Worker;

// Member conveys no rank. Look only at one fresh, same-pass WOM disappearance
// and arrival, and never turn the probe into a tracked player or a sync.
internal static class MemberRenameEvidence
{
    private const string ProbeEvent = "WOM_MEMBER_RENAME_PROBE";
    private sealed record Observation(TempleNameChangeDetection Pair, string Version,
        PlayerSnapshot History, DateTimeOffset CreatedAt);

    // Return the number of single-attempt Temple reads for the regular worker's pacing.
    public static async Task<int> ProbeAsync(TrackerDbContext db, ITempleProbeClient temple, IPlayerUpdateQueue queue,
        ILogger logger, CancellationToken ct)
    {
        if (await ObserveAsync(db, ct) is not { } initial ||
            await ReceiptAsync(db, initial, ct) is not null) return 0;
        var pair = initial.Pair;
        var receipt = new LifecycleEvent
        {
            EventType = ProbeEvent, Status = "DONE", PlayerId = pair.PreviousPlayerId,
            MetadataJson = JsonUtil.Serialize(new { pair.WomOnlyEventId, pair.WomMissingEventId }),
            CreatedAt = DateTimeOffset.UtcNow
        };

        // Claim the WOM-only event once, including across restart, timeouts
        // and unsuccessful matches. Don't lock a player during provider I/O.
        await using (var tx = await ReviewCases.LockAsync(db, ct, pair.PreviousPlayerId))
        {
            await LockWomOnlyAsync(db, pair.WomOnlyEventId!.Value, ct);
            if ((await ObserveAsync(db, ct))?.Version != initial.Version ||
                await ReceiptAsync(db, initial, ct) is not null || queue.HasPriorityRequests) return 0;
            db.LifecycleEvents.Add(receipt);
            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
        }

        var calls = 1;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var stats = await temple.GetPlayerStatsOnceAsync(pair.NewUsername, timeout.Token);
            if (stats is null) return calls;
            var candidate = new PlayerSnapshot
            {
                TotalLevel = stats.TotalLevel, Ehb = stats.Ehb, Ehp = stats.Ehp, Collections = stats.Collections
            };
            var old = initial.History;
            // No relaxed EHB match: the stronger signals needed to waive
            // that check (pets in particular) haven't been established.
            if (!Usable(candidate) || PlayerSnapshotContaminationGuard.Evaluate(old, candidate).IsContaminated ||
                RenameMatchRules.Evaluate(old, candidate) is not { IsMatch: true, EhbIgnoredReason: null,
                    CollectionsDelta: <= RenameMatchRules.MaxCollectionsDeltaWithStrongIdentity })
                return calls;

            // Evaluate a lower bound from the new name alone. No old pet count or
            // manual override is evidence of this person's eligibility.
            var rank = RankEvaluator.Evaluate(candidate).Rank;
            if (RankRules.RankOrder(rank) < RankRules.RankOrder(pair.Rank))
            {
                if (old.PetCount == 0 || (await ObserveAsync(db, ct))?.Version != initial.Version ||
                    queue.HasPriorityRequests) return calls;
                timeout.Token.ThrowIfCancellationRequested();
                calls++;
                var pets = await temple.GetPetsOnceAsync(pair.NewUsername, timeout.Token);
                if (pets is not >= 0 || Math.Abs(pets.Value - old.PetCount) > RenameMatchRules.MaxPetCountDeltaWithStrongIdentity)
                    return calls;
                candidate.PetCount = pets.Value;
                rank = RankEvaluator.Evaluate(candidate).Rank;
            }
            timeout.Token.ThrowIfCancellationRequested();
            if (!RankRules.IsExactKnownClanRankMatch(rank, pair.Rank)) return calls;
            if ((await ObserveAsync(db, ct))?.Version != initial.Version) return calls;
            receipt.MetadataJson = JsonUtil.Serialize(new
            {
                pair.WomOnlyEventId, pair.WomMissingEventId, TempleRank = rank,
                PetsRead = calls == 2, MatchedEvidence = initial.Version
            });
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Member rename probe {Id} could not confirm a match ({Reason}).",
                receipt.Id, ex.GetType().Name);
        }
        return calls;
    }

    public static async Task<TempleNameChangeDetection?> VerifiedAsync(
        TrackerDbContext db, CancellationToken ct, TempleNameChangeDetection? pending = null)
    {
        if (await ObserveAsync(db, ct, pending) is not { } observation ||
            await ReceiptAsync(db, observation, ct) is not { } receipt ||
            receipt.PlayerId != observation.Pair.PreviousPlayerId ||
            !LifecycleMetadataMatcher.HasStringProperty(receipt.MetadataJson, "MatchedEvidence", observation.Version) ||
            !LifecycleMetadataMatcher.HasStringProperty(receipt.MetadataJson, "TempleRank", observation.Pair.Rank))
            return null;
        return observation.Pair;
    }

    private static async Task<LifecycleEvent?> ReceiptAsync(TrackerDbContext db, Observation observation, CancellationToken ct)
    {
        var rows = await db.LifecycleEvents.AsNoTracking().Where(e => e.EventType == ProbeEvent &&
            e.CreatedAt >= observation.CreatedAt).ToListAsync(ct);
        return rows.FirstOrDefault(e => LifecycleMetadataMatcher.HasIntProperty(e.MetadataJson,
            "WomOnlyEventId", observation.Pair.WomOnlyEventId!.Value));
    }

    public static async Task LockWomOnlyAsync(TrackerDbContext db, int id, CancellationToken ct)
    {
        if (db.Database.IsNpgsql() && db.Database.CurrentTransaction is not null)
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT "Id" FROM "LifecycleEvents" WHERE "Id" = {id} AND "EventType" = 'WOM_ONLY_ACTION_REQUIRED' FOR UPDATE""", ct);
    }

    private static bool Usable(PlayerSnapshot s) =>
        s.TotalLevel > 0 && s.Collections >= 0 && s.PetCount >= 0 &&
        double.IsFinite(s.Ehb) && s.Ehb >= 0 && double.IsFinite(s.Ehp) && s.Ehp >= 0 &&
        (s.Ehb > 0 || s.Ehp > 0 || s.Collections > 0);

    private static async Task<Observation?> ObserveAsync(TrackerDbContext db, CancellationToken ct,
        TempleNameChangeDetection? pending = null)
    {
        var now = DateTimeOffset.UtcNow;
        var cutoff = now - DiscordPromotionBotWorker.TempleNameChangeDetectionWindow;
        // A posted review remains valid beyond discovery; recheck only its
        // original episode. Never choose between competing fresh subjects.
        var query = db.LifecycleEvents.AsNoTracking().Where(e => e.Status == "OPEN");
        var rows = await (pending is null
            ? query.Where(e => e.CreatedAt >= cutoff && (e.EventType == "WOM_ONLY_ACTION_REQUIRED" ||
                e.EventType == "WOM_MISSING_ACTION_REQUIRED" || e.EventType == "TEMPLE_MISSING_ACTION_REQUIRED" ||
                e.EventType == "MISSING_IN_ROSTER"))
            : query.Where(e => e.Id == pending.WomOnlyEventId || e.Id == pending.WomMissingEventId))
            .Take(3).ToListAsync(ct);
        if (rows.Count != 2 || rows.FirstOrDefault(e => e.EventType == "WOM_ONLY_ACTION_REQUIRED") is not { } added ||
            rows.FirstOrDefault(e => e.EventType == "WOM_MISSING_ACTION_REQUIRED") is not { } missing ||
            added.CreatedAt > now || missing.CreatedAt != added.CreatedAt ||
            !LifecycleMetadataMatcher.HasStringProperty(added.MetadataJson, "ActualWomRole", "member") ||
            !LifecycleMetadataMatcher.TryGetStringProperty(added.MetadataJson, "Username", out var name)) return null;
        name = UsernameRules.NormalizeUsername(name);

        var cases = await ReviewCases.ReadAsync(db, ct);
        var previous = cases.Get(missing.PlayerId);
        if (previous is not { IsMissing: true, TempleRequiredId: null } || previous.WomRequiredId != missing.Id ||
            previous.EventIds.Length != 1 || cases.IsControlledByMerge(previous.Player) ||
            cases.WomRoleSubject(previous.Player.Username) is not { Owner.Id: var id, Ambiguous: false } old || id != missing.PlayerId ||
            cases.WomRoleSubject(name) is not { Owner: null, Ambiguous: false } target ||
            (pending is null && (old.Reserved || target.Reserved))) return null;

        var related = await db.LifecycleEvents.AsNoTracking().Where(e =>
            (e.Status == "OPEN" && (e.EventType == "WOM_ONLY_IGNORED" || e.EventType == "WOM_ONLY_ACTION_REQUIRED" ||
                (e.EventType == PlayerSnapshotContaminationGuard.EventType && e.PlayerId == id))) ||
            (e.CreatedAt >= missing.CreatedAt && e.EventType == TempleNameChangeReviewEventTypes.ActionApplied))
            .ToListAsync(ct);
        if (related.Any(e => e.EventType == PlayerSnapshotContaminationGuard.EventType ||
            (e.EventType == TempleNameChangeReviewEventTypes.ActionApplied &&
                (e.PlayerId == id || LifecycleMetadataMatcher.HasStringProperty(e.MetadataJson, "NewUsername", name))) ||
            (e.Id != added.Id && ReviewCases.ReferencesWomOnlySubject(e, name)))) return null;

        var rank = await db.Players.AsNoTracking().Where(p => p.Id == id).Select(p => p.CurrentRank).SingleOrDefaultAsync(ct);
        if (rank is null || RankRules.RankOrder(rank) == 0) return null;
        var history = await db.PlayerSnapshots.AsNoTracking().Where(s => s.PlayerId == id)
            .OrderByDescending(s => s.Timestamp).ThenByDescending(s => s.Id).FirstOrDefaultAsync(ct);
        if (history is null || !Usable(history) || history.Timestamp > missing.CreatedAt) return null;

        var pair = new TempleNameChangeDetection(id, UsernameRules.NormalizeUsername(previous.Player.Username),
            name, rank, "Member", missing.Id, null, added.Id);
        // DetectedAt and the arbitrary WOM-only anchor change on a healthy
        // sync. Neither identifies the player. Bind actual decision evidence.
        var version = ReviewCases.Fingerprint(new
        {
            pair, missing.CreatedAt, missing.MetadataJson, history.Id, history.Timestamp,
            history.TotalLevel, history.Ehp, history.Ehb, history.Collections, history.PetCount
        });
        return new(pair, version, history, added.CreatedAt);
    }
}
