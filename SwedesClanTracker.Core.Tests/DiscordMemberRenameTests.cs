using System.Net;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SwedesClanTracker.Core;
using SwedesClanTracker.Core.Tests.Postgres;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public sealed partial class DiscordMissingActionBehaviorTests
{
    [Theory]
    [InlineData("confirm", 1, 0, true)]
    [InlineData("decline", 1, 0, true)]
    [InlineData("mismatch-ignored", 1, 0, true)]
    [InlineData("stale-click", 1, 0, true)]
    [InlineData("pet-rank", 1, 1, true)]
    [InlineData("pets-unavailable", 1, 1, false)]
    [InlineData("pets-disagree", 1, 1, false)]
    [InlineData("unrelated", 1, 0, false)]
    [InlineData("wrong-rank", 1, 0, false)]
    [InlineData("empty", 1, 0, false)]
    [InlineData("timeout", 1, 0, false)]
    [InlineData("stats-429", 1, 0, false)]
    [InlineData("stats-503", 1, 0, false)]
    [InlineData("stats-network", 1, 0, false)]
    [InlineData("pets-429", 1, 1, false)]
    [InlineData("pets-503", 1, 1, false)]
    [InlineData("pets-network", 1, 1, false)]
    [InlineData("manual-before-pets", 1, 0, false)]
    [InlineData("stale-role", 1, 0, false)]
    [InlineData("stale-snapshot", 1, 0, false)]
    [InlineData("closed", 1, 0, false)]
    [InlineData("competing", 0, 0, false)]
    [InlineData("competing-after-IO", 1, 0, false)]
    [InlineData("old-unrelated", 1, 0, true)]
    [InlineData("different-pass", 0, 0, false)]
    [InlineData("old-renamed", 1, 0, false)]
    [InlineData("no-history", 0, 0, false)]
    [InlineData("ignored", 0, 0, false)]
    [InlineData("expired", 0, 0, false)]
    [InlineData("degraded", 0, 0, false)]
    public Task Member_rename_from_roster_to_discord(string scenario, int stats, int pets, bool expected) =>
        RunMemberRenameAsync(new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, scenario, stats, pets, expected);

    [PostgresFact]
    public async Task Member_rename_is_claimed_before_IO_and_works_on_migrated_postgres()
    {
        await using var cluster = new DisposablePostgres();
        await cluster.StartAsync();
        await using var pinned = await cluster.OpenAsync();
        await pinned.Database.MigrateAsync();
        await RunMemberRenameAsync(new DbContextOptionsBuilder<TrackerDbContext>()
            .UseNpgsql(pinned.Database.GetDbConnection()).Options, "confirm", 1, 0, true);
    }

    private static async Task RunMemberRenameAsync(DbContextOptions<TrackerDbContext> options, string scenario,
        int stats, int pets, bool expected)
    {
        var petRank = scenario is "pet-rank" or "pets-unavailable" or "pets-disagree" or "manual-before-pets" ||
            scenario.StartsWith("pets-", StringComparison.Ordinal);
        var snapshot = new PlayerSnapshot
        {
            TotalLevel = 2250, Ehb = petRank ? 1600 : scenario == "wrong-rank" ? 2999 : 2123,
            Ehp = 1334, Collections = 890, PetCount = 35, Timestamp = DateTimeOffset.UtcNow.AddDays(-1)
        };
        var old = new Player
        {
            Username = "Old name", CurrentRank = "Brigadier", Status = PlayerStatus.ACTIVE,
            LastSynced = snapshot.Timestamp, StoredPetCount = 34, ManualPetOverride = 35
        };
        if (scenario != "no-history") old.Snapshots.Add(snapshot);
        var anchor = new Player { Username = "Anchor", Status = PlayerStatus.ACTIVE };
        var roles = new Dictionary<string, string?> { ["Anchor"] = "Brassican", ["New name"] = "member" };
        if (scenario == "competing") roles.Add("Second", "Captain");
        var wom = new FakeWiseOldManClient(roles);
        var temple = new MemberTemple(snapshot, scenario);
        var useTransport = scenario.StartsWith("stats-", StringComparison.Ordinal) ||
            scenario is "pets-429" or "pets-503" or "pets-network";
        var transport = new ProbeTransport(scenario);
        using var httpClient = new HttpClient(transport);
        ITempleProbeClient probe = useTransport ? new TempleClient(httpClient, NullLogger<TempleClient>.Instance) : temple;
        PlayerUpdateQueue? activeQueue = null;
        await using var read = new TrackerDbContext(options);
        read.AddRange(anchor, old);
        await read.SaveChangesAsync();
        // Real roster logic creates both linked requirements, and gives
        // the WOM-only row an unrelated anchor. New name is NOT in Temple.
        await new TrackerSyncService(read, temple, wom).SyncRosterAndQueueAsync(default);
        var joined = await read.LifecycleEvents.FirstAsync(e => e.EventType == "WOM_ONLY_ACTION_REQUIRED");
        var missing = await read.LifecycleEvents.SingleAsync(e => e.EventType == "WOM_MISSING_ACTION_REQUIRED");
        Assert.Equal(anchor.Id, joined.PlayerId);
        if (scenario == "expired") joined.CreatedAt = missing.CreatedAt = DateTimeOffset.UtcNow.AddHours(-7);
        if (scenario == "different-pass") missing.CreatedAt = joined.CreatedAt.AddMinutes(-1);
        if (scenario == "old-unrelated")
            read.Add(new LifecycleEvent { PlayerId = anchor.Id, EventType = "WOM_MISSING_ACTION_REQUIRED",
                CreatedAt = DateTimeOffset.UtcNow.AddHours(-7), MetadataJson = JsonUtil.Serialize(new { anchor.Username }) });
        // The usual state of a tracked player outside the in-game clan.
        if (scenario == "mismatch-ignored")
            read.Add(new LifecycleEvent { PlayerId = old.Id, EventType = "WOM_RANK_MISMATCH_IGNORED",
                CreatedAt = DateTimeOffset.UtcNow.AddMonths(-1),
                MetadataJson = JsonUtil.Serialize(new { Player = old.Username, ExpectedRank = "Brigadier", ActualWomRole = "member" }) });
        if (scenario == "ignored")
            read.Add(new LifecycleEvent { PlayerId = anchor.Id, EventType = "WOM_ONLY_IGNORED",
                CreatedAt = DateTimeOffset.UtcNow, MetadataJson = joined.MetadataJson });
        await read.SaveChangesAsync();
        read.ChangeTracker.Clear();
        var events = read.LifecycleEvents.AsNoTracking();
        var probes = events.Where(e => e.EventType == "WOM_MEMBER_RENAME_PROBE");
        bool claimed = false;
        async Task DuringLookup()
        {
            claimed = await probes.CountAsync() == 1;
            var incoming = await read.LifecycleEvents.SingleAsync(e => e.Id == joined.Id);
            if (scenario == "closed") incoming.Status = "DONE";
            if (scenario == "old-renamed") (await read.Players.SingleAsync(p => p.Id == old.Id)).Username = "Changed";
            if (scenario == "competing-after-IO")
                read.Add(new LifecycleEvent { PlayerId = anchor.Id, EventType = "WOM_ONLY_ACTION_REQUIRED",
                    CreatedAt = DateTimeOffset.UtcNow, MetadataJson = JsonUtil.Serialize(new { Username = "Other", ActualWomRole = "member" }) });
            if (scenario == "stale-role")
                incoming.MetadataJson = JsonUtil.Serialize(new { Username = "New name", ActualWomRole = "imp" });
            if (scenario == "stale-snapshot") (await read.PlayerSnapshots.SingleAsync()).Ehp++;
            await read.SaveChangesAsync();
            read.ChangeTracker.Clear();
            if (scenario == "manual-before-pets") activeQueue!.EnqueueFront(anchor.Id);
        }
        temple.DuringLookup = transport.DuringLookup = DuringLookup;

        if (scenario == "degraded") wom.ReconciliationFailure = true;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tracker:TempleApiCallsPerMinute"] = "120000",
            ["TemporaryDiscordBot:Enabled"] = "true", ["TemporaryDiscordBot:GuildId"] = "123",
            ["TemporaryDiscordBot:ChannelId"] = "321", ["TemporaryDiscordBot:Token"] = "offline-test"
        }).Build();
        await using var services = new ServiceCollection()
            .AddScoped(_ => new TrackerDbContext(options))
            .AddSingleton<IWiseOldManClient>(wom)
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<ITempleClient>(temple)
            .AddSingleton(probe)
            .AddScoped<ITrackerSyncService, TrackerSyncService>()
            .BuildServiceProvider();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var status = new AppStatusReporter(factory, NullLogger<AppStatusReporter>.Instance);
        async Task PassAsync()
        {
            temple.NormalTurn = new(TaskCreationOptions.RunContinuationsAsynchronously);
            activeQueue = new PlayerUpdateQueue();
            using var tracker = new TrackerWorker(factory, activeQueue, status, NullLogger<TrackerWorker>.Instance);
            await tracker.StartAsync(default);
            try { await temple.NormalTurn.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
            finally { await tracker.StopAsync(default); }
        }
        await PassAsync();
        // A restart rewrites DetectedAt, not the episode ID. A closed
        // requirement would start a fresh episode, not the same attempt.
        if (scenario is not ("closed" or "stale-role" or "old-renamed" or "competing-after-IO")) await PassAsync();
        Assert.Equal(stats, await probes.CountAsync());
        Assert.Equal(stats > 0, claimed);

        var channel = (RenameChannel)DispatchProxy.Create(typeof(Discord.ITextChannel), typeof(RenameChannel));
        var responses = new List<string>();
        var http = new RecordingHttpClientFactory(temple.Names);
        var bot = CreateWorker(services, http, new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel),
            RespondToComponentAsync = (_, text, _) => { responses.Add(text); return Task.CompletedTask; },
            UpdateComponentMessageAsync = (_, _) => Task.CompletedTask
        });
        using var gateway = SetOfflineGuild(bot, 321);
        Task Tick() => InvokePrivateAsync(bot, "PostTempleNameChangeNeededMessages", CancellationToken.None);
        await Tick();
        await Tick();
        Assert.Equal(expected ? 1 : 0, channel.Live.Count);
        var pending = events.Where(e => e.EventType == TempleNameChangeReviewEventTypes.Required);
        Assert.Equal(expected ? 1 : 0, await pending.CountAsync());
        if (expected)
        {
            var requirement = await pending.SingleAsync();
            Assert.Equal(old.Id, requirement.PlayerId);
            Assert.True(LifecycleMetadataMatcher.HasStringProperty(requirement.MetadataJson, "WomRole", "Member"));
            Assert.True(LifecycleMetadataMatcher.HasStringProperty(requirement.MetadataJson, "Rank", "Brigadier"));
            Assert.Equal("OPEN", (await events.SingleAsync(e => e.Id == joined.Id)).Status);
            var (id, card) = channel.Live.Single();
            var action = scenario == "decline" ? "decline" : "confirm";
            var button = Assert.Single(ReadMessageButtons(card.Message!),
                b => b.CustomId.StartsWith($"templename:{action}:", StringComparison.Ordinal));
            if (scenario == "stale-click")
            {
                (await read.LifecycleEvents.SingleAsync(e => e.Id == joined.Id)).Status = "DONE";
                await read.SaveChangesAsync();
            }
            await InvokeHandlerAsync(bot, "ProcessButtonActionAsync", CreateComponent(id), button.CustomId.Split(':'));
            if (action == "confirm" && scenario != "stale-click")
            {
                // The old name is still on Temple. Only the press after the update counts.
                Assert.StartsWith("<@77> Temple still shows `Old name`", Assert.Single(responses));
                Assert.Equal("OPEN", (await events.SingleAsync(e => e.Id == missing.Id)).Status);
                Assert.Equal(stats, temple.Stats);
                responses.Clear();
                http.RosterJson = """["Anchor","New name"]""";
                await InvokeHandlerAsync(bot, "ProcessButtonActionAsync", CreateComponent(id), button.CustomId.Split(':'));
                stats++;
                Assert.Equal("New name", (await read.Players.AsNoTracking().SingleAsync(p => p.Id == old.Id)).Username);
            }
            if (scenario == "stale-click") Assert.Equal(ReviewCases.Stale, Assert.Single(responses));
            else Assert.Empty(responses);
            Assert.Equal(action == "confirm" && scenario != "stale-click" ? "DONE" : "OPEN",
                (await events.SingleAsync(e => e.Id == missing.Id)).Status);
            if (scenario == "decline")
            {
                await PassAsync();
                await Tick();
                Assert.False(await pending.AnyAsync(e => e.Status == "OPEN"));
            }
        }
        if (useTransport)
        {
            var expectedRequests = new List<string> { "/api/player_stats.php" };
            if (pets > 0) expectedRequests.Add("/api/collection-log/player_collection_log.php");
            Assert.Equal(expectedRequests, transport.Paths);
            Assert.Equal((0, 0), (temple.Stats, temple.Pets));
        }
        else Assert.Equal((stats, pets), (temple.Stats, temple.Pets));
        Assert.Equal(2, await read.Players.CountAsync());
        Assert.Equal("Brigadier", (await read.Players.AsNoTracking().SingleAsync(p => p.Id == old.Id)).CurrentRank);
        Assert.Empty(read.PromotionCandidates);
        Assert.Equal(0, wom.Writes);
    }

    private sealed class ProbeTransport(string scenario) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public Func<Task>? DuringLookup { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var path = request.RequestUri!.AbsolutePath;
            Assert.Contains("player=New%20name", request.RequestUri.Query, StringComparison.Ordinal);
            Paths.Add(path);
            if (DuringLookup is not null) await DuringLookup();
            if (scenario.StartsWith("pets-", StringComparison.Ordinal) && path == "/api/player_stats.php")
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":{"Overall_level":2250,"Ehb":1600,"Ehp":1334,"Collections":890}}""")
                };
            if (scenario.EndsWith("-network", StringComparison.Ordinal))
                throw new HttpRequestException("Simulated network failure");
            return new(scenario.EndsWith("-429", StringComparison.Ordinal)
                ? HttpStatusCode.TooManyRequests : HttpStatusCode.ServiceUnavailable);
        }
    }

    private sealed class MemberTemple(PlayerSnapshot snapshot, string scenario) : ITempleClient, ITempleProbeClient
    {
        public string[] Names { get; } = ["Anchor", "Old name"];
        public TaskCompletionSource NormalTurn { get; set; } = new();
        public Func<Task>? DuringLookup { get; set; }
        public int Stats { get; private set; }
        public int Pets { get; private set; }
        public Task<IReadOnlyList<string>> GetRosterAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(Names);
        public async Task<PlayerStatsDto?> GetPlayerStatsAsync(string username, CancellationToken ct)
        {
            Assert.NotEqual("New name", username);
            NormalTurn.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        }

        public async Task<PlayerStatsDto?> GetPlayerStatsOnceAsync(string username, CancellationToken ct)
        {
            Assert.Equal("New name", username);
            Stats++;
            if (DuringLookup is not null) await DuringLookup();
            if (scenario == "timeout") throw new TaskCanceledException();
            if (scenario == "empty") return null;
            return new(scenario == "unrelated" ? 2001 : snapshot.TotalLevel,
                snapshot.Ehb + 1, snapshot.Ehp, snapshot.Collections);
        }

        public Task<int?> GetPetsAsync(string username, CancellationToken ct) => throw new NotSupportedException();

        public Task<int?> GetPetsOnceAsync(string username, CancellationToken ct)
        {
            Assert.Equal("New name", username);
            Pets++;
            return Task.FromResult<int?>(scenario switch { "pets-unavailable" => null, "pets-disagree" => 40, _ => 35 });
        }
    }
}
