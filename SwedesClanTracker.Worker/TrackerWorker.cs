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
                    var priorityRequests = await db.LifecycleEvents
                        .Where(x => x.EventType == "PRIORITY_UPDATE_REQUEST" && x.Status == "OPEN")
                        .OrderBy(x => x.CreatedAt)
                        .ToListAsync(stoppingToken);
                    attemptedRequests.IntersectWith(priorityRequests.Select(x => x.Id));
                    var openMergeReviews = await MergeReviewPolicy.GetOpenReferencesAsync(db, stoppingToken);
                    HashSet<string>? rosterSet = null;
                    foreach (var req in priorityRequests)
                    {
                        var player = await db.Players.FirstOrDefaultAsync(x => x.Id == req.PlayerId, stoppingToken);
                        if (player is not null)
                        {
                            rosterSet ??= (await templeClient.GetRosterAsync(stoppingToken))
                                .Select(UsernameRules.NormalizeUsername)
                                .Where(x => !string.IsNullOrWhiteSpace(x))
                                .ToHashSet(StringComparer.OrdinalIgnoreCase);

                            if (!rosterSet.Contains(UsernameRules.NormalizeUsername(player.Username)) &&
                                player.Status != PlayerStatus.REMOVED_CONFIRMED)
                            {
                                player.Status = PlayerStatus.MISSING_PENDING_REVIEW;
                                var previousIdentityIsControlledByMerge = MergeReviewPolicy.ControlsPreviousIdentity(
                                    openMergeReviews,
                                    player.Id,
                                    player.Username);
                                if (previousIdentityIsControlledByMerge)
                                {
                                    req.Status = "DONE";
                                    continue;
                                }

                                await MissingReviewLifecycle.EnsureOpenPairAsync(
                                    db,
                                    player,
                                    "PRIORITY_UPDATE_REQUEST",
                                    stoppingToken);
                            }
                            else
                            {
                                // Recover interrupted /update work. Repeated failures must
                                // share fair review turns rather than always jump the line.
                                if (attemptedRequests.Contains(req.Id) ||
                                    player.Status is PlayerStatus.MISSING_PENDING_REVIEW or PlayerStatus.NEW_PENDING_REVIEW)
                                    queue.EnqueueMissingPriority(player.Id, req.Id);
                                else
                                    queue.EnqueueFront(player.Id, req.Id);
                                continue;
                            }
                        }
                        // A missing player or absent roster member has no stats job.
                        req.Status = "DONE";
                    }
                    if (priorityRequests.Count > 0)
                    {
                        await db.SaveChangesAsync(stoppingToken);
                    }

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
