using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace SwedesClanTracker.Core;

public sealed record WomAttemptReview(
    int AttemptId, DateTimeOffset CreatedAt, int OwnerId, string? OwnerName,
    int? OriginalPlayerId, string? AttemptedName, int? CandidateId, string? RequestedRole, string? Outcome,
    int[] TransferReceiptIds, string? ReviewVersion, string? BlockedReason);

public sealed record WomReconciliationResult(
    bool Reconciled, bool Retryable, string Details, string? ObservedRole = null);

// An operator may recognize the observed role without approving a candidate,
// changing either rank, or attributing a possibly unrelated external update.
public sealed class PromotionWomRecovery(TrackerDbContext db, IWiseOldManClient wom)
{
    public const string ReconciledEvent = "PROMOTION_WOM_ATTEMPT_RECONCILED";
    private const string Changed = "This hold changed or already closed. Refresh /api/promotions/wom-attempts.";
    private const string Identity = "Verify the original WOM name, unique active owner and rename history. The hold stays open.";
    private const string Incomplete = "Attempt evidence is incomplete. Verify the original request before any further action.";

    public async Task<IReadOnlyList<WomAttemptReview>> ListAsync(CancellationToken ct)
    {
        var rows = await Open().OrderBy(x => x.Id).ToArrayAsync(ct);
        if (rows.Length == 0) return [];
        var cases = await ReviewCases.ReadAsync(db, ct);
        var reviews = new List<WomAttemptReview>();
        foreach (var row in rows) reviews.Add(await DescribeAsync(row, cases, ct));
        return reviews;
    }

    public async Task<WomReconciliationResult> ReconcileAsync(
        int id, string version, string actor, CancellationToken ct)
    {
        var stale = new WomReconciliationResult(false, false, Changed);
        var displayed = await CurrentAsync(id, ct);
        if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(actor) ||
            displayed?.ReviewVersion != version) return stale;

        // Same player-first order as approvals, manual WOM commands and merges.
        // Transfer receipts move with the attempt; previous owners must no longer exist.
        await using var tx = await ReviewCases.LockAsync(db, ct, displayed.OwnerId, displayed.OriginalPlayerId!.Value);
        if (tx is not null)
        {
            int[] evidence = [id, .. displayed.TransferReceiptIds];
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT "Id" FROM "LifecycleEvents" WHERE "Id" = ANY ({evidence}) ORDER BY "Id" FOR UPDATE""", ct);
        }
        if ((await CurrentAsync(id, ct))?.ReviewVersion != version) return stale;

        string? role;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            // Use the strict fresh/unique WOM name matcher, never the passive cache.
            role = (await wom.CheckRoleForUpdateAsync(displayed.AttemptedName!, timeout.Token)).Role;
            timeout.Token.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (PromotionWomAttempt.IsTimeout(ex) || ex is HttpRequestException or
            InvalidOperationException or NotSupportedException or WiseOldManRateLimitException)
        {
            ct.ThrowIfCancellationRequested();
            return new(false, true, "A fresh, unique Wise Old Man role could not be verified. The hold stays open. Check the roster and retry.");
        }
        if (!RankRules.IsKnownClanRank(role ?? "") ||
            RankRules.RankOrder(role!) < RankRules.RankOrder(displayed.RequestedRole!))
            return new(false, false, "The original WOM name must show the requested clan rank or higher. Check the roster; the hold stays open.");

        // Alias collisions and new reservations can appear even with row locks.
        if ((await CurrentAsync(id, ct))?.ReviewVersion != version) return stale;
        var attempt = await db.LifecycleEvents.SingleAsync(x => x.Id == id, ct);
        var standing = await db.Players.Where(p => p.Id == displayed.OwnerId).Select(p => p.CurrentRank).SingleAsync(ct);
        var caughtUp = RankRules.IsKnownClanRank(standing) && RankRules.RankOrder(standing) >= RankRules.RankOrder(role!);
        attempt.Status = "DONE"; // Never rewrite the original outcome or actor.
        db.Add(new LifecycleEvent
        {
            PlayerId = displayed.OwnerId, EventType = ReconciledEvent, Status = caughtUp ? "DONE" : "OPEN",
            CreatedAt = DateTimeOffset.UtcNow,
            MetadataJson = JsonUtil.Serialize(new
            {
                displayed.AttemptId, displayed.CandidateId, displayed.OriginalPlayerId, Player = displayed.AttemptedName,
                displayed.OwnerId, displayed.OwnerName, displayed.RequestedRole, ObservedRole = role,
                displayed.TransferReceiptIds, displayed.ReviewVersion, HandledBy = actor, Source = "web-wom-reconciliation"
            })
        });
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return new(true, false, "Observed the requested role or higher. This hold closed. No rank or promotion changed.", role);
    }

    // Stage under the same player lock as a successful explicit WOM command
    // (null rank) or an import that caught up with the observed role. A failed
    // command, mere dismissal, new candidate or elapsed time retires nothing.
    public static async Task<bool> RetireObservationsAsync(
        TrackerDbContext db, int ownerId, string username, string? importedRank, CancellationToken ct)
    {
        var rows = await db.LifecycleEvents.Where(e => e.PlayerId == ownerId &&
            e.EventType == ReconciledEvent && e.Status == "OPEN").ToArrayAsync(ct);
        // A verified rename preserves the canonical owner, not the display
        // name in the old audit. Retire only for that owner's current name.
        if (rows.Length == 0 || !await db.Players.AnyAsync(p => p.Id == ownerId && p.Username == username, ct))
            return false;
        var changed = false;
        foreach (var row in rows)
        {
            if (importedRank is not null &&
                (!LifecycleMetadataMatcher.TryGetStringProperty(row.MetadataJson, "ObservedRole", out var role) ||
                 !RankRules.IsKnownClanRank(role) || !RankRules.IsKnownClanRank(importedRank) ||
                 RankRules.RankOrder(importedRank) < RankRules.RankOrder(role))) continue;
            row.Status = "DONE";
            changed = true;
        }
        return changed;
    }

    private IQueryable<LifecycleEvent> Open() => db.LifecycleEvents.AsNoTracking().Where(e =>
        e.EventType == PromotionWomAttempt.EventType && e.Status == "OPEN");

    private async Task<WomAttemptReview?> CurrentAsync(int id, CancellationToken ct)
    {
        var row = await Open().SingleOrDefaultAsync(e => e.Id == id, ct);
        return row is null ? null : await DescribeAsync(row, await ReviewCases.ReadAsync(db, ct), ct);
    }

    private async Task<WomAttemptReview> DescribeAsync(LifecycleEvent row, ReviewCases cases, CancellationToken ct)
    {
        var current = cases.Get(row.PlayerId);
        var owner = current?.Player;
        var attempt = PromotionWomAttempt.Read(row);
        var review = new WomAttemptReview(row.Id, row.CreatedAt, row.PlayerId, owner?.Username,
            attempt?.PlayerId, attempt?.Player, attempt?.CandidateId, attempt?.RequestedRole, attempt?.Outcome,
            [], null, Incomplete);
        if (attempt is null || attempt.PlayerId <= 0 || attempt.CandidateId <= 0 ||
            string.IsNullOrWhiteSpace(attempt.Player) || !RankRules.IsKnownClanRank(attempt.OldRank) ||
            !RankRules.IsKnownClanRank(attempt.RequestedRole) ||
            RankRules.RankOrder(attempt.RequestedRole) <= RankRules.RankOrder(attempt.OldRank) ||
            attempt.Outcome is not ("Unknown" or "Acknowledged") ||
            (attempt.Outcome == "Acknowledged" && attempt.HttpStatus is not (>= 200 and < 300))) return review;

        var subject = cases.WomRoleSubject(attempt.Player);
        var blocked = review with { BlockedReason = Identity };
        if (owner is not { Status: PlayerStatus.ACTIVE } || subject.Owner != owner || subject.Reserved ||
            subject.Ambiguous || cases.IsControlled(owner) ||
            await MergeReviewPolicy.BlocksPromotionAsync(db, owner.Id, owner.Username, ct)) return blocked;

        var chain = new List<LifecycleEvent>();
        if (owner.Id != attempt.PlayerId)
        {
            var receipts = await db.LifecycleEvents.AsNoTracking().Where(e => e.PlayerId == row.PlayerId &&
                e.EventType == "MERGE_ACTION_APPLIED" && e.Id > row.Id).OrderBy(e => e.Id).ToArrayAsync(ct);
            var prior = attempt.PlayerId;
            var retired = new HashSet<int>();
            foreach (var receipt in receipts)
            {
                Transfer? transfer;
                try { transfer = JsonSerializer.Deserialize<Transfer>(receipt.MetadataJson, PromotionWomAttempt.EvidenceJson); }
                catch (JsonException) { continue; }
                if (transfer?.TransferredWomAttemptIds?.Contains(row.Id) != true) continue;

                // Historical receipts listing only pending candidates do not
                // prove which attempt or original player was transferred.
                if (transfer.Action is not ("confirm" or "reassign" or "manual-reassign") ||
                    transfer.TransferredPlayerId != prior || !retired.Add(prior) || transfer.CanonicalPlayerId <= 0 ||
                    !UsernameRules.SameWomRoleSubject(transfer.TransferredPlayer, attempt.Player) ||
                    !UsernameRules.SameWomRoleSubject(transfer.CanonicalPlayer, attempt.Player) ||
                    transfer.NewPlayer != transfer.CanonicalPlayer) return blocked;
                chain.Add(receipt);
                prior = transfer.CanonicalPlayerId;
            }
            var oldIds = retired.ToArray();
            if (prior != owner.Id || retired.Contains(owner.Id) ||
                await db.Players.AnyAsync(p => oldIds.Contains(p.Id), ct)) return blocked;
        }

        return review with
        {
            TransferReceiptIds = chain.Select(e => e.Id).ToArray(),
            ReviewVersion = ReviewCases.Fingerprint(new
            {
                row.Id, row.PlayerId, row.CreatedAt, row.MetadataJson, current!.Version,
                Transfers = chain.Select(e => new { e.Id, e.MetadataJson })
            }),
            BlockedReason = null
        };
    }

    private sealed record Transfer(
        string Action, int TransferredPlayerId, string TransferredPlayer, int CanonicalPlayerId,
        string CanonicalPlayer, string NewPlayer, int[]? TransferredWomAttemptIds);
}
