using System.Net;
using System.Reflection;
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
    [InlineData("cancel-merge")]
    [InlineData("cancel-current")]
    [InlineData("rejected")]
    [InlineData("confirm")]
    [InlineData("reassign")]
    [InlineData("dismiss-on-merge")]
    [InlineData("approved")]
    [InlineData("deleted")]
    [InlineData("renamed")]
    [InlineData("retargeted")]
    [InlineData("suggested")]
    [InlineData("other-post")]
    [InlineData("send-failed")]
    public async Task Promotion_delivery_rechecks_the_exact_card_after_send(string scenario)
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var workerDb = new TrackerDbContext(options);
        await using var writer = new TrackerDbContext(options);
        await CheckPromotionDeliveryAsync(workerDb, writer, scenario);
    }

    [PostgresFact]
    public async Task Promotion_delivery_does_not_hold_player_locks_across_Discord_or_save_a_transferred_owner()
    {
        await using var cluster = new DisposablePostgres();
        await cluster.StartAsync();
        await using var workerDb = await cluster.OpenAsync();
        await workerDb.Database.MigrateAsync();
        await using var writer = await cluster.OpenAsync();
        await CheckPromotionDeliveryAsync(workerDb, writer, "manual");
    }

    private static async Task CheckPromotionDeliveryAsync(TrackerDbContext workerDb, TrackerDbContext writer, string scenario)
    {
        var incoming = new Player { Username = "Fresh", Status = PlayerStatus.ACTIVE, EligibleRank = "Commander" };
        incoming.Snapshots.Add(new PlayerSnapshot { TotalLevel = 2200, Timestamp = DateTimeOffset.UtcNow });
        var previous = new Player
        {
            Username = "Before", Status = PlayerStatus.MISSING_PENDING_REVIEW,
            CurrentRank = scenario == "dismiss-on-merge" ? "Captain" : "Brassican"
        };
        var candidate = new PromotionCandidate
        {
            Player = incoming, OldRank = "Brassican", NewRank = "Commander", CreatedAt = DateTimeOffset.UtcNow,
            Reason = "2200 total", WomRoleAtEvaluation = "Commander", CandidateType = PromotionCandidateType.wom_already_at_new_rank
        };
        writer.AddRange(previous, candidate);
        await writer.SaveChangesAsync();

        var http = new RecordingHttpClientFactory();
        var wom = new FakeWiseOldManClient();
        var responses = new List<string>();
        var handled = 0;
        var paused = DispatchProxy.Create<IMessageChannel, PausedPromotionChannel>();
        var sent = (PausedPromotionChannel)paused;
        object channel = paused;
        var clock = new PromotionClock();
        await using var provider = new ServiceCollection()
            .AddSingleton(workerDb)
            .AddScoped<IPromotionApprovalService>(_ => new PromotionApprovalService(workerDb, wom))
            .BuildServiceProvider();
        var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = id => Task.FromResult<object?>(id == 321 ? channel : null),
            RespondToComponentAsync = (_, text, _) => { responses.Add(text); return Task.CompletedTask; },
            UpdateComponentMessageAsync = (_, _) => { handled++; return Task.CompletedTask; }
        });
        SetWorkerDiscordState(worker, 321);
        SetField(worker, "_cleanupClock", clock);
        Task Step(string name) => InvokePrivateAsync(worker, name, CancellationToken.None);
        Task Post() => Step("PostPendingPromotionCandidates");
        Task<List<LifecycleEvent>> Rows(string type) =>
            writer.LifecycleEvents.AsNoTracking().Where(x => x.EventType == type).ToListAsync();
        using var shutdown = new CancellationTokenSource();
        var sending = InvokePrivateAsync(worker, "PostPendingPromotionCandidates", shutdown.Token);
        await Task.WhenAny(sending, sent.Started.Task).WaitAsync(TimeSpan.FromSeconds(10));
        if (sending.IsCompleted) await sending;
        Assert.False(sending.IsCompleted);

        if (scenario is "manual" or "cancel-merge" or "confirm" or "reassign" or "dismiss-on-merge")
        {
            if (scenario is "confirm" or "reassign")
            {
                incoming.Status = PlayerStatus.MERGE_SUGGESTED;
                foreach (var type in new[] { "MERGE_SUGGESTED", "MERGE_ACTION_REQUIRED" })
                    writer.Add(new LifecycleEvent
                    {
                        PlayerId = incoming.Id, EventType = type,
                        MetadataJson = JsonUtil.Serialize(new { NewPlayer = incoming.Username, SuggestedPrevious = previous.Username })
                    });
                await writer.SaveChangesAsync();
            }
            var merge = new MergeReviewService(writer, wom);
            var version = await VersionAsync(writer, incoming.Id);
            var result = scenario switch
            {
                "confirm" => await merge.ConfirmSuggestedAsync(incoming.Id, "tester", "web", default, version),
                "reassign" => await merge.ReassignAsync(incoming.Id, previous.Username, "tester", "web", default, version),
                _ => await merge.ManualReassignAsync(incoming.Id, previous.Username, "tester", "web", default, version)
            };
            Assert.True(result.Success, result.Message);
            Assert.Equal(previous.Id, candidate.PlayerId);
        }
        else
        {
            if (scenario == "approved") candidate.Status = PromotionStatus.APPROVED;
            if (scenario == "deleted") writer.Remove(candidate);
            if (scenario == "renamed") incoming.Username = "Changed";
            if (scenario is "retargeted" or "rejected") candidate.NewRank = "Captain";
            if (scenario == "suggested")
                writer.Add(new LifecycleEvent
                {
                    PlayerId = previous.Id, EventType = "MERGE_SUGGESTED",
                    MetadataJson = JsonUtil.Serialize(new { SuggestedPreviousPlayerId = incoming.Id })
                });
            if (scenario == "other-post")
                writer.Add(new LifecycleEvent
                {
                    EventType = "PROMOTION_DISCORD_POSTED", Status = "DONE", PlayerId = incoming.Id,
                    MetadataJson = JsonUtil.Serialize(new { CandidateId = candidate.Id, ChannelId = 321UL, DiscordMessageId = 901UL })
                });
            await writer.SaveChangesAsync();
        }

        if (scenario == "send-failed")
        {
            sent.Send.SetException(new TimeoutException());
            await Assert.ThrowsAsync<TimeoutException>(() => sending);
            Assert.Empty(await Rows("PROMOTION_DISCORD_DELETE_SCHEDULED"));
        }
        else
        {
            if (scenario.StartsWith("cancel-")) shutdown.Cancel();
            sent.Send.SetResult((IUserMessage)sent.State.Message!);
            if (shutdown.IsCancellationRequested)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);
            else await sending;

            if (scenario == "cancel-current")
            {
                var saved = Assert.Single(await Rows("PROMOTION_DISCORD_POSTED"));
                Assert.Equal(incoming.Id, saved.PlayerId);
                Assert.Equal(900UL, ExtractMetadataUlong(saved.MetadataJson, "DiscordMessageId"));
                Assert.Equal("DONE", Assert.Single(await Rows("DISCORD_POST_LEASE")).Status);
                Assert.Empty(await Rows("PROMOTION_DISCORD_DELETE_SCHEDULED"));
                await Post();
                Assert.Equal(1, sent.State.SendCalls);
                return;
            }
            Assert.DoesNotContain(await Rows("PROMOTION_DISCORD_POSTED"), row =>
                ExtractMetadataUlong(row.MetadataJson, "DiscordMessageId") == 900);
            var cleanup = Assert.Single(await Rows("PROMOTION_DISCORD_DELETE_SCHEDULED"));
            Assert.Equal(candidate.PlayerId, cleanup.PlayerId);
            Assert.Equal(321UL, ExtractMetadataUlong(cleanup.MetadataJson, "ChannelId"));
            Assert.Equal(900UL, ExtractMetadataUlong(cleanup.MetadataJson, "DiscordMessageId"));
            Assert.Equal("OPEN", cleanup.Status);

            if (candidate.Status == PromotionStatus.PENDING && scenario != "deleted")
            {
                foreach (var button in ReadMessageButtons(sent.State.Message!).Take(2))
                    await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(), button.CustomId.Split(':'));
                if (scenario == "suggested")
                {
                    Assert.Equal(2, responses.Count);
                    Assert.All(responses, x => Assert.Contains("rename review", x));
                    (await writer.LifecycleEvents.SingleAsync(x => x.EventType == "MERGE_SUGGESTED")).Status = "DONE";
                    await writer.SaveChangesAsync();
                }
                else Assert.Equal(new[] { ReviewCases.Stale, ReviewCases.Stale }, responses);
                Assert.Empty(await Rows("PROMOTION_DISCORD_ACTION_APPLIED"));
            }

            // In production merge handling can itself call the poster before scheduled deletes run.
            sent.DeleteFailure = new TimeoutException();
            await Step("ProcessMergeActionUpdates");
            await Step("ProcessScheduledDeletes");
            await Post();
            Assert.Equal(new ulong[] { 900 }, sent.Deletes);
            Assert.Equal("OPEN", Assert.Single(await Rows("PROMOTION_DISCORD_DELETE_SCHEDULED")).Status);
            Assert.Equal(1, sent.State.SendCalls);
            Assert.Single(await Rows("DISCORD_POST_LEASE"));
            clock.Now = clock.Now.AddMinutes(2);
            sent.DeleteFailure = scenario switch
            {
                "manual" => new Discord.Net.HttpException(HttpStatusCode.NotFound, null!, DiscordErrorCode.UnknownMessage),
                "rejected" => new Discord.Net.HttpException(HttpStatusCode.Forbidden, null!, DiscordErrorCode.MissingPermissions),
                _ => null
            };
            await Step("ProcessScheduledDeletes");
            await Step("ProcessScheduledDeletes");
            Assert.Equal(new ulong[] { 900, 900 }, sent.Deletes);
            var completed = Assert.Single(await Rows("PROMOTION_DISCORD_DELETE_SCHEDULED"));
            Assert.Equal(scenario == "rejected" ? "FAILED" : "DONE", completed.Status);
            Assert.Contains(scenario switch { "manual" => "NOT_FOUND", "rejected" => "REJECTED", _ => "DELETED" },
                completed.MetadataJson);
        }

        var next = new FakeMessageState();
        channel = CreateFakeMessageChannel(next, 321, 901);
        await Post();
        await Post();
        var active = scenario is not ("approved" or "deleted" or "dismiss-on-merge");
        Assert.Equal(active && scenario != "other-post" ? 1 : 0, next.SendCalls);
        var posted = await Rows("PROMOTION_DISCORD_POSTED");
        if (active)
        {
            var current = Assert.Single(posted);
            Assert.Equal(candidate.PlayerId, current.PlayerId);
            Assert.Equal((ulong)candidate.Id, ExtractMetadataUlong(current.MetadataJson, "CandidateId"));
            Assert.Equal(901UL, ExtractMetadataUlong(current.MetadataJson, "DiscordMessageId"));
            Assert.Equal(PromotionStatus.PENDING, (await writer.PromotionCandidates.AsNoTracking().SingleAsync()).Status);
        }
        else Assert.Empty(posted);
        Assert.Equal(0, handled);
        if (scenario is "manual" or "send-failed")
        {
            var approve = scenario == "manual";
            var action = approve ? "approve" : "dismiss";
            var button = Assert.Single(ReadMessageButtons(next.Message!), x => x.CustomId.StartsWith($"promo:{action}:"));
            workerDb.ChangeTracker.Clear();
            await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(901), button.CustomId.Split(':'));
            Assert.Equal(1, handled);
            var outcome = Assert.Single(await Rows("PROMOTION_DISCORD_ACTION_APPLIED"));
            Assert.Equal(candidate.PlayerId, outcome.PlayerId);
            Assert.Equal(901UL, ExtractMetadataUlong(outcome.MetadataJson, "DiscordMessageId"));
            Assert.Equal(approve ? PromotionStatus.APPROVED : PromotionStatus.DISMISSED,
                (await writer.PromotionCandidates.AsNoTracking().SingleAsync()).Status);
        }
        if (scenario == "rejected")
        {
            // The old send's controls still exist, with the same case version.
            responses.Clear();
            foreach (var button in ReadMessageButtons(sent.State.Message!).Take(2))
                await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(), button.CustomId.Split(':'));
            var menu = Assert.Single(ReadMessageButtons(sent.State.Message!),
                x => x.CustomId.StartsWith("promo:rename-select:")).CustomId;
            var option = $"{previous.Id}:{await VersionAsync(writer, previous.Id)}";
            await InvokePrivateAsync(worker, "HandlePromotionRenameSelectAsync", RenameChoice(option, 900), menu);
            Assert.Equal(new[] { ReviewCases.Stale, ReviewCases.Stale, ReviewCases.Stale }, responses);
            Assert.Empty(await Rows("PROMOTION_DISCORD_ACTION_APPLIED"));
            Assert.Empty(await Rows("MERGE_ACTION_REQUIRED"));
            Assert.Equal(PlayerStatus.ACTIVE, (await writer.Players.AsNoTracking().SingleAsync(p => p.Id == incoming.Id)).Status);

            var alternate = new Player { Username = "Alternate", Status = PlayerStatus.MISSING_PENDING_REVIEW };
            writer.Add(alternate);
            await writer.SaveChangesAsync();
            await InvokePrivateAsync(worker, "HandlePromotionRenameSelectAsync", RenameChoice(option, 901), menu);
            Assert.Equal(1, handled);
            var first = Assert.Single(await Rows("MERGE_ACTION_REQUIRED"));
            Assert.True(LifecycleMetadataMatcher.HasIntProperty(first.MetadataJson, "PreviousPlayerId", previous.Id));

            var inline = $"promo:rename-select:{candidate.Id}:{await VersionAsync(writer, incoming.Id)}";
            var change = $"{alternate.Id}:{await VersionAsync(writer, alternate.Id)}";
            workerDb.ChangeTracker.Clear();
            await InvokePrivateAsync(worker, "HandlePromotionRenameSelectAsync", RenameChoice(change, 901), inline);
            Assert.Equal(2, handled);
            var selected = Assert.Single(await Rows("MERGE_ACTION_REQUIRED"));
            Assert.Equal(first.Id, selected.Id);
            Assert.True(LifecycleMetadataMatcher.HasIntProperty(selected.MetadataJson, "PreviousPlayerId", alternate.Id));
            Assert.Equal(901UL, ExtractMetadataUlong(Assert.Single(await Rows("MERGE_DISCORD_POSTED")).MetadataJson,
                "DiscordMessageId"));
        }
        Assert.All(await Rows("DISCORD_POST_LEASE"), x => Assert.Equal("DONE", x.Status));
        Assert.Equal(0, http.RequestCount);
    }

    private static object RenameChoice(string value, ulong messageId)
    {
        var component = CreateComponent(messageId);
        var data = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Discord.WebSocket.SocketMessageComponentData));
        SetField(data, "<Values>k__BackingField", new[] { value });
        SetField(component, "<Data>k__BackingField", data);
        return component;
    }

    [Theory]
    [InlineData("Other", 321)]
    [InlineData("Fresh", 777)]
    [InlineData("Fresh", 321, true)]
    public async Task Promotion_delivery_rejects_an_explicit_name_channel_or_owner_mismatch(
        string rendered, int channel, bool wrongOwner = false)
    {
        await using var db = CreateDbContext();
        var owner = new Player { Username = "Fresh", Status = PlayerStatus.ACTIVE, EligibleRank = "Commander" };
        owner.Snapshots.Add(new PlayerSnapshot { TotalLevel = 2200, Timestamp = DateTimeOffset.UtcNow });
        var previous = new Player { Username = "Previous", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var candidate = new PromotionCandidate
        {
            Player = owner, OldRank = "Brassican", NewRank = "Commander", WomRoleAtEvaluation = "Commander",
            CandidateType = PromotionCandidateType.wom_already_at_new_rank
        };
        db.AddRange(candidate, previous);
        await db.SaveChangesAsync();
        db.Add(new LifecycleEvent
        {
            PlayerId = owner.Id, EventType = "PROMOTION_DISCORD_POSTED", Status = "DONE",
            MetadataJson = JsonUtil.Serialize(new
            {
                CandidateId = candidate.Id, PlayerName = rendered, PostedPlayerId = wrongOwner ? previous.Id : owner.Id,
                ChannelId = channel, DiscordMessageId = 900
            })
        });
        await db.SaveChangesAsync();
        await using var provider = new ServiceCollection()
            .AddSingleton(db)
            .AddSingleton<IPromotionApprovalService>(new PromotionApprovalService(db, new FakeWiseOldManClient()))
            .BuildServiceProvider();
        var responses = new List<string>();
        var worker = CreateWorker(provider, new RecordingHttpClientFactory(), new DiscordPromotionBotWorkerTestHooks
        {
            RespondToComponentAsync = (_, text, _) => { responses.Add(text); return Task.CompletedTask; },
            UpdateComponentMessageAsync = (_, _) => throw new InvalidOperationException("Unexpected Discord edit")
        });
        foreach (var action in new[] { "approve", "dismiss" })
            await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(), ["promo", action, candidate.Id.ToString()]);
        var choice = RenameChoice($"{previous.Id}:{await VersionAsync(db, previous.Id)}", 900);
        await InvokePrivateAsync(worker, "HandlePromotionRenameSelectAsync", choice,
            $"promo:rename-select:{candidate.Id}:{await VersionAsync(db, owner.Id)}");
        Assert.Equal(new[] { ReviewCases.Stale, ReviewCases.Stale, ReviewCases.Stale }, responses);
        Assert.Equal(PromotionStatus.PENDING, candidate.Status);
        Assert.Equal(PlayerStatus.ACTIVE, owner.Status);
        Assert.Single(await db.LifecycleEvents.ToListAsync());
    }

    private sealed class PromotionClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private class PausedPromotionChannel : DispatchProxy
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<IUserMessage> Send { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public FakeMessageState State { get; } = new();
        public List<ulong> Deletes { get; } = [];
        public Exception? DeleteFailure { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == "get_Id") return 321UL;
            if (method?.Name == "SendMessageAsync")
            {
                Assert.Equal(1, ++State.SendCalls);
                CreateFakeMessageChannel(State, 321, 900);
                CaptureComponentCollection(State, args![6], true);
                Started.SetResult();
                return Send.Task;
            }
            if (method?.Name == "DeleteMessageAsync")
            {
                Deletes.Add((ulong)args![0]!);
                return DeleteFailure is null ? Task.CompletedTask : Task.FromException(DeleteFailure);
            }
            if (method?.Name == "GetMessageAsync") return CreateTaskResult(method.ReturnType, State.Message);
            throw new NotSupportedException(method?.Name);
        }
    }
}
