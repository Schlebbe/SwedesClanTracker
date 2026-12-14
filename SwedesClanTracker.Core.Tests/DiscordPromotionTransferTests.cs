using System.Text.Json.Nodes;
using Discord;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SwedesClanTracker.Core;
using SwedesClanTracker.Core.Tests.Postgres;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public sealed partial class DiscordMissingActionBehaviorTests
{
    [Theory]
    [InlineData("manual")]
    [InlineData("legacy")]
    [InlineData("confirm")]
    [InlineData("reassign")]
    [InlineData("prior-name")]
    [InlineData("abort")]
    public async Task Registered_promotion_card_cannot_follow_a_merge(string scenario)
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var workerDb = new TrackerDbContext(options);
        await using var writer = new TrackerDbContext(options);
        await CheckRegisteredPromotionAsync(workerDb, writer, scenario);
    }

    [PostgresFact]
    public Task Postgres_registered_promotion_dismissal_waiting_for_a_rename_rechecks_the_delivery() =>
        CheckDismissalWaitingForRenameAsync(singleRow: false);

    [PostgresFact]
    public Task Postgres_registered_promotion_dismissal_waiting_for_a_single_row_rename_rechecks_the_name() =>
        CheckDismissalWaitingForRenameAsync(singleRow: true);

    private static async Task CheckDismissalWaitingForRenameAsync(bool singleRow)
    {
        await using var cluster = new DisposablePostgres();
        await cluster.StartAsync();
        await using var writer = await cluster.OpenAsync();
        await writer.Database.MigrateAsync();
        await using var workerDb = await cluster.OpenAsync();
        await using var observer = await cluster.OpenAsync();
        var next = new Player { Username = "Next", Status = PlayerStatus.ACTIVE };
        var current = new Player { Username = "Old", Status = PlayerStatus.ACTIVE, EligibleRank = "Commander" };
        var candidate = new PromotionCandidate { Player = current, OldRank = "Brassican", NewRank = "Commander" };
        if (!singleRow) writer.Add(next);
        writer.Add(candidate);
        await writer.SaveChangesAsync();
        writer.Add(new LifecycleEvent
        {
            PlayerId = current.Id, EventType = "PROMOTION_DISCORD_POSTED", Status = "DONE", CreatedAt = DateTimeOffset.UtcNow,
            MetadataJson = JsonUtil.Serialize(new
            {
                CandidateId = candidate.Id, PostedPlayerId = current.Id, PlayerName = current.Username,
                ChannelId = 321UL, DiscordMessageId = 900UL
            })
        });
        await writer.SaveChangesAsync();

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?> { [current.Username] = null })
        {
            DuringRoleRead = _ => { entered.TrySetResult(); return release.Task.WaitAsync(timeout.Token); }
        };
        await using var provider = new ServiceCollection()
            .AddSingleton(workerDb)
            .AddScoped<IPromotionApprovalService>(_ => new PromotionApprovalService(workerDb, wom))
            .BuildServiceProvider();
        var responses = new List<string>();
        var worker = CreateWorker(provider, new RecordingHttpClientFactory(), new()
        {
            RespondToComponentAsync = (_, text, _) => { responses.Add(text); return Task.CompletedTask; },
            UpdateComponentMessageAsync = (_, _) => Task.CompletedTask
        });
        var writerPid = ((Npgsql.NpgsqlConnection)writer.Database.GetDbConnection()).ProcessID;
        var workerPid = ((Npgsql.NpgsqlConnection)workerDb.Database.GetDbConnection()).ProcessID;
        async Task RenameAsync()
        {
            if (!singleRow)
            {
                var merge = await new MergeReviewService(writer, wom).ManualReassignAsync(
                    next.Id, current.Username, "tester", "web-manual", timeout.Token, await VersionAsync(writer, next.Id));
                Assert.True(merge.Success, merge.Message);
                return;
            }

            // The one-row Temple handoff changes the name in place. There is
            // no MERGE_ACTION_APPLIED boundary to invalidate the old receipt.
            await using var tx = await ReviewCases.LockAsync(writer, timeout.Token, current.Id);
            current.Username = next.Username;
            await writer.SaveChangesAsync(timeout.Token);
            entered.TrySetResult();
            await release.Task.WaitAsync(timeout.Token);
            await tx!.CommitAsync(timeout.Token);
        }
        var rename = RenameAsync();
        Task? click = null;
        try
        {
            await entered.Task.WaitAsync(timeout.Token);
            click = InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(),
                ["promo", "dismiss", candidate.Id.ToString()]);
            while (!await observer.Database.SqlQuery<bool>(
                       $"SELECT {writerPid} = ANY(pg_blocking_pids({workerPid})) AS \"Value\"").SingleAsync(timeout.Token))
            {
                Assert.False(click.IsCompleted, "Discord did not wait for the rename lock.");
                await Task.Delay(25, timeout.Token);
            }
        }
        finally
        {
            release.TrySetResult();
            if (click is null) await rename;
            else await Task.WhenAll(rename, click);
        }

        Assert.Equal(!singleRow, await observer.LifecycleEvents.AnyAsync(x => x.EventType == "MERGE_ACTION_APPLIED"));
        Assert.Equal("Next", (await observer.Players.SingleAsync()).Username);
        var stillPending = await observer.PromotionCandidates.SingleAsync();
        Assert.Equal(current.Id, stillPending.PlayerId);
        Assert.Equal(PromotionStatus.PENDING, stillPending.Status);
        Assert.Single(responses);
        Assert.False(await observer.LifecycleEvents.AnyAsync(x => x.EventType == "PROMOTION_DISCORD_ACTION_APPLIED"));
        Assert.Equal(0, wom.Writes);
    }

    [PostgresFact]
    public async Task Postgres_registered_promotion_card_cannot_follow_a_manual_merge()
    {
        await using var cluster = new DisposablePostgres();
        await cluster.StartAsync();
        await using var workerDb = await cluster.OpenAsync();
        await workerDb.Database.MigrateAsync();
        await using var writer = await cluster.OpenAsync();
        await CheckRegisteredPromotionAsync(workerDb, writer, "manual");
    }

    private static async Task CheckRegisteredPromotionAsync(TrackerDbContext workerDb, TrackerDbContext writer, string scenario)
    {
        var incoming = new Player { Username = "Lindal", Status = PlayerStatus.ACTIVE };
        var previous = new Player { Username = "Previous", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var owner = scenario == "prior-name" ? previous : incoming;
        owner.Status = PlayerStatus.ACTIVE;
        owner.EligibleRank = "Commander";
        owner.Snapshots.Add(new PlayerSnapshot { TotalLevel = 2200, Timestamp = DateTimeOffset.UtcNow });
        var candidate = new PromotionCandidate
        {
            Player = owner, OldRank = "Brassican", NewRank = "Commander", CreatedAt = DateTimeOffset.UtcNow,
            Reason = "2200 total", WomRoleAtEvaluation = "Brassican", CandidateType = PromotionCandidateType.needs_wom_rank_update
        };
        writer.AddRange(incoming, previous, candidate);
        await writer.SaveChangesAsync();

        var wom = new FakeWiseOldManClient(new Dictionary<string, string?>
        {
            [previous.Username] = null,
            [incoming.Username] = "Brassican"
        });
        var http = new RecordingHttpClientFactory();
        var responses = new List<string>();
        var deliveries = new List<FakeMessageState>();
        Task<IUserMessage> Send(object? components)
        {
            var state = new FakeMessageState();
            CreateFakeMessageChannel(state, 321, 900UL + (ulong)deliveries.Count);
            CaptureComponentCollection(state, components, true);
            deliveries.Add(state);
            return Task.FromResult((IUserMessage)state.Message!);
        }
        var channel = RankProxy.Create<IMessageChannel>((name, args) => name switch
        {
            "get_Id" => 321UL,
            "SendMessageAsync" => Send(args[6]),
            "GetMessageAsync" => Task.FromResult((IMessage)deliveries[(int)(ulong)args[0]! - 900].Message!),
            _ => throw new NotSupportedException(name)
        });
        await using var provider = new ServiceCollection()
            .AddSingleton(workerDb)
            .AddScoped<IPromotionApprovalService>(_ => new PromotionApprovalService(workerDb, wom))
            .BuildServiceProvider();
        var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = id => Task.FromResult<object?>(id == 321 ? channel : null),
            RespondToComponentAsync = (_, text, _) => { responses.Add(text); return Task.CompletedTask; },
            UpdateComponentMessageAsync = (_, _) => Task.CompletedTask
        });
        SetWorkerDiscordState(worker, 321);
        async Task Step(string name)
        {
            workerDb.ChangeTracker.Clear();
            await InvokePrivateAsync(worker, name, CancellationToken.None);
        }
        async Task Click(ulong id, string customId)
        {
            workerDb.ChangeTracker.Clear();
            await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(id), customId.Split(':'));
        }

        await Step("PostPendingPromotionCandidates");
        var first = Assert.Single(deliveries);
        var buttons = ReadMessageButtons(first.Message!).Select(x => x.CustomId)
            .Where(x => x.StartsWith("promo:approve:") || x.StartsWith("promo:dismiss:")).ToArray();
        Assert.Equal(2, buttons.Length);
        var posted = await writer.LifecycleEvents.SingleAsync(x => x.EventType == "PROMOTION_DISCORD_POSTED");
        Assert.Equal(owner.Id, posted.PlayerId);
        if (scenario == "legacy")
        {
            var legacy = JsonNode.Parse(posted.MetadataJson)!.AsObject();
            legacy.Remove("PostedPlayerId");
            posted.MetadataJson = legacy.ToJsonString();
            await writer.SaveChangesAsync();
        }
        if (scenario is "confirm" or "reassign" or "abort")
        {
            incoming.Status = PlayerStatus.MERGE_SUGGESTED;
            writer.AddRange(CreateMergeEvent(incoming.Id, "MERGE_SUGGESTED", previous.Username, previous.Id),
                CreateMergeEvent(incoming.Id, "MERGE_ACTION_REQUIRED", previous.Username, previous.Id));
            await writer.SaveChangesAsync();
        }

        var merge = new MergeReviewService(writer, wom);
        var version = await VersionAsync(writer, incoming.Id);
        var result = scenario switch
        {
            "abort" => await merge.AbortAsync(incoming.Id, "tester", "web", default, version),
            "confirm" => await merge.ConfirmSuggestedAsync(incoming.Id, "tester", "web", default, version),
            "reassign" => await merge.ReassignAsync(incoming.Id, previous.Username, "tester", "discord", default,
                version, await VersionAsync(writer, previous.Id)),
            _ => await merge.ManualReassignAsync(incoming.Id, previous.Username, "tester", "web-manual", default, version)
        };
        Assert.True(result.Success, result.Message);
        if (scenario == "abort")
        {
            await Step("ProcessMergeActionUpdates");
            Assert.Single(deliveries);
            await Click(900, Assert.Single(buttons, x => x.StartsWith("promo:dismiss:")));
            Assert.Equal(PromotionStatus.DISMISSED, (await writer.PromotionCandidates.AsNoTracking().SingleAsync()).Status);
            Assert.Equal(0, wom.Writes);
            return;
        }

        Assert.Equal(previous.Id, candidate.PlayerId);
        Assert.Equal(previous.Id, posted.PlayerId);
        Assert.Equal("Lindal", previous.Username);
        async Task RejectOldButtons()
        {
            responses.Clear();
            foreach (var button in buttons) await Click(900, button);
            Assert.Equal(new[] { ReviewCases.Stale, ReviewCases.Stale }, responses);
            Assert.Equal(0, wom.Writes);
            Assert.Equal(PromotionStatus.PENDING, (await writer.PromotionCandidates.AsNoTracking().SingleAsync()).Status);
            Assert.False(await writer.LifecycleEvents.AnyAsync(x => x.EventType == "PROMOTION_DISCORD_ACTION_APPLIED"));
        }
        await RejectOldButtons(); // No worker cleanup has had a chance to run.
        if (scenario is "manual" or "confirm") await Step("PostPendingPromotionCandidates");
        await Step("ProcessMergeActionUpdates");
        await Step("PostPendingPromotionCandidates");
        await Step("PostPendingPromotionCandidates");
        await RejectOldButtons();
        Assert.Equal(2, deliveries.Count);
        Assert.Empty(ReadMessageButtons(first.Message!));
        var current = await writer.LifecycleEvents.AsNoTracking()
            .SingleAsync(x => x.EventType == "PROMOTION_DISCORD_POSTED" && x.Id != posted.Id);
        Assert.Equal(previous.Id, current.PlayerId);
        Assert.True(LifecycleMetadataMatcher.HasIntProperty(current.MetadataJson, "PostedPlayerId", previous.Id));
        Assert.True(LifecycleMetadataMatcher.HasStringProperty(current.MetadataJson, "PlayerName", "Lindal"));
        Assert.Equal(901UL, ExtractMetadataUlong(current.MetadataJson, "DiscordMessageId"));
        Assert.DoesNotContain(await writer.LifecycleEvents.AsNoTracking()
            .Where(x => x.EventType == "PROMOTION_DISCORD_DELETE_SCHEDULED").ToListAsync(),
            x => ExtractMetadataUlong(x.MetadataJson, "DiscordMessageId") == 901UL);
        var approve = Assert.Single(ReadMessageButtons(deliveries[1].Message!), x => x.CustomId.StartsWith("promo:approve:"));
        await Click(901, approve.CustomId);
        var applied = await writer.LifecycleEvents.AsNoTracking().SingleAsync(x => x.EventType == "PROMOTION_DISCORD_ACTION_APPLIED");
        Assert.Equal(previous.Id, applied.PlayerId);
        Assert.Equal(901UL, ExtractMetadataUlong(applied.MetadataJson, "DiscordMessageId"));
        Assert.Equal(1, wom.Writes);
        Assert.Equal(0, http.RequestCount);
    }

    [Fact]
    public async Task Registered_promotion_rank_controls_cannot_be_reissued_for_a_transferred_approval()
    {
        await using var db = CreateDbContext();
        await using var fixture = new RankFixture(db);
        var incoming = fixture.Player;
        var previous = new Player { Username = "Old", CurrentRank = "Captain", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var candidate = new PromotionCandidate
        {
            Player = incoming, OldRank = "Commander", NewRank = "Captain", Status = PromotionStatus.APPROVED
        };
        db.AddRange(previous, candidate);
        await db.SaveChangesAsync();
        var post = new LifecycleEvent
        {
            PlayerId = incoming.Id, EventType = "PROMOTION_DISCORD_POSTED", Status = "DONE", CreatedAt = DateTimeOffset.UtcNow,
            MetadataJson = JsonUtil.Serialize(new
            {
                CandidateId = candidate.Id, PostedPlayerId = incoming.Id, PlayerName = incoming.Username,
                DiscordMessageId = 900UL, ChannelId = 321UL, DiscordRankActionAvailable = true,
                DiscordRankActionCompleted = false, DiscordMatchUserId = 201, DiscordMatchIsUniqueExact = true,
                DiscordMatchCandidates = new[] { new { UserId = 201UL, Strength = "Exact", Score = 100 } }
            })
        };
        db.AddRange(post, new LifecycleEvent
        {
            PlayerId = incoming.Id, EventType = "PROMOTION_DISCORD_ACTION_APPLIED",
            MetadataJson = JsonUtil.Serialize(new { CandidateId = candidate.Id, Action = "approve", Source = "web" })
        });
        await db.SaveChangesAsync();
        var before = post.MetadataJson;
        var merged = await new MergeReviewService(db, new FakeWiseOldManClient()).ManualReassignAsync(
            incoming.Id, previous.Username, "tester", "web-manual", default, await VersionAsync(db, incoming.Id));
        Assert.True(merged.Success, merged.Message);
        db.ChangeTracker.Clear();
        await InvokePrivateAsync(fixture.Worker, "ProcessMessageActionUpdates", CancellationToken.None);
        Assert.Empty(ReadMessageButtons(fixture.State.Message!));
        // Even a version computed against the transferred row cannot authorize a member choice or role write.
        var version = (string)RankWorkerMethod("PromotionRankVersion").Invoke(fixture.Worker, [candidate, previous.Username, post])!;
        await InvokePrivateAsync(fixture.Worker, "HandlePromotionDiscordSelectionAsync", CreateSelectedRankComponent("201", 950),
            $"promo:discord-user:{candidate.Id}:{version}");
        await InvokeHandlerAsync(fixture.Worker, "ProcessButtonActionAsync", CreateComponent(),
            ["promo", "discord-rank", candidate.Id.ToString(), version]);
        Assert.Equal(2, fixture.Responses.Count);
        Assert.Empty(fixture.Writes);
        Assert.Equal(before, (await db.LifecycleEvents.AsNoTracking().SingleAsync(x => x.Id == post.Id)).MetadataJson);
        Assert.False(await db.LifecycleEvents.AnyAsync(x => x.EventType == "PROMOTION_DISCORD_RANK_ACTION_APPLIED"));
        Assert.Equal(0, fixture.Http.RequestCount);
    }
}
