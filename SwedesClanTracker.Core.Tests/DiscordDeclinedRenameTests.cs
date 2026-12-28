using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SwedesClanTracker.Core;
using SwedesClanTracker.Core.Tests.Postgres;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public sealed partial class DiscordMissingActionBehaviorTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public Task Declined_rename_restores_both_independent_reviews(
        bool alreadyPosted, bool retryDeletes, bool failSuppressionLookup) =>
        CheckDeclinedRenameAsync(new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, alreadyPosted, retryDeletes, failSuppressionLookup);

    [PostgresFact]
    public async Task Declined_rename_keeps_restored_cards_after_cleanup_retries_on_Postgres()
    {
        await using var cluster = new DisposablePostgres();
        await cluster.StartAsync();
        await using var pinned = await cluster.OpenAsync();
        await pinned.Database.MigrateAsync();
        await CheckDeclinedRenameAsync(new DbContextOptionsBuilder<TrackerDbContext>()
            .UseNpgsql(pinned.Database.GetDbConnection()).Options, alreadyPosted: true, retryDeletes: true);
    }

    private static async Task CheckDeclinedRenameAsync(
        DbContextOptions<TrackerDbContext> options, bool alreadyPosted, bool retryDeletes, bool failSuppressionLookup = false)
    {
        // Temple still lists the leaver. A manual WOM sync loses that name and
        // gains an unrelated player of the same rank. Neither roster proves identity.
        string[] temple = ["Anchor", "Leaver"];
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?>
        {
            ["Anchor"] = "Lieutenant", ["Leaver"] = null, ["Joiner"] = "Lieutenant"
        });
        var requests = new List<HttpMethod>();
        var http = new RecordingHttpClientFactory(temple)
        {
            StatusFor = req => { requests.Add(req.Method); return HttpStatusCode.OK; }
        };
        await using var provider = new ServiceCollection()
            .AddScoped(_ => new TrackerDbContext(options))
            .AddScoped<IWiseOldManClient>(_ => wom)
            .BuildServiceProvider();
        await using var db = new TrackerDbContext(options);
        var anchor = new Player { Username = "Anchor", Status = PlayerStatus.ACTIVE, CurrentRank = "Lieutenant" };
        var snapshot = new PlayerSnapshot { TotalLevel = 2134, Ehb = 800, PetCount = 5, Timestamp = DateTimeOffset.UtcNow };
        var leaver = new Player
        {
            Username = "Leaver", Status = PlayerStatus.ACTIVE, CurrentRank = "Lieutenant", EligibleRank = "Lieutenant",
            LastSynced = snapshot.Timestamp, StoredPetCount = 5, Snapshots = { snapshot }
        };
        db.AddRange(anchor, leaver);
        await db.SaveChangesAsync();
        var sync = new TrackerSyncService(db, new FakeTempleRoster(temple), wom);
        await sync.SyncRosterAndQueueAsync(CancellationToken.None);
        var missing = await db.LifecycleEvents.SingleAsync(e => e.EventType == "WOM_MISSING_ACTION_REQUIRED");
        var join = await db.LifecycleEvents.SingleAsync(e => e.EventType == "WOM_ONLY_ACTION_REQUIRED");
        // Expire the WOM-only posting grace period without waiting out the discovery window.
        missing.CreatedAt = join.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var channel = (RenameChannel)DispatchProxy.Create(typeof(Discord.ITextChannel), typeof(RenameChannel));
        var clock = new PromotionClock();
        var handled = 0;
        var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = id => Task.FromResult<object?>(id == 321 ? channel : null),
            RespondToComponentAsync = (_, text, _) => throw new InvalidOperationException(text),
            UpdateComponentMessageAsync = (_, _) => { handled++; return Task.CompletedTask; }
        });
        using var gateway = SetOfflineGuild(worker, 321);
        SetField(worker, "_cleanupClock", clock);

        Task Step(string name) => InvokePrivateAsync(worker, name, CancellationToken.None);
        async Task PostOrdinaryCardsAsync()
        {
            await Step("PostTempleMissingActionMessages");
            await Step("PostWomMissingActionMessages");
            await Step("PostWomOnlyActionMessages");
        }
        async Task DispatchAsync()
        {
            await Step("ProcessScheduledDeletes");
            await Step("PostTempleNameChangeNeededMessages");
            await PostOrdinaryCardsAsync();
            await Step("PostMergeActionMessages");
            await Step("ReconcileCompletedMessageDeletes");
        }
        var events = db.LifecycleEvents.AsNoTracking();
        async Task<ulong> PostedIdAsync(string type, int requirement)
        {
            var posts = await events.Where(e => e.EventType == type).ToListAsync();
            var post = Assert.Single(posts, e => channel.Live.ContainsKey(ExtractMetadataUlong(e.MetadataJson, "DiscordMessageId")));
            Assert.Equal((ulong)requirement, ExtractMetadataUlong(post.MetadataJson, "RequiredEventId"));
            return ExtractMetadataUlong(post.MetadataJson, "DiscordMessageId");
        }
        async Task AssertOrdinaryCardsAsync()
        {
            var missingId = await PostedIdAsync("WOM_MISSING_DISCORD_POSTED", missing.Id);
            var joinId = await PostedIdAsync("WOM_ONLY_DISCORD_POSTED", join.Id);
            AssertActualButtons(channel.Live[missingId], ExpectedMissingButtonIds("wom", leaver.Id, await VersionAsync(db, leaver.Id)));
            AssertActualButtons(channel.Live[joinId], [$"womonly:add:{join.Id}", $"womonly:ignore:{join.Id}"]);
        }

        // Sync can land after the detector but before the ordinary posters run.
        if (alreadyPosted)
        {
            await PostOrdinaryCardsAsync();
            await AssertOrdinaryCardsAsync();
        }
        var originals = channel.Live.Keys.Order().ToArray();
        // Suppression schedules cleanup even when Discord cannot return the message.
        // In that case the joiner keeps both its buttons and its cached render fingerprint.
        ulong? unavailable = failSuppressionLookup ? await PostedIdAsync("WOM_ONLY_DISCORD_POSTED", join.Id) : null;
        channel.FailNextLookup = unavailable;
        await DispatchAsync();
        Assert.Null(channel.FailNextLookup);
        var pair = await events.SingleAsync(e => e.EventType == TempleNameChangeReviewEventTypes.Required);
        Assert.Equal("OPEN", pair.Status);
        Assert.Equal(leaver.Id, pair.PlayerId);
        Assert.Equal((ulong)missing.Id, ExtractMetadataUlong(pair.MetadataJson, "WomMissingEventId"));
        Assert.Equal((ulong)join.Id, ExtractMetadataUlong(pair.MetadataJson, "WomOnlyEventId"));
        var pairId = await PostedIdAsync(TempleNameChangeReviewEventTypes.DiscordPosted, pair.Id);
        Assert.Equal(alreadyPosted ? 3 : 1, channel.Live.Count);
        foreach (var card in channel.Live.Where(x => x.Key != pairId))
        {
            if (card.Key == unavailable)
                AssertActualButtons(card.Value, [$"womonly:add:{join.Id}", $"womonly:ignore:{join.Id}"]);
            else
                Assert.Empty(ReadMessageButtons(card.Value.Message!));
        }

        // Use the actual versioned button at the worker's post-authorization dispatch boundary.
        var decline = Assert.Single(ReadMessageButtons(channel.Live[pairId].Message!),
            b => b.CustomId.StartsWith($"templename:decline:{pair.Id}:", StringComparison.Ordinal));
        Assert.False(decline.IsDisabled);
        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(pairId), decline.CustomId.Split(':'));
        Assert.Equal(1, handled);
        var decision = await events.SingleAsync(e => e.EventType == TempleNameChangeReviewEventTypes.ActionApplied);
        using var metadata = JsonDocument.Parse(decision.MetadataJson);
        Assert.Equal("decline", metadata.RootElement.GetProperty("Action").GetString());
        Assert.Equal(pair.Id, metadata.RootElement.GetProperty("RequiredEventId").GetInt32());

        // A normal cleanup removes the disabled originals before the poster runs.
        // On a transient failure the same messages get their controls restored in place.
        clock.Now = DateTimeOffset.UtcNow.AddMinutes(2);
        channel.FailDeletes = retryDeletes;
        await DispatchAsync();
        Assert.Equal(retryDeletes ? 2 : 0, channel.FailedDeletes);
        Assert.Equal(retryDeletes ? [] : originals, channel.Deleted.Order());
        await AssertOrdinaryCardsAsync();
        var restored = channel.Live.Keys.Where(id => id != pairId).Order().ToArray();
        Assert.Equal(2, restored.Length);
        if (retryDeletes) Assert.Equal(originals, restored);

        // Unchanged evidence must neither resurrect the suggestion nor lose either
        // restored card to a stale cleanup retry, even if a repost could hide that loss.
        await sync.SyncRosterAndQueueAsync(CancellationToken.None);
        db.ChangeTracker.Clear();
        clock.Now = clock.Now.AddMinutes(10);
        channel.FailDeletes = false;
        await DispatchAsync();
        Assert.Equal([pairId], channel.Deleted.Skip(retryDeletes ? 0 : originals.Length));
        Assert.Equal(restored, channel.Live.Keys.Order());
        await AssertOrdinaryCardsAsync();
        Assert.Equal("DONE", (await events.SingleAsync(e => e.EventType == TempleNameChangeReviewEventTypes.Required)).Status);
        Assert.Equal("OPEN", (await events.SingleAsync(e => e.Id == missing.Id)).Status);
        Assert.Equal("OPEN", (await events.SingleAsync(e => e.Id == join.Id)).Status);
        Assert.False(await events.AnyAsync(e => e.EventType.StartsWith("MERGE_")));
        var players = await db.Players.AsNoTracking().ToListAsync();
        Assert.Equal(2, players.Count);
        var old = Assert.Single(players, p => p.Id == leaver.Id);
        Assert.Equal(("Leaver", PlayerStatus.MISSING_PENDING_REVIEW, "Lieutenant", "Lieutenant", 5),
            (old.Username, old.Status, old.CurrentRank, old.EligibleRank, old.StoredPetCount));
        var other = Assert.Single(players, p => p.Id == anchor.Id);
        Assert.Equal(("Anchor", PlayerStatus.ACTIVE, "Lieutenant", "Brassican", 0),
            (other.Username, other.Status, other.CurrentRank, other.EligibleRank, other.StoredPetCount));
        var history = await db.PlayerSnapshots.AsNoTracking().SingleAsync();
        Assert.Equal((snapshot.Id, leaver.Id), (history.Id, history.PlayerId));
        Assert.True(history.HasSameStats(snapshot));
        Assert.Equal(0, wom.Writes);

        // A later sync brings Leaver back but loses Anchor. The same joiner and
        // same message can now belong to a different, legitimate reservation.
        var joinId = await PostedIdAsync("WOM_ONLY_DISCORD_POSTED", join.Id);
        wom = new FakeWiseOldManClient(new Dictionary<string, string?>
        {
            ["Anchor"] = null, ["Leaver"] = "Lieutenant", ["Joiner"] = "Lieutenant"
        });
        await new TrackerSyncService(db, new FakeTempleRoster(temple), wom).SyncRosterAndQueueAsync(CancellationToken.None);
        db.ChangeTracker.Clear();
        await DispatchAsync();
        var next = await events.SingleAsync(e => e.EventType == TempleNameChangeReviewEventTypes.Required && e.Status == "OPEN");
        Assert.Equal(anchor.Id, next.PlayerId);
        Assert.Equal((ulong)join.Id, ExtractMetadataUlong(next.MetadataJson, "WomOnlyEventId"));
        Assert.Empty(ReadMessageButtons(channel.Live[joinId].Message!));
        var patches = channel.Live[joinId].ModifyCalls;
        await Step("PostTempleNameChangeNeededMessages");
        Assert.Equal(patches, channel.Live[joinId].ModifyCalls);
        Assert.NotEmpty(requests);
        Assert.All(requests, method => Assert.Equal(HttpMethod.Get, method));
        Assert.Equal(0, wom.Writes);
    }

    private class RenameChannel : DispatchProxy
    {
        public Dictionary<ulong, FakeMessageState> Live { get; } = [];
        public List<ulong> Deleted { get; } = [];
        public ulong? FailNextLookup { get; set; }
        public bool FailDeletes { get; set; }
        public bool FailNextEdit { get; set; }
        public int FailedDeletes { get; private set; }
        private ulong nextId = 900;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method?.Name)
            {
                case "get_Id":
                    return 321UL;
                case "get_GuildId":
                    return 123UL;
                case "SendMessageAsync":
                    var state = new FakeMessageState { FailNextEdit = FailNextEdit };
                    FailNextEdit = false;
                    var id = nextId++;
                    Live.Add(id, state);
                    return method.Invoke(CreateFakeMessageChannel(state, 321, id, guildId: 123), args);
                case "GetMessageAsync":
                    var lookup = (ulong)args![0]!;
                    if (lookup == FailNextLookup)
                    {
                        FailNextLookup = null;
                        throw new HttpRequestException("Temporary Discord lookup failure");
                    }
                    return CreateTaskResult(method.ReturnType, Live.GetValueOrDefault(lookup)?.Message);
                case "DeleteMessageAsync":
                    if (FailDeletes)
                    {
                        FailedDeletes++;
                        throw new HttpRequestException("Temporary Discord outage");
                    }
                    var deleted = (ulong)args![0]!;
                    Deleted.Add(deleted);
                    Live.Remove(deleted);
                    return Task.CompletedTask;
                default:
                    throw new NotSupportedException(method?.Name);
            }
        }
    }
}
