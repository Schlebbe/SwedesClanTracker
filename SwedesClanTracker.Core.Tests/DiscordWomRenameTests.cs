using System.Net;
using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SwedesClanTracker.Core;
using SwedesClanTracker.Core.Tests.Postgres;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

// The whole rename: roster sync, WOM lookup, card, Temple check, merge. Only the
// network and Discord are replaced.
public sealed partial class DiscordMissingActionBehaviorTests
{
    private const string TagOld = "<@77> Temple still shows `Alkolistt`";

    private sealed class RenameScene : IAsyncDisposable
    {
        private readonly DbContextOptions<TrackerDbContext> options;
        private readonly ServiceProvider provider;
        private readonly IDisposable gateway;
        private readonly DiscordPromotionBotWorker bot;
        public RenameWom Wom { get; } = new();
        public WomNames Names { get; } = new();
        public FixedTempleStats Stats { get; } = new(new(2100, 510, 610, 700));
        public List<string> Temple { get; } = ["Anchor", "Alkolistt"];
        public RecordingHttpClientFactory Http { get; } = new();
        public RenameChannel Channel { get; } = (RenameChannel)DispatchProxy.Create(typeof(Discord.ITextChannel), typeof(RenameChannel));
        public List<(string Text, bool Private)> Replies { get; } = [];
        public List<string> Handled { get; } = [];
        public int PlayerId { get; private set; }
        public Dictionary<ulong, string> People { get; } = new() { [77] = "Tester", [78] = "Second_one", [79] = "Third" };
        public bool PeopleLoaded { get; set; } = true;
        private int posts;

        private RenameScene(DbContextOptions<TrackerDbContext> options, ulong role)
        {
            this.options = options;
            provider = new ServiceCollection()
                .AddScoped(_ => new TrackerDbContext(options))
                .AddSingleton<IWiseOldManClient>(Wom).AddSingleton<IWomNameChangeClient>(Names)
                .AddSingleton<ITempleProbeClient>(Stats)
                .AddScoped<IMergeReviewService, MergeReviewService>().BuildServiceProvider();
            bot = CreateWorker(provider, Http, new DiscordPromotionBotWorkerTestHooks
            {
                ReadWomListPeople = () => (People, PeopleLoaded),
                ResolveMessageChannelAsync = _ => Task.FromResult<object?>(Channel),
                RespondToComponentAsync = (_, text, hidden) => { Replies.Add((text, hidden)); return Task.CompletedTask; },
                UpdateComponentMessageAsync = (_, embed) => { Handled.Add(((Discord.Embed)embed).Footer?.Text ?? ""); return Task.CompletedTask; }
            });
            gateway = SetOfflineGuild(bot, 321);
            SetField(bot, "_options", new DiscordBotOptions { ChannelId = 321, GuildId = 123, WomListRoleId = role });
        }

        public static async Task<RenameScene> CreateAsync(DbContextOptions<TrackerDbContext>? options = null, ulong role = 0, string womRole = "Colonel")
        {
            var scene = new RenameScene(options ?? new DbContextOptionsBuilder<TrackerDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, role);
            // The rank is higher than these stats give. Renames must not care.
            var player = new Player
            {
                Username = "Alkolistt", CurrentRank = "Colonel", EligibleRank = "Brassican", Status = PlayerStatus.ACTIVE,
                LastSynced = DateTimeOffset.UtcNow.AddHours(-3),
                Snapshots = { new PlayerSnapshot { TotalLevel = 2099, Ehp = 600, Ehb = 500, Collections = 700, Timestamp = DateTimeOffset.UtcNow.AddHours(-3) } }
            };
            await using var db = scene.Db();
            db.AddRange(new Player { Username = "Anchor", Status = PlayerStatus.ACTIVE }, player);
            await db.SaveChangesAsync();
            scene.PlayerId = player.Id;
            scene.Wom.Roles["Anchor"] = "Brassican";
            scene.Wom.Roles["Alkolistt"] = womRole;
            return scene;
        }

        public TrackerDbContext Db() => new(options);

        // What Ignore on the rank mismatch card leaves behind.
        public async Task IgnoreMismatchAsync(string username)
        {
            await using var db = Db();
            var player = await db.Players.SingleAsync(x => x.Username == username);
            var required = await db.LifecycleEvents.SingleAsync(x => x.PlayerId == player.Id && x.EventType == "WOM_RANK_MISMATCH_REQUIRED" && x.Status == "OPEN");
            required.Status = "DONE";
            db.LifecycleEvents.Add(new LifecycleEvent
            {
                PlayerId = player.Id, EventType = "WOM_RANK_MISMATCH_IGNORED", Status = "OPEN", CreatedAt = DateTimeOffset.UtcNow,
                MetadataJson = JsonUtil.Serialize(new { Player = username, ExpectedRank = player.CurrentRank, ActualWomRole = Wom.Roles[username], IgnoredBy = "tester" })
            });
            await db.SaveChangesAsync();
        }

        // A proposal like the tracker makes it, for a player who has the lowest rank.
        public async Task ProposePromotionAsync(string username)
        {
            await using var db = Db();
            var player = await db.Players.Include(x => x.Snapshots).SingleAsync(x => x.Username == username);
            player.CurrentRank = "Brassican";
            player.EligibleRank = "Commander";
            player.Snapshots.Add(new PlayerSnapshot { TotalLevel = 2200, Timestamp = DateTimeOffset.UtcNow });
            var role = Wom.Roles.GetValueOrDefault(username);
            db.PromotionCandidates.Add(new PromotionCandidate
            {
                PlayerId = player.Id, OldRank = player.CurrentRank, NewRank = player.EligibleRank, CreatedAt = DateTimeOffset.UtcNow,
                WomRoleAtEvaluation = role, CandidateType = RankRules.ClassifyPromotionCandidate(player.EligibleRank, role)
            });
            await db.SaveChangesAsync();
        }

        public async Task<PromotionApprovalResult> ApprovePromotionAsync(string username)
        {
            await using var db = Db();
            var player = await db.Players.SingleAsync(x => x.Username == username);
            var candidate = await db.PromotionCandidates.SingleAsync(x => x.PlayerId == player.Id && x.Status == PromotionStatus.PENDING);
            var result = await new PromotionApprovalService(db, Wom).ApproveAsync(candidate, player, "tester", "discord", default);
            Assert.True(result.Approved, result.Details);
            return result;
        }

        public async Task<string> OutsideAsync(params string[] names)
        {
            await using var db = Db();
            return await (Task<string>)typeof(DiscordPromotionBotWorker).GetMethod("RequestOutsideAsync", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [db, names, "tester", CancellationToken.None])!;
        }

        // What /outside-list answers.
        public async Task<string> ListCommandAsync(bool womAnswers = true)
        {
            await using var db = Db();
            var roles = womAnswers ? await Wom.GetMemberRolesAsync(default) : null;
            return (await (Task<Discord.Embed>)typeof(DiscordPromotionBotWorker).GetMethod("BuildOutsideListEmbedAsync", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [db, roles, CancellationToken.None])!) is var embed && !embed.Description.Contains('@')
                ? embed.Description : throw new InvalidOperationException("The list must not tag anybody.");
        }

        public async Task<int> OpenMismatchesAsync(string username)
        {
            await using var db = Db();
            var id = (await db.Players.SingleAsync(x => x.Username == username)).Id;
            return await db.LifecycleEvents.CountAsync(x => x.PlayerId == id && x.EventType == "WOM_RANK_MISMATCH_REQUIRED" && x.Status == "OPEN");
        }

        public async Task<bool> IsOutsideAsync(string username)
        {
            await using var db = Db();
            var id = (await db.Players.SingleAsync(x => x.Username == username)).Id;
            return (await db.LifecycleEvents.Where(x => x.PlayerId == id).ToListAsync()).Any(OutsidePlayers.IsMarked);
        }

        // What Remove on the missing card leaves behind.
        public async Task RemoveAsync(string username)
        {
            Temple.Remove(username);
            await using var db = Db();
            var player = await db.Players.SingleAsync(x => x.Username == username);
            player.Status = PlayerStatus.REMOVED_CONFIRMED;
            foreach (var row in await db.LifecycleEvents.Where(x => x.PlayerId == player.Id && x.Status == "OPEN" &&
                x.EventType.EndsWith("MISSING_ACTION_REQUIRED")).ToListAsync()) row.Status = "DONE";
            await db.SaveChangesAsync();
        }

        // Same rank and same stats as the first player, so only the names tell them apart.
        public async Task<int> AddPlayerAsync(string username, string womRole)
        {
            var player = new Player
            {
                Username = username, CurrentRank = "Colonel", EligibleRank = "Brassican", Status = PlayerStatus.ACTIVE,
                LastSynced = DateTimeOffset.UtcNow.AddHours(-3),
                Snapshots = { new PlayerSnapshot { TotalLevel = 2099, Ehp = 600, Ehb = 500, Collections = 700, Timestamp = DateTimeOffset.UtcNow.AddHours(-3) } }
            };
            await using var db = Db();
            db.Add(player);
            await db.SaveChangesAsync();
            Temple.Add(username);
            Wom.Roles[username] = womRole;
            return player.Id;
        }

        public async Task<List<LifecycleEvent>> EventsAsync(string type)
        {
            await using var db = Db();
            return await db.LifecycleEvents.AsNoTracking().Where(x => x.EventType == type).OrderBy(x => x.Id).ToListAsync();
        }

        public async Task<List<Player>> PlayersAsync()
        {
            await using var db = Db();
            return await db.Players.AsNoTracking().OrderBy(x => x.Id).ToListAsync();
        }

        public void RenameOnWom(string old, string next)
        {
            Wom.Roles[next] = Wom.Roles[old];
            Wom.Roles.Remove(old);
        }

        public void RenameOnTemple(string old, string next)
        {
            Temple.Remove(old);
            Temple.Add(next);
        }

        public async Task SyncAsync()
        {
            await using var db = Db();
            await new TrackerSyncService(db, new FakeTempleRoster([.. Temple]), Wom).SyncRosterAndQueueAsync(default);
        }

        public async Task ScanAsync()
        {
            Http.RosterJson = System.Text.Json.JsonSerializer.Serialize(Temple);
            LetTimePass();
            foreach (var step in new[]
            {
                "ProcessMergeActionUpdates", "PostTempleNameChangeNeededMessages", "PostTempleMissingActionMessages",
                "PostWomMissingActionMessages", "PostWomOnlyActionMessages", "PostMergeActionMessages"
            })
                await InvokePrivateAsync(bot, step, CancellationToken.None);
            Assert.True(posts <= Channel.Live.Count + Channel.Deleted.Count);
            posts = Channel.Live.Count + Channel.Deleted.Count;
        }

        // Discord edits are spaced out and Temple's roster is cached for a few seconds.
        public void LetTimePass()
        {
            SetField(bot, "<templeRosterCache>P", new TempleRosterCache());
            var edits = (System.Collections.IDictionary)typeof(DiscordPromotionBotWorker)
                .GetField("_messagePatchStateByMessageId", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(bot)!;
            edits.Clear();
        }

        public async Task TickAsync()
        {
            await SyncAsync();
            await ScanAsync();
        }

        public async Task EditAsync(string type, Action<LifecycleEvent> edit)
        {
            await using var db = Db();
            foreach (var row in await db.LifecycleEvents.Where(x => x.EventType == type).ToListAsync()) edit(row);
            await db.SaveChangesAsync();
        }

        // Let the next lookup or submission fall due without waiting for it.
        public Task DueAsync(string type) => EditAsync(type, row =>
        {
            var metadata = JsonNode.Parse(row.MetadataJson)!.AsObject();
            metadata.Remove("NextAttemptAt");
            row.MetadataJson = metadata.ToJsonString();
        });

        // As if WOM's last answer about a name was this many minutes older.
        public Task AgeLookupsAsync(int minutes) => EditAsync("WOM_NAME_CHANGE_LOOKUP", row =>
        {
            var metadata = JsonNode.Parse(row.MetadataJson)!.AsObject();
            if (metadata["CheckedAt"] is { } at) metadata["CheckedAt"] = at.GetValue<DateTimeOffset>().AddMinutes(-minutes);
            row.MetadataJson = metadata.ToJsonString();
        });

        public (ulong Id, FakeMessageState State) Card(string title)
        {
            var card = Assert.Single(Channel.Live, x => (x.Value.ModifiedEmbed ?? x.Value.SentEmbed)?.Title == title &&
                (x.Value.ModifiedEmbed ?? x.Value.SentEmbed)!.Footer is null);
            return (card.Key, card.Value);
        }

        public bool Has(string title) => Channel.Live.Any(x => x.Value.SentEmbed?.Title == title);

        public async Task PressAsync((ulong Id, FakeMessageState State) card, string action = "confirm")
        {
            Http.RosterJson = System.Text.Json.JsonSerializer.Serialize(Temple);
            var button = Assert.Single(ReadMessageButtons(card.State.Message!), x => x.CustomId.StartsWith($"templename:{action}:", StringComparison.Ordinal));
            await InvokeHandlerAsync(bot, "ProcessButtonActionAsync", CreateComponent(card.Id), button.CustomId.Split(':'));
        }

        public async Task PressListAsync((ulong Id, FakeMessageState State) card, ulong user)
        {
            var button = Assert.Single(ReadMessageButtons(card.State.Message!));
            await InvokeHandlerAsync(bot, "ProcessButtonActionAsync", CreateComponent(card.Id, userId: user), button.CustomId.Split(':'));
        }

        // A press on a button as it was shown earlier, whatever the card looks like now.
        public async Task PressOldAsync(ulong card, string customId)
        {
            Http.RosterJson = System.Text.Json.JsonSerializer.Serialize(Temple);
            Http.Methods.Clear();
            await InvokeHandlerAsync(bot, "ProcessButtonActionAsync", CreateComponent(card), customId.Split(':'));
        }

        public void SetWomCode(string? code) =>
            ((Microsoft.Extensions.Configuration.IConfiguration)typeof(DiscordPromotionBotWorker)
                .GetField("<configuration>P", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(bot)!)["WiseOldMan:VerificationCode"] = code;

        // After a failed request the bot waits a few minutes before it asks WOM again.
        public void EndLookupWait() => ((System.Collections.IDictionary)typeof(DiscordPromotionBotWorker)
            .GetField("_renameNotBefore", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(bot)!).Clear();

        // The real cleanup step, once every delay has passed.
        public async Task CleanUpAsync()
        {
            await InvokePrivateAsync(bot, "ReconcileCompletedMessageDeletes", CancellationToken.None);
            SetField(bot, "_cleanupClock", new LaterClock());
            await InvokePrivateAsync(bot, "ProcessScheduledDeletes", CancellationToken.None);
            SetField(bot, "_cleanupClock", TimeProvider.System);
        }

        private sealed class LaterClock : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddMinutes(11);
        }

        public string[] LiveTitles() => Channel.Live.Values.Select(x => x.SentEmbed!.Title).Order().ToArray();

        public async ValueTask DisposeAsync()
        {
            gateway.Dispose();
            bot.Dispose();
            await provider.DisposeAsync();
        }
    }

    private const string KnownTitle = "Update Temple: a player changed name";
    private const string GuessTitle = "Maybe a rename: check first";
    private const string ListTitle = "Update your Always Included list";
    private const string StaleTitle = "Someone synced with an old list";

    private sealed class WomNames : IWomNameChangeClient
    {
        private long id = 100;
        public List<WomNameChange> Changes { get; } = [];
        public List<string> Lookups { get; } = [];
        public List<(string Old, string New)> Submissions { get; } = [];
        public Func<WomNameChangeSubmission>? OnSubmit { get; set; }
        public Exception? Failure { get; set; }

        public void Record(string old, string next, string status = "approved", double hoursAgo = 0.1, long player = 1) =>
            Changes.Add(new(id++, old.ToLowerInvariant(), next.ToLowerInvariant(), status,
                DateTimeOffset.UtcNow.AddHours(-hoursAgo), status == "approved" ? DateTimeOffset.UtcNow.AddHours(-hoursAgo) : null)
            { PlayerId = player });

        public Task<IReadOnlyList<WomNameChange>> FindNameChangesAsync(string username, CancellationToken ct)
        {
            Lookups.Add(username);
            if (Failure is not null) throw Failure;
            return Task.FromResult<IReadOnlyList<WomNameChange>>(Changes.Where(x =>
                x.OldName.StartsWith(username, StringComparison.OrdinalIgnoreCase) ||
                x.NewName.StartsWith(username, StringComparison.OrdinalIgnoreCase)).OrderByDescending(x => x.CreatedAt).ToList());
        }

        public Task<WomNameChangeSubmission> SubmitNameChangeAsync(string oldName, string newName, CancellationToken ct)
        {
            Submissions.Add((oldName, newName));
            return Task.FromResult(OnSubmit?.Invoke() ?? new(true, true, "HTTP 201"));
        }
    }

    private sealed class RenameWom : IWiseOldManClient
    {
        public Dictionary<string, string> Roles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int Writes { get; private set; }
        public Task<string?> GetMemberRoleAsync(string username, CancellationToken ct) => Task.FromResult(Roles.GetValueOrDefault(username));
        public Task<string?> GetMemberRoleFreshAsync(string username, CancellationToken ct) => GetMemberRoleAsync(username, ct);
        public Task<IReadOnlyDictionary<string, string>> GetMemberRolesFreshAsync(CancellationToken ct) => GetMemberRolesAsync(ct);
        public Task<IReadOnlyDictionary<string, string>> GetMemberRolesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(Roles, StringComparer.OrdinalIgnoreCase));
        public Task<bool> IsImpAccountAsync(string username, CancellationToken ct) => Task.FromResult(false);
        public Task<WomRoleUpdateResult> UpdateMemberRoleAsync(string username, string role, CancellationToken ct, bool invalidateCache = true)
        {
            Writes++;
            Roles[username] = role.ToLowerInvariant();
            return Task.FromResult(new WomRoleUpdateResult(true, 200, "ok", role, null, username));
        }
        public Task<(bool Success, string Details)> RemoveMemberAsync(string username, CancellationToken ct)
        {
            Writes++;
            return Task.FromResult((true, "ok"));
        }
        public Task InvalidateCacheAsync(CancellationToken ct) => Task.CompletedTask;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task Wom_rename_is_merged_after_the_temple_check_without_a_merge_card(bool syncSeesTempleFirst, bool nobodyPresses) =>
        RunRecordedRenameAsync(null, syncSeesTempleFirst, nobodyPresses);

    [PostgresFact]
    public async Task Wom_rename_is_merged_on_migrated_postgres()
    {
        await using var cluster = new DisposablePostgres();
        await cluster.StartAsync();
        await using var pinned = await cluster.OpenAsync();
        await pinned.Database.MigrateAsync();
        await RunRecordedRenameAsync(new DbContextOptionsBuilder<TrackerDbContext>()
            .UseNpgsql(pinned.Database.GetDbConnection()).Options, syncSeesTempleFirst: true, nobodyPresses: false);
    }

    private static async Task RunRecordedRenameAsync(DbContextOptions<TrackerDbContext>? options, bool syncSeesTempleFirst, bool nobodyPresses)
    {
        await using var scene = await RenameScene.CreateAsync(options);
        // Someone else joined with the same rank, which used to be the suggestion.
        scene.Wom.Roles["Joiner"] = "Colonel";
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.Names.Record("Alkolistt", "Acrophy");
        await scene.TickAsync();
        await scene.TickAsync();

        var card = scene.Card(KnownTitle);
        Assert.Contains("`Alkolistt` is now `Acrophy`", card.State.Description);
        Assert.Equal(["I've updated Temple", "Not the same player"], ReadMessageButtons(card.State.Message!).Select(x => x.Label));
        Assert.False(scene.Has("WiseOldMan Membership Missing"));
        // The second request asks whether they changed name once more.
        Assert.Equal(["Alkolistt", "acrophy"], scene.Names.Lookups);

        if (!nobodyPresses)
        {
            await scene.PressAsync(card);
            Assert.StartsWith(TagOld, Assert.Single(scene.Replies).Text);
            Assert.False(scene.Replies[0].Private);
            Assert.Equal("Alkolistt", (await scene.PlayersAsync()).Single(x => x.Id == scene.PlayerId).Username);
            await scene.ScanAsync();
            Assert.Contains(scene.Card(KnownTitle).State.ModifiedEmbed!.Fields, x => x.Name == "Last check" && x.Value.Contains("still shows"));
        }

        scene.RenameOnTemple("Alkolistt", "Acrophy");
        if (syncSeesTempleFirst) await scene.SyncAsync();
        Assert.Equal(syncSeesTempleFirst ? 3 : 2, (await scene.PlayersAsync()).Count);
        // The card's button survives the sync that notices Temple first.
        if (nobodyPresses) await scene.ScanAsync();
        else await scene.PressAsync(card);

        var players = await scene.PlayersAsync();
        Assert.Equal(["Anchor", "Acrophy"], players.Select(x => x.Username));
        var player = players.Single(x => x.Id == scene.PlayerId);
        Assert.Equal((PlayerStatus.ACTIVE, "Colonel"), (player.Status, player.CurrentRank));
        await using (var db = scene.Db()) Assert.Equal(scene.PlayerId, (await db.PlayerSnapshots.SingleAsync()).PlayerId);
        Assert.Equal("DONE", Assert.Single(await scene.EventsAsync(TempleNameChangeReviewEventTypes.Required)).Status);
        if (!nobodyPresses) Assert.Contains("Alkolistt is now Acrophy", Assert.Single(scene.Handled));

        await scene.TickAsync();
        await scene.TickAsync();
        Assert.Empty(await scene.EventsAsync("MERGE_DISCORD_POSTED"));
        Assert.Empty(scene.Names.Submissions);
        Assert.Empty(await scene.EventsAsync("WOM_LIST_UPDATE_DISCORD_POSTED"));
        await scene.CleanUpAsync();
        Assert.DoesNotContain(KnownTitle, scene.LiveTitles());
        // The second request asks whether they changed name once more.
        Assert.Equal(["Alkolistt", "acrophy"], scene.Names.Lookups);
        Assert.Equal(0, scene.Wom.Writes);
        Assert.All(scene.Http.Methods, x => Assert.Equal(HttpMethod.Get, x));
    }

    [Theory]
    [InlineData("both", "Temple has both `Alkolistt` and `Acrophy`", false)]
    [InlineData("neither", "Neither `Alkolistt` nor `Acrophy` is in our Temple group", false)]
    [InlineData("stats", "The stats don't fit the same player", false)]
    [InlineData("roster-down", "Temple didn't answer", true)]
    [InlineData("stats-down", "Temple didn't answer", true)]
    public async Task Unfinished_temple_update_changes_nothing_and_says_why(string problem, string reply, bool blamesNobody)
    {
        await using var scene = await RenameScene.CreateAsync();
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.Names.Record("Alkolistt", "Acrophy");
        await scene.TickAsync();
        var card = scene.Card(KnownTitle);
        if (problem is "both") scene.Temple.Add("Acrophy");
        else if (problem is "neither") scene.Temple.Remove("Alkolistt");
        else scene.RenameOnTemple("Alkolistt", "Acrophy");
        if (problem == "stats") scene.Stats.Stats = new(1500, 10, 10, 20);
        if (problem == "stats-down") scene.Stats.Stats = null;
        if (problem == "roster-down") scene.Http.StatusFor = _ => HttpStatusCode.BadGateway;

        await scene.PressAsync(card);

        var answer = Assert.Single(scene.Replies);
        Assert.Contains(reply, answer.Text);
        Assert.Equal(blamesNobody, answer.Private);
        Assert.Equal(!blamesNobody, answer.Text.Contains("<@77>"));
        Assert.Empty(scene.Handled);
        var required = Assert.Single(await scene.EventsAsync(TempleNameChangeReviewEventTypes.Required));
        Assert.Equal("OPEN", required.Status);
        Assert.Equal(blamesNobody, !required.MetadataJson.Contains("LastCheck"));
        Assert.Equal("Alkolistt", (await scene.PlayersAsync()).Single(x => x.Id == scene.PlayerId).Username);

        // The same button works once Temple is right.
        scene.LetTimePass();
        scene.Http.StatusFor = null;
        scene.Stats.Stats = new(2100, 510, 610, 700);
        scene.Temple.RemoveAll(x => x is "Alkolistt" or "Acrophy");
        scene.Temple.Add("Acrophy");
        await scene.PressAsync(card);
        Assert.Equal("Acrophy", (await scene.PlayersAsync()).Single(x => x.Id == scene.PlayerId).Username);
    }

    [Fact]
    public async Task Late_wom_record_turns_the_guess_into_a_confirmed_card()
    {
        await using var scene = await RenameScene.CreateAsync();
        scene.RenameOnWom("Alkolistt", "Acrophy");
        await scene.TickAsync();
        var guess = scene.Card(GuessTitle);
        Assert.Contains("Wise Old Man has no record of it", guess.State.Description);
        Assert.Equal("Same player, Temple updated", ReadMessageButtons(guess.State.Message!)[0].Label);
        for (var i = 0; i < 5; i++) await scene.TickAsync();
        Assert.Single(scene.Names.Lookups); // Scanning again is not a reason to ask again.

        scene.Names.Record("Alkolistt", "Acrophy");
        await scene.DueAsync("WOM_NAME_CHANGE_LOOKUP");
        await scene.TickAsync();
        Assert.Equal(guess.Id, scene.Card(KnownTitle).Id);
        Assert.Equal(3, scene.Names.Lookups.Count);
        Assert.Single(await scene.EventsAsync(TempleNameChangeReviewEventTypes.Required));

        // The old button showed a guess, so it no longer counts.
        scene.RenameOnTemple("Alkolistt", "Acrophy");
        await scene.PressAsync(scene.Card(KnownTitle));
        Assert.Equal("Acrophy", (await scene.PlayersAsync()).Single(x => x.Id == scene.PlayerId).Username);
        await scene.ScanAsync();
        Assert.Empty(scene.Names.Submissions);
    }

    [Fact]
    public async Task Wom_record_replaces_a_guess_that_picked_the_wrong_player()
    {
        await using var scene = await RenameScene.CreateAsync();
        // Beroendet and Kastrioti: one left and another with the same rank arrived.
        scene.Wom.Roles.Remove("Alkolistt");
        scene.Wom.Roles["Kastrioti"] = "Colonel";
        await scene.TickAsync();
        Assert.Contains("`Kastrioti`", scene.Card(GuessTitle).State.Description);

        scene.Wom.Roles["Acrophy"] = "Imp";
        scene.Names.Record("Alkolistt", "Acrophy");
        await scene.DueAsync("WOM_NAME_CHANGE_LOOKUP");
        await scene.TickAsync();
        Assert.Contains("`Acrophy`", scene.Card(KnownTitle).State.Description);
        var reviews = await scene.EventsAsync(TempleNameChangeReviewEventTypes.Required);
        Assert.Equal(["DONE", "OPEN"], reviews.Select(x => x.Status));
        await scene.CleanUpAsync();
        Assert.DoesNotContain(GuessTitle, scene.LiveTitles());
        Assert.Contains(KnownTitle, scene.LiveTitles());
    }

    [Fact]
    public async Task Merge_suggestion_for_the_wrong_player_is_corrected_by_wom()
    {
        await using var scene = await RenameScene.CreateAsync();
        int wrongId;
        await using (var db = scene.Db())
        {
            var wrong = new Player { Username = "Lookalike", CurrentRank = "Beast", Status = PlayerStatus.ACTIVE };
            db.Add(wrong);
            await db.SaveChangesAsync();
            wrongId = wrong.Id;
        }
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.Names.Record("Alkolistt", "Acrophy");
        await scene.TickAsync();
        scene.RenameOnTemple("Alkolistt", "Acrophy");
        await scene.SyncAsync();
        await using (var db = scene.Db())
        {
            var next = await db.Players.SingleAsync(x => x.Username == "Acrophy");
            next.Status = PlayerStatus.MERGE_SUGGESTED;
            foreach (var row in await db.LifecycleEvents.Where(x => x.PlayerId == next.Id && x.Status == "OPEN").ToListAsync()) row.Status = "DONE";
            foreach (var type in new[] { "MERGE_SUGGESTED", "MERGE_ACTION_REQUIRED" })
                db.Add(new LifecycleEvent
                {
                    PlayerId = next.Id, EventType = type, Status = "OPEN", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                    MetadataJson = JsonUtil.Serialize(new { NewPlayer = "Acrophy", SuggestedPrevious = "Lookalike", SuggestedPreviousPlayerId = wrongId })
                });
            await db.SaveChangesAsync();
        }
        scene.Stats.Stats = null; // Temple is busy, so the card has to wait. No merge card meanwhile.
        await scene.ScanAsync();
        Assert.Empty(await scene.EventsAsync("MERGE_DISCORD_POSTED"));

        scene.Stats.Stats = new(2100, 510, 610, 700);
        await scene.PressAsync(scene.Card(KnownTitle));
        var players = await scene.PlayersAsync();
        Assert.Equal("Acrophy", players.Single(x => x.Id == scene.PlayerId).Username);
        Assert.Equal("Lookalike", players.Single(x => x.Id == wrongId).Username);
        await scene.ScanAsync();
        Assert.Empty(await scene.EventsAsync("MERGE_DISCORD_POSTED"));
    }

    [Theory]
    [InlineData("accepted", 1)]
    [InlineData("refused", 1)]
    [InlineData("limited-first", 2)]
    [InlineData("pending", 0)]
    [InlineData("wrong-stats", 0)]
    public async Task Confirmed_rename_that_wom_missed_is_submitted_once(string scenario, int calls)
    {
        await using var scene = await RenameScene.CreateAsync();
        if (scenario == "pending") scene.Names.Record("Alkolistt", "Acrophy", "pending");
        if (scenario == "refused") scene.Names.OnSubmit = () => new(false, true, "HTTP 400: not tracked");
        if (scenario == "limited-first")
            scene.Names.OnSubmit = () => scene.Names.Submissions.Count == 1
                ? throw new WiseOldManRateLimitException(DateTimeOffset.UtcNow.AddMinutes(5), "limited") : new(true, true, "HTTP 201");
        scene.RenameOnWom("Alkolistt", "Acrophy");
        await scene.TickAsync();
        var card = scene.Card(GuessTitle);
        if (scenario == "pending") Assert.Contains("hasn't approved it", card.State.Description);
        await scene.PressAsync(card);
        await scene.ScanAsync();
        Assert.Empty(scene.Names.Submissions); // Temple isn't updated, so nothing is certain yet.

        scene.RenameOnTemple("Alkolistt", "Acrophy");
        if (scenario == "wrong-stats") scene.Stats.Stats = new(2277, 3000, 3000, 1500);
        await scene.PressAsync(card);
        for (var i = 0; i < 3; i++) await scene.ScanAsync();
        if (scenario == "limited-first")
        {
            Assert.Single(scene.Names.Submissions);
            await scene.DueAsync("WOM_NAME_CHANGE_SUBMIT");
            for (var i = 0; i < 3; i++) await scene.ScanAsync();
        }
        Assert.Equal(Enumerable.Repeat(("Alkolistt", "Acrophy"), calls), scene.Names.Submissions);
        Assert.Equal(scenario == "wrong-stats" ? "Alkolistt" : "Acrophy", (await scene.PlayersAsync()).Single(x => x.Id == scene.PlayerId).Username);
        Assert.All(await scene.EventsAsync("WOM_NAME_CHANGE_SUBMIT"), x => Assert.Equal("DONE", x.Status));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Guess_button_still_works_after_the_sync_has_seen_temple(bool scanToo)
    {
        await using var scene = await RenameScene.CreateAsync();
        scene.RenameOnWom("Alkolistt", "Acrophy");
        await scene.TickAsync();
        var card = scene.Card(GuessTitle);
        scene.RenameOnTemple("Alkolistt", "Acrophy");
        await scene.SyncAsync();
        if (scanToo) await scene.ScanAsync();
        Assert.Empty(await scene.EventsAsync("MERGE_DISCORD_POSTED"));

        await scene.PressAsync(card);
        Assert.Empty(scene.Replies);
        Assert.Equal(["Anchor", "Acrophy"], (await scene.PlayersAsync()).Select(x => x.Username));
        await scene.TickAsync();
        Assert.Equal([("Alkolistt", "Acrophy")], scene.Names.Submissions);
        Assert.Empty(await scene.EventsAsync("MERGE_DISCORD_POSTED"));
    }

    [Fact]
    public async Task Declined_wom_record_is_not_suggested_again()
    {
        await using var scene = await RenameScene.CreateAsync();
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.Names.Record("Alkolistt", "Acrophy");
        await scene.TickAsync();
        await scene.PressAsync(scene.Card(KnownTitle), "decline");
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        Assert.Equal("DONE", Assert.Single(await scene.EventsAsync(TempleNameChangeReviewEventTypes.Required)).Status);
        Assert.True(scene.Has("WiseOldMan Membership Missing"));
        Assert.Equal("Alkolistt", (await scene.PlayersAsync()).Single(x => x.Id == scene.PlayerId).Username);
    }

    [Fact]
    public async Task Finished_rename_is_not_suggested_backwards_right_away_but_can_be_undone_later()
    {
        await using var scene = await RenameScene.CreateAsync();
        // Wallnero became Ollon Glans, which WOM never recorded, and changed back a day later.
        scene.RenameOnWom("Alkolistt", "Acrophy");
        await scene.TickAsync();
        scene.RenameOnTemple("Alkolistt", "Acrophy");
        await scene.PressAsync(scene.Card(GuessTitle));
        Assert.Equal("Acrophy", (await scene.PlayersAsync()).Single(x => x.Id == scene.PlayerId).Username);

        scene.RenameOnWom("Acrophy", "Alkolistt");
        await scene.TickAsync();
        Assert.Single(await scene.EventsAsync(TempleNameChangeReviewEventTypes.Required));

        foreach (var type in new[] { "MERGE_ACTION_APPLIED", "TEMPLE_NAME_CHANGE_RESOLVED_BY_LIVE_CHECK" })
            await scene.EditAsync(type, x => x.CreatedAt = DateTimeOffset.UtcNow.AddHours(-2));
        await scene.ScanAsync();
        var back = (await scene.EventsAsync(TempleNameChangeReviewEventTypes.Required))[^1];
        Assert.Equal("OPEN", back.Status);
        Assert.True(LifecycleMetadataMatcher.HasStringProperty(back.MetadataJson, "NewUsername", "Alkolistt"));
    }

    [Fact]
    public async Task Rename_back_that_wom_records_needs_no_waiting()
    {
        await using var scene = await RenameScene.CreateAsync();
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.Names.Record("Alkolistt", "Acrophy", hoursAgo: 0.5);
        await scene.TickAsync();
        scene.RenameOnTemple("Alkolistt", "Acrophy");
        await scene.ScanAsync();
        scene.RenameOnWom("Acrophy", "Alkolistt");
        scene.Names.Record("Acrophy", "Alkolistt");
        await scene.TickAsync();
        Assert.Contains("`Acrophy` is now `Alkolistt`", scene.Card(KnownTitle).State.Description);
    }

    [Fact]
    public async Task Two_quick_renames_end_on_the_name_they_have_now()
    {
        await using var scene = await RenameScene.CreateAsync();
        scene.RenameOnWom("Alkolistt", "Third");
        scene.Names.Record("Alkolistt", "Middle", hoursAgo: 2);
        scene.Names.Record("Middle", "Third", hoursAgo: 1);
        await scene.TickAsync();
        Assert.Contains("`Alkolistt` is now `Third`", scene.Card(KnownTitle).State.Description);
        Assert.Equal(["Alkolistt", "middle", "third"], scene.Names.Lookups);
    }

    [Fact]
    public async Task Old_records_and_other_names_prove_nothing()
    {
        await using var scene = await RenameScene.CreateAsync();
        scene.Wom.Roles.Remove("Alkolistt");
        scene.Wom.Roles["Someone"] = "Beast";
        scene.Names.Record("Alkolistt", "Someone", hoursAgo: 24 * 40);
        scene.Names.Record("Alkolistt two", "Someone");
        scene.Names.Record("Alkolistt", "Someone", "denied");
        await scene.TickAsync();
        Assert.Empty(await scene.EventsAsync(TempleNameChangeReviewEventTypes.Required));
        Assert.True(scene.Has("WiseOldMan Membership Missing"));
    }

    [Fact]
    public async Task Wom_is_asked_a_few_times_only()
    {
        await using var scene = await RenameScene.CreateAsync();
        scene.Wom.Roles.Remove("Alkolistt");
        scene.Names.Failure = new WiseOldManRateLimitException(DateTimeOffset.UtcNow.AddMinutes(10), "limited");
        for (var i = 0; i < 5; i++) await scene.TickAsync();
        Assert.Single(scene.Names.Lookups); // Told to wait, so it waits.

        scene.Names.Failure = null;
        for (var i = 0; i < 12; i++)
        {
            await scene.DueAsync("WOM_NAME_CHANGE_LOOKUP");
            await scene.TickAsync();
        }
        // The refused request did not use up one of the seven attempts.
        Assert.Equal(8, scene.Names.Lookups.Count);
        Assert.Equal("DONE", Assert.Single(await scene.EventsAsync("WOM_NAME_CHANGE_LOOKUP")).Status);
    }

    [Fact]
    public async Task Emptied_wom_group_is_not_looked_up_name_by_name()
    {
        await using var scene = await RenameScene.CreateAsync();
        await using (var db = scene.Db())
        {
            for (var i = 0; i < 20; i++)
            {
                db.Add(new Player { Username = $"Member {i}", Status = PlayerStatus.ACTIVE });
                scene.Temple.Add($"Member {i}");
            }
            await db.SaveChangesAsync();
        }
        await scene.SyncAsync();
        await scene.ScanAsync();
        Assert.Empty(scene.Names.Lookups);
    }

    [Fact]
    public async Task List_role_is_tagged_once_and_warned_when_an_old_list_is_synced()
    {
        // Zaxxs, December 2026: outside the in-game clan, renamed, then two syncs with the old list.
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        scene.Wom.Roles["Ohara"] = "member";
        await using (var db = scene.Db())
        {
            db.Add(new Player { Username = "Ohara", Status = PlayerStatus.ACTIVE });
            await db.SaveChangesAsync();
        }
        scene.Temple.Add("Ohara");
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.Names.Record("Alkolistt", "Acrophy");
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        var list = scene.Card(ListTitle).State;
        Assert.Equal("<@77> <@78> <@79>", list.SentText);
        Assert.Contains("```\nAcrophy, Ohara\n```", list.Description);

        scene.RenameOnTemple("Alkolistt", "Acrophy");
        await scene.TickAsync();
        Assert.Equal("Acrophy", (await scene.PlayersAsync()).Single(x => x.Id == scene.PlayerId).Username);
        Assert.False(scene.Has(StaleTitle));

        scene.RenameOnWom("Acrophy", "Alkolistt"); // What a sync with the old list does.
        for (var i = 0; i < 3; i++)
        {
            await scene.TickAsync();
            foreach (var type in new[] { "WOM_ONLY_ACTION_REQUIRED", "WOM_MISSING_ACTION_REQUIRED" })
                await scene.EditAsync(type, x => x.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-30));
        }
        var warning = scene.Card(StaleTitle).State;
        Assert.Equal("<@77> <@78> <@79>", warning.SentText);
        Assert.Empty(ReadMessageButtons(warning.Message!));
        Assert.EndsWith("\n\n<@78> <@77> <@79>", warning.Description);
        Assert.Equal("", warning.Content);
        Assert.Contains("`Alkolistt` is back on Wise Old Man and `Acrophy` is gone", warning.Description);
        Assert.Contains("```\nAcrophy, Ohara\n```", warning.Description);
        Assert.False(scene.Has("WiseOldMan Membership Missing"));
        Assert.False(scene.Has("WiseOldMan Only Player Detected"));
        Assert.False(scene.Has(GuessTitle));

        scene.RenameOnWom("Alkolistt", "Acrophy");
        await scene.TickAsync();
        Assert.StartsWith("Fixed:", warning.ModifiedEmbed?.Footer?.Text);
        // The warning goes. The list still waits for its three people.
        await scene.CleanUpAsync();
        Assert.Equal([ListTitle], scene.LiveTitles());
        Assert.Equal(["OPEN", "DONE"], (await scene.EventsAsync("WOM_LIST_UPDATE_DISCORD_POSTED")).Select(x => x.Status));
        Assert.Equal(PlayerStatus.ACTIVE, (await scene.PlayersAsync()).Single(x => x.Id == scene.PlayerId).Status);
        Assert.Equal(0, scene.Wom.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stranger_taking_the_old_name_does_not_hide_the_rename(bool strangerJoinsTheClan)
    {
        await using var scene = await RenameScene.CreateAsync();
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.Names.Record("Alkolistt", "Acrophy", hoursAgo: 2);
        scene.Names.Record("Stranger", "Alkolistt", hoursAgo: 1, player: 2);
        await scene.TickAsync();
        await scene.TickAsync();
        Assert.Contains("`Alkolistt` is now `Acrophy`", scene.Card(KnownTitle).State.Description);
        Assert.False(scene.Has(GuessTitle));

        scene.RenameOnTemple("Alkolistt", "Acrophy");
        await scene.PressAsync(scene.Card(KnownTitle));
        Assert.Equal("Acrophy", (await scene.PlayersAsync()).Single(x => x.Id == scene.PlayerId).Username);
        if (!strangerJoinsTheClan) return;

        // The stranger joins under a name that used to be ours. They are a new player.
        scene.Temple.Add("Alkolistt");
        scene.Wom.Roles["Alkolistt"] = "Colonel";
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        var players = await scene.PlayersAsync();
        Assert.Equal(["Anchor", "Acrophy", "Alkolistt"], players.Select(x => x.Username));
        Assert.Equal((scene.PlayerId, PlayerStatus.ACTIVE), (players[1].Id, players[1].Status));
        // Nobody is asked anything: the finished card is still the only one ever posted.
        Assert.Equal(1, scene.Channel.Live.Count + scene.Channel.Deleted.Count);
        Assert.Empty(await scene.EventsAsync("MERGE_DISCORD_POSTED"));
        Assert.Single(await scene.EventsAsync(TempleNameChangeReviewEventTypes.Required));
    }

    [Fact]
    public async Task Stranger_can_take_the_first_name_after_two_quick_renames()
    {
        // The game holds an old name for its owner, but only until they change name again.
        await using var scene = await RenameScene.CreateAsync();
        scene.RenameOnWom("Alkolistt", "Third");
        scene.Names.Record("Alkolistt", "Middle", hoursAgo: 4);
        scene.Names.Record("Middle", "Third", hoursAgo: 3);
        scene.Names.Record("Stranger", "Alkolistt", hoursAgo: 2, player: 2);
        scene.Names.Record("Other", "Middle", hoursAgo: 2, player: 3);
        await scene.TickAsync();
        Assert.Contains("`Alkolistt` is now `Third`", scene.Card(KnownTitle).State.Description);

        scene.RenameOnTemple("Alkolistt", "Third");
        await scene.PressAsync(scene.Card(KnownTitle));
        Assert.Equal("Third", (await scene.PlayersAsync()).Single(x => x.Id == scene.PlayerId).Username);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stranger_joining_with_the_old_name_does_not_close_the_rename(bool pressed)
    {
        // They join before anyone updated Temple, so the old name is on both rosters again.
        await using var scene = await RenameScene.CreateAsync();
        scene.RenameOnWom("Alkolistt", "Third");
        scene.Names.Record("Alkolistt", "Middle", hoursAgo: 4);
        scene.Names.Record("Middle", "Third", hoursAgo: 3);
        await scene.TickAsync();
        var card = scene.Card(KnownTitle);

        scene.Names.Record("Stranger", "Alkolistt", hoursAgo: 1, player: 2);
        scene.Wom.Roles["Alkolistt"] = "Brassican";
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        Assert.Equal(card.Id, scene.Card(KnownTitle).Id);
        Assert.Equal(1, scene.Channel.Live.Count + scene.Channel.Deleted.Count);

        scene.RenameOnTemple("Alkolistt", "Third");
        if (pressed) await scene.PressAsync(card);
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        var ours = (await scene.PlayersAsync()).Single(x => x.Id == scene.PlayerId);
        Assert.Equal(("Third", PlayerStatus.ACTIVE, "Colonel"), (ours.Username, ours.Status, ours.CurrentRank));

        // Now the stranger is what they are: somebody who is only on Wise Old Man.
        var waiting = Assert.Single(await scene.EventsAsync("WOM_ONLY_ACTION_REQUIRED"), x => x.Status == "OPEN");
        Assert.Contains("Alkolistt", waiting.MetadataJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Player_who_changes_back_before_temple_is_updated_closes_the_rename()
    {
        await using var scene = await RenameScene.CreateAsync();
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.Names.Record("Alkolistt", "Acrophy", hoursAgo: 2);
        await scene.TickAsync();
        Assert.True(scene.Has(KnownTitle));

        scene.Names.Record("Acrophy", "Alkolistt", hoursAgo: 1);
        scene.RenameOnWom("Acrophy", "Alkolistt");
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        var ours = (await scene.PlayersAsync()).Single(x => x.Id == scene.PlayerId);
        Assert.Equal(("Alkolistt", PlayerStatus.ACTIVE), (ours.Username, ours.Status));
        Assert.DoesNotContain(await scene.EventsAsync(TempleNameChangeReviewEventTypes.Required), x => x.Status == "OPEN");
    }

    [Fact]
    public async Task Stranger_who_leaves_the_name_again_is_not_followed()
    {
        await using var scene = await RenameScene.CreateAsync();
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.Names.Record("Alkolistt", "Acrophy", hoursAgo: 4);
        scene.Names.Record("Stranger", "Alkolistt", hoursAgo: 3, player: 2);
        scene.Names.Record("Alkolistt", "Elsewhere", hoursAgo: 2, player: 2);
        await scene.TickAsync();
        Assert.Contains("`Alkolistt` is now `Acrophy`", scene.Card(KnownTitle).State.Description);
    }

    [Fact]
    public async Task Stranger_with_the_old_name_is_not_put_on_the_list()
    {
        await using var scene = await CreateListSceneAsync();
        scene.RenameOnTemple("Alkolistt", "Acrophy");
        await scene.TickAsync();
        scene.Names.Record("Stranger", "Alkolistt", player: 2);
        scene.RenameOnWom("Acrophy", "Alkolistt"); // An old list was synced.
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        var warning = scene.Card(StaleTitle).State.Description;
        Assert.Contains("```\nAcrophy\n```", warning);
        Assert.Contains("```\nAcrophy\n```", scene.Card(ListTitle).State.Description);
    }

    private static (ulong Id, FakeMessageState State) RenameCard(RenameScene scene, string previous, string next) =>
        Assert.Single(scene.Channel.Live.Where(x => x.Value.SentEmbed?.Title == KnownTitle &&
            x.Value.Description.Contains($"`{previous}` is now `{next}`")).Select(x => (x.Key, x.Value)));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Two_outside_players_renaming_together_stay_apart(bool pressed)
    {
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        var second = await scene.AddPlayerAsync("Zaxxs", "member");
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.RenameOnWom("Zaxxs", "Bzaxx");
        scene.Names.Record("Zaxxs", "Bzaxx", player: 2);
        scene.Names.Record("Alkolistt", "Acrophy");
        await scene.TickAsync();
        await scene.TickAsync();

        var (one, two) = (RenameCard(scene, "Alkolistt", "Acrophy"), RenameCard(scene, "Zaxxs", "Bzaxx"));
        var list = scene.Card(ListTitle);
        Assert.Contains("`Alkolistt` is now called `Acrophy`", list.State.Description);
        Assert.Contains("`Zaxxs` is now called `Bzaxx`", list.State.Description);
        Assert.Contains("```\nAcrophy, Bzaxx\n```", list.State.Description);
        Assert.Equal(3, scene.Channel.Live.Count);

        // Temple is only updated for the second one, and the first button is pressed.
        scene.RenameOnTemple("Zaxxs", "Bzaxx");
        await scene.PressAsync(one);
        Assert.Contains("Temple still shows `Alkolistt`", Assert.Single(scene.Replies).Text);
        if (pressed) await scene.PressAsync(two);
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        var players = await scene.PlayersAsync();
        Assert.Equal(("Alkolistt", PlayerStatus.MISSING_PENDING_REVIEW), (players.Single(x => x.Id == scene.PlayerId).Username, players.Single(x => x.Id == scene.PlayerId).Status));
        Assert.Equal(("Bzaxx", PlayerStatus.ACTIVE), (players.Single(x => x.Id == second).Username, players.Single(x => x.Id == second).Status));

        scene.RenameOnTemple("Alkolistt", "Acrophy");
        if (pressed) await scene.PressAsync(one);
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        players = await scene.PlayersAsync();
        Assert.Equal(["Anchor", "Acrophy", "Bzaxx"], players.Select(x => x.Username));
        Assert.All(players, x => Assert.Equal(PlayerStatus.ACTIVE, x.Status));
        Assert.Empty(await scene.EventsAsync("MERGE_DISCORD_POSTED"));

        foreach (var user in new ulong[] { 77, 78, 79 }) await scene.PressListAsync(list, user);
        await scene.TickAsync();
        await scene.CleanUpAsync();
        Assert.DoesNotContain(scene.Channel.Live.Values, x => x.SentEmbed!.Title == ListTitle);
        Assert.Single(await scene.EventsAsync("WOM_LIST_UPDATE_DISCORD_POSTED"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task List_that_already_had_the_second_rename_is_not_asked_for_again(int pressedFirst)
    {
        // Both new names are on Wise Old Man, but it records the second rename a bit later.
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        await scene.AddPlayerAsync("Zaxxs", "member");
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.RenameOnWom("Zaxxs", "Bzaxx");
        scene.Names.Record("Alkolistt", "Acrophy");
        await scene.TickAsync();
        var list = scene.Card(ListTitle);
        Assert.Contains("```\nAcrophy, Bzaxx\n```", list.State.Description);
        foreach (var user in new ulong[] { 77, 78, 79 }.Take(pressedFirst)) await scene.PressListAsync(list, user);

        scene.Names.Record("Zaxxs", "Bzaxx", player: 2);
        await scene.DueAsync("WOM_NAME_CHANGE_LOOKUP");
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        RenameCard(scene, "Zaxxs", "Bzaxx");
        Assert.Single(await scene.EventsAsync("WOM_LIST_UPDATE_DISCORD_POSTED"));
        if (pressedFirst == 3) return;
        Assert.Equal(list.Id, scene.Card(ListTitle).Id);
        Assert.Contains("`Zaxxs` is now called `Bzaxx`", list.State.ModifiedEmbed!.Description);
        Assert.StartsWith("Updated (1 of 3)", Status(list.State));
    }

    [Fact]
    public async Task Old_list_with_two_old_names_gives_one_warning()
    {
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        await scene.AddPlayerAsync("Zaxxs", "member");
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.RenameOnWom("Zaxxs", "Bzaxx");
        scene.Names.Record("Alkolistt", "Acrophy");
        scene.Names.Record("Zaxxs", "Bzaxx", player: 2);
        await scene.TickAsync();
        scene.RenameOnTemple("Alkolistt", "Acrophy");
        scene.RenameOnTemple("Zaxxs", "Bzaxx");
        for (var i = 0; i < 2; i++) await scene.TickAsync();

        scene.RenameOnWom("Acrophy", "Alkolistt");
        scene.RenameOnWom("Bzaxx", "Zaxxs");
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        var warning = scene.Card(StaleTitle);
        Assert.Contains("`Alkolistt` is back on Wise Old Man and `Acrophy` is gone", warning.State.Description);
        Assert.Contains("`Zaxxs` is back on Wise Old Man and `Bzaxx` is gone", warning.State.Description);
        Assert.Contains("```\nAcrophy, Bzaxx\n```", warning.State.Description);

        // It stays until both are right.
        scene.RenameOnWom("Alkolistt", "Acrophy");
        await scene.TickAsync();
        Assert.True(scene.Card(StaleTitle).Id == warning.Id);
        scene.RenameOnWom("Zaxxs", "Bzaxx");
        await scene.TickAsync();
        Assert.StartsWith("Fixed", warning.State.ModifiedEmbed!.Footer!.Value.Text);
        Assert.Equal(["Anchor", "Acrophy", "Bzaxx"], (await scene.PlayersAsync()).Select(x => x.Username));
    }

    [Theory]
    [InlineData("member", false)]
    [InlineData("member", true)]
    [InlineData("Colonel", false)]
    [InlineData("Colonel", true)]
    public async Task Two_renames_are_never_guessed_crosswise(string role, bool womKnowsOne)
    {
        await using var scene = await RenameScene.CreateAsync(womRole: role);
        await scene.AddPlayerAsync("Zaxxs", role);
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.RenameOnWom("Zaxxs", "Bzaxx");
        if (womKnowsOne) scene.Names.Record("Alkolistt", "Acrophy");
        for (var i = 0; i < 4; i++)
        {
            await scene.TickAsync();
            await scene.DueAsync("WOM_NAME_CHANGE_LOOKUP");
        }
        foreach (var text in scene.Channel.Live.Values.Select(x => x.Description))
        {
            Assert.DoesNotContain("`Alkolistt` is now `Bzaxx`", text);
            Assert.DoesNotContain("`Zaxxs` is now `Acrophy`", text);
        }
        Assert.Equal(womKnowsOne, scene.Has(KnownTitle));
        if (!womKnowsOne) Assert.False(scene.Has(GuessTitle));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Player_whose_name_a_clanmate_takes_is_never_merged_away(bool templeInOrder)
    {
        // The first one changed name twice, which frees the first name, and the second one takes it.
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        var second = await scene.AddPlayerAsync("Zaxxs", "member");
        scene.RenameOnWom("Alkolistt", "Third");
        scene.RenameOnWom("Zaxxs", "Alkolistt");
        scene.Names.Record("Alkolistt", "Middle", hoursAgo: 4);
        scene.Names.Record("Middle", "Third", hoursAgo: 3);
        scene.Names.Record("Zaxxs", "Alkolistt", hoursAgo: 2, player: 2);
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        var card = RenameCard(scene, "Zaxxs", "Alkolistt");
        const string First = "Update that player's name on Temple first";
        Assert.Contains(card.State.ModifiedEmbed!.Fields, x => x.Name == "Last check" && x.Value.Contains(First));

        if (!templeInOrder)
        {
            scene.Temple.Remove("Zaxxs"); // Temple already has the new name, so they just remove the old one.
            await scene.PressAsync(card);
            Assert.Contains(First, Assert.Single(scene.Replies).Text);
            for (var i = 0; i < 3; i++) await scene.TickAsync();
            Assert.Equal(["Anchor", "Alkolistt", "Zaxxs"], (await scene.PlayersAsync()).Select(x => x.Username));
        }
        scene.RenameOnTemple("Alkolistt", "Third");
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        Assert.Equal("Third", (await scene.PlayersAsync()).Single(x => x.Id == scene.PlayerId).Username);
        // The name is free now, so no card says to wait any longer.
        Assert.DoesNotContain(scene.Channel.Live.Values, x => (x.ModifiedEmbed ?? x.SentEmbed) is { Footer: null } embed &&
            embed.Fields.Any(field => field.Value.Contains(First)));
        scene.RenameOnTemple("Zaxxs", "Alkolistt");
        for (var i = 0; i < 4; i++) await scene.TickAsync();

        var players = await scene.PlayersAsync();
        Assert.Equal([(scene.PlayerId, "Third"), (second, "Alkolistt")], players.Skip(1).Select(x => (x.Id, x.Username)));
        Assert.All(players, x => Assert.Equal(PlayerStatus.ACTIVE, x.Status));
        Assert.DoesNotContain(await scene.EventsAsync(TempleNameChangeReviewEventTypes.Required), x => x.Status == "OPEN");
        Assert.Contains("```\nAlkolistt, Third\n```", scene.Card(ListTitle).State.Description);
        Assert.False(scene.Has(StaleTitle));
    }

    private const string MissingTitle = "WiseOldMan Membership Missing";
    private static string? FieldOf(FakeMessageState card, string name) =>
        (card.ModifiedEmbed ?? card.SentEmbed)!.Fields.Where(x => x.Name == name).Select(x => x.Value).SingleOrDefault();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Player_who_renames_and_leaves_gets_the_missing_card(bool leftBeforeTheCard)
    {
        await using var scene = await RenameScene.CreateAsync();
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.Names.Record("Alkolistt", "Acrophy");
        if (!leftBeforeTheCard)
        {
            await scene.TickAsync();
            var card = scene.Card(KnownTitle);
            scene.Wom.Roles.Remove("Acrophy");
            for (var i = 0; i < 2; i++) await scene.TickAsync();
            // They may have changed name once more, so ask WOM again before saying anything.
            Assert.Equal(card.Id, scene.Card(KnownTitle).Id);
            Assert.False(scene.Has(MissingTitle));
            await scene.AgeLookupsAsync(11);
            for (var i = 0; i < 2; i++) await scene.TickAsync();
            Assert.Equal("No longer needed: Acrophy has left the clan.", card.State.ModifiedEmbed!.Footer!.Value.Text);
            Assert.Empty(ReadMessageButtons(card.State.Message!));
        }
        scene.Wom.Roles.Remove("Acrophy");
        for (var i = 0; i < 2; i++) await scene.TickAsync();

        // The old name is all the tracker knows, so say who it is. Adding that name back would be wrong.
        var missing = scene.Card(MissingTitle);
        Assert.Contains("`acrophy`", FieldOf(missing.State, "Changed name"));
        Assert.Equal(["Review rename", "Remove from Temple (keep history)"], ReadMessageButtons(missing.State.Message!).Select(x => x.Label));

        // It settles: WOM is asked three more times at most.
        for (var i = 0; i < 8; i++)
        {
            await scene.AgeLookupsAsync(60 * 25);
            await scene.TickAsync();
        }
        // Each time also asks whether the new name was changed again.
        Assert.Equal(4, scene.Names.Lookups.Count(x => x == "Alkolistt"));
        await scene.CleanUpAsync();
        Assert.Equal([MissingTitle], scene.LiveTitles());

        // They come back under the new name.
        scene.Wom.Roles["Acrophy"] = "Colonel";
        for (var i = 0; i < 2; i++) await scene.TickAsync();
        Assert.Contains("`Alkolistt` is now `Acrophy`", scene.Card(KnownTitle).State.Description);
        scene.RenameOnTemple("Alkolistt", "Acrophy");
        await scene.PressAsync(scene.Card(KnownTitle));
        Assert.Equal(("Acrophy", PlayerStatus.ACTIVE), (await scene.PlayersAsync()).Where(x => x.Id == scene.PlayerId).Select(x => (x.Username, x.Status)).Single());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task List_leaves_out_someone_who_left_while_it_was_taken(bool templeUpdatedFirst)
    {
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        await scene.AddPlayerAsync("Zaxxs", "member");
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.Names.Record("Alkolistt", "Acrophy");
        await scene.TickAsync();
        var first = scene.Card(ListTitle);
        await scene.PressListAsync(first, 77);
        if (templeUpdatedFirst)
        {
            scene.RenameOnTemple("Alkolistt", "Acrophy");
            for (var i = 0; i < 2; i++) await scene.TickAsync();
        }

        scene.Wom.Roles.Remove("Acrophy");
        await scene.TickAsync();
        await scene.AgeLookupsAsync(11);
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        Assert.Equal("Replaced by a newer list.", first.State.ModifiedEmbed!.Footer!.Value.Text);
        var second = scene.Card(ListTitle);
        Assert.Contains("`Acrophy` (was `Alkolistt`) has left and is no longer on the list.", second.State.Description);
        Assert.DoesNotContain("is now called", second.State.Description);
        Assert.Contains("```\nZaxxs\n```", second.State.Description);
        Assert.StartsWith("Updated (0 of 3)", Status(second.State));
        Assert.False(scene.Has(StaleTitle));

        // Coming back makes that list wrong again.
        scene.Wom.Roles["Acrophy"] = "member";
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        Assert.Contains("```\nAcrophy, Zaxxs\n```", scene.Card(ListTitle).State.Description);
        Assert.Equal(3, (await scene.EventsAsync("WOM_LIST_UPDATE_DISCORD_POSTED")).Count);
    }

    [Fact]
    public async Task Third_name_while_the_card_waits_is_not_taken_for_leaving()
    {
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.Names.Record("Alkolistt", "Acrophy", hoursAgo: 1);
        await scene.TickAsync();
        var first = scene.Card(KnownTitle);

        scene.RenameOnWom("Acrophy", "Third");
        scene.Names.Record("Acrophy", "Third");
        for (var i = 0; i < 2; i++) await scene.TickAsync();
        await scene.AgeLookupsAsync(11);
        for (var i = 0; i < 2; i++) await scene.TickAsync();
        Assert.StartsWith("No longer needed: something changed", first.State.ModifiedEmbed!.Footer!.Value.Text);
        Assert.Contains("`Alkolistt` is now `Third`", scene.Card(KnownTitle).State.Description);
        Assert.Contains("```\nThird\n```", scene.Card(ListTitle).State.Description);
        Assert.DoesNotContain("has left", scene.Card(ListTitle).State.Description);
        Assert.False(scene.Has(MissingTitle));
    }

    [Fact]
    public async Task Unavailable_wom_never_means_that_someone_left()
    {
        await using var scene = await RenameScene.CreateAsync();
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.Names.Record("Alkolistt", "Acrophy");
        await scene.TickAsync();
        scene.Wom.Roles.Remove("Acrophy");
        await scene.AgeLookupsAsync(11);
        scene.Names.Failure = new HttpRequestException("down");
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        Assert.True(scene.Has(KnownTitle));
        Assert.Null(scene.Card(KnownTitle).State.ModifiedEmbed?.Footer);
    }

    private static int ListCards(RenameScene scene) => scene.Channel.Live.Values.Count(x => x.SentEmbed?.Title == ListTitle);

    [Fact]
    public async Task Outside_player_who_leaves_gives_a_new_list_once_they_are_removed()
    {
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        var zaxxs = await scene.AddPlayerAsync("Zaxxs", "member");
        await scene.AddPlayerAsync("Bifur", "member");
        await scene.TickAsync();
        Assert.Equal(0, ListCards(scene));

        // Gone from WOM can also mean that somebody synced a list without them.
        scene.Wom.Roles.Remove("Zaxxs");
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        Assert.True(scene.Has(MissingTitle));
        Assert.Equal(0, ListCards(scene));

        await scene.RemoveAsync("Zaxxs");
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        var first = scene.Card(ListTitle);
        Assert.StartsWith("`Zaxxs` has left and is no longer on the list.", first.State.Description);
        Assert.Contains("```\nAlkolistt, Bifur\n```", first.State.Description);
        Assert.Equal("<@77> <@78> <@79>", first.State.SentText);
        Assert.Equal(zaxxs, Assert.Single(await scene.EventsAsync("WOM_LIST_UPDATE_DISCORD_POSTED")).PlayerId);

        // Another one leaves before everybody has taken it: one list for both.
        await scene.PressListAsync(first, 77);
        scene.Wom.Roles.Remove("Bifur");
        await scene.RemoveAsync("Bifur");
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        Assert.Equal("Replaced by a newer list.", first.State.ModifiedEmbed!.Footer!.Value.Text);
        var second = scene.Card(ListTitle);
        Assert.StartsWith("`Zaxxs` has left and is no longer on the list.\n`Bifur` has left and is no longer on the list.", second.State.Description);
        Assert.Contains("```\nAlkolistt\n```", second.State.Description);

        foreach (var user in new ulong[] { 77, 78, 79 }) await scene.PressListAsync(second, user);
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        await scene.CleanUpAsync();
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        Assert.Equal(0, ListCards(scene));
        Assert.Equal(2, (await scene.EventsAsync("WOM_LIST_UPDATE_DISCORD_POSTED")).Count);
        Assert.Single(await scene.EventsAsync("WOM_LIST_NAMES"));
    }

    [Theory]
    [InlineData("comes back")] // Somebody synced a list without them, and it was put right.
    [InlineData("in the clan")] // The list never kept them.
    [InlineData("joined the clan")] // They got a rank before they left, so the list no longer kept them.
    [InlineData("left long ago")] // Before the tracker started to remember the list.
    [InlineData("empty group")] // One bad sync removes everybody.
    public async Task No_list_is_posted_when_the_list_is_not_why(string why)
    {
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        await scene.AddPlayerAsync("Zaxxs", why == "in the clan" ? "Colonel" : "member");
        if (why == "left long ago")
        {
            scene.Wom.Roles.Remove("Zaxxs");
            await scene.RemoveAsync("Zaxxs");
        }
        await scene.TickAsync();
        if (why == "joined the clan")
        {
            scene.Wom.Roles["Zaxxs"] = "Colonel";
            await scene.TickAsync();
        }
        var roles = scene.Wom.Roles.ToList();
        if (why == "empty group") scene.Wom.Roles.Clear();
        scene.Wom.Roles.Remove("Zaxxs");
        for (var i = 0; i < 2; i++) await scene.TickAsync();
        if (why is "in the clan" or "joined the clan") await scene.RemoveAsync("Zaxxs");
        if (why is "comes back" or "empty group") foreach (var (name, role) in roles) scene.Wom.Roles[name] = role;
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        Assert.Equal(0, ListCards(scene));
        Assert.Empty(await scene.EventsAsync("WOM_LIST_UPDATE_DISCORD_POSTED"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Renamed_player_who_leaves_after_everyone_has_the_list_gives_a_new_one(bool templeUpdated)
    {
        await using var scene = await CreateListSceneAsync();
        await scene.AddPlayerAsync("Zaxxs", "member");
        await scene.SyncAsync();
        await scene.IgnoreMismatchAsync("Zaxxs");
        await scene.TickAsync();
        foreach (var user in new ulong[] { 77, 78, 79 }) await scene.PressListAsync(scene.Card(ListTitle), user);
        if (templeUpdated) scene.RenameOnTemple("Alkolistt", "Acrophy");
        for (var i = 0; i < 2; i++) await scene.TickAsync();
        await scene.CleanUpAsync();
        Assert.Equal(0, ListCards(scene));

        scene.Wom.Roles.Remove("Acrophy");
        await scene.TickAsync();
        await scene.AgeLookupsAsync(11);
        for (var i = 0; i < 2; i++) await scene.TickAsync();
        if (templeUpdated)
        {
            Assert.Equal(0, ListCards(scene));
            await scene.RemoveAsync("Acrophy");
            for (var i = 0; i < 2; i++) await scene.TickAsync();
        }
        Assert.StartsWith("`Acrophy` (was `Alkolistt`) has left and is no longer on the list.", scene.Card(ListTitle).State.Description);
        Assert.Contains("```\nZaxxs\n```", scene.Card(ListTitle).State.Description);
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        Assert.Equal(1, ListCards(scene));
    }

    private static async Task TickTimesAsync(RenameScene scene, int times)
    {
        for (var i = 0; i < times; i++) await scene.TickAsync();
    }

    [Fact]
    public async Task New_outside_player_gives_a_list_only_when_their_member_role_is_ignored()
    {
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        await scene.TickAsync();

        // /add: Member on WOM first, then Temple, a promotion card and a rank.
        scene.Wom.Roles["Zaxxs"] = "member";
        await TickTimesAsync(scene, 2);
        scene.Wom.Roles.Remove("Zaxxs");
        var zaxxs = await scene.AddPlayerAsync("Zaxxs", "member");
        await TickTimesAsync(scene, 2);
        await scene.ProposePromotionAsync("Zaxxs");
        await TickTimesAsync(scene, 2);
        await scene.ApprovePromotionAsync("Zaxxs");
        await TickTimesAsync(scene, 2);
        Assert.Equal(0, ListCards(scene));

        // The next in-game sync does not know them, but the list of whoever synced does.
        scene.Wom.Roles["Zaxxs"] = "member";
        await TickTimesAsync(scene, 2);
        Assert.Equal(0, ListCards(scene));
        await scene.IgnoreMismatchAsync("Zaxxs");
        await TickTimesAsync(scene, 3);
        var card = scene.Card(ListTitle);
        Assert.StartsWith("`Zaxxs` is new on the list.\n\n1.", card.State.Description);
        Assert.Contains("```\nAlkolistt, Zaxxs\n```", card.State.Description);
        Assert.Equal("<@77> <@78> <@79>", card.State.SentText);
        Assert.Equal(zaxxs, Assert.Single(await scene.EventsAsync("WOM_LIST_UPDATE_DISCORD_POSTED")).PlayerId);

        foreach (var user in new ulong[] { 77, 78, 79 }) await scene.PressListAsync(card, user);
        await TickTimesAsync(scene, 2);
        await scene.CleanUpAsync();
        await TickTimesAsync(scene, 3);
        Assert.Equal(0, ListCards(scene));
        Assert.Single(await scene.EventsAsync("WOM_LIST_UPDATE_DISCORD_POSTED"));

        // From now on they count as known, so their leaving is announced too.
        scene.Wom.Roles.Remove("Zaxxs");
        await TickTimesAsync(scene, 2);
        await scene.RemoveAsync("Zaxxs");
        await TickTimesAsync(scene, 2);
        Assert.StartsWith("`Zaxxs` has left and is no longer on the list.", scene.Card(ListTitle).State.Description);
    }

    [Theory]
    [InlineData("promotion")]
    [InlineData("in-game sync")]
    [InlineData("ignored too early")] // Somebody pressed Ignore before the promotion was approved.
    [InlineData("added, then removed")]
    public async Task New_clan_member_is_never_put_on_the_list(string how)
    {
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        await scene.TickAsync();
        await scene.AddPlayerAsync("Newbie", "member");
        await TickTimesAsync(scene, 2);
        if (how is "promotion" or "ignored too early") await scene.ProposePromotionAsync("Newbie");
        if (how == "ignored too early") await scene.IgnoreMismatchAsync("Newbie");
        await TickTimesAsync(scene, 2);
        Assert.Equal(0, ListCards(scene));

        // A card for somebody else in the meantime must not list them either.
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.Names.Record("Alkolistt", "Acrophy", "approved", 1);
        await TickTimesAsync(scene, 3);
        Assert.Contains("```\nAcrophy\n```", scene.Card(ListTitle).State.Description);

        if (how == "in-game sync") scene.Wom.Roles["Newbie"] = "Colonel";
        else if (how == "added, then removed")
        {
            scene.Wom.Roles.Remove("Newbie");
            await scene.RemoveAsync("Newbie");
        }
        else await scene.ApprovePromotionAsync("Newbie");
        await TickTimesAsync(scene, 3);
        Assert.Single(await scene.EventsAsync("WOM_LIST_UPDATE_DISCORD_POSTED"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // The very first scan happens while a bad sync has removed half of them.
    public async Task Outside_players_from_before_the_bot_kept_a_list_are_not_new(bool someAreGone)
    {
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        var known = Enumerable.Range(1, 15).Select(x => $"Outside {x}").ToList();
        foreach (var name in known) await scene.AddPlayerAsync(name, "member");
        await scene.SyncAsync();
        foreach (var name in known.Append("Alkolistt")) await scene.IgnoreMismatchAsync(name);
        await scene.ProposePromotionAsync("Outside 1");
        if (someAreGone) foreach (var name in known.Take(7)) scene.Wom.Roles.Remove(name);

        await TickTimesAsync(scene, 3);
        foreach (var name in known) scene.Wom.Roles[name] = "member";
        await TickTimesAsync(scene, 3);
        Assert.Empty(await scene.EventsAsync("WOM_LIST_UPDATE_DISCORD_POSTED"));
        var row = Assert.Single(await scene.EventsAsync("WOM_LIST_NAMES"));
        Assert.All(known.Append("Alkolistt"), name => Assert.Contains($"\"{name}\"", row.MetadataJson));
    }

    [Fact]
    public async Task Promoted_outside_player_stays_on_the_list_and_is_not_new_again()
    {
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        await scene.AddPlayerAsync("Zaxxs", "member");
        await scene.SyncAsync();
        await scene.IgnoreMismatchAsync("Zaxxs");
        await scene.TickAsync();
        await scene.ProposePromotionAsync("Zaxxs");
        await scene.ApprovePromotionAsync("Zaxxs");
        await TickTimesAsync(scene, 2);

        Assert.Equal("member", scene.Wom.Roles["Zaxxs"]);
        Assert.True(await scene.IsOutsideAsync("Zaxxs"));
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.Names.Record("Alkolistt", "Acrophy", "approved", 1);
        await TickTimesAsync(scene, 3);
        Assert.Contains("```\nAcrophy, Zaxxs\n```", scene.Card(ListTitle).State.Description);

        // Nobody has to press Ignore again after the next sync.
        await TickTimesAsync(scene, 3);
        Assert.Equal(0, await scene.OpenMismatchesAsync("Zaxxs"));
        Assert.Single(await scene.EventsAsync("WOM_LIST_UPDATE_DISCORD_POSTED"));
    }

    [Theory]
    [InlineData("before the tracker knows them")]
    [InlineData("before the promotion")]
    [InlineData("after the promotion")] // WOM shows their real rank until the next in-game sync.
    [InlineData("after Reinstate")] // Somebody synced without them first.
    public async Task Outside_command_works_whenever_it_is_used(string when)
    {
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        await scene.TickAsync();
        if (when == "before the tracker knows them")
        {
            Assert.Contains("isn't in the tracker yet", await scene.OutsideAsync("zaxxs"));
            await TickTimesAsync(scene, 2);
            Assert.Equal(0, ListCards(scene));
        }
        await scene.AddPlayerAsync("Zaxxs", "member");
        await scene.TickAsync();
        await scene.ProposePromotionAsync("Zaxxs");
        if (when is "after the promotion" or "after Reinstate")
        {
            await scene.ApprovePromotionAsync("Zaxxs");
            Assert.NotEqual("member", scene.Wom.Roles["Zaxxs"]);
        }
        if (when == "after Reinstate")
        {
            scene.Wom.Roles.Remove("Zaxxs");
            await TickTimesAsync(scene, 2);
            scene.Wom.Roles["Zaxxs"] = "member";
            await scene.TickAsync();
        }
        if (when != "before the tracker knows them") Assert.Contains("`Zaxxs` will be marked", await scene.OutsideAsync("zaxxs"));
        await TickTimesAsync(scene, 3);
        Assert.StartsWith("`Zaxxs` is new on the list.", scene.Card(ListTitle).State.Description);
        Assert.Contains("```\nAlkolistt, Zaxxs\n```", scene.Card(ListTitle).State.Description);
        Assert.Contains("already marked", await scene.OutsideAsync("Zaxxs"));

        // The next in-game sync, with the new list.
        scene.Wom.Roles["Zaxxs"] = "member";
        await scene.TickAsync();
        if (when.StartsWith("before")) Assert.Contains("left unchanged", (await scene.ApprovePromotionAsync("Zaxxs")).Details);
        await TickTimesAsync(scene, 3);
        Assert.Equal("member", scene.Wom.Roles["Zaxxs"]);
        Assert.True(await scene.IsOutsideAsync("Zaxxs"));
        Assert.Equal(0, await scene.OpenMismatchesAsync("Zaxxs"));
        Assert.Single(await scene.EventsAsync("WOM_LIST_UPDATE_DISCORD_POSTED"));
        Assert.Single(await scene.EventsAsync("OUTSIDE_PLAYER_REQUESTED"), x => x.Status == "DONE");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // The in-game rank is the one the tracker has.
    public async Task Outside_player_who_joins_the_clan_climbs_ranks_like_everybody_else(bool sameRank)
    {
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        await scene.AddPlayerAsync("Vietcongs", "member");
        await scene.OutsideAsync("Vietcongs");
        await TickTimesAsync(scene, 2);
        Assert.True(await scene.IsOutsideAsync("Vietcongs"));

        scene.Wom.Roles["Vietcongs"] = sameRank ? "colonel" : "captain";
        await TickTimesAsync(scene, 2);
        Assert.False(await scene.IsOutsideAsync("Vietcongs"));
        // A different rank shows up on a mismatch card instead of being hidden by the old mark.
        Assert.Equal(sameRank ? 0 : 1, await scene.OpenMismatchesAsync("Vietcongs"));

        scene.Wom.Roles["Vietcongs"] = "brassican";
        await scene.ProposePromotionAsync("Vietcongs");
        await scene.ApprovePromotionAsync("Vietcongs");
        Assert.Equal(1, scene.Wom.Writes);
        Assert.Equal((await scene.PlayersAsync()).Single(x => x.Username == "Vietcongs").CurrentRank.ToLowerInvariant(), scene.Wom.Roles["Vietcongs"]);
    }

    [Fact]
    public async Task Removed_outside_player_who_is_added_again_is_not_outside_any_more()
    {
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        await scene.AddPlayerAsync("Zaxxs", "member");
        await scene.OutsideAsync("Zaxxs");
        await TickTimesAsync(scene, 2);
        scene.Wom.Roles.Remove("Zaxxs");
        await scene.TickAsync();
        await scene.RemoveAsync("Zaxxs");
        await TickTimesAsync(scene, 2);
        Assert.StartsWith("`Zaxxs` has left", scene.Card(ListTitle).State.Description);
        scene.Temple.Add("Zaxxs");
        scene.Wom.Roles["Zaxxs"] = "member";
        await TickTimesAsync(scene, 3);
        Assert.False(await scene.IsOutsideAsync("Zaxxs"));
        Assert.Contains("```\nAlkolistt\n```", scene.Card(ListTitle).State.Description);
    }

    [Fact]
    public async Task Outside_request_for_somebody_who_never_shows_up_expires()
    {
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        await scene.OutsideAsync("Typo", "Alkolistt");
        await scene.EditAsync("OUTSIDE_PLAYER_REQUESTED", row => row.CreatedAt = DateTimeOffset.UtcNow.AddHours(-25));
        await TickTimesAsync(scene, 2);
        Assert.Equal(["EXPIRED", "DONE"], (await scene.EventsAsync("OUTSIDE_PLAYER_REQUESTED")).Select(x => x.Status));
        Assert.True((bool)typeof(DiscordPromotionBotWorker).GetMethod("IsAdminLockedSlashCommand", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, ["outside"])!);
        // Already on the list, so there is nothing to tell anybody.
        Assert.Equal(0, ListCards(scene));
    }

    [Fact]
    public async Task New_outside_player_joins_the_card_that_is_waiting()
    {
        await using var scene = await CreateListSceneAsync();
        var first = scene.Card(ListTitle);
        await scene.PressListAsync(first, 77);
        await scene.AddPlayerAsync("Zaxxs", "member");
        await TickTimesAsync(scene, 2);
        await scene.IgnoreMismatchAsync("Zaxxs");
        await TickTimesAsync(scene, 3);
        Assert.Equal("Replaced by a newer list.", first.State.ModifiedEmbed!.Footer!.Value.Text);
        var second = scene.Card(ListTitle);
        Assert.StartsWith("`Alkolistt` is now called `Acrophy`.\n`Zaxxs` is new on the list.", second.State.Description);
        Assert.Contains("```\nAcrophy, Zaxxs\n```", second.State.Description);

        scene.Wom.Roles.Remove("Zaxxs");
        await scene.RemoveAsync("Zaxxs");
        await TickTimesAsync(scene, 3);
        Assert.StartsWith("`Alkolistt` is now called `Acrophy`.\n`Zaxxs` has left and is no longer on the list.", scene.Card(ListTitle).State.Description);
    }

    [Fact]
    public async Task Outside_player_who_joins_the_clan_and_leaves_it_again_is_new_again()
    {
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        await scene.AddPlayerAsync("Vietcongs", "member");
        await scene.SyncAsync();
        await scene.IgnoreMismatchAsync("Vietcongs");
        await scene.TickAsync();
        scene.Wom.Roles["Vietcongs"] = "Colonel";
        await TickTimesAsync(scene, 2);
        scene.Wom.Roles["Vietcongs"] = "member";
        await TickTimesAsync(scene, 2);
        Assert.Equal(0, ListCards(scene));
        await scene.IgnoreMismatchAsync("Vietcongs");
        await TickTimesAsync(scene, 2);
        Assert.StartsWith("`Vietcongs` is new on the list.", scene.Card(ListTitle).State.Description);
    }

    private static async Task<RenameScene> CreateListSceneAsync(ulong role = 555)
    {
        var scene = await RenameScene.CreateAsync(role: role, womRole: "member");
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.Names.Record("Alkolistt", "Acrophy", hoursAgo: 1);
        await scene.TickAsync();
        return scene;
    }

    private static string Status(FakeMessageState state) =>
        Assert.Single((state.ModifiedEmbed ?? state.SentEmbed)!.Fields, x => x.Name.StartsWith("Updated (")) is var field
            ? $"{field.Name}\n{field.Value}" : "";

    [Fact]
    public async Task List_card_shows_everyone_and_goes_away_when_all_have_updated()
    {
        await using var scene = await CreateListSceneAsync();
        var card = scene.Card(ListTitle);
        // Notified when it was sent, then only the card itself shows the names.
        Assert.Equal(("<@77> <@78> <@79>", ""), (card.State.SentText, card.State.Content));
        Assert.Equal("Updated (0 of 3)\n❌ <@78>: not yet\n❌ <@77>: not yet\n❌ <@79>: not yet", Status(card.State));

        await scene.PressListAsync(card, 12);
        Assert.Contains("Only the people named on this card", Assert.Single(scene.Replies).Text);
        await scene.PressListAsync(card, 78);
        Assert.Equal("Updated (1 of 3)\n✅ <@78>: updated\n❌ <@77>: not yet\n❌ <@79>: not yet", Status(card.State));
        await scene.PressListAsync(card, 78);
        Assert.Contains("already marked", scene.Replies[^1].Text);
        await scene.PressListAsync(card, 77);

        // Finishing the rename itself does not finish the list.
        scene.RenameOnTemple("Alkolistt", "Acrophy");
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        await scene.CleanUpAsync();
        Assert.Equal([ListTitle], scene.LiveTitles());
        Assert.Equal(card.Id, scene.Card(ListTitle).Id);

        await scene.PressListAsync(card, 79);
        Assert.StartsWith("Updated (3 of 3)", Status(card.State));
        Assert.Equal("Done: everyone has the new list.", card.State.ModifiedEmbed!.Footer!.Value.Text);
        Assert.Empty(ReadMessageButtons(card.State.Message!));
        Assert.Equal([ListTitle], scene.LiveTitles()); // Readable for a few minutes.
        await scene.CleanUpAsync();
        Assert.Empty(scene.LiveTitles());
        await scene.TickAsync();
        Assert.Empty(scene.LiveTitles());
        Assert.Equal(2, scene.Replies.Count);
        Assert.All(scene.Replies, x => Assert.True(x.Private));
    }

    [Fact]
    public async Task List_card_follows_who_has_the_role()
    {
        await using var scene = await CreateListSceneAsync();
        var card = scene.Card(ListTitle);
        await scene.PressListAsync(card, 77);
        await scene.PressListAsync(card, 78);

        // Discord is still loading its members, so a missing name proves nothing.
        scene.PeopleLoaded = false;
        scene.People.Remove(79);
        await scene.ScanAsync();
        Assert.StartsWith("Updated (2 of 3)", Status(card.State));
        Assert.Null(card.State.ModifiedEmbed!.Footer);

        scene.PeopleLoaded = true;
        scene.People[80] = "New admin";
        await scene.ScanAsync();
        Assert.Contains("❌ <@80>: not yet", Status(card.State));
        Assert.DoesNotContain("<@79>", Status(card.State));

        scene.People.Remove(80);
        await scene.ScanAsync();
        await scene.CleanUpAsync();
        Assert.DoesNotContain(ListTitle, scene.LiveTitles());
    }

    [Fact]
    public async Task List_card_waits_for_the_member_list_before_it_is_posted()
    {
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        scene.PeopleLoaded = false;
        scene.People.Clear();
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.Names.Record("Alkolistt", "Acrophy");
        await scene.TickAsync();
        Assert.False(scene.Has(ListTitle));
        scene.PeopleLoaded = true;
        scene.People[77] = "Tester";
        await scene.TickAsync();
        Assert.Equal("<@77>", scene.Card(ListTitle).State.SentText);
    }

    [Fact]
    public async Task List_card_is_not_posted_twice_when_the_edit_after_it_fails()
    {
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.Names.Record("Alkolistt", "Acrophy");
        scene.Channel.FailNextEdit = true;
        await scene.TickAsync();
        var card = scene.Card(ListTitle);
        Assert.Equal("<@77> <@78> <@79>", card.State.Content);
        await scene.ScanAsync();
        Assert.Equal(card.Id, scene.Card(ListTitle).Id);
        Assert.Equal("", card.State.Content);
        Assert.Single(ReadMessageButtons(card.State.Message!));
    }

    [Fact]
    public async Task Newer_list_replaces_the_one_still_waiting()
    {
        await using var scene = await CreateListSceneAsync();
        var first = scene.Card(ListTitle);
        await scene.PressListAsync(first, 77);
        scene.RenameOnTemple("Alkolistt", "Acrophy");
        await scene.TickAsync();
        scene.RenameOnWom("Acrophy", "Third name");
        scene.Names.Record("Acrophy", "Third name");
        await scene.TickAsync();

        Assert.Equal("Replaced by a newer list.", first.State.ModifiedEmbed!.Footer!.Value.Text);
        Assert.Empty(ReadMessageButtons(first.State.Message!));
        var second = scene.Card(ListTitle);
        Assert.NotEqual(first.Id, second.Id);
        Assert.StartsWith("Updated (0 of 3)", Status(second.State));
        Assert.Contains("```\nThird name\n```", second.State.Description);
        Assert.Contains("`Alkolistt` is now called `Acrophy`", second.State.Description);
        await scene.CleanUpAsync();
        Assert.Equal(second.Id, Assert.Single(scene.Channel.Live, x => x.Value.SentEmbed!.Title == ListTitle).Key);
    }

    [Fact]
    public async Task Deleted_list_card_comes_back_with_what_was_done()
    {
        await using var scene = await CreateListSceneAsync();
        var card = scene.Card(ListTitle);
        await scene.PressListAsync(card, 77);
        scene.Channel.Live.Remove(card.Id);
        scene.Channel.Deleted.Add(card.Id);
        await scene.ScanAsync();
        var again = scene.Card(ListTitle).State;
        Assert.Contains("✅ <@77>: updated", Status(again));
        Assert.Equal("<@78> <@79>", again.SentText);
    }

    [Fact]
    public async Task Old_list_synced_before_temple_is_updated_is_noticed_too()
    {
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.Names.Record("Alkolistt", "Acrophy");
        await scene.TickAsync();
        scene.RenameOnWom("Acrophy", "Alkolistt");
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        Assert.Contains("```\nAcrophy\n```", scene.Card(StaleTitle).State.Description);

        scene.RenameOnWom("Alkolistt", "Acrophy");
        for (var i = 0; i < 3; i++) await scene.TickAsync();
        Assert.Equal("OPEN", (await scene.EventsAsync(TempleNameChangeReviewEventTypes.Required))[^1].Status);
        Assert.Equal(2, (await scene.EventsAsync("WOM_LIST_UPDATE_DISCORD_POSTED")).Count);
    }

    [Fact]
    public async Task Changing_back_is_not_mistaken_for_an_old_list()
    {
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.Names.Record("Alkolistt", "Acrophy", hoursAgo: 1);
        await scene.TickAsync();
        scene.RenameOnWom("Acrophy", "Alkolistt");
        scene.Names.Record("Acrophy", "Alkolistt");
        var lookups = scene.Names.Lookups.Count;
        for (var i = 0; i < 4; i++) await scene.TickAsync();
        Assert.False(scene.Has(StaleTitle));
        Assert.Equal(lookups + 1, scene.Names.Lookups.Count);
        var posts = await scene.EventsAsync("WOM_LIST_UPDATE_DISCORD_POSTED");
        Assert.Equal(["DONE", "OPEN"], posts.Select(x => x.Status));
        Assert.Contains("`Acrophy` is now called `Alkolistt`", scene.Card(ListTitle).State.Description);
        await scene.CleanUpAsync();
        Assert.Single(scene.LiveTitles(), ListTitle);
    }

    [Theory]
    [InlineData("Colonel", true)]
    [InlineData("Colonel", false)] // They joined without a rename that WOM knows of.
    [InlineData("member", true)]
    public async Task Middle_name_taken_by_a_clanmate_is_not_taken_for_ours(string role, bool womKnowsTheOther)
    {
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: role);
        scene.RenameOnWom("Alkolistt", "Third");
        scene.Wom.Roles["Middle"] = "Brassican";
        scene.Names.Record("Alkolistt", "Middle", hoursAgo: 4);
        scene.Names.Record("Middle", "Third", hoursAgo: 3);
        if (womKnowsTheOther) scene.Names.Record("Other", "Middle", hoursAgo: 2, player: 3);
        await TickTimesAsync(scene, 3);
        Assert.Contains("`Alkolistt` is now `Third`", scene.Card(KnownTitle).State.Description);
        // One request for each name, however many scans there are.
        Assert.Equal(["Alkolistt", "middle", "third"], scene.Names.Lookups);

        scene.RenameOnTemple("Alkolistt", "Third");
        await scene.PressAsync(scene.Card(KnownTitle));
        Assert.Equal("Third", (await scene.PlayersAsync()).Single(x => x.Id == scene.PlayerId).Username);
    }

    [Fact]
    public async Task Someone_who_changes_to_our_players_new_name_later_is_not_followed()
    {
        // Another account left the same name. Only our own account's changes count.
        await using var scene = await RenameScene.CreateAsync();
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.Names.Record("Alkolistt", "Acrophy", hoursAgo: 2);
        scene.Names.Record("Acrophy", "Elsewhere", hoursAgo: 1, player: 2);
        await TickTimesAsync(scene, 2);
        Assert.Contains("`Alkolistt` is now `Acrophy`", scene.Card(KnownTitle).State.Description);
    }

    [Theory]
    [InlineData("Remove")]
    [InlineData("Reinstate")]
    public async Task Missing_card_from_before_the_old_list_was_noticed_does_nothing(string button)
    {
        await using var scene = await CreateListSceneAsync();
        scene.RenameOnTemple("Alkolistt", "Acrophy");
        await TickTimesAsync(scene, 2);
        scene.Names.Failure = new HttpRequestException(); // WOM can't say yet whether they changed back.
        scene.RenameOnWom("Acrophy", "Alkolistt");
        await TickTimesAsync(scene, 2);
        var card = scene.Card(MissingTitle);
        var id = ReadMessageButtons(card.State.Message!).Single(x => x.Label!.StartsWith(button)).CustomId;

        scene.Names.Failure = null;
        scene.EndLookupWait();
        await TickTimesAsync(scene, 2);
        Assert.True(scene.Has(StaleTitle));
        await scene.PressOldAsync(card.Id, id);
        Assert.Contains("old Always Included list", Assert.Single(scene.Replies).Text);
        Assert.DoesNotContain(scene.Http.Methods, x => x != HttpMethod.Get);
        Assert.Contains("Acrophy", scene.Temple);

        // A sync with the right list settles it, and both cards go.
        scene.RenameOnWom("Alkolistt", "Acrophy");
        await TickTimesAsync(scene, 3);
        await scene.CleanUpAsync();
        Assert.Equal([ListTitle], scene.LiveTitles());
        Assert.Equal(PlayerStatus.ACTIVE, (await scene.PlayersAsync()).Single(x => x.Id == scene.PlayerId).Status);
    }

    [Fact]
    public async Task Old_name_is_not_added_to_temple_from_a_card_that_was_already_there()
    {
        await using var scene = await CreateListSceneAsync();
        scene.RenameOnTemple("Alkolistt", "Acrophy");
        await TickTimesAsync(scene, 2);
        scene.Names.Failure = new HttpRequestException();
        scene.RenameOnWom("Acrophy", "Alkolistt");
        await scene.TickAsync();
        await scene.EditAsync("WOM_ONLY_ACTION_REQUIRED", x => x.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-30));
        await scene.ScanAsync();
        var card = scene.Card("WiseOldMan Only Player Detected");
        var buttons = ReadMessageButtons(card.State.Message!).Where(x => x.CustomId.StartsWith("womonly:")).ToList();
        Assert.NotEmpty(buttons);

        scene.Names.Failure = null;
        scene.EndLookupWait();
        await scene.TickAsync();
        Assert.True(scene.Has(StaleTitle));
        foreach (var button in buttons)
        {
            await scene.PressOldAsync(card.Id, button.CustomId);
            Assert.Contains("old Always Included list", scene.Replies[^1].Text);
            Assert.DoesNotContain(scene.Http.Methods, x => x != HttpMethod.Get);
        }
        Assert.Empty(await scene.EventsAsync("WOM_ONLY_IGNORED"));
    }

    [Fact]
    public async Task Old_reinstate_button_does_not_bring_back_a_name_that_was_changed()
    {
        await using var scene = await RenameScene.CreateAsync();
        scene.Wom.Roles.Remove("Alkolistt");
        await TickTimesAsync(scene, 2);
        var card = scene.Card(MissingTitle);
        var id = ReadMessageButtons(card.State.Message!).Single(x => x.Label!.StartsWith("Reinstate")).CustomId;

        scene.Names.Record("Alkolistt", "Acrophy");
        await scene.DueAsync("WOM_NAME_CHANGE_LOOKUP");
        await scene.TickAsync();
        await scene.PressOldAsync(card.Id, id);
        Assert.Contains("`Alkolistt` is now called `acrophy`", Assert.Single(scene.Replies).Text);
        Assert.DoesNotContain(scene.Http.Methods, x => x != HttpMethod.Get);
        Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, (await scene.PlayersAsync()).Single(x => x.Id == scene.PlayerId).Status);
    }

    [Fact]
    public async Task Warning_about_an_old_list_always_shows_the_newest_list()
    {
        await using var scene = await CreateListSceneAsync();
        scene.RenameOnTemple("Alkolistt", "Acrophy");
        await TickTimesAsync(scene, 2);
        scene.RenameOnWom("Acrophy", "Alkolistt");
        await TickTimesAsync(scene, 2);
        var warning = scene.Card(StaleTitle);
        Assert.Contains("```\nAcrophy\n```", warning.State.Description);

        // Somebody adds a new outside player before anyone has synced again.
        await scene.AddPlayerAsync("Zaxxs", "member");
        await scene.OutsideAsync("Zaxxs");
        await TickTimesAsync(scene, 3);
        Assert.Equal(warning.Id, scene.Card(StaleTitle).Id);
        Assert.Contains("```\nAcrophy, Zaxxs\n```", warning.State.ModifiedEmbed!.Description);
        Assert.Contains("```\nAcrophy, Zaxxs\n```", scene.Card(ListTitle).State.Description);

        // And the player leaves again.
        scene.Wom.Roles.Remove("Zaxxs");
        await scene.TickAsync();
        await scene.RemoveAsync("Zaxxs");
        await TickTimesAsync(scene, 3);
        Assert.Contains("```\nAcrophy\n```", warning.State.ModifiedEmbed!.Description);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // Discord never says that it has everybody. The card must not wait for ever.
    public async Task List_card_waits_until_everyone_in_the_role_is_known(bool neverLoads)
    {
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        scene.PeopleLoaded = false;
        scene.People.Clear();
        scene.People[77] = "Tester";
        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.Names.Record("Alkolistt", "Acrophy");
        await TickTimesAsync(scene, 2);
        Assert.False(scene.Has(ListTitle));
        if (neverLoads)
        {
            await scene.EditAsync("WOM_LIST_UPDATE_DISCORD_POSTED", x => x.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-11));
            await scene.TickAsync();
            Assert.Equal("<@77>", scene.Card(ListTitle).State.SentText);
            return;
        }
        scene.People[78] = "Second_one";
        scene.People[79] = "Third";
        scene.PeopleLoaded = true;
        await scene.TickAsync();
        var card = scene.Card(ListTitle);
        Assert.Equal("<@77> <@78> <@79>", card.State.SentText);
        await scene.PressListAsync(card, 77);
        await scene.TickAsync();
        Assert.StartsWith("Updated (1 of 3)", Status(scene.Card(ListTitle).State));
    }

    [Fact]
    public async Task List_command_shows_the_same_list_as_the_cards()
    {
        await using var scene = await RenameScene.CreateAsync(role: 555, womRole: "member");
        Assert.Contains("hasn't read the list yet", await scene.ListCommandAsync());
        await scene.TickAsync();
        Assert.StartsWith("1 player. ", await scene.ListCommandAsync());
        Assert.EndsWith("```\nAlkolistt\n```", await scene.ListCommandAsync());

        // Asked for right after /outside, before the scan has added them.
        await scene.AddPlayerAsync("Zaxxs", "member");
        await scene.OutsideAsync("zaxxs");
        Assert.Contains("```\nAlkolistt\n```\nNot on the list yet: `Zaxxs`.", await scene.ListCommandAsync(), StringComparison.OrdinalIgnoreCase);
        await TickTimesAsync(scene, 2);
        Assert.EndsWith("```\nAlkolistt, Zaxxs\n```", await scene.ListCommandAsync());

        scene.RenameOnWom("Alkolistt", "Acrophy");
        scene.Names.Record("Alkolistt", "Acrophy");
        await TickTimesAsync(scene, 2);
        Assert.EndsWith("```\nAcrophy, Zaxxs\n```", await scene.ListCommandAsync());
        Assert.Contains("```\nAcrophy, Zaxxs\n```", scene.Card(ListTitle).State.Description);

        // An old list still means the new names, and the warning already explains why one is gone.
        scene.RenameOnWom("Acrophy", "Alkolistt");
        await TickTimesAsync(scene, 2);
        Assert.True(scene.Has(StaleTitle));
        Assert.EndsWith("```\nAcrophy, Zaxxs\n```", await scene.ListCommandAsync());
        scene.RenameOnWom("Alkolistt", "Acrophy");
        await scene.TickAsync();

        // Gone, and nobody has decided why. Without an answer from WOM nothing is claimed.
        var card = scene.Card(ListTitle);
        foreach (var user in scene.People.Keys) await scene.PressListAsync(card, user);
        scene.Wom.Roles.Remove("Zaxxs");
        await scene.TickAsync();
        Assert.Contains("Not on Wise Old Man right now: `Zaxxs`.", await scene.ListCommandAsync());
        Assert.EndsWith("```\nAcrophy, Zaxxs\n```", await scene.ListCommandAsync(womAnswers: false));
        await scene.RemoveAsync("Zaxxs");
        await TickTimesAsync(scene, 2);
        Assert.EndsWith("```\nAcrophy\n```", await scene.ListCommandAsync());
    }

    [Fact]
    public async Task Queued_name_change_is_not_sent_without_the_verification_code()
    {
        await using var scene = await RenameScene.CreateAsync();
        scene.Names.OnSubmit = () => throw new WiseOldManRateLimitException(DateTimeOffset.UtcNow.AddMinutes(5), "limited");
        scene.RenameOnWom("Alkolistt", "Acrophy");
        await scene.TickAsync();
        scene.RenameOnTemple("Alkolistt", "Acrophy");
        await scene.PressAsync(scene.Card(GuessTitle));
        await scene.ScanAsync();
        Assert.Single(scene.Names.Submissions);

        scene.Names.OnSubmit = null;
        scene.SetWomCode(null);
        await scene.DueAsync("WOM_NAME_CHANGE_SUBMIT");
        await scene.ScanAsync();
        Assert.Single(scene.Names.Submissions);
        scene.SetWomCode("wom-code");
        await scene.ScanAsync();
        Assert.Equal(2, scene.Names.Submissions.Count);
    }

    [Theory]
    [InlineData(2099, 600, 500, 700, true)]
    [InlineData(2101, 655, 540, 710, true)] // Two days of play.
    [InlineData(2099, 700, 500, 700, false)] // More hours than have passed.
    [InlineData(2098, 600, 500, 700, false)] // Levels never go down.
    [InlineData(2099, 580, 500, 700, false)]
    [InlineData(2099, 600, 500, 690, false)]
    [InlineData(2099, double.NaN, 500, 700, false)]
    public void Same_account_only_gains_what_time_allows(int level, double ehp, double ehb, int collections, bool expected)
    {
        var now = DateTimeOffset.UtcNow;
        var saved = new PlayerSnapshot { TotalLevel = 2099, Ehp = 600, Ehb = 500, Collections = 700, Timestamp = now.AddDays(-2) };
        Assert.Equal(expected, WomNameChanges.CanBeSameAccount(saved, new(level, ehb, ehp, collections), now));
    }
}
