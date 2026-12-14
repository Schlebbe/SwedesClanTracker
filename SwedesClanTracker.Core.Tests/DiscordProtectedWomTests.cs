using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SwedesClanTracker.Core.Tests.Postgres;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public sealed partial class DiscordMissingActionBehaviorTests
{
    [Fact]
    public async Task Verified_Temple_rename_cannot_erase_a_reconciled_floor_or_attach_it_to_a_reused_name()
    {
        await using var db = CreateDbContext();
        var player = new Player { Username = "Old", Status = PlayerStatus.ACTIVE, EligibleRank = "Commander" };
        player.Snapshots.Add(new PlayerSnapshot { TotalLevel = 2200, Timestamp = DateTimeOffset.UtcNow });
        var original = new PromotionCandidate
        {
            Player = player, OldRank = "Brassican", NewRank = "Commander",
            CandidateType = PromotionCandidateType.needs_wom_rank_update, WomRoleAtEvaluation = "Brassican"
        };
        db.Add(original);
        await db.SaveChangesAsync();
        db.Add(new LifecycleEvent
        {
            PlayerId = player.Id, EventType = LifecycleActionHistory.PromotionWriteAttempt,
            MetadataJson = JsonUtil.Serialize(new
            {
                CandidateId = original.Id, PlayerId = player.Id, Player = player.Username,
                OldRank = "Brassican", RequestedRole = "Commander", Outcome = "Unknown"
            })
        });
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?> { ["Old"] = "Captain", ["New"] = "Brassican" });
        var recovery = new PromotionWomRecovery(db, wom);
        var review = Assert.Single(await recovery.ListAsync(default));
        Assert.True((await recovery.ReconcileAsync(review.AttemptId, review.ReviewVersion!, "operator", default)).Reconciled);
        player.Status = PlayerStatus.MISSING_PENDING_REVIEW;
        db.Add(new LifecycleEvent
        {
            PlayerId = player.Id, EventType = TempleNameChangeReviewEventTypes.Required,
            MetadataJson = JsonUtil.Serialize(new
            {
                PreviousUsername = "Old", PreviousPlayerId = player.Id, NewUsername = "New",
                Rank = player.CurrentRank, ConfirmedAt = DateTimeOffset.UtcNow.AddMinutes(-10)
            })
        });
        await db.SaveChangesAsync();
        await using var provider = BuildProvider(db, wom);
        using var worker = CreateWorker(provider, new RecordingHttpClientFactory(["New"]), new());
        await InvokePrivateAsync(worker, "ReconcileConfirmedTempleNameChangesAsync", db, CancellationToken.None);
        Assert.Equal("New", player.Username);
        var service = new PromotionApprovalService(db, wom);
        Assert.False((await service.ApproveAsync(original, player, "operator", "discord", default)).Approved);
        Assert.True(await service.DismissAsync(original, () => { }, default));
        var replacement = new PromotionCandidate
        {
            Player = player, OldRank = "Brassican", NewRank = "Commander",
            CandidateType = PromotionCandidateType.needs_wom_rank_update, WomRoleAtEvaluation = "Brassican"
        };
        db.Add(replacement);
        await db.SaveChangesAsync();
        Assert.False((await service.ApproveAsync(replacement, player, "operator", "discord", default)).Approved);
        Assert.Equal(0, wom.Writes);

        var reused = new Player { Username = "Old", Status = PlayerStatus.ACTIVE, EligibleRank = "Commander" };
        reused.Snapshots.Add(new PlayerSnapshot { TotalLevel = 2200, Timestamp = DateTimeOffset.UtcNow });
        var different = new PromotionCandidate
        {
            Player = reused, OldRank = "Brassican", NewRank = "Commander",
            CandidateType = PromotionCandidateType.needs_wom_rank_update, WomRoleAtEvaluation = "Brassican"
        };
        db.Add(different);
        await db.SaveChangesAsync();
        var fresh = new FakeWiseOldManClient(new Dictionary<string, string?> { ["Old"] = "Brassican" });
        Assert.True((await new PromotionApprovalService(db, fresh).ApproveAsync(different, reused, "operator", "discord", default)).Approved);
        Assert.Equal(1, fresh.Writes);
    }

    [Fact]
    public async Task Discord_approval_reports_a_journal_deadline_without_handling_the_card()
    {
        await using var db = new TrackerDbContext(new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).AddInterceptors(new DeadlineOnIntent()).Options);
        var player = new Player { Username = "Synthetic", Status = PlayerStatus.ACTIVE, EligibleRank = "Commander" };
        player.Snapshots.Add(new PlayerSnapshot { TotalLevel = 2200, Timestamp = DateTimeOffset.UtcNow });
        var candidate = new PromotionCandidate
        {
            Player = player, OldRank = "Brassican", NewRank = "Commander", WomRoleAtEvaluation = "Brassican",
            CandidateType = PromotionCandidateType.needs_wom_rank_update
        };
        db.Add(candidate);
        await db.SaveChangesAsync();
        db.Add(new LifecycleEvent
        {
            PlayerId = player.Id, EventType = "PROMOTION_DISCORD_POSTED", Status = "DONE",
            MetadataJson = JsonUtil.Serialize(new
            {
                CandidateId = candidate.Id, PlayerName = player.Username, PostedPlayerId = player.Id,
                ChannelId = 321, DiscordMessageId = 900, DiscordMatchCandidates = Array.Empty<object>()
            })
        });
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?> { [player.Username] = "Brassican" });
        var responses = new List<string>();
        await using var services = new ServiceCollection().AddSingleton(db)
            .AddSingleton<IPromotionApprovalService>(new PromotionApprovalService(db, wom)).BuildServiceProvider();
        using var worker = CreateWorker(services, new RecordingHttpClientFactory(), new()
        {
            RespondToComponentAsync = (_, text, _) => { responses.Add(text); return Task.CompletedTask; },
            UpdateComponentMessageAsync = (_, _) => throw new InvalidOperationException("Unexpected Discord edit")
        });
        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(), ["promo", "approve", candidate.Id.ToString()]);
        Assert.Contains("timed out", Assert.Single(responses));
        Assert.Equal(0, wom.Writes);
        Assert.Single(await db.LifecycleEvents.AsNoTracking().ToListAsync());
        Assert.Equal(PromotionStatus.PENDING, candidate.Status);
        Assert.Equal("Brassican", player.CurrentRank);
    }

    private sealed class DeadlineOnIntent : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<LifecycleEvent>()
                .Any(e => e.State == EntityState.Added && e.Entity.EventType == LifecycleActionHistory.PromotionWriteAttempt))
                throw new TimeoutException();
            return ValueTask.FromResult(result);
        }
    }

    [Theory]
    [InlineData(" mEmBeR ")]
    [InlineData("Imp")]
    [InlineData("Short_Green_Guy")]
    public async Task Manual_pets_can_raise_eligibility_but_not_propose_a_protected_promotion(string current)
    {
        await using var db = CreateDbContext();
        var player = new Player { Username = "Example", Status = PlayerStatus.ACTIVE, ManualPetOverride = 10 };
        player.Snapshots.Add(new PlayerSnapshot { Timestamp = DateTimeOffset.UtcNow.AddMinutes(-1) });
        db.PromotionCandidates.Add(new PromotionCandidate { Player = player, OldRank = "Brassican", NewRank = "Captain" });
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?> { [player.Username] = current });
        await using var provider = BuildProvider(db, wom);
        using var worker = CreateWorker(provider, new RecordingHttpClientFactory(), new DiscordPromotionBotWorkerTestHooks());

        await InvokePrivateAsync(worker, "ReevaluatePlayerForManualPetsAsync", db, wom, player);
        await db.SaveChangesAsync();
        Assert.Equal("Captain", player.EligibleRank);
        Assert.Equal("Brassican", player.CurrentRank);
        Assert.False(await db.PromotionCandidates.AnyAsync(x => x.Status == PromotionStatus.PENDING));
        Assert.Equal(0, wom.Writes);
    }

    [Theory]
    [InlineData("valid", " bRaSsiCan ", true)]
    [InlineData("fresh", "Member")]
    [InlineData("fresh", "iMp")]
    [InlineData("fresh", "Short_Green_Guy")]
    [InlineData("fresh", "retired")]
    [InlineData("fresh", null)]
    [InlineData("fresh", "General")]
    [InlineData("offline")]
    [InlineData("legacy")]
    [InlineData("legacy-short")]
    [InlineData("wrong-version")]
    [InlineData("requeued")]
    [InlineData("different-message")]
    [InlineData("inactive")]
    [InlineData("changed-rank")]
    [InlineData("renamed")]
    [InlineData("duplicate")]
    [InlineData("dash-duplicate")]
    [InlineData("open-attempt")]
    [InlineData("reconciled", "Commander", true)]
    [InlineData("merge-during-read")]
    [InlineData("rank-during-read")]
    [InlineData("requeue-during-read")]
    [InlineData("duplicate-during-read")]
    public async Task Set_WOM_requires_the_exact_post_current_player_and_a_fresh_matching_clan_role(
        string change, string? role = "Brassican", bool allowed = false)
    {
        await using var db = CreateDbContext();
        await CheckOutboundMismatchAsync(db, change, role, allowed);
    }

    [PostgresFact]
    public async Task Postgres_WOM_mismatch_card_blocks_Member_and_permits_a_current_regular_rank()
    {
        await using var cluster = new DisposablePostgres();
        await cluster.StartAsync();
        await using var db = await cluster.OpenAsync();
        await db.Database.MigrateAsync();
        await CheckOutboundMismatchAsync(db, "fresh", "Member", false);
        await CheckOutboundMismatchAsync(db, "valid", "Brassican", true, reuse: true);
    }

    private static async Task CheckOutboundMismatchAsync(
        TrackerDbContext db, string change, string? role, bool allowed, bool reuse = false)
    {
        var (player, required) = reuse
            ? (await db.Players.SingleAsync(), await db.LifecycleEvents.SingleAsync(x => x.EventType == "WOM_RANK_MISMATCH_REQUIRED"))
            : await SeedMismatchAsync(db, "Captain", change == "reconciled" ? "Commander" : "Brassican");
        var state = new FakeMessageState();
        var channel = CreateFakeMessageChannel(state, 321UL, 900UL);
        var responses = new List<string>();
        var http = new RecordingHttpClientFactory();
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?> { [player.Username] = role });
        var edits = 0;
        await using var provider = BuildProvider(db, wom);
        using var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel),
            RespondToComponentAsync = (_, text, _) => { responses.Add(text); return Task.CompletedTask; },
            UpdateComponentMessageAsync = (_, _) => { edits++; return Task.CompletedTask; }
        });
        SetWorkerDiscordState(worker, 321UL);
        await InvokePrivateAsync(worker, "PostWomRankMismatchMessages", CancellationToken.None);
        var button = Assert.Single(ReadMessageButtons(state.Message!), x => x.CustomId.StartsWith("womrank:sync_db_to_wom:"));
        Assert.InRange(button.CustomId.Length, 1, 100);
        var parts = button.CustomId.Split(':');
        var post = await db.LifecycleEvents.SingleAsync(x => x.EventType == "WOM_RANK_MISMATCH_DISCORD_POSTED");
        if (change == "legacy") parts = parts[..4];
        if (change == "legacy-short") parts = parts[..3];
        if (change == "wrong-version") parts[^1] = "stale";
        if (change == "requeued") post.MetadataJson = post.MetadataJson.Replace("{", """{"RequeuedAt":"earlier",""");
        if (change == "inactive") player.Status = PlayerStatus.MISSING_PENDING_REVIEW;
        if (change == "changed-rank") player.CurrentRank = "General";
        if (change == "renamed") player.Username = "Someone Else";
        if (change == "duplicate") db.Add(new Player { Username = "test_player" });
        if (change == "dash-duplicate") db.Add(new Player { Username = "test-player" });
        if (change is "open-attempt" or "reconciled")
            db.Add(new LifecycleEvent
            {
                PlayerId = player.Id, EventType = "PROMOTION_WOM_WRITE_ATTEMPT",
                MetadataJson = JsonUtil.Serialize(new
                {
                    CandidateId = 987, PlayerId = player.Id, Player = player.Username,
                    OldRank = "Brassican", RequestedRole = change == "reconciled" ? "Commander" : "General", Outcome = "Unknown"
                })
            });
        await db.SaveChangesAsync();
        var standing = player.CurrentRank;
        db.ChangeTracker.Clear();
        if (change == "reconciled")
        {
            var recovery = new PromotionWomRecovery(db, wom);
            var review = Assert.Single(await recovery.ListAsync(default));
            Assert.True((await recovery.ReconcileAsync(review.AttemptId, review.ReviewVersion!, "operator", default)).Reconciled);
            Assert.Equal(0, wom.Writes);
            db.ChangeTracker.Clear();
        }
        wom.DuringRoleRead = async _ =>
        {
            if (change == "offline") throw new HttpRequestException();
            if (change == "merge-during-read") db.Add(new LifecycleEvent { PlayerId = player.Id, EventType = "MERGE_SUGGESTED" });
            if (change == "duplicate-during-read") db.Add(new Player { Username = "test_player" });
            if (change == "rank-during-read") (await db.Players.SingleAsync()).CurrentRank = "General";
            if (change == "requeue-during-read")
            {
                var current = await db.LifecycleEvents.SingleAsync(x => x.Id == post.Id);
                current.MetadataJson = current.MetadataJson.Replace("{", """{"RequeuedAt":"earlier",""");
            }
            await db.SaveChangesAsync();
        };

        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(change == "different-message" ? 901UL : 900UL), parts);

        Assert.Equal(0, http.RequestCount); // No raw HTTP escape hatch.
        Assert.Equal(allowed ? 1 : 0, wom.Writes);
        Assert.Equal(allowed ? 1 : 0, edits);
        Assert.Equal(allowed ? 0 : 1, responses.Count);
        db.ChangeTracker.Clear();
        Assert.Equal(change == "rank-during-read" ? "General" : standing, (await db.Players.SingleAsync(x => x.Id == player.Id)).CurrentRank);
        Assert.Equal(allowed ? "DONE" : "OPEN", (await db.LifecycleEvents.SingleAsync(x => x.Id == required.Id)).Status);
        Assert.Equal(allowed ? 1 : 0, await db.LifecycleEvents.CountAsync(x => x.EventType == "WOM_RANK_MISMATCH_ACTION_APPLIED"));
        var description = (state.ModifiedEmbed ?? state.SentEmbed)!.Description;
        Assert.Contains("Set WOM to Captain", description);
        Assert.Contains(change == "reconciled" ? "Set tracker to Commander" : "Set tracker to Brassican", description);
    }
}
