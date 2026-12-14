using System.Net;
using System.Reflection;
using Discord;
using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Core;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public sealed partial class DiscordMissingActionBehaviorTests
{
    [Theory]
    [InlineData("unavailable")]
    [InlineData("forbidden")]
    [InlineData("delete-timeout")]
    [InlineData("delete-then-confirmed-missing")]
    [InlineData("gone")]
    [InlineData("malformed")]
    [InlineData("replaced-during-lookup")]
    [InlineData("reopened")]
    [InlineData("resolved")]
    [InlineData("edited")]
    [InlineData("replaced")]
    public async Task Requeue_retries_only_the_original_unresolved_message(string scenario)
    {
        await using var db = CreateDbContext();
        var (player, required) = await SeedMismatchAsync(db, "Brassican", "Captain");
        string Delivery(ulong id) => JsonUtil.Serialize(new { RequiredEventId = required.Id, ChannelId = 321UL, DiscordMessageId = id });
        var post = new LifecycleEvent
        {
            PlayerId = player.Id, EventType = "WOM_RANK_MISMATCH_DISCORD_POSTED", Status = "DONE",
            MetadataJson = scenario == "malformed" ? JsonUtil.Serialize(new { RequiredEventId = required.Id }) : Delivery(900)
        };
        db.Add(post);
        await db.SaveChangesAsync();
        var request = await QueueRepostAsync(db, player.Id);
        var state = new FakeMessageState();
        var channel = CreateFakeMessageChannel(state, 321, 900);
        var first = true;
        var deletes = 0;
        var lookups = 0;
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        var worker = CreateWorker(provider, new RecordingHttpClientFactory(), new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = async id =>
            {
                lookups++;
                if (!first && scenario == "delete-then-confirmed-missing")
                    throw new Discord.Net.HttpException(HttpStatusCode.NotFound, null!, DiscordErrorCode.UnknownMessage);
                if (!first) return channel;
                switch (scenario)
                {
                    case "forbidden":
                        throw new Discord.Net.HttpException(HttpStatusCode.Forbidden, null!, DiscordErrorCode.MissingPermissions);
                    case "gone":
                        throw new Discord.Net.HttpException(HttpStatusCode.NotFound, null!, DiscordErrorCode.UnknownMessage);
                    case "delete-timeout":
                    case "delete-then-confirmed-missing":
                        state.Message = DispatchProxy.Create<IUserMessage, LostDeleteResponse>();
                        ((LostDeleteResponse)state.Message).Delete = () =>
                        {
                            deletes++;
                            state.Message = null; // Discord accepted it, but the reply never arrived.
                            throw new TimeoutException();
                        };
                        return channel;
                    case "replaced-during-lookup":
                        post.MetadataJson = Delivery(901);
                        await db.SaveChangesAsync();
                        return channel;
                    default:
                        return null;
                }
            }
        });
        SetWorkerDiscordState(worker, 321UL);
        Task Tick() => InvokePrivateAsync(worker, "ProcessReviewCardRequeueRequests", CancellationToken.None);
        Task<LifecycleEvent> Read(int id) => db.LifecycleEvents.AsNoTracking().SingleAsync(x => x.Id == id);
        await Tick();
        first = false;
        Assert.Equal(0, state.DeleteCalls);
        var terminal = scenario is "malformed" or "gone" or "replaced-during-lookup";
        Assert.Equal(terminal ? "DONE" : "OPEN", (await Read(request.Id)).Status);
        Assert.Equal(scenario == "gone", (await Read(post.Id)).MetadataJson.Contains("RequeuedAt"));
        if (scenario == "replaced-during-lookup") Assert.Equal(Delivery(901), (await Read(post.Id)).MetadataJson);
        if (!terminal)
        {
            Assert.Equal(Delivery(900), (await Read(post.Id)).MetadataJson);
            Assert.False(await db.LifecycleEvents.AnyAsync(x => x.EventType == "DISCORD_POSTED_MESSAGE_MISSING"));
        }

        if (scenario is "resolved" or "reopened") required.Status = "DONE";
        if (scenario == "reopened")
            db.Add(new LifecycleEvent { PlayerId = player.Id, EventType = required.EventType, MetadataJson = required.MetadataJson });
        if (scenario == "edited") required.MetadataJson = "{}";
        if (scenario == "replaced") post.MetadataJson = Delivery(901);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await Tick();
        await Tick();
        // A timeout followed only by SDK null is not proof of deletion.
        // A later typed UnknownMessage does resolve that same pending attempt.
        var recovered = scenario is "unavailable" or "forbidden" or "delete-then-confirmed-missing";
        Assert.Equal(recovered ? 2 : scenario == "malformed" ? 0 : scenario == "delete-timeout" ? 3 : 1, lookups);
        Assert.Equal(scenario is "unavailable" or "forbidden" ? 1 : 0, state.DeleteCalls);
        Assert.Equal(scenario.StartsWith("delete-") ? 1 : 0, deletes);
        Assert.Equal(scenario == "delete-timeout" ? "FAILED" : "DONE", (await Read(request.Id)).Status);
        Assert.Equal(recovered || scenario == "gone", (await Read(post.Id)).MetadataJson.Contains("RequeuedAt"));
        Assert.Equal(recovered || scenario == "gone" ? 1 : 0,
            await db.LifecycleEvents.CountAsync(x => x.EventType == "DISCORD_POSTED_MESSAGE_MISSING"));
        Assert.Equal(scenario is "resolved" or "reopened" ? "DONE" : "OPEN", (await Read(required.Id)).Status);
    }

    [Fact]
    public async Task Requeue_cannot_repeat_a_completed_sibling_or_delete_its_replacement()
    {
        await using var db = CreateDbContext();
        var (player, required) = await SeedMismatchAsync(db, "Brassican", "Captain");
        var other = new LifecycleEvent
        {
            PlayerId = player.Id, EventType = "WOM_ONLY_ACTION_REQUIRED", MetadataJson = JsonUtil.Serialize(new { player.Username })
        };
        db.Add(other);
        await db.SaveChangesAsync();
        LifecycleEvent Post(string type, int requirement, ulong channelId, ulong messageId) => new()
        {
            PlayerId = player.Id, EventType = type, Status = "DONE", CreatedAt = DateTimeOffset.UtcNow,
            MetadataJson = JsonUtil.Serialize(new { RequiredEventId = requirement, ChannelId = channelId, DiscordMessageId = messageId })
        };
        var done = Post("WOM_RANK_MISMATCH_DISCORD_POSTED", required.Id, 321, 900);
        var pending = Post("WOM_ONLY_DISCORD_POSTED", other.Id, 322, 901);
        db.AddRange(done, pending);
        await db.SaveChangesAsync();
        var request = await QueueRepostAsync(db, player.Id);
        var calls = new List<ulong>();
        var a = new FakeMessageState();
        var b = new FakeMessageState();
        var first = true;
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        var worker = CreateWorker(provider, new RecordingHttpClientFactory(), new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = id =>
            {
                calls.Add(id);
                return Task.FromResult<object?>(id == 321 ? CreateFakeMessageChannel(a, id, first ? 900UL : 902UL)
                    : first ? null : CreateFakeMessageChannel(b, id, 901));
            }
        });
        SetWorkerDiscordState(worker, 321);
        Task Tick() => InvokePrivateAsync(worker, "ProcessReviewCardRequeueRequests", CancellationToken.None);
        await Tick();
        Assert.Equal(1, a.DeleteCalls);
        Assert.Equal(0, b.DeleteCalls);
        Assert.Equal("OPEN", request.Status);
        Assert.Contains("RequeuedAt", done.MetadataJson);
        db.Add(Post(done.EventType, required.Id, 321, 902));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        calls.Clear();
        first = false;
        await Tick();
        await Tick();
        Assert.Equal(new ulong[] { 322 }, calls);
        Assert.Equal(1, a.DeleteCalls);
        Assert.Equal(1, b.DeleteCalls);
        Assert.Equal("DONE", (await db.LifecycleEvents.AsNoTracking().SingleAsync(x => x.Id == request.Id)).Status);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, DiscordErrorCode.MissingPermissions)]
    [InlineData(HttpStatusCode.NotFound, DiscordErrorCode.UnknownChannel)]
    public async Task Requeue_cannot_be_preempted_by_active_poster_on_an_inaccessible_old_channel(
        HttpStatusCode status, DiscordErrorCode code)
    {
        await using var db = CreateDbContext();
        var (player, required) = await SeedMismatchAsync(db, "Brassican", "Captain");
        var old = new FakeMessageState();
        var destination = new FakeMessageState();
        var oldChannel = CreateFakeMessageChannel(old, 321, 900);
        var writableChannel = CreateFakeMessageChannel(destination, 322, 901, guildId: 123);
        var denied = DispatchProxy.Create<IMessageChannel, InaccessibleChannel>();
        var blocked = (InaccessibleChannel)denied;
        blocked.Failure = new Discord.Net.HttpException(status, null!, code);
        var inaccessible = false;
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        var worker = CreateWorker(provider, new RecordingHttpClientFactory(), new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = id => Task.FromResult<object?>(id switch
            {
                321 => inaccessible ? denied : oldChannel,
                322 => writableChannel,
                _ => throw new InvalidOperationException()
            })
        });
        SetWorkerDiscordState(worker, 321);
        Task Post() => InvokePrivateAsync(worker, "PostWomRankMismatchMessages", CancellationToken.None);
        async Task Tick()
        {
            await Post(); // The real maintenance pass posts first, then processes requeues.
            await InvokePrivateAsync(worker, "ProcessReviewCardRequeueRequests", CancellationToken.None);
        }

        await Post();
        var original = await db.LifecycleEvents.AsNoTracking().SingleAsync(x => x.EventType == "WOM_RANK_MISMATCH_DISCORD_POSTED");
        var request = await QueueRepostAsync(db, player.Id);
        inaccessible = true;
        using var gateway = SetOfflineGuild(worker, 322);
        await Tick();
        Assert.Equal(0, destination.SendCalls);
        Assert.Equal(new ulong[] { 900, 900 }, blocked.MessageIds);
        Assert.Equal("OPEN", request.Status);
        Assert.Equal(original.MetadataJson, (await db.LifecycleEvents.AsNoTracking().SingleAsync(x => x.Id == original.Id)).MetadataJson);
        Assert.False(await db.LifecycleEvents.AnyAsync(x => x.EventType == "DISCORD_POSTED_MESSAGE_MISSING"));

        inaccessible = false;
        await Tick();
        Assert.Equal(1, old.DeleteCalls);
        Assert.Equal("DONE", request.Status);
        Assert.Equal(0, destination.SendCalls);
        await Tick();
        await Tick();
        Assert.Equal(1, destination.SendCalls);
        Assert.Equal(0, destination.DeleteCalls);
        Assert.Equal(1, old.DeleteCalls);
        Assert.Equal("OPEN", required.Status);
        var replacement = await db.LifecycleEvents.AsNoTracking().SingleAsync(x => x.EventType == original.EventType && x.Id != original.Id);
        Assert.Equal(322UL, ExtractMetadataUlong(replacement.MetadataJson, "ChannelId"));
        Assert.Equal(901UL, ExtractMetadataUlong(replacement.MetadataJson, "DiscordMessageId"));
    }

    private class InaccessibleChannel : DispatchProxy
    {
        public Exception Failure { get; set; } = null!;
        public List<ulong> MessageIds { get; } = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == "get_Id") return 321UL;
            if (method?.Name == "GetMessageAsync")
            {
                MessageIds.Add((ulong)args![0]!);
                throw Failure;
            }
            throw new NotSupportedException(method?.Name);
        }
    }

    private static async Task<LifecycleEvent> QueueRepostAsync(TrackerDbContext db, int playerId)
    {
        var review = (await ReviewCases.ReadAsync(db, default)).Get(playerId)!;
        var snapshot = await review.CapturePostsAsync(db, default);
        var request = new LifecycleEvent
        {
            PlayerId = playerId, EventType = "DISCORD_REVIEW_REQUEUE_REQUESTED",
            MetadataJson = JsonUtil.Serialize(new { PostsVersion = snapshot.Version })
        };
        db.Add(request);
        await db.SaveChangesAsync();
        return request;
    }

    private class LostDeleteResponse : DispatchProxy
    {
        public Action Delete { get; set; } = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == "get_Id") return 900UL;
            if (method?.Name == "DeleteAsync") Delete();
            throw new NotSupportedException(method?.Name);
        }
    }
}
