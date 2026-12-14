using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Worker;

public class TrackerWorker(
    IServiceScopeFactory scopeFactory,
    IPlayerUpdateQueue queue,
    AppStatusReporter statusReporter,
    ILogger<TrackerWorker> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var clock = timeProvider ?? TimeProvider.System;
        var nextRosterSyncUtc = clock.GetUtcNow();
        var attemptedRequests = new HashSet<int>();
        await statusReporter.ReportAsync("Tracker", "Starting", "Tracker worker is starting.", stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            int? currentPlayerId = null;
            string? currentUsername = null;
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var sync = scope.ServiceProvider.GetRequiredService<ITrackerSyncService>();
                var templeClient = scope.ServiceProvider.GetRequiredService<ITempleClient>();
                var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
                var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();
                var callsPerMinute = Math.Max(1, config.GetValue<int?>("Tracker:TempleApiCallsPerMinute") ?? 5);
                var playerDelay = TimeSpan.FromSeconds((60d / callsPerMinute) * 2d);

                if (clock.GetUtcNow() >= nextRosterSyncUtc)
                {
                    await statusReporter.ReportAsync("Tracker", "Syncing roster", "Checking the Temple roster and queueing player updates.", stoppingToken);
                    await RecoverPriorityRequestsAsync(db, templeClient, attemptedRequests, stoppingToken);

                    var queued = await QueueRosterAsync(sync, db, queue, stoppingToken);
                    logger.LogInformation("Queued {Count} players for sync", queued);
                    await statusReporter.ReportAsync("Tracker", "Roster synced", $"Queued {queued} players for sync.", stoppingToken, new { QueuedPlayers = queued });
                    nextRosterSyncUtc = clock.GetUtcNow().AddMinutes(1);
                }

                if (queue.TryDequeue(out var playerId, out var requestIds))
                {
                    var username = await db.Players
                        .Where(x => x.Id == playerId)
                        .Select(x => x.Username)
                        .FirstOrDefaultAsync(stoppingToken);
                    currentPlayerId = playerId;
                    currentUsername = username;
                    await statusReporter.ReportAsync(
                        "Tracker",
                        "Processing player",
                        string.IsNullOrWhiteSpace(username) ? $"Syncing player #{playerId}." : $"Syncing {username}.",
                        stoppingToken,
                        new { PlayerId = playerId, Username = username });
                    attemptedRequests.UnionWith(requestIds);
                    await sync.ProcessPlayerAsync(playerId, stoppingToken, requestIds);
                    await Task.Delay(playerDelay, stoppingToken);
                    continue;
                }

                var wait = nextRosterSyncUtc - clock.GetUtcNow();
                await statusReporter.ReportAsync("Tracker", "Waiting", "Waiting for the next roster sync or queued player.", stoppingToken, new { NextRosterSyncUtc = nextRosterSyncUtc });
                await queue.WaitForItemAsync(wait, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                var failureNow = clock.GetUtcNow();
                if (ex is WiseOldManRateLimitException rateLimit)
                {
                    var retryDelay = rateLimit.RetryAfterUtc - failureNow;
                    if (retryDelay < TimeSpan.FromSeconds(30)) retryDelay = TimeSpan.FromSeconds(30);
                    var retryAt = failureNow.Add(retryDelay);
                    if (retryAt > nextRosterSyncUtc)
                    {
                        nextRosterSyncUtc = retryAt;
                    }

                    logger.LogWarning(
                        "Wise Old Man rate limit reached; tracker roster sync will not retry before {RetryAtUtc}.",
                        nextRosterSyncUtc);
                }
                else if (nextRosterSyncUtc <= failureNow)
                {
                    nextRosterSyncUtc = failureNow.AddMinutes(1);
                }

                if (currentPlayerId.HasValue)
                {
                    await statusReporter.ReportAsync(
                        "Tracker",
                        "Error",
                        string.IsNullOrWhiteSpace(currentUsername)
                            ? $"Tracker cycle failed while syncing player #{currentPlayerId.Value}: {ex.Message}"
                            : $"Tracker cycle failed while syncing {currentUsername}: {ex.Message}",
                        stoppingToken,
                        new
                        {
                            Error = ex.GetType().Name,
                            PlayerId = currentPlayerId.Value,
                            Username = currentUsername
                        });
                    logger.LogError(
                        ex,
                        "Worker cycle failed while syncing player {PlayerId} ({Username}).",
                        currentPlayerId.Value,
                        currentUsername);
                }
                else
                {
                    await statusReporter.ReportAsync("Tracker", "Error", $"Tracker cycle failed: {ex.Message}", stoppingToken, new { Error = ex.GetType().Name });
                    logger.LogError(ex, "Worker cycle failed.");
                }
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private async Task RecoverPriorityRequestsAsync(TrackerDbContext db, ITempleClient templeClient,
        HashSet<int> attempted, CancellationToken ct)
    {
        var pending = await db.LifecycleEvents.AsNoTracking()
            .Where(e => e.EventType == PriorityUpdateRequest.EventType && e.Status == "OPEN")
            .OrderBy(e => e.CreatedAt).Select(e => new { e.Id, e.PlayerId }).ToListAsync(ct);
        var ids = pending.Select(e => e.Id).ToArray();
        attempted.IntersectWith(ids);
        if (pending.Count == 0) return;

        var playerIds = pending.Select(e => e.PlayerId).Distinct().ToArray();
        var lastSeen = await db.Players.AsNoTracking().Where(p => playerIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, p => p.LastSeen, ct);
        var before = await ReviewCases.ReadAsync(db, ct);
        var roster = (await templeClient.GetRosterAsync(ct))
            .Select(UsernameRules.NormalizeUsername).Where(name => name.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // A transfer can keep the request ID, and a removal can keep the
        // player ID. Check both ownership and the same episode after I/O.
        await using var decision = db.Database.IsNpgsql() ? await db.Database.BeginTransactionAsync(ct) : null;
        var available = await ReviewCases.LockAvailableForSyncAsync(db, playerIds, ct);
        var current = await ReviewCases.ReadAsync(db, ct);
        var players = await db.Players.Where(p => playerIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
        // Decide once per player, before an earlier request in this same
        // batch can stage that player's transition to MISSING.
        var owners = players.Values
            .Where(p => available.TryGetValue(p.Id, out var live) && lastSeen.TryGetValue(p.Id, out var seen) &&
                live.LastSeen == seen)
            .Select(p => new ReviewIdentity(p.Id, p.Username, p.Status))
            .Where(p => current.HasSameSyncEvidence(before, p)).ToDictionary(p => p.Id);
        var requests = await db.LifecycleEvents.Where(e => ids.Contains(e.Id) &&
            e.EventType == PriorityUpdateRequest.EventType && e.Status == "OPEN").ToDictionaryAsync(e => e.Id, ct);
        foreach (var item in pending)
        {
            if (!requests.TryGetValue(item.Id, out var req) || req.PlayerId != item.PlayerId) continue;
            if (!players.TryGetValue(item.PlayerId, out var player))
            {
                if (!lastSeen.ContainsKey(item.PlayerId)) req.Status = "DONE";
                continue;
            }
            if (!owners.TryGetValue(item.PlayerId, out var owner)) continue;

            if (!roster.Contains(UsernameRules.NormalizeUsername(player.Username)) &&
                player.Status != PlayerStatus.REMOVED_CONFIRMED)
            {
                player.Status = PlayerStatus.MISSING_PENDING_REVIEW;
                if (!current.IsControlledByMerge(owner))
                    await MissingReviewLifecycle.EnsureOpenPairAsync(db, player, "PRIORITY_UPDATE_REQUEST", ct);
                req.Status = "DONE";
            }
            else if (attempted.Contains(req.Id) || PriorityUpdateRequest.IsRetry(req) ||
                player.Status is PlayerStatus.MISSING_PENDING_REVIEW or PlayerStatus.NEW_PENDING_REVIEW)
                queue.EnqueueMissingPriority(player.Id, req.Id);
            else
                queue.EnqueueFront(player.Id, req.Id);
        }
        await db.SaveChangesAsync(ct);
        if (decision is not null) await decision.CommitAsync(ct);
    }

    public static async Task<int> QueueRosterAsync(
        ITrackerSyncService sync, TrackerDbContext db, IPlayerUpdateQueue queue, CancellationToken ct)
    {
        var discoveries = new HashSet<int>();
        var ids = await sync.SyncRosterAndQueueAsync(ct, discoveries);
        var queuedStatuses = await db.Players
            .Where(x => ids.Contains(x.Id))
            .Select(x => new { x.Id, x.Status })
            .ToDictionaryAsync(x => x.Id, x => x.Status, ct);

        foreach (var id in ids)
        {
            if (!queuedStatuses.TryGetValue(id, out var status)) continue;
            if (status is PlayerStatus.NEW_PENDING_REVIEW or PlayerStatus.MISSING_PENDING_REVIEW)
                queue.EnqueueMissingPriority(id);
            else
                queue.EnqueueBack(id);
        }
        discoveries.RemoveWhere(id => !queuedStatuses.TryGetValue(id, out var status) ||
            status != PlayerStatus.NEW_PENDING_REVIEW);
        queue.SetRosterDiscoveries(discoveries);
        return ids.Count;
    }
}
