using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace SwedesClanTracker.Core;

public interface ITrackerSyncService
{
    Task<IReadOnlyList<int>> SyncRosterAndQueueAsync(CancellationToken ct, ISet<int>? newlyDiscovered = null);
    Task ProcessPlayerAsync(int playerId, CancellationToken ct, int[]? priorityRequestIds = null);
}

public class TrackerSyncService(TrackerDbContext db, ITempleClient templeClient, IWiseOldManClient wiseOldManClient) : ITrackerSyncService
{
    public async Task<IReadOnlyList<int>> SyncRosterAndQueueAsync(CancellationToken ct, ISet<int>? newlyDiscovered = null)
    {
        var now = DateTimeOffset.UtcNow;
        var roster = await templeClient.GetRosterAsync(ct);
        var rosterSet = roster
            .Select(NormalizeUsername)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var existing = await db.Players
            .OrderBy(x => x.LastSynced == null ? 0 : 1)
            .ThenBy(x => x.LastSynced)
            .ThenBy(x => x.ManualPetOverride == null && x.StoredPetCount == 0 ? 0 : 1)
            .ThenBy(x => x.Username)
            .ToListAsync(ct);
        var trackedDbUsernames = existing
            .Select(x => NormalizeUsername(x.Username))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Temple membership is the discovery source. Persist newly discovered
        // players and their NEW_PLAYER events before consulting WOM so a
        // temporary WOM failure cannot lose the discovery.
        var discoveredPlayers = new List<Player>();
        foreach (var username in rosterSet.Where(trackedDbUsernames.Add).OrderBy(x => x))
        {
            var p = new Player
            {
                Username = username,
                LastSeen = now,
                Status = PlayerStatus.NEW_PENDING_REVIEW
            };
            db.Players.Add(p);
            discoveredPlayers.Add(p);
        }

        if (discoveredPlayers.Count > 0)
        {
            // Events have no FK navigation: we need generated player IDs first.
            // Roll back both saves together, without holding locks over provider I/O.
            await using var discovery = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(ct)
                : null;
            await db.SaveChangesAsync(ct);
            foreach (var p in discoveredPlayers)
            {
                db.LifecycleEvents.Add(new LifecycleEvent
                {
                    PlayerId = p.Id,
                    EventType = "NEW_PLAYER",
                    MetadataJson = JsonUtil.Serialize(new { p.Username, CreatedAt = now }),
                    Status = "OPEN",
                    CreatedAt = now
                });
            }

            await db.SaveChangesAsync(ct);
            if (discovery is not null) await discovery.CommitAsync(ct);
        }

        // WOM-dependent status, rank, and review work remains unchanged and is
        // intentionally allowed to propagate its fetch failure to the worker.
        var womRoles = await wiseOldManClient.GetMemberRolesForReconciliationAsync(ct);
        // Repair before evaluating ANY previous identity, regardless of iteration order.
        // A missing Temple subject will leave merge review below, so never open a new companion for it.
        await RepairMergeCompanionsAsync(existing.Where(p => p.Status == PlayerStatus.MERGE_SUGGESTED &&
            rosterSet.Contains(NormalizeUsername(p.Username))).ToArray(), now, ct);
        var openMergeReviews = await MergeReviewPolicy.GetOpenReferencesAsync(db, ct, includeStaged: true);
        var templeHandoffs = await db.LifecycleEvents.AsNoTracking()
            .Where(x => x.EventType == TempleNameChangeReviewEventTypes.Required && x.Status == "OPEN")
            .ToListAsync(ct);
        var queue = new List<int>();
        var recoveries = new List<(Player Player, LifecycleEvent Requirement)>();

        foreach (var player in existing)
        {
            await CloseReviewLifecycleEventsResolvedByStatusAsync(player, ct);

            womRoles.TryGetValue(NormalizeUsername(player.Username), out var womRole);
            var missingInWom = string.IsNullOrWhiteSpace(womRole);
            var previousIdentityIsControlledByMerge = MergeReviewPolicy.ControlsPreviousIdentity(
                openMergeReviews,
                player.Id,
                player.Username);

            if (player.Status == PlayerStatus.MISSING_PENDING_REVIEW &&
                ReviewCases.AwaitingTempleHandoff(templeHandoffs, player.Id, player.Username) &&
                (missingInWom || !rosterSet.Contains(NormalizeUsername(player.Username))))
                continue;

            if (rosterSet.Contains(NormalizeUsername(player.Username)))
            {
                player.LastSeen = now;
                if (missingInWom && player.Status is not (PlayerStatus.MERGE_SUGGESTED or PlayerStatus.REMOVED_CONFIRMED))
                {
                    var wasNew = player.Status == PlayerStatus.NEW_PENDING_REVIEW && player.LastSynced is null;
                    player.Status = PlayerStatus.MISSING_PENDING_REVIEW;
                    var closed = await CloseOpenLifecycleEventsAsync(player.Id, ct, "NEW_PLAYER", "MERGE_SUGGESTED", "MERGE_ACTION_REQUIRED");
                    var hasWomPendingAction = await db.LifecycleEvents.AnyAsync(x =>
                        x.PlayerId == player.Id &&
                        x.EventType == "WOM_MISSING_ACTION_REQUIRED" &&
                        x.Status == "OPEN", ct);
                    if (!hasWomPendingAction)
                    {
                        // Carry only a proven discovery through a transient WOM absence.
                        // A blank LastSynced on a legacy ACTIVE identity is not evidence.
                        var interrupted = wasNew && !previousIdentityIsControlledByMerge &&
                            closed is [{ EventType: "NEW_PLAYER" } discovery] &&
                            LifecycleMetadataMatcher.HasStringProperty(discovery.MetadataJson, "Username", player.Username);
                        db.LifecycleEvents.Add(new LifecycleEvent
                        {
                            PlayerId = player.Id,
                            EventType = "WOM_MISSING_ACTION_REQUIRED",
                            MetadataJson = interrupted
                                ? JsonUtil.Serialize(new { player.Username, MissingAt = now, DiscoveredPlayerId = player.Id, Source = DeferredDiscovery.Source })
                                : JsonUtil.Serialize(new { player.Username, MissingAt = now }),
                            Status = "OPEN",
                            CreatedAt = now
                        });
                    }
                }
                else if (player.Status == PlayerStatus.MISSING_PENDING_REVIEW)
                {
                    player.Status = PlayerStatus.ACTIVE;
                    var resolved = await CloseOpenLifecycleEventsAsync(player.Id, ct,
                        "NEW_PLAYER",
                        "MERGE_SUGGESTED",
                        "MERGE_ACTION_REQUIRED",
                        "MISSING_IN_ROSTER",
                        "TEMPLE_MISSING_ACTION_REQUIRED",
                        "WOM_MISSING_ACTION_REQUIRED");
                    if (!previousIdentityIsControlledByMerge && resolved is [var missing] &&
                        DeferredDiscovery.CanRestore(player, missing))
                        recoveries.Add((player, missing));
                }
                if (!missingInWom)
                {
                    await EnsureWomRankMismatchLifecycleAsync(player, womRole!, now, ct);
                }
                queue.Add(player.Id);
            }
            else if (player.Status != PlayerStatus.REMOVED_CONFIRMED)
            {
                player.Status = PlayerStatus.MISSING_PENDING_REVIEW;
                await CloseOpenLifecycleEventsAsync(player.Id, ct, "NEW_PLAYER", "MERGE_SUGGESTED", "MERGE_ACTION_REQUIRED");

                // A previous username that is already controlled by an open
                // rename review is expected to be absent while the decision is
                // pending. Preserve any existing evidence, but do not create a
                // new independent missing decision on every roster sync.
                if (previousIdentityIsControlledByMerge)
                {
                    continue;
                }

                var hasOpenMissingEvent = await db.LifecycleEvents.AnyAsync(x =>
                    x.PlayerId == player.Id &&
                    x.EventType == "MISSING_IN_ROSTER" &&
                    x.Status == "OPEN", ct);
                if (!hasOpenMissingEvent)
                {
                    db.LifecycleEvents.Add(new LifecycleEvent
                    {
                        PlayerId = player.Id,
                        EventType = "MISSING_IN_ROSTER",
                        MetadataJson = JsonUtil.Serialize(new { player.Username, MissingAt = now }),
                        Status = "OPEN",
                        CreatedAt = now
                    });
                }
                var hasPendingAction = await db.LifecycleEvents.AnyAsync(x =>
                    x.PlayerId == player.Id &&
                    x.EventType == "TEMPLE_MISSING_ACTION_REQUIRED" &&
                    x.Status == "OPEN", ct);
                if (!hasPendingAction)
                {
                    db.LifecycleEvents.Add(new LifecycleEvent
                    {
                        PlayerId = player.Id,
                        EventType = "TEMPLE_MISSING_ACTION_REQUIRED",
                        MetadataJson = JsonUtil.Serialize(new { player.Username, MissingAt = now }),
                        Status = "OPEN",
                        CreatedAt = now
                    });
                }
            }
        }

        // Preserve the existing queue contract: discovered ids are returned
        // after pre-existing players, but only after WOM-dependent work succeeds.
        queue.AddRange(discoveredPlayers.Select(x => x.Id));

        await EnsureWomOnlyActionRequiredLifecycleAsync(
            now,
            rosterSet,
            trackedDbUsernames,
            womRoles,
            ct);

        // Keep the roster's single final save. Lock only affected discoveries,
        // in the same order as manual decisions, after every provider read.
        await using var recovery = recoveries.Count == 0 ? null :
            await ReviewCases.LockAsync(db, ct, recoveries.Select(x => x.Player.Id).Order().ToArray());
        if (recoveries.Count > 0) await DeferredDiscovery.RestoreRosterAsync(db, recoveries, now, ct);
        await db.SaveChangesAsync(ct);
        if (recovery is not null) await recovery.CommitAsync(ct);
        // Only this successful pass can grant a first-discovery queue turn.
        // Existing NEW players may already have attempted a stats fetch.
        newlyDiscovered?.UnionWith(discoveredPlayers.Select(x => x.Id));
        return queue;
    }

    private async Task EnsureWomOnlyActionRequiredLifecycleAsync(
        DateTimeOffset now,
        HashSet<string> rosterUsernames,
        HashSet<string> dbUsernames,
        IReadOnlyDictionary<string, string> womRoles,
        CancellationToken ct)
    {
        var anchorPlayerId = await db.Players
            .OrderBy(x => x.Id)
            .Select(x => (int?)x.Id)
            .FirstOrDefaultAsync(ct);
        if (!anchorPlayerId.HasValue) return;

        var openIgnored = await db.LifecycleEvents
            .Where(x => x.EventType == "WOM_ONLY_IGNORED" && x.Status == "OPEN")
            .ToListAsync(ct);
        var ignoredByUsername = openIgnored
            .Select(x => (Event: x, Username: ReadLifecycleUsername(x.MetadataJson)))
            .Where(x => !string.IsNullOrWhiteSpace(x.Username))
            .GroupBy(x => NormalizeUsername(x.Username!), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(x => x.Event.CreatedAt).Select(x => x.Event).ToList(),
                StringComparer.OrdinalIgnoreCase);

        foreach (var ignoredGroup in ignoredByUsername.Values)
        {
            ignoredGroup[0].PlayerId = anchorPlayerId.Value;
            foreach (var duplicateIgnored in ignoredGroup.Skip(1))
            {
                duplicateIgnored.Status = "DONE";
            }
        }

        var ignoredSet = ignoredByUsername.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var mergeSuppressedUsernames = await GetMergePendingPreviousUsernamesAsync(ct);

        var openRequired = await db.LifecycleEvents
            .Where(x => x.EventType == "WOM_ONLY_ACTION_REQUIRED" && x.Status == "OPEN")
            .ToListAsync(ct);
        var requiredByUsername = openRequired
            .Select(x => (Event: x, Username: ReadLifecycleUsername(x.MetadataJson)))
            .Where(x => !string.IsNullOrWhiteSpace(x.Username))
            .GroupBy(x => NormalizeUsername(x.Username!), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(x => x.Event.CreatedAt).Select(x => x.Event).ToList(),
                StringComparer.OrdinalIgnoreCase);

        foreach (var requiredGroup in requiredByUsername.Values)
        {
            foreach (var duplicateRequired in requiredGroup.Skip(1))
            {
                duplicateRequired.Status = "DONE";
            }
        }

        foreach (var openEventWithoutUsername in openRequired.Where(x => string.IsNullOrWhiteSpace(ReadLifecycleUsername(x.MetadataJson))))
        {
            openEventWithoutUsername.Status = "DONE";
        }

        foreach (var (womUsername, womRoleRaw) in womRoles)
        {
            var normalizedUsername = NormalizeUsername(womUsername);
            var womRole = womRoleRaw?.Trim() ?? "";
            if (!ShouldRequireWomOnlyAction(normalizedUsername, womRole, rosterUsernames, dbUsernames, ignoredSet))
            {
                continue;
            }
            if (mergeSuppressedUsernames.Contains(normalizedUsername))
            {
                continue;
            }

            if (requiredByUsername.TryGetValue(normalizedUsername, out var existingRequired) && existingRequired.Count > 0)
            {
                var requiredEvent = existingRequired[0];
                requiredEvent.PlayerId = anchorPlayerId.Value;
                requiredEvent.MetadataJson = JsonUtil.Serialize(new
                {
                    Username = normalizedUsername,
                    ActualWomRole = womRole,
                    Source = "roster-sync",
                    DetectedAt = now
                });
                continue;
            }

            db.LifecycleEvents.Add(new LifecycleEvent
            {
                PlayerId = anchorPlayerId.Value,
                EventType = "WOM_ONLY_ACTION_REQUIRED",
                MetadataJson = JsonUtil.Serialize(new
                {
                    Username = normalizedUsername,
                    ActualWomRole = womRole,
                    Source = "roster-sync",
                    DetectedAt = now
                }),
                Status = "OPEN",
                CreatedAt = now
            });
        }

        foreach (var (username, requiredEvents) in requiredByUsername)
        {
            if (requiredEvents.Count == 0) continue;
            if (!womRoles.TryGetValue(username, out var womRoleRaw))
            {
                requiredEvents[0].Status = "DONE";
                continue;
            }

            var womRole = womRoleRaw?.Trim() ?? "";
            if (!ShouldRequireWomOnlyAction(username, womRole, rosterUsernames, dbUsernames, ignoredSet))
            {
                requiredEvents[0].Status = "DONE";
                continue;
            }
            if (mergeSuppressedUsernames.Contains(username))
            {
                requiredEvents[0].Status = "DONE";
                continue;
            }

            requiredEvents[0].PlayerId = anchorPlayerId.Value;
            requiredEvents[0].MetadataJson = JsonUtil.Serialize(new
            {
                Username = username,
                ActualWomRole = womRole,
                Source = "roster-sync",
                DetectedAt = now
            });
        }
    }

    private static bool ShouldRequireWomOnlyAction(
        string normalizedUsername,
        string womRole,
        HashSet<string> rosterUsernames,
        HashSet<string> dbUsernames,
        HashSet<string> ignoredUsernames)
    {
        if (string.IsNullOrWhiteSpace(normalizedUsername)) return false;
        if (string.IsNullOrWhiteSpace(womRole)) return false;
        if (dbUsernames.Contains(normalizedUsername)) return false;
        if (rosterUsernames.Contains(normalizedUsername)) return false;
        if (ignoredUsernames.Contains(normalizedUsername)) return false;
        return !IsSpecialWomRole(womRole);
    }

    private static string? ReadLifecycleUsername(string metadataJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(metadataJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!doc.RootElement.TryGetProperty("Username", out var usernameProperty)) return null;
            if (usernameProperty.ValueKind != JsonValueKind.String) return null;
            return NormalizeUsername(usernameProperty.GetString() ?? "");
        }
        catch
        {
            return null;
        }
    }

    private async Task<HashSet<string>> GetMergePendingPreviousUsernamesAsync(CancellationToken ct)
    {
        var references = await MergeReviewPolicy.GetOpenReferencesAsync(db, ct, includeStaged: true);
        var usernames = references
            .Select(x => x.SuggestedPreviousUsername)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => MergeReviewPolicy.Normalize(x))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var playerIds = references
            .Where(x => x.SuggestedPreviousPlayerId.HasValue)
            .Select(x => x.SuggestedPreviousPlayerId!.Value)
            .ToArray();
        if (playerIds.Length == 0) return usernames;

        var idUsernames = await db.Players
            .Where(x => playerIds.Contains(x.Id))
            .Select(x => x.Username)
            .ToListAsync(ct);
        foreach (var username in idUsernames)
        {
            var normalized = MergeReviewPolicy.Normalize(username);
            if (!string.IsNullOrWhiteSpace(normalized)) usernames.Add(normalized);
        }

        return usernames;
    }

    private async Task EnsureWomRankMismatchLifecycleAsync(Player player, string womRole, DateTimeOffset now, CancellationToken ct)
    {
        if (player.Status != PlayerStatus.ACTIVE) return;
        if (RankRules.IsExactKnownClanRankMatch(player.CurrentRank, womRole))
        {
            await CloseOpenLifecycleEventsAsync(player.Id, ct, "WOM_RANK_MISMATCH_REQUIRED", "WOM_RANK_MISMATCH_IGNORED");
            return;
        }

        // Recruit is retained only for legacy or restored records.
        // Brassican is not special: a WOM Member role is a real mismatch
        // for a Brassican player and must remain visible for review.
        var isLegacyRecruit = string.Equals(player.CurrentRank, "Recruit", StringComparison.OrdinalIgnoreCase);
        if (isLegacyRecruit || IsSpecialWomRole(womRole))
        {
            await CloseOpenLifecycleEventsAsync(player.Id, ct, "WOM_RANK_MISMATCH_REQUIRED");
            return;
        }

        var isIgnored = await db.LifecycleEvents.AnyAsync(x =>
            x.PlayerId == player.Id &&
            x.EventType == "WOM_RANK_MISMATCH_IGNORED" &&
            x.Status == "OPEN", ct);
        if (isIgnored)
        {
            await CloseOpenLifecycleEventsAsync(player.Id, ct, "WOM_RANK_MISMATCH_REQUIRED");
            return;
        }

        var direction = GetWomRankMismatchDirection(player.CurrentRank, womRole);
        var openMismatches = await db.LifecycleEvents
            .Where(x =>
            x.PlayerId == player.Id &&
            x.EventType == "WOM_RANK_MISMATCH_REQUIRED" &&
            x.Status == "OPEN")
            .ToListAsync(ct);
        if (openMismatches.Count > 0)
        {
            foreach (var ev in openMismatches)
            {
                ev.MetadataJson = JsonUtil.Serialize(new
                {
                    player.Username,
                    ExpectedRank = player.CurrentRank,
                    ActualWomRole = womRole,
                    Direction = direction,
                    Source = "roster-sync",
                    DetectedAt = now
                });
            }
            return;
        }

        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = player.Id,
            EventType = "WOM_RANK_MISMATCH_REQUIRED",
            MetadataJson = JsonUtil.Serialize(new
            {
                player.Username,
                ExpectedRank = player.CurrentRank,
                ActualWomRole = womRole,
                Direction = direction,
                Source = "roster-sync",
                DetectedAt = now
            }),
            Status = "OPEN",
            CreatedAt = now
        });
    }

    public async Task ProcessPlayerAsync(int playerId, CancellationToken ct, int[]? priorityRequestIds = null)
    {
        // A direct notification and roster recovery can refer to the same request.
        // Never repeat work for a completed or transferred request, or acknowledge
        // another /update that arrived while this job was running.
        List<LifecycleEvent> requests = [];
        if (priorityRequestIds is { Length: > 0 })
        {
            requests = await db.LifecycleEvents
                .Where(x => priorityRequestIds.Contains(x.Id) && x.PlayerId == playerId &&
                    x.EventType == "PRIORITY_UPDATE_REQUEST" && x.Status == "OPEN")
                .ToListAsync(ct);
            if (requests.Count == 0) return;
        }

        var player = await db.Players.FirstOrDefaultAsync(x => x.Id == playerId, ct);
        if (player is null) return;
        Task<List<LifecycleEvent>> OpenRechecksAsync() =>
            db.LifecycleEvents.Where(x => x.PlayerId == playerId &&
                x.EventType == RenameReviewEventTypes.RecheckRequested && x.Status == "OPEN").ToListAsync(ct);
        List<LifecycleEvent> rechecks = player.Status == PlayerStatus.ACTIVE ? await OpenRechecksAsync() : [];
        var stats = await templeClient.GetPlayerStatsAsync(player.Username, ct);
        if (stats is null) return;
        var apiPets = await templeClient.GetPetsAsync(player.Username, ct);

        var candidateStoredPetCount = player.StoredPetCount;
        if (apiPets.HasValue && apiPets.Value > candidateStoredPetCount)
        {
            candidateStoredPetCount = apiPets.Value;
        }

        var updatedPets = candidateStoredPetCount;
        int? updatedManualPetOverride = player.ManualPetOverride;
        if (player.ManualPetOverride.HasValue)
        {
            if (candidateStoredPetCount >= player.ManualPetOverride.Value)
            {
                updatedManualPetOverride = null;
            }
            else
            {
                updatedPets = player.ManualPetOverride.Value;
            }
        }

        var syncedAt = DateTimeOffset.UtcNow;
        var snapshot = new PlayerSnapshot
        {
            PlayerId = player.Id,
            Timestamp = syncedAt,
            TotalLevel = stats.TotalLevel,
            Ehb = stats.Ehb,
            Ehp = stats.Ehp,
            Collections = stats.Collections,
            PetCount = updatedPets
        };
        var latestSnapshot = await db.PlayerSnapshots
            .Where(x => x.PlayerId == player.Id)
            .OrderByDescending(x => x.Timestamp)
            .FirstOrDefaultAsync(ct);
        var contamination = PlayerSnapshotContaminationGuard.Evaluate(latestSnapshot, snapshot);
        if (contamination.IsContaminated)
        {
            await UpsertOpenLifecycleEventAsync(player.Id, PlayerSnapshotContaminationGuard.EventType, new
            {
                player.Username,
                LatestSnapshotId = latestSnapshot!.Id,
                LatestSnapshotAt = latestSnapshot.Timestamp,
                PreviousTotalLevel = latestSnapshot.TotalLevel,
                NewTotalLevel = snapshot.TotalLevel,
                PreviousEhb = latestSnapshot.Ehb,
                NewEhb = snapshot.Ehb,
                PreviousEhp = latestSnapshot.Ehp,
                NewEhp = snapshot.Ehp,
                contamination.TotalLevelDrop,
                contamination.EhbDrop,
                contamination.EhpDrop,
                contamination.Reasons,
                Source = "sync-snapshot-guard",
                DetectedAt = syncedAt
            }, ct);
            // Save the warning before returning; candidate stats and pets are still local.
            await SaveOutcomeAsync();
            return;
        }

        // Finish network I/O before checking a deferred observation. A manual
        // review can be selected and aborted even during this last role lookup.
        var womRole = player.Status == PlayerStatus.REMOVED_CONFIRMED
            ? null
            : await wiseOldManClient.GetMemberRoleAsync(player.Username, ct);
        // The first dequeue shares the roster's tracked MISSING row. Discord
        // can recover it before that dequeue, or even during the fetch above.
        var firstMissingSample = player.Status == PlayerStatus.MISSING_PENDING_REVIEW &&
            player.LastSynced is null && latestSnapshot is null;
        var verifyDiscovery = firstMissingSample || rechecks.Any(DeferredDiscovery.IsMarker);
        await using var decision = verifyDiscovery ? await ReviewCases.LockAsync(db, ct, playerId) : null;
        if (verifyDiscovery)
        {
            var priorStatus = player.Status;
            var before = (player.Username, player.StoredPetCount, player.ManualPetOverride, player.LastSynced);
            await db.Entry(player).ReloadAsync(ct);
            // A transfer, another sync or an override supersedes the whole sample.
            // A retired marker alone does not: still accept these stats and /update.
            if (db.Entry(player).State == EntityState.Detached ||
                (player.Status != priorStatus && player.Status != PlayerStatus.ACTIVE) ||
                (player.Username, player.StoredPetCount, player.ManualPetOverride, player.LastSynced) != before)
                return;

            // Pick up automatic evidence only. A /update issued during this
            // lookup still owns its own request and manual rename check.
            if (firstMissingSample && player.Status == PlayerStatus.ACTIVE)
                rechecks = (await OpenRechecksAsync()).Where(DeferredDiscovery.IsMarker).ToList();
        }

        player.StoredPetCount = candidateStoredPetCount;
        player.ManualPetOverride = updatedManualPetOverride;
        await CloseOpenLifecycleEventsAsync(player.Id, ct, PlayerSnapshotContaminationGuard.EventType);
        if (latestSnapshot is null || !snapshot.HasSameStats(latestSnapshot))
        {
            db.PlayerSnapshots.Add(snapshot);
        }
        var rankResult = RankEvaluator.Evaluate(snapshot);
        player.EligibleRank = rankResult.Rank;
        var renameRecheckRequested = rechecks.Any(e => !DeferredDiscovery.IsMarker(e));
        var firstObservation = player.LastSynced is null && latestSnapshot is null &&
            await DeferredDiscovery.IsPendingAsync(db, player, rechecks, ct);
        player.LastSynced = syncedAt;
        foreach (var recheck in rechecks) recheck.Status = "DONE";
        var shouldEvaluateRename = player.Status == PlayerStatus.NEW_PENDING_REVIEW || renameRecheckRequested || firstObservation;
        if (shouldEvaluateRename)
        {
            var missingCandidates = await db.Players
                .Where(x => x.Status == PlayerStatus.MISSING_PENDING_REVIEW && x.Id != player.Id)
                .Select(x => new
                {
                    x.Id,
                    x.Username
                })
                .ToListAsync(ct);
            var missingCandidateIds = missingCandidates.Select(x => x.Id).ToArray();
            IReadOnlyList<PlayerSnapshot> candidateSnapshots = missingCandidateIds.Length == 0
                ? Array.Empty<PlayerSnapshot>()
                : await db.PlayerSnapshots
                    .Where(x => missingCandidateIds.Contains(x.PlayerId))
                    .OrderByDescending(x => x.Timestamp)
                    .ToListAsync(ct);
            var rankedCandidates = missingCandidates
                .Select(x => new
                {
                    x.Id,
                    x.Username,
                    Match = RenameMatchRules.EvaluateWithTrustedHistory(
                        candidateSnapshots.Where(s => s.PlayerId == x.Id).ToArray(),
                        snapshot)
                })
                .Where(x => x.Match.IsMatch)
                .OrderBy(x => x.Match.Score)
                .ThenBy(x => x.Username)
                .ToList();
            var match = rankedCandidates.FirstOrDefault();
            if (match is not null)
            {
                player.Status = PlayerStatus.MERGE_SUGGESTED;
                await CloseOpenLifecycleEventsAsync(player.Id, ct, "NEW_PLAYER");
                var mergeMetadata = new
                {
                    NewPlayer = player.Username,
                    SuggestedPrevious = match.Username,
                    SuggestedPreviousPlayerId = match.Id,
                    match.Match.EhbIgnoredReason,
                    CandidatePreviousPlayers = rankedCandidates.Take(5).Select(x => new
                    {
                        PreviousPlayer = x.Username,
                        x.Match.TotalLevelDelta,
                        x.Match.EhbDelta,
                        x.Match.EhpDelta,
                        x.Match.CollectionsDelta,
                        x.Match.PetCountDelta,
                        x.Match.EhbIgnoredReason
                    }),
                    Source = renameRecheckRequested ? "manual-update-rename-recheck" : "sync-auto-rename",
                    DetectedAt = DateTimeOffset.UtcNow
                };
                await UpsertOpenLifecycleEventAsync(player.Id, "MERGE_SUGGESTED", mergeMetadata, ct);
                await UpsertOpenLifecycleEventAsync(player.Id, "MERGE_ACTION_REQUIRED", mergeMetadata, ct);
            }
            else if (player.Status == PlayerStatus.NEW_PENDING_REVIEW)
            {
                player.Status = PlayerStatus.ACTIVE;
                await CloseOpenLifecycleEventsAsync(player.Id, ct, "NEW_PLAYER", "MERGE_SUGGESTED", "MERGE_ACTION_REQUIRED");
            }
        }

        // Removed identities can still supply recovery history, but not new promotions.
        if (player.Status == PlayerStatus.REMOVED_CONFIRMED)
        {
            await SaveOutcomeAsync();
            return;
        }

        var hasCurrentPromotion = await PendingPromotionLifecycle.RefreshAsync(
            db, player, syncedAt, "player-sync", dismissReached: true, ct);
        var isRankUpgradeExcludedRole = RankRules.IsExcludedFromWomPromotion(womRole);
        if (isRankUpgradeExcludedRole)
        {
            var pendingForExcludedRole = await db.PromotionCandidates
                .Where(x => x.PlayerId == player.Id && x.Status == PromotionStatus.PENDING)
                .ToListAsync(ct);
            if (pendingForExcludedRole.Count > 0)
            {
                db.PromotionCandidates.RemoveRange(pendingForExcludedRole);
            }
        }
        else if (!hasCurrentPromotion &&
                 RankRules.IsKnownClanRank(player.CurrentRank) &&
                 RankRules.RankOrder(player.EligibleRank) > RankRules.RankOrder(player.CurrentRank))
        {
            var candidateType = RankRules.ClassifyPromotionCandidate(player.EligibleRank, womRole);
            db.PromotionCandidates.Add(new PromotionCandidate
            {
                PlayerId = player.Id,
                OldRank = player.CurrentRank,
                NewRank = player.EligibleRank,
                Reason = rankResult.Explanation,
                CandidateType = candidateType,
                WomRoleAtEvaluation = NormalizeObservedWomRole(womRole),
                Status = PromotionStatus.PENDING,
                CreatedAt = DateTimeOffset.UtcNow
            });
            db.LifecycleEvents.Add(new LifecycleEvent
            {
                PlayerId = player.Id,
                EventType = "PROMOTION_CANDIDATE_CREATED",
                MetadataJson = JsonUtil.Serialize(new
                {
                    player.Username,
                    OldRank = player.CurrentRank,
                    NewRank = player.EligibleRank,
                    Reason = rankResult.Explanation,
                    CandidateType = candidateType,
                    WomRoleAtEvaluation = NormalizeObservedWomRole(womRole)
                }),
                Status = "DONE",
                CreatedAt = DateTimeOffset.UtcNow
            });
        }

        await SaveOutcomeAsync();
        if (decision is not null) await decision.CommitAsync(ct);

        async Task SaveOutcomeAsync()
        {
            // Accepted stats (or a rejected sample's warning) and the request
            // acknowledgement commit together. No stats or exceptions leave it OPEN.
            foreach (var request in requests) request.Status = "DONE";
            await db.SaveChangesAsync(ct);
        }
    }

    private static string? NormalizeObservedWomRole(string? womRole) =>
        string.IsNullOrWhiteSpace(womRole) ? null : RankRules.NormalizeRankName(womRole);

    private async Task CloseReviewLifecycleEventsResolvedByStatusAsync(Player player, CancellationToken ct)
    {
        var resolvedEventTypes = new List<string>();
        if (player.Status != PlayerStatus.NEW_PENDING_REVIEW)
        {
            resolvedEventTypes.Add("NEW_PLAYER");
        }
        if (player.Status != PlayerStatus.MERGE_SUGGESTED)
        {
            resolvedEventTypes.Add("MERGE_SUGGESTED");
            resolvedEventTypes.Add("MERGE_ACTION_REQUIRED");
        }
        resolvedEventTypes.Add("DISCORD_MARK_RENAME_SUSPECT");
        if (player.Status != PlayerStatus.MISSING_PENDING_REVIEW)
        {
            resolvedEventTypes.AddRange([
                "MISSING_IN_ROSTER",
                "TEMPLE_MISSING_ACTION_REQUIRED",
                "WOM_MISSING_ACTION_REQUIRED"
            ]);
        }
        if (player.Status == PlayerStatus.REMOVED_CONFIRMED)
        {
            resolvedEventTypes.AddRange([
                "WOM_RANK_MISMATCH_REQUIRED",
                "WOM_RANK_MISMATCH_IGNORED"
            ]);
        }

        if (resolvedEventTypes.Count > 0)
        {
            await CloseOpenLifecycleEventsAsync(player.Id, ct, resolvedEventTypes.Distinct().ToArray());
        }
    }

    private async Task RepairMergeCompanionsAsync(Player[] players, DateTimeOffset now, CancellationToken ct)
    {
        if (players.Length == 0) return;
        var ids = players.Select(p => p.Id).ToArray();
        await db.LifecycleEvents.Where(e => ids.Contains(e.PlayerId) && e.Status == "OPEN" &&
            (e.EventType == "MERGE_ACTION_REQUIRED" || e.EventType == "MERGE_SUGGESTED")).LoadAsync(ct);
        // EF queries alone miss Added rows. Work from both persisted and staged
        // evidence, never rewrite history or choose between conflicting payloads.
        var evidence = db.LifecycleEvents.Local.Where(e => e.Status == "OPEN" &&
            e.EventType is "MERGE_SUGGESTED" or "MERGE_ACTION_REQUIRED").ToLookup(e => e.PlayerId);
        foreach (var player in players)
        {
            var rows = evidence[player.Id];
            var suggested = rows.Any(e => e.EventType == "MERGE_SUGGESTED");
            var required = rows.Any(e => e.EventType == "MERGE_ACTION_REQUIRED");
            if (suggested && required) continue;
            var payloads = rows.Select(e => e.MetadataJson).Distinct().Take(2).ToArray();
            if (payloads.Length > 1) continue;
            var metadata = payloads.SingleOrDefault() ??
                JsonUtil.Serialize(new { NewPlayer = player.Username, Source = "status-normalizer", DetectedAt = now });
            if (!suggested) Add("MERGE_SUGGESTED");
            if (!required) Add("MERGE_ACTION_REQUIRED");

            void Add(string eventType) => db.LifecycleEvents.Add(new LifecycleEvent
            {
                PlayerId = player.Id,
                EventType = eventType,
                MetadataJson = metadata,
                Status = "OPEN",
                CreatedAt = now
            });
        }
    }

    private async Task UpsertOpenLifecycleEventAsync(int playerId, string eventType, object metadata, CancellationToken ct)
    {
        var openEvents = await db.LifecycleEvents
            .Where(x => x.PlayerId == playerId && x.EventType == eventType && x.Status == "OPEN")
            .OrderBy(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .ToListAsync(ct);
        if (openEvents.Count > 0)
        {
            if (!openEvents[0].MetadataJson.Contains("\"SuggestedPrevious\":"))
            {
                openEvents[0].MetadataJson = JsonUtil.Serialize(metadata);
            }
            foreach (var duplicate in openEvents.Skip(1))
            {
                duplicate.Status = "DONE";
            }
            return;
        }

        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = playerId,
            EventType = eventType,
            MetadataJson = JsonUtil.Serialize(metadata),
            Status = "OPEN",
            CreatedAt = DateTimeOffset.UtcNow
        });
    }

    private async Task<List<LifecycleEvent>> CloseOpenLifecycleEventsAsync(int playerId, CancellationToken ct, params string[] eventTypes)
    {
        var events = await db.LifecycleEvents
            .Where(x => x.PlayerId == playerId && x.Status == "OPEN" && eventTypes.Contains(x.EventType))
            .ToListAsync(ct);
        foreach (var ev in events)
        {
            ev.Status = "DONE";
        }
        return events;
    }

    private static string GetWomRankMismatchDirection(string expectedRank, string actualWomRole)
    {
        var expected = RankRules.RankOrder(expectedRank);
        var actual = RankRules.RankOrder(actualWomRole);
        if (actual > expected) return "higher";
        if (actual < expected) return "lower";
        return "different";
    }

    private static bool IsSpecialWomRole(string role)
    {
        return RankRules.IsSpecialWomRole(role);
    }

    private static string NormalizeUsername(string input) => UsernameRules.NormalizeUsername(input);
}
