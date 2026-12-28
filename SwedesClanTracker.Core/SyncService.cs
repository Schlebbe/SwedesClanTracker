using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace SwedesClanTracker.Core;

public interface ITrackerSyncService
{
    Task<IReadOnlyList<int>> SyncRosterAndQueueAsync(CancellationToken ct, ISet<int>? newlyDiscovered = null,
        WorkerRosterPass? worker = null);
    Task ProcessPlayerAsync(int playerId, CancellationToken ct, int[]? priorityRequestIds = null,
        WorkerRosterPass? worker = null);
}

public class TrackerSyncService(TrackerDbContext db, ITempleClient templeClient, IWiseOldManClient wiseOldManClient) : ITrackerSyncService
{
    public async Task<IReadOnlyList<int>> SyncRosterAndQueueAsync(CancellationToken ct, ISet<int>? newlyDiscovered = null,
        WorkerRosterPass? worker = null)
    {
        worker?.Begin();
        var now = DateTimeOffset.UtcNow;
        var observed = await db.Players.AsNoTracking().ToDictionaryAsync(p => p.Id, ct);
        var evidence = await SyncEvidence.ReadAsync(db, ct);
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
        // A rename during the Temple call must not rediscover its former name.
        var trackedDbUsernames = existing.Concat(observed.Values)
            .Select(x => NormalizeUsername(x.Username))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // A previous queue pass can leave stale tracked entities in this scope.
        // Do not discard other tracked rows or staged companion repairs.
        existing.RemoveAll(p => !observed.TryGetValue(p.Id, out var prior) || !SyncEvidence.SamePlayer(prior, p));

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
            var staged = db.ChangeTracker.Entries<LifecycleEvent>()
                .Where(e => e.State == EntityState.Added && e.Entity.Status == "OPEN" &&
                    e.Entity.EventType is "MERGE_SUGGESTED" or "MERGE_ACTION_REQUIRED")
                .Select(e => e.Entity).ToArray();
            await db.SaveChangesAsync(ct);
            if (staged.Length > 0) evidence = evidence.IncludingSavedCompanions(staged);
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

        // The API's run-once operation promises a reconciliation, not a stats
        // queue. Only the worker can consume a partial plan across scopes.
        async Task<IReadOnlyDictionary<string, string>> ReadRoles(CancellationToken token) =>
            await wiseOldManClient.GetMemberRolesForReconciliationAsync(token) ??
                throw new HttpRequestException("Wise Old Man did not return a roster.");
        var statsOwners = worker is null ? [] : UncontestedOwners();
        var womRoles = worker is null ? await ReadRoles(ct) : await worker.ReadWomAsync(ReadRoles, ct);
        if (womRoles is null)
            return await PlanTempleOnlyAsync(worker!, statsOwners, observed, evidence, ct);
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
            if (player.Status == PlayerStatus.MISSING_PENDING_REVIEW && !missingInWom &&
                ReviewCases.OldNameIsSomebodyElse(templeHandoffs, player.Id, player.Username, womRoles.Keys))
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

        await using var commit = db.Database.IsNpgsql() ? await db.Database.BeginTransactionAsync(ct) : null;
        var (discarded, busy) = await evidence.DiscardSupersededAsync(db, observed, discoveredPlayers, ct);
        queue.RemoveAll(discarded.Contains);
        discoveredPlayers.RemoveAll(p => discarded.Contains(p.Id));
        recoveries.RemoveAll(x => busy.Contains(x.Player.Id));
        if (recoveries.Any(x => discarded.Contains(x.Player.Id)))
            throw new DbUpdateConcurrencyException("WOM discovery changed during roster recovery. Retry the roster.");
        if (recoveries.Count > 0) await DeferredDiscovery.RestoreRosterAsync(db, recoveries, now, ct);
        await db.SaveChangesAsync(ct);
        if (commit is not null) await commit.CommitAsync(ct);
        // A later per-player lookup can be the first to encounter an expired
        // cache. Bind its fallback to this pass, not an arbitrary queue entry.
        if (worker is not null)
        {
            worker.AuthorizePlan(queue);
            var postgres = db.Database.IsNpgsql();
            foreach (var p in statsOwners.Where(p => p.Status == PlayerStatus.ACTIVE && !discarded.Contains(p.Id)))
                worker.Remember(p, postgres);
        }
        // Only this successful pass can grant a first-discovery queue turn.
        // Existing NEW players may already have attempted a stats fetch.
        newlyDiscovered?.UnionWith(discoveredPlayers.Select(x => x.Id));
        return queue;

        Player[] UncontestedOwners()
        {
            var names = observed.Values.ToLookup(p => NormalizeUsername(p.Username), StringComparer.OrdinalIgnoreCase);
            return existing.Where(p => p.Status == PlayerStatus.ACTIVE && rosterSet.Contains(NormalizeUsername(p.Username)) &&
                names[NormalizeUsername(p.Username)].Count() == 1 && evidence.IsUncontested(p)).ToArray();
        }
    }

    private async Task<IReadOnlyList<int>> PlanTempleOnlyAsync(WorkerRosterPass worker, Player[] statsOwners,
        Dictionary<int, Player> observed, SyncEvidence before, CancellationToken ct)
    {
        if (statsOwners.Length == 0) return [];
        var candidates = statsOwners.Select(p => p.Id).ToArray();
        await using var tx = db.Database.IsNpgsql() ? await db.Database.BeginTransactionAsync(ct) : null;
        var available = await ReviewCases.LockAvailableForSyncAsync(db, candidates, ct);
        var current = await SyncEvidence.ReadAsync(db, ct);
        var rechecks = await db.LifecycleEvents.AsNoTracking().Where(e => e.Status == "OPEN" &&
            e.EventType == RenameReviewEventTypes.RecheckRequested).ToListAsync(ct);
        var deferred = rechecks.Where(DeferredDiscovery.IsMarker).Select(e => e.PlayerId).ToHashSet();
        var queue = new List<int>();
        foreach (var id in candidates)
        {
            var prior = observed[id];
            if (!available.TryGetValue(id, out var owner) || !SyncEvidence.SamePlayer(prior, owner) ||
                prior.LastSeen != owner.LastSeen || prior.LastSynced != owner.LastSynced ||
                !before.Matches(current, owner) || deferred.Contains(id)) continue;
            worker.Remember(owner);
            queue.Add(id);
        }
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
        var ignores = await db.LifecycleEvents.Where(x => x.PlayerId == player.Id &&
            x.EventType == OutsidePlayers.IgnoredEventType && x.Status == "OPEN").ToListAsync(ct);
        foreach (var ignore in ignores) OutsidePlayers.Follow(ignore, womRole);
        if (RankRules.IsExactKnownClanRankMatch(player.CurrentRank, womRole))
        {
            foreach (var ignore in ignores.Where(x => !OutsidePlayers.Covers(x, womRole))) ignore.Status = "DONE";
            await CloseOpenLifecycleEventsAsync(player.Id, ct, "WOM_RANK_MISMATCH_REQUIRED");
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

        if (ignores.Any(x => x.Status == "OPEN"))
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

    public async Task ProcessPlayerAsync(int playerId, CancellationToken ct, int[]? priorityRequestIds = null,
        WorkerRosterPass? worker = null)
    {
        // A direct notification and roster recovery can refer to the same request.
        // Never repeat work for a completed or transferred request, or acknowledge
        // another /update that arrived while this job was running.
        var requested = priorityRequestIds ?? [];
        IQueryable<LifecycleEvent> OpenRequests() => db.LifecycleEvents.Where(e =>
            requested.Contains(e.Id) && e.PlayerId == playerId &&
            e.EventType == PriorityUpdateRequest.EventType && e.Status == "OPEN");
        Dictionary<int, LifecycleEvent> originalRequests = [];
        if (requested.Length > 0)
        {
            originalRequests = await OpenRequests().AsNoTracking().ToDictionaryAsync(e => e.Id, ct);
            if (originalRequests.Count == 0) return;
            requested = originalRequests.Keys.ToArray();
        }
        if (worker is not null && !worker.CanProcess(playerId, requested.Length > 0)) return;

        // The worker can share this context with its preceding roster pass. Bind
        // every observation to persisted values, not a cached entity instance.
        var observed = await db.Players.AsNoTracking().FirstOrDefaultAsync(x => x.Id == playerId, ct);
        if (observed is null || worker?.StatsOnly == true && !worker.Owns(observed)) return;
        IQueryable<LifecycleEvent> OpenRechecks() => db.LifecycleEvents.Where(e => e.PlayerId == playerId &&
            e.EventType == RenameReviewEventTypes.RecheckRequested && e.Status == "OPEN");
        int[] checks = observed.Status == PlayerStatus.ACTIVE ||
            observed.Status == PlayerStatus.MISSING_PENDING_REVIEW && observed.LastSynced is null
            ? await OpenRechecks().Select(e => e.Id).ToArrayAsync(ct) : [];
        Task<PlayerSnapshot?> LatestAsync() => db.PlayerSnapshots.AsNoTracking().Where(s => s.PlayerId == playerId)
            .OrderByDescending(s => s.Timestamp).ThenByDescending(s => s.Id).FirstOrDefaultAsync(ct);
        var latestSnapshot = await LatestAsync();
        var evidence = await SyncEvidence.ReadAsync(db, ct, playerId);
        if (worker?.StatsOnly == true && !evidence.IsUncontested(observed)) return;
        var pending = db.PromotionCandidates.Where(p => p.PlayerId == playerId && p.Status == PromotionStatus.PENDING)
            .OrderBy(p => p.Id).Select(p => new { p.Id, p.OldRank, p.NewRank, p.CandidateType, p.WomRoleAtEvaluation });
        var proposals = await pending.ToListAsync(ct);
        var stats = await ReadProviderAsync(() => templeClient.GetPlayerStatsAsync(observed.Username, ct));
        if (stats is null)
        {
            if (requested.Length > 0) await SaveFailureAsync("NoStats");
            return;
        }
        var apiPets = await ReadProviderAsync(() => templeClient.GetPetsAsync(observed.Username, ct));

        var candidateStoredPetCount = observed.StoredPetCount;
        if (apiPets.HasValue && apiPets.Value > candidateStoredPetCount)
        {
            candidateStoredPetCount = apiPets.Value;
        }

        var updatedPets = candidateStoredPetCount;
        int? updatedManualPetOverride = observed.ManualPetOverride;
        if (observed.ManualPetOverride.HasValue)
        {
            if (candidateStoredPetCount >= observed.ManualPetOverride.Value)
            {
                updatedManualPetOverride = null;
            }
            else
            {
                updatedPets = observed.ManualPetOverride.Value;
            }
        }

        var syncedAt = DateTimeOffset.UtcNow;
        var snapshot = new PlayerSnapshot
        {
            PlayerId = observed.Id,
            Timestamp = syncedAt,
            TotalLevel = stats.TotalLevel,
            Ehb = stats.Ehb,
            Ehp = stats.Ehp,
            Collections = stats.Collections,
            PetCount = updatedPets
        };
        var contamination = PlayerSnapshotContaminationGuard.Evaluate(latestSnapshot, snapshot);
        string? womRole = null;
        if (!contamination.IsContaminated && observed.Status != PlayerStatus.REMOVED_CONFIRMED)
        {
            // A passive display lookup may fall back to an expired role or
            // stale absence. Neither can drive a promotion or a rename.
            Task<string?> ReadRole(CancellationToken token) =>
                wiseOldManClient.GetMemberRoleForReconciliationAsync(observed.Username, token);
            womRole = worker is null ? await ReadProviderAsync(() => ReadRole(ct)) : await worker.ReadWomAsync(ReadRole, ct);
        }

        // Finish every provider read before locking. Ownership, the version of
        // the review and the input to the contamination guard must still match,
        // even for rejected samples and removed-player history.
        await using var decision = await LockForOutcomeAsync();
        if (await RevalidateAsync() is not { } valid) return;
        var (player, current, recovered, requests) = valid;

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

        List<LifecycleEvent> rechecks = [];
        if (recovered)
        {
            var marker = await evidence.MatchAutomaticRecoveryAsync(db, current, player, checks, ct);
            if (marker is null) return;
            rechecks.Add(marker);
        }
        else if (worker?.StatsOnly != true && player.Status == PlayerStatus.ACTIVE && checks.Length > 0)
            rechecks = await OpenRechecks().Where(e => checks.Contains(e.Id)).ToListAsync(ct);

        player.StoredPetCount = candidateStoredPetCount;
        player.ManualPetOverride = updatedManualPetOverride;
        await CloseOpenLifecycleEventsAsync(player.Id, ct, PlayerSnapshotContaminationGuard.EventType);
        if (latestSnapshot is null || !snapshot.HasSameStats(latestSnapshot))
        {
            db.PlayerSnapshots.Add(snapshot);
        }
        if (worker?.StatsOnly == true)
        {
            // An accepted Temple refresh satisfies the stats request only.
            // Leave /update's independent rename check for a healthy pass.
            player.LastSynced = syncedAt;
            await SaveOutcomeAsync();
            return;
        }
        var rankResult = RankEvaluator.Evaluate(snapshot);
        player.EligibleRank = rankResult.Rank;
        var renameRecheckRequested = rechecks.Any(e => !DeferredDiscovery.IsMarker(e));
        var firstObservation = recovered || player.LastSynced is null && latestSnapshot is null &&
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

        async Task SaveOutcomeAsync()
        {
            // Accepted stats (or a rejected sample's warning) and the request
            // acknowledgement commit together.
            foreach (var request in requests) request.Status = "DONE";
            await db.SaveChangesAsync(ct);
            if (decision is not null) await decision.CommitAsync(ct);
        }

        async Task<T> ReadProviderAsync<T>(Func<Task<T>> lookup)
        {
            try { return await lookup(); }
            catch (Exception ex) when (requested.Length > 0 && !ct.IsCancellationRequested)
            {
                // Charge only the external lookup, never a storage error or worker stop.
                await SaveFailureAsync(ex is TimeoutException or OperationCanceledException ? "Timeout" : "ProviderError");
                throw; // Preserve worker error reporting and WOM rate-limit handling.
            }
        }

        async Task SaveFailureAsync(string reason)
        {
            ct.ThrowIfCancellationRequested();
            await using var tx = await LockForOutcomeAsync();
            if (await RevalidateAsync() is not { Recovered: false } attempt) return;
            foreach (var request in attempt.Requests) PriorityUpdateRequest.RecordFailure(request, reason);
            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
        }

        async Task<IDbContextTransaction?> LockForOutcomeAsync()
        {
            if (worker?.StatsOnly != true) return await ReviewCases.LockAsync(db, ct, playerId);
            // RevalidateAsync acquires only available rows inside this transaction.
            return db.Database.IsNpgsql() ? await db.Database.BeginTransactionAsync(ct) : null;
        }

        async Task<(Player Player, SyncEvidence Current, bool Recovered, List<LifecycleEvent> Requests)?> RevalidateAsync()
        {
            if (worker?.StatsOnly == true && !(await ReviewCases.LockAvailableForSyncAsync(db, [playerId], ct)).ContainsKey(playerId))
                return null;
            var owner = await db.Players.FindAsync([playerId], ct);
            if (owner is null) return null;
            await db.Entry(owner).ReloadAsync(ct);
            if (db.Entry(owner).State == EntityState.Detached ||
                (owner.Username, owner.StoredPetCount, owner.ManualPetOverride, owner.LastSynced, owner.CurrentRank, owner.EligibleRank) !=
                (observed.Username, observed.StoredPetCount, observed.ManualPetOverride, observed.LastSynced, observed.CurrentRank, observed.EligibleRank))
                return null;

            if (!proposals.SequenceEqual(await pending.ToListAsync(ct))) return null;
            var latest = await LatestAsync();
            if (latest?.Id != latestSnapshot?.Id || latest?.Timestamp != latestSnapshot?.Timestamp ||
                latest is not null && !latest.HasSameStats(latestSnapshot!)) return null;

            // Only the original first MISSING observation can follow automatic
            // recovery to ACTIVE. Do not consume a later manual /update or recheck.
            var recovery = observed.Status == PlayerStatus.MISSING_PENDING_REVIEW &&
                observed.LastSynced is null && latestSnapshot is null && owner.Status == PlayerStatus.ACTIVE;
            var live = await SyncEvidence.ReadAsync(db, ct, playerId);
            if (!recovery && (observed.Status != owner.Status || !evidence.Matches(live, owner))) return null;
            if (worker?.StatsOnly == true)
            {
                if (!worker.Owns(observed) || !worker.Owns(owner) || !live.IsUncontested(owner)) return null;
                var names = await db.Players.Select(p => p.Username).ToListAsync(ct);
                if (names.Count(n => string.Equals(NormalizeUsername(n), NormalizeUsername(owner.Username),
                        StringComparison.OrdinalIgnoreCase)) != 1 ||
                    (await OpenRechecks().AsNoTracking().ToListAsync(ct)).Any(DeferredDiscovery.IsMarker)) return null;
            }

            List<LifecycleEvent> open = [];
            if (requested.Length > 0)
            {
                // Select persisted values alongside the tracked entity: this scope
                // may still hold a row from roster recovery. A concurrent retry,
                // transfer or completion invalidates the result of this lookup.
                var rows = await OpenRequests().Select(e => new { Request = e, e.MetadataJson, e.CreatedAt }).ToListAsync(ct);
                if (rows.Count != requested.Length) return null;
                foreach (var row in rows)
                {
                    var request = row.Request;
                    var prior = originalRequests[request.Id];
                    if (row.CreatedAt != prior.CreatedAt || row.MetadataJson != prior.MetadataJson ||
                        request.PlayerId != playerId || request.Status != "OPEN" || request.EventType != PriorityUpdateRequest.EventType ||
                        request.MetadataJson != row.MetadataJson)
                        return null;
                    open.Add(request);
                }
            }
            return (owner, live, recovery, open);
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
