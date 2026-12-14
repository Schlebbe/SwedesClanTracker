using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SwedesClanTracker.Core;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

[Collection("WiseOldManClient")]
public sealed class WomOutageWorkerTests
{
    [Theory]
    [InlineData(9601, HttpStatusCode.ServiceUnavailable, false)]
    [InlineData(9602, HttpStatusCode.OK, true)]
    [InlineData(9603, HttpStatusCode.PartialContent, true)]
    [InlineData(9604, HttpStatusCode.TooManyRequests, false)]
    public async Task Outage_keeps_Temple_stats_and_priority_work_but_not_role_or_review_inferences(
        int group, HttpStatusCode status, bool staleCache)
    {
        await using var db = new TrackerDbContext(options);
        var old = DateTimeOffset.UtcNow.AddDays(-1);
        var active = new Player { Username = "Active", Status = PlayerStatus.ACTIVE, LastSeen = old, ManualPetOverride = 9 };
        var priority = new Player { Username = "Top_Name", Status = PlayerStatus.ACTIVE, EligibleRank = "Commander" };
        var reserved = new Player { Username = "Held", Status = PlayerStatus.ACTIVE };
        var missing = new Player { Username = "Missing", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var merge = new Player { Username = "Review", Status = PlayerStatus.MERGE_SUGGESTED };
        var deferred = new Player { Username = "Deferred", Status = PlayerStatus.ACTIVE };
        db.AddRange(active, priority, reserved, missing, merge, deferred,
            new Player { Username = "Removed", Status = PlayerStatus.REMOVED_CONFIRMED },
            new Player { Username = "Absent", Status = PlayerStatus.ACTIVE },
            new Player { Username = "Alias Name", Status = PlayerStatus.ACTIVE },
            new Player { Username = "Alias_Name", Status = PlayerStatus.ACTIVE });
        await db.SaveChangesAsync();
        var request = new LifecycleEvent { PlayerId = priority.Id, EventType = PriorityUpdateRequest.EventType };
        var pending = new PromotionCandidate
        {
            PlayerId = priority.Id, OldRank = "Brassican", NewRank = "Commander", WomRoleAtEvaluation = "Commander",
            CandidateType = PromotionCandidateType.wom_already_at_new_rank
        };
        db.AddRange(request, pending,
            new LifecycleEvent { PlayerId = priority.Id, EventType = RenameReviewEventTypes.RecheckRequested },
            new LifecycleEvent { PlayerId = active.Id, EventType = "WOM_RANK_MISMATCH_REQUIRED" },
            new LifecycleEvent { PlayerId = active.Id, EventType = "WOM_ONLY_ACTION_REQUIRED" },
            new LifecycleEvent { PlayerId = missing.Id, EventType = "WOM_MISSING_ACTION_REQUIRED" },
            new LifecycleEvent { PlayerId = merge.Id, EventType = "MERGE_SUGGESTED",
                MetadataJson = JsonUtil.Serialize(new { SuggestedPreviousPlayerId = reserved.Id }) },
            new LifecycleEvent { PlayerId = deferred.Id, EventType = RenameReviewEventTypes.RecheckRequested,
                MetadataJson = """{"Source":"sync-deferred-discovery"}""" });
        await db.SaveChangesAsync();
        var original = db.LifecycleEvents.Local.Where(e => e.Id != request.Id).ToDictionary(e => e.Id, e => e.MetadataJson);
        var temple = new Temple(["Active", "Top Name", "Held", "Missing", "Review", "Deferred", "Removed", "Alias Name", "Brand New"]);
        var handler = new Export();
        using var http = new HttpClient(handler);
        var wom = new WiseOldManClient(http, Configuration(group));
        if (staleCache)
        {
            Assert.Equal("Commander", await wom.GetMemberRoleAsync("Top Name", default));
            await wom.InvalidateCacheAsync(default);
        }
        handler.Status = status;
        // A syntactically valid prefix must never become absence evidence or a cached rank.
        handler.Body = "Player,Role\nActive,General\ntruncated";
        var queue = new PlayerUpdateQueue();
        queue.EnqueueMissingPriority(missing.Id); // still queued from a preceding, healthy pass
        queue.EnqueueBack(reserved.Id);
        await RunUntilIdleAsync(temple, wom, queue);

        db.ChangeTracker.Clear();
        Assert.Equal(["Top_Name", "Active"], temple.Lookups);
        Assert.Equal(staleCache ? 2 : 1, handler.Reads);
        Assert.Equal(2, await db.PlayerSnapshots.CountAsync());
        var member = await db.Players.SingleAsync(p => p.Id == active.Id);
        Assert.NotNull(member.LastSynced);
        Assert.Equal(old, member.LastSeen);
        Assert.Equal(7, member.StoredPetCount);
        Assert.Equal(9, member.ManualPetOverride);
        Assert.Equal(9, (await db.PlayerSnapshots.SingleAsync(s => s.PlayerId == member.Id)).PetCount);
        Assert.Equal("Brassican", member.EligibleRank);
        var target = await db.Players.SingleAsync(p => p.Id == priority.Id);
        Assert.Equal("Commander", target.EligibleRank);
        Assert.All(await db.Players.ToListAsync(), p => Assert.Equal("Brassican", p.CurrentRank));
        var retained = await db.PromotionCandidates.SingleAsync();
        Assert.Equal(pending.Id, retained.Id);
        Assert.Equal(PromotionStatus.PENDING, retained.Status);
        // Even a database-only approval cannot rely on stale derived eligibility.
        var result = await new PromotionApprovalService(db, wom).ApproveAsync(retained, target, "Test", "Test", default);
        Assert.False(result.Approved);
        Assert.Contains("latest stats", result.Details);
        var events = await db.LifecycleEvents.ToDictionaryAsync(e => e.Id);
        Assert.Equal("DONE", events[request.Id].Status);
        foreach (var (id, metadata) in original)
        {
            Assert.Equal("OPEN", events[id].Status);
            Assert.Equal(metadata, events[id].MetadataJson);
        }
        var discovery = Assert.Single(events.Values, e => e.EventType == "NEW_PLAYER");
        Assert.Equal(PlayerStatus.NEW_PENDING_REVIEW, (await db.Players.SingleAsync(p => p.Id == discovery.PlayerId)).Status);
        var heartbeat = Assert.Single(events.Values, e => e.EventType == AppStatusConstants.EventType);
        Assert.True(LifecycleMetadataMatcher.HasStringProperty(heartbeat.MetadataJson, "State", "Error"));
        Assert.Contains("Wise Old Man", heartbeat.MetadataJson);
        Assert.Contains("Temple", heartbeat.MetadataJson);
        Assert.Equal(original.Count + 3, events.Count);
    }

    [Fact]
    public async Task First_failure_between_roster_and_player_never_uses_passive_cache_or_spends_a_priority_retry()
    {
        await using var db = new TrackerDbContext(options);
        var player = new Player { Username = "Active", Status = PlayerStatus.ACTIVE };
        db.AddRange(player, new Player { Username = "Other", Status = PlayerStatus.ACTIVE });
        await db.SaveChangesAsync();
        var request = new LifecycleEvent { PlayerId = player.Id, EventType = PriorityUpdateRequest.EventType,
            MetadataJson = """{"FailedAttempts":2}""" };
        db.Add(request);
        await db.SaveChangesAsync();
        var handler = new Export { Body = "Player,Role\nActive,Brassican\nOther,Brassican\n" };
        using var http = new HttpClient(handler);
        var wom = new WiseOldManClient(http, Configuration(9605));
        var temple = new Temple(["Active", "Other"])
        {
            OnLookup = async (_, ct) =>
            {
                await wom.InvalidateCacheAsync(ct);
                handler.Status = HttpStatusCode.ServiceUnavailable;
                return new(2300, 0, 0, 0);
            }
        };
        await RunUntilIdleAsync(temple, wom, new());

        db.ChangeTracker.Clear();
        Assert.Equal(["Active", "Other"], temple.Lookups);
        Assert.Equal("Brassican", await wom.GetMemberRoleAsync("Active", default)); // stale display data still exists
        Assert.Equal(2, handler.Reads);
        Assert.Equal(2, await db.PlayerSnapshots.CountAsync());
        Assert.Empty(await db.PromotionCandidates.ToArrayAsync());
        Assert.All(await db.Players.ToListAsync(), p => Assert.Equal("Brassican", p.EligibleRank));
        var saved = await db.LifecycleEvents.SingleAsync(e => e.Id == request.Id);
        Assert.Equal("DONE", saved.Status);
        Assert.Equal(request.MetadataJson, saved.MetadataJson);
    }

    [Fact]
    public async Task Long_WOM_cooldown_does_not_block_roster_turns_or_ordinary_queue_and_recovery_evaluates_unchanged_stats()
    {
        await using var db = new TrackerDbContext(options);
        string[] names = ["Retry", "Alpha", "Bravo"];
        foreach (var name in names) db.Add(new Player { Username = name, Status = PlayerStatus.ACTIVE });
        await db.SaveChangesAsync();
        var request = new LifecycleEvent { PlayerId = db.Players.Local.First(p => p.Username == "Retry").Id,
            EventType = PriorityUpdateRequest.EventType };
        db.Add(request);
        await db.SaveChangesAsync();
        var clock = new ManualClock();
        var times = new List<DateTimeOffset>();
        var retryAt = clock.Now.AddMinutes(5);
        var handler = new Export
        {
            Body = "Player,Role\nRetry,Brassican\nAlpha,Brassican\nBravo,Brassican\n",
            BeforeRead = () =>
            {
                times.Add(clock.Now);
                if (times.Count == 1) throw new WiseOldManRateLimitException(retryAt, "cooldown");
                return Task.CompletedTask;
            }
        };
        using var http = new HttpClient(handler);
        var wom = new WiseOldManClient(http, Configuration(9606));
        var turn = 0;
        var temple = new Temple(names)
        {
            OnLookup = (_, _) =>
            {
                if (++turn <= 5) clock.Now = clock.Now.AddMinutes(1); // new roster every turn
                return Task.FromResult<PlayerStatsDto?>(turn <= 3 ? null : new(2300, 0, 0, 0));
            }
        };
        await RunUntilIdleAsync(temple, wom, new(), clock);

        db.ChangeTracker.Clear();
        Assert.Equal([retryAt.AddMinutes(-5), retryAt], times);
        Assert.Equal(["Retry", "Retry", "Retry", "Alpha", "Bravo"], temple.Lookups.Take(5).ToArray());
        var failed = await db.LifecycleEvents.SingleAsync(e => e.Id == request.Id);
        Assert.Equal("FAILED", failed.Status);
        Assert.True(LifecycleMetadataMatcher.HasIntProperty(failed.MetadataJson, "FailedAttempts", 3));
        Assert.True(LifecycleMetadataMatcher.HasStringProperty(failed.MetadataJson, "LastFailure", "NoStats"));
        Assert.Equal(3, await db.PlayerSnapshots.CountAsync());
        Assert.Equal(3, await db.PromotionCandidates.CountAsync(p => p.NewRank == "Commander"));
        Assert.All(await db.Players.ToListAsync(), p => Assert.Equal("Commander", p.EligibleRank));
        var heartbeat = await db.LifecycleEvents.SingleAsync(e => e.EventType == AppStatusConstants.EventType);
        Assert.True(LifecycleMetadataMatcher.HasStringProperty(heartbeat.MetadataJson, "State", "Waiting"));
    }

    [Theory]
    [InlineData("roster rename")]
    [InlineData("lookup remove")]
    [InlineData("incoming merge")]
    [InlineData("alias")]
    [InlineData("transfer")]
    [InlineData("fresher roster")]
    public async Task Stats_only_never_commits_to_a_changed_owner_or_request(string race)
    {
        await using var admin = new TrackerDbContext(options);
        var player = new Player { Username = "First Name", Status = PlayerStatus.ACTIVE };
        var other = new Player { Username = "Other", Status = PlayerStatus.ACTIVE };
        admin.AddRange(player, other);
        await admin.SaveChangesAsync();
        var request = new LifecycleEvent { PlayerId = player.Id, EventType = PriorityUpdateRequest.EventType };
        admin.Add(request);
        await admin.SaveChangesAsync();
        var handler = new Export
        {
            BeforeRead = async () =>
            {
                if (race == "roster rename")
                {
                    player.Username = "Renamed";
                    await admin.SaveChangesAsync();
                }
                throw new TaskCanceledException("HTTP timeout");
            }
        };
        using var http = new HttpClient(handler);
        var wom = new WiseOldManClient(http, Configuration(9607));
        var temple = new Temple([player.Username])
        {
            OnLookup = async (_, _) =>
            {
                switch (race)
                {
                    case "lookup remove": player.Status = PlayerStatus.REMOVED_CONFIRMED; break;
                    case "incoming merge":
                        admin.Add(new LifecycleEvent { PlayerId = other.Id, EventType = "MERGE_SUGGESTED",
                            MetadataJson = JsonUtil.Serialize(new { SuggestedPrevious = "First_Name" }) });
                        break;
                    case "alias": other.Username = "First_Name"; break;
                    case "transfer": request.PlayerId = other.Id; break;
                    case "fresher roster": player.LastSeen = DateTimeOffset.UtcNow; break;
                }
                await admin.SaveChangesAsync();
                return new(2300, 0, 0, 0);
            }
        };
        await using var scope = new TrackerDbContext(options);
        var sync = new TrackerSyncService(scope, temple, wom);
        var pass = new WorkerRosterPass(TimeProvider.System);
        var ids = await sync.SyncRosterAndQueueAsync(default, worker: pass);
        Assert.True(pass.StatsOnly);
        Assert.Equal(race != "roster rename", ids.Contains(player.Id));
        await sync.ProcessPlayerAsync(player.Id, default, [request.Id], pass);

        admin.ChangeTracker.Clear();
        Assert.Equal(race == "roster rename" ? 0 : 1, temple.Lookups.Count);
        Assert.Empty(await admin.PlayerSnapshots.ToArrayAsync());
        Assert.Equal("OPEN", (await admin.LifecycleEvents.SingleAsync(e => e.Id == request.Id)).Status);
        Assert.All(await admin.Players.ToListAsync(), p => Assert.Null(p.LastSynced));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Shutdown_is_not_a_provider_failure_and_restart_recovers_the_exact_priority_request(bool atWom)
    {
        await using var db = new TrackerDbContext(options);
        var player = new Player { Username = "Active", Status = PlayerStatus.ACTIVE };
        db.Add(player);
        await db.SaveChangesAsync();
        var request = new LifecycleEvent { PlayerId = player.Id, EventType = PriorityUpdateRequest.EventType };
        db.Add(request);
        await db.SaveChangesAsync();
        using var stop = new CancellationTokenSource();
        var handler = new Export
        {
            Status = HttpStatusCode.ServiceUnavailable,
            BeforeRead = () =>
            {
                if (atWom) stop.Cancel();
                stop.Token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            }
        };
        using var http = new HttpClient(handler);
        var wom = new WiseOldManClient(http, Configuration(atWom ? 9609 : 9610));
        var pass = new WorkerRosterPass(TimeProvider.System);
        var interrupted = new Temple(["Active"])
        {
            OnLookup = (_, ct) =>
            {
                stop.Cancel();
                return Task.FromCanceled<PlayerStatsDto?>(ct);
            }
        };
        await using (var scope = new TrackerDbContext(options))
        {
            var sync = new TrackerSyncService(scope, interrupted, wom);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await sync.SyncRosterAndQueueAsync(stop.Token, worker: pass);
                await sync.ProcessPlayerAsync(player.Id, stop.Token, [request.Id], pass);
            });
        }
        Assert.Equal(!atWom, pass.StatsOnly);
        var open = await db.LifecycleEvents.AsNoTracking().SingleAsync();
        Assert.Equal("OPEN", open.Status);
        Assert.Equal("{}", open.MetadataJson);
        Assert.Empty(await db.PlayerSnapshots.ToArrayAsync());
        using var restartHttp = new HttpClient(new Export { Status = HttpStatusCode.ServiceUnavailable });
        await RunUntilIdleAsync(new Temple(["Active"]), new WiseOldManClient(restartHttp, Configuration(9611)), new());
        Assert.Equal("DONE", (await db.LifecycleEvents.AsNoTracking().SingleAsync(e => e.Id == request.Id)).Status);
        Assert.Single(await db.PlayerSnapshots.ToArrayAsync());
        Assert.Empty(await db.PromotionCandidates.ToArrayAsync());
    }

    [Fact]
    public async Task Invalid_Temple_pass_invalidates_prior_Outage_plan_without_using_a_stale_queued_turn()
    {
        await using var db = new TrackerDbContext(options);
        var player = new Player { Username = "Active", Status = PlayerStatus.ACTIVE };
        db.Add(player);
        await db.SaveChangesAsync();
        using var http = new HttpClient(new Export { Status = HttpStatusCode.ServiceUnavailable });
        var temple = new Temple(["Active"]);
        var sync = new TrackerSyncService(db, temple, new WiseOldManClient(http, Configuration(9612)));
        var pass = new WorkerRosterPass(TimeProvider.System);
        var queue = new PlayerUpdateQueue();
        Assert.Equal(1, await TrackerWorker.QueueRosterAsync(sync, db, queue, default, pass));
        temple.InvalidRoster = true;
        await Assert.ThrowsAsync<JsonException>(() => TrackerWorker.QueueRosterAsync(sync, db, queue, default, pass));
        Assert.True(queue.TryDequeue(out var id));
        Assert.False(pass.CanProcess(id));
        await sync.ProcessPlayerAsync(id, default, worker: pass);
        Assert.Empty(temple.Lookups);
        Assert.Empty(await db.PlayerSnapshots.ToArrayAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Worker_deadline_cancels_inflight_WOM_read_before_continuing_stats_and_recovering(bool atPlayer)
    {
        await using var db = new TrackerDbContext(options);
        db.AddRange(new Player { Username = "Alpha", Status = PlayerStatus.ACTIVE },
            new Player { Username = "Bravo", Status = PlayerStatus.ACTIVE });
        await db.SaveChangesAsync();
        var clock = new ManualClock();
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var handler = new Export
        {
            Body = "Player,Role\nAlpha,Brassican\nBravo,Brassican\n",
            DuringRead = async ct =>
            {
                if (++reads != (atPlayer ? 2 : 1)) return;
                started.SetResult(ct);
                try { await Task.Delay(Timeout.Infinite, ct); }
                finally { settled.SetResult(); }
            }
        };
        using var http = new HttpClient(handler);
        var wom = new WiseOldManClient(http, Configuration(atPlayer ? 9620 : 9621));
        var settledBeforeNextPlayer = false;
        var temple = new Temple(["Alpha", "Bravo"]);
        temple.OnLookup = async (_, ct) =>
        {
            if (atPlayer && temple.Lookups.Count == 1) await wom.InvalidateCacheAsync(ct);
            if (temple.Lookups.Count == 2)
            {
                settledBeforeNextPlayer = settled.Task.IsCompleted;
                clock.Now = clock.Now.AddMinutes(1); // next pass can recover
            }
            return new(2300, 0, 0, 0);
        };
        var run = RunUntilIdleAsync(temple, wom, new(), clock);
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromMilliseconds(4999));
        Assert.False(token.IsCancellationRequested);
        Assert.False(settled.Task.IsCompleted);
        Assert.Equal(atPlayer ? 1 : 0, temple.Lookups.Count);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await run;
        Assert.True(token.IsCancellationRequested);
        Assert.True(settledBeforeNextPlayer);
        Assert.Equal(atPlayer ? 3 : 2, handler.Reads); // one failed observation and a single recovery GET
        Assert.Equal(["Alpha", "Bravo", "Alpha", "Bravo"], temple.Lookups);
        Assert.Equal(2, await db.PlayerSnapshots.CountAsync());
        Assert.Equal(2, await db.PromotionCandidates.CountAsync());
    }

    [Fact]
    public async Task Worker_deadline_includes_waiting_for_another_consumers_WOM_cache_lock()
    {
        await using var db = new TrackerDbContext(options);
        var player = new Player { Username = "Active", Status = PlayerStatus.ACTIVE };
        db.Add(player);
        await db.SaveChangesAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var busy = new HttpClient(new Export { DuringRead = ct =>
        {
            entered.SetResult();
            return release.Task.WaitAsync(ct);
        }});
        var holder = new WiseOldManClient(busy, Configuration(9622)).GetMemberRolesFreshAsync(default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var handler = new Export();
            using var http = new HttpClient(handler);
            var clock = new ManualClock();
            var pass = new WorkerRosterPass(clock);
            var sync = new TrackerSyncService(db, new Temple(["Active"]), new WiseOldManClient(http, Configuration(9623)));
            var waiting = sync.SyncRosterAndQueueAsync(default, worker: pass);
            Assert.False(waiting.IsCompleted);
            clock.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal([player.Id], await waiting.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.True(pass.StatsOnly);
            await sync.ProcessPlayerAsync(player.Id, default, worker: pass);
            Assert.Single(await db.PlayerSnapshots.ToArrayAsync());
            Assert.Empty(await db.PromotionCandidates.ToArrayAsync());
            Assert.False(holder.IsCompleted);
            Assert.Equal(0, handler.Reads);
        }
        finally
        {
            release.TrySetResult();
            await holder;
        }
    }

    [Theory]
    [InlineData("gone", false)]
    [InlineData("late failure", false)]
    [InlineData("closed notification", false)]
    [InlineData("present", true)]
    [InlineData("WOM missing", true)]
    [InlineData("removed history", true)]
    [InlineData("direct removed request", true)]
    public async Task Recovery_checks_leftover_stats_turns_against_the_current_plan_or_a_live_request(
        string scenario, bool processBravo)
    {
        await using var db = new TrackerDbContext(options);
        var bravo = new Player { Username = "Bravo", Status = PlayerStatus.ACTIVE };
        db.AddRange(new Player { Username = "Alpha", Status = PlayerStatus.ACTIVE }, bravo);
        await db.SaveChangesAsync();
        var clock = new ManualClock();
        var queue = new PlayerUpdateQueue();
        var initial = true;
        var handler = new Export
        {
            Body = scenario == "WOM missing" ? "Player,Role\nAlpha,Brassican\n" :
                "Player,Role\nAlpha,Brassican\nBravo,Brassican\n",
            BeforeRead = () =>
            {
                if (!initial) return Task.CompletedTask;
                initial = false;
                throw new WiseOldManRateLimitException(clock.Now.AddSeconds(30), "test");
            }
        };
        using var http = new HttpClient(handler);
        var temple = new Temple(["Alpha", "Bravo"]);
        temple.OnLookup = async (_, ct) =>
        {
            if (temple.Lookups.Count == 1)
            {
                // Bravo is still waiting in the ordinary FIFO when the next
                // roster becomes due. Its old turn is not proof of membership.
                clock.Now = clock.Now.AddMinutes(1);
                if (!processBravo || scenario == "direct removed request") temple.Members = ["Alpha"];
                if (scenario is "removed history" or "direct removed request")
                    bravo.Status = PlayerStatus.REMOVED_CONFIRMED;
                if (scenario is "closed notification" or "direct removed request")
                {
                    var request = new LifecycleEvent { PlayerId = bravo.Id, EventType = PriorityUpdateRequest.EventType,
                        Status = scenario == "closed notification" ? "DONE" : "OPEN" };
                    db.Add(request);
                    await db.SaveChangesAsync(ct);
                    queue.EnqueueFront(bravo.Id, request.Id);
                }
                await db.SaveChangesAsync(ct);
                if (scenario == "late failure") throw new HttpRequestException("Temple failed after the next roster was due.");
            }
            return new(2300, 0, 0, 0);
        };
        await RunUntilIdleAsync(temple, new WiseOldManClient(http, Configuration(9630 + scenario.Length)), queue, clock);
        db.ChangeTracker.Clear();
        Assert.Equal(2, handler.Reads);
        Assert.Equal("Alpha", temple.Lookups.First());
        Assert.Equal(2, temple.Lookups.Count(n => n == "Alpha"));
        Assert.Equal(processBravo, temple.Lookups.Contains("Bravo"));
        Assert.Equal(processBravo, await db.PlayerSnapshots.AnyAsync(p => p.PlayerId == bravo.Id));
        var saved = await db.Players.SingleAsync(p => p.Id == bravo.Id);
        Assert.Equal(processBravo, saved.LastSynced.HasValue);
        if (!processBravo)
        {
            Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, saved.Status);
            Assert.Equal("Brassican", saved.EligibleRank);
            Assert.False(await db.PromotionCandidates.AnyAsync(p => p.PlayerId == bravo.Id));
        }
        if (scenario == "direct removed request")
            Assert.Equal("DONE", (await db.LifecycleEvents.SingleAsync(e => e.EventType == PriorityUpdateRequest.EventType)).Status);
    }

    [Postgres.PostgresFact]
    public async Task Busy_owners_are_skipped_both_at_roster_and_at_commit_without_delaying_the_next_member()
    {
        await using var cluster = new Postgres.DisposablePostgres();
        await cluster.StartAsync();
        await using var admin = await cluster.OpenAsync();
        await admin.Database.MigrateAsync();
        var busy = new Player { Username = "Busy", Status = PlayerStatus.ACTIVE };
        var late = new Player { Username = "Contended", Status = PlayerStatus.ACTIVE };
        var free = new Player { Username = "Free", Status = PlayerStatus.ACTIVE };
        admin.AddRange(busy, late, free);
        await admin.SaveChangesAsync();
        var request = new LifecycleEvent { PlayerId = late.Id, EventType = PriorityUpdateRequest.EventType };
        admin.Add(request);
        await admin.SaveChangesAsync();
        await using var held = await ReviewCases.LockAsync(admin, default, busy.Id);
        await using var db = await cluster.OpenAsync();
        var temple = new Temple([busy.Username, late.Username, free.Username])
        {
            OnLookup = async (name, ct) =>
            {
                Assert.Null(db.Database.CurrentTransaction);
                if (name == late.Username)
                    await admin.Database.ExecuteSqlInterpolatedAsync(
                        $"""SELECT 1 FROM "Players" WHERE "Id" = {late.Id} FOR UPDATE""", ct);
                return new(2300, 0, 0, 0);
            }
        };
        using var http = new HttpClient(new Export { Status = HttpStatusCode.ServiceUnavailable });
        var sync = new TrackerSyncService(db, temple, new WiseOldManClient(http, Configuration(9608)));
        var pass = new WorkerRosterPass(TimeProvider.System);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        Assert.Equal([late.Id, free.Id], await sync.SyncRosterAndQueueAsync(ct, worker: pass));
        await sync.ProcessPlayerAsync(late.Id, ct, [request.Id], pass);
        await sync.ProcessPlayerAsync(free.Id, ct, worker: pass);
        Assert.Equal(free.Id, (await admin.PlayerSnapshots.AsNoTracking().SingleAsync(ct)).PlayerId);
        Assert.Equal("OPEN", (await admin.LifecycleEvents.AsNoTracking().SingleAsync(ct)).Status);
    }

    private readonly DbContextOptions<TrackerDbContext> options = new DbContextOptionsBuilder<TrackerDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    private static IConfiguration Configuration(int group) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tracker:TempleApiCallsPerMinute"] = "120000",
            ["WiseOldMan:GroupId"] = group.ToString()
        }).Build();

    private async Task RunUntilIdleAsync(ITempleClient temple, IWiseOldManClient wom, PlayerUpdateQueue queue,
        TimeProvider? clock = null)
    {
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var services = new ServiceCollection()
            .AddScoped(_ =>
            {
                var context = new TrackerDbContext(options);
                context.SavedChanges += (_, _) =>
                {
                    if (context.LifecycleEvents.Local.Any(e => e.EventType == AppStatusConstants.EventType &&
                        e.MetadataJson.Contains("NextRosterSyncUtc"))) idle.TrySetResult();
                };
                return context;
            })
            .AddSingleton(wom).AddSingleton(temple).AddSingleton(Configuration(9600))
            .AddScoped<ITrackerSyncService, TrackerSyncService>()
            .BuildServiceProvider();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var reporter = new AppStatusReporter(factory, NullLogger<AppStatusReporter>.Instance);
        using var worker = new TrackerWorker(factory, queue, reporter, NullLogger<TrackerWorker>.Instance, clock);
        await worker.StartAsync(default);
        try { await idle.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { await worker.StopAsync(default); }
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
        private Deadline? deadline;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            deadline = new Deadline(Now.Add(dueTime), callback, state);

        public void Advance(TimeSpan by)
        {
            Now = Now.Add(by);
            deadline?.FireIfDue(Now);
        }

        private sealed class Deadline(DateTimeOffset due, TimerCallback callback, object? state) : ITimer
        {
            private bool disposed;
            public void FireIfDue(DateTimeOffset now)
            {
                if (!disposed && now >= due) callback(state);
            }
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => disposed = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class Temple(string[] roster) : ITempleClient
    {
        public List<string> Lookups { get; } = [];
        public Func<string, CancellationToken, Task<PlayerStatsDto?>>? OnLookup { get; set; }
        public string[] Members { get; set; } = roster;
        public bool InvalidRoster { get; set; }
        public Task<IReadOnlyList<string>> GetRosterAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(InvalidRoster ? TempleRoster.ParseMembers("[null]") : Members);
        public Task<PlayerStatsDto?> GetPlayerStatsAsync(string username, CancellationToken ct)
        {
            Lookups.Add(username);
            return OnLookup?.Invoke(username, ct) ?? Task.FromResult<PlayerStatsDto?>(new(2200, 1000, 20, 10));
        }
        public Task<int?> GetPetsAsync(string username, CancellationToken ct) => Task.FromResult<int?>(7);
    }

    private sealed class Export : HttpMessageHandler
    {
        public int Reads { get; private set; }
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string Body { get; set; } = "Player,Role\nTop Name,Commander\nActive,Brassican\n";
        public Func<Task>? BeforeRead { get; init; }
        public Func<CancellationToken, Task>? DuringRead { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.EndsWith("/csv", request.RequestUri!.AbsolutePath);
            Reads++;
            if (BeforeRead is not null) await BeforeRead();
            if (DuringRead is not null) await DuringRead(cancellationToken);
            return new HttpResponseMessage(Status) { Content = new StringContent(Body) };
        }
    }
}
