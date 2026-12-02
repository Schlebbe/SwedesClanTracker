namespace SwedesClanTracker.Core;

public sealed record RenameMatchEvaluation(
    bool IsMatch,
    int TotalLevelDelta,
    double EhbDelta,
    double EhpDelta,
    int CollectionsDelta,
    int PetCountDelta,
    double Score,
    string? EhbIgnoredReason);

public static class RenameReviewEventTypes
{
    public const string RecheckRequested = "RENAME_RECHECK_REQUESTED";
}

public static class RenameMatchRules
{
    public const int MaxSnapshotsToEvaluate = 5;
    public const int MaxTotalLevelDelta = 5;
    public const double MaxEhbDelta = 10;
    public const double MaxEhpDelta = 10;
    public const double MaxEhbDeltaWithStrongIdentity = 15;
    public const int MaxCollectionsDeltaWithStrongIdentity = 5;
    public const int MaxPetCountDeltaWithStrongIdentity = 1;
    public const int MaxCollectionsDeltaWhenIgnoringZeroEhb = 2;
    public const int MaxPetCountDeltaWhenIgnoringZeroEhb = 1;

    public static RenameMatchEvaluation EvaluateWithTrustedHistory(
        IReadOnlyList<PlayerSnapshot> previousSnapshots,
        PlayerSnapshot newSnapshot)
    {
        if (previousSnapshots.Count == 0)
        {
            return new RenameMatchEvaluation(false, 0, 0, 0, 0, 0, double.MaxValue, null);
        }

        var orderedSnapshots = previousSnapshots
            .OrderByDescending(x => x.Timestamp)
            .Take(MaxSnapshotsToEvaluate)
            .ToArray();
        var latestEvaluation = Evaluate(orderedSnapshots[0], newSnapshot);
        if (latestEvaluation.IsMatch || !HasStableIdentitySignals(latestEvaluation))
        {
            return latestEvaluation;
        }

        var historicalMatch = orderedSnapshots
            .Skip(1)
            .Select(snapshot => Evaluate(snapshot, newSnapshot))
            .Where(x => x.IsMatch)
            .OrderBy(x => x.Score)
            .FirstOrDefault();
        if (historicalMatch is null)
        {
            return latestEvaluation;
        }

        return historicalMatch with
        {
            EhbIgnoredReason = string.IsNullOrWhiteSpace(historicalMatch.EhbIgnoredReason)
                ? "historical-snapshot-after-latest-ehb-outlier"
                : $"{historicalMatch.EhbIgnoredReason};historical-snapshot-after-latest-ehb-outlier"
        };
    }

    public static RenameMatchEvaluation Evaluate(PlayerSnapshot previousSnapshot, PlayerSnapshot newSnapshot)
    {
        var totalLevelDelta = Math.Abs(previousSnapshot.TotalLevel - newSnapshot.TotalLevel);
        var ehbDelta = Math.Abs(previousSnapshot.Ehb - newSnapshot.Ehb);
        var ehpDelta = Math.Abs(previousSnapshot.Ehp - newSnapshot.Ehp);
        var collectionsDelta = Math.Abs(previousSnapshot.Collections - newSnapshot.Collections);
        var petCountDelta = Math.Abs(previousSnapshot.PetCount - newSnapshot.PetCount);

        var strictMatch =
            totalLevelDelta <= MaxTotalLevelDelta &&
            ehbDelta <= MaxEhbDelta &&
            ehpDelta <= MaxEhpDelta;
        if (strictMatch)
        {
            return new RenameMatchEvaluation(
                true,
                totalLevelDelta,
                ehbDelta,
                ehpDelta,
                collectionsDelta,
                petCountDelta,
                totalLevelDelta + ehbDelta + ehpDelta,
                null);
        }

        // EHB can be recalculated between snapshots. Keep the stricter rule above,
        // but allow a small EHB-only variance when the durable identity signals
        // (total level, EHP, collections, and pets) still agree closely.
        var strongIdentityMatch =
            totalLevelDelta <= MaxTotalLevelDelta &&
            ehbDelta <= MaxEhbDeltaWithStrongIdentity &&
            ehpDelta <= MaxEhpDelta &&
            collectionsDelta <= MaxCollectionsDeltaWithStrongIdentity &&
            petCountDelta <= MaxPetCountDeltaWithStrongIdentity;
        if (strongIdentityMatch)
        {
            return new RenameMatchEvaluation(
                true,
                totalLevelDelta,
                ehbDelta,
                ehpDelta,
                collectionsDelta,
                petCountDelta,
                500 + totalLevelDelta + ehbDelta + ehpDelta + collectionsDelta + petCountDelta,
                "strong-identity-match-with-tolerated-ehb-variance");
        }

        var zeroEhbLooksTransient =
            HasZeroAndNonZeroEhb(previousSnapshot.Ehb, newSnapshot.Ehb) &&
            totalLevelDelta <= MaxTotalLevelDelta &&
            ehpDelta <= MaxEhpDelta &&
            collectionsDelta <= MaxCollectionsDeltaWhenIgnoringZeroEhb &&
            petCountDelta <= MaxPetCountDeltaWhenIgnoringZeroEhb;
        if (zeroEhbLooksTransient)
        {
            return new RenameMatchEvaluation(
                true,
                totalLevelDelta,
                ehbDelta,
                ehpDelta,
                collectionsDelta,
                petCountDelta,
                totalLevelDelta + ehpDelta + collectionsDelta + petCountDelta + 1000,
                "zero-ehb-with-strong-total-ehp-collections-pet-match");
        }

        return new RenameMatchEvaluation(
            false,
            totalLevelDelta,
            ehbDelta,
            ehpDelta,
            collectionsDelta,
            petCountDelta,
            double.MaxValue,
            null);
    }

    private static bool HasZeroAndNonZeroEhb(double left, double right)
    {
        return (IsZero(left) && right > MaxEhbDelta) ||
            (IsZero(right) && left > MaxEhbDelta);
    }

    private static bool IsZero(double value) => Math.Abs(value) < 0.000001;

    private static bool HasStableIdentitySignals(RenameMatchEvaluation evaluation)
    {
        return evaluation.TotalLevelDelta <= MaxTotalLevelDelta &&
            evaluation.EhpDelta <= MaxEhpDelta &&
            evaluation.CollectionsDelta <= MaxCollectionsDeltaWithStrongIdentity &&
            evaluation.PetCountDelta <= MaxPetCountDeltaWithStrongIdentity &&
            evaluation.EhbDelta > MaxEhbDeltaWithStrongIdentity;
    }
}
