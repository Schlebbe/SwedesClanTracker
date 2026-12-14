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
    [InlineData("confirm")]
    [InlineData("reassign")]
    [InlineData("dismiss-on-merge")]
    [InlineData("approved")]
    [InlineData("deleted")]
    [InlineData("renamed")]
    [InlineData("retargeted")]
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
        var sending = Post();
        await Task.WhenAny(sending, sent.Started.Task).WaitAsync(TimeSpan.FromSeconds(10));
        if (sending.IsCompleted) await sending;
        Assert.False(sending.IsCompleted);

        if (scenario is "manual" or "confirm" or "reassign" or "dismiss-on-merge")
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
            if (scenario == "retargeted") candidate.NewRank = "Captain";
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
            sent.Send.SetResult((IUserMessage)sent.State.Message!);
            await sending;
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
                Assert.Equal(new[] { ReviewCases.Stale, ReviewCases.Stale }, responses);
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
            sent.DeleteFailure = scenario == "manual"
                ? new Discord.Net.HttpException(HttpStatusCode.NotFound, null!, DiscordErrorCode.UnknownMessage) : null;
            await Step("ProcessScheduledDeletes");
            await Step("ProcessScheduledDeletes");
            Assert.Equal(new ulong[] { 900, 900 }, sent.Deletes);
            var completed = Assert.Single(await Rows("PROMOTION_DISCORD_DELETE_SCHEDULED"));
            Assert.Equal("DONE", completed.Status);
            Assert.Contains(scenario == "manual" ? "NOT_FOUND" : "DELETED", completed.MetadataJson);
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
        Assert.All(await Rows("DISCORD_POST_LEASE"), x => Assert.Equal("DONE", x.Status));
        Assert.Equal(0, http.RequestCount);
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
