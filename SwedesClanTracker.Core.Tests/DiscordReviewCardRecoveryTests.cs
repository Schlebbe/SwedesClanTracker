using System.Net;
using System.Text.RegularExpressions;
using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Core.Tests.Postgres;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public sealed partial class DiscordMissingActionBehaviorTests
{
    [Theory]
    [InlineData("wom-rank", "forbidden")]
    [InlineData("wom-rank", "unknown-channel")]
    [InlineData("wom-rank", "live")]
    [InlineData("wom-only", "forbidden")]
    [InlineData("temple-missing", "forbidden")]
    [InlineData("wom-missing", "unknown-channel")]
    [InlineData("merge", "forbidden")]
    public async Task Private_requeue_replaces_one_card_and_rejects_the_original_after_restart(string kind, string state)
    {
        await using var db = CreateDbContext();
        var (owner, required, post, subject, action, poster) = await SeedRecoveryAsync(db, kind);
        var before = (await ReviewCases.ReadAsync(db, default)).Get(owner.Id)!;
        var discord = new RecoveryDiscord { State = state };
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?>
        {
            [subject] = kind == "wom-missing" ? null : "Captain"
        });
        var http = new RecordingHttpClientFactory(kind == "wom-missing" ? [subject] : []);
        await using var provider = BuildProvider(db, wom);
        using var gateway = DiscordRankAuditPrivacyTests.CreateOfflineClient();
        using var worker = discord.Worker(provider, gateway, http);
        var registered = (SlashCommandBuilder)RankWorkerMethod("BuildRequeueCommand").Invoke(null, null)!;
        Assert.Equal("requeue-review-card", registered.Name);
        Assert.Equal(["player", "replace"], registered.Options.Select(x => x.Name));
        registered.Build();

        Task<string> Slash(string? code = null, bool admin = true) =>
            DiscordRankAuditPrivacyTests.DispatchRequeueAsync(worker, subject, code, admin);
        Assert.Contains("admin", await Slash(admin: false), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, discord.Lookups);
        if (kind == "wom-only")
            Assert.Contains("No matching", await DiscordRankAuditPrivacyTests.DispatchRequeueAsync(worker, owner.Username));
        var code = RecoveryCode(await Slash());
        Assert.Equal(0, discord.Sends);
        Assert.Contains("No matching", await Slash(code + "x"));
        Assert.Equal(0, discord.Sends);

        var outcome = await Slash(code);
        Assert.Contains("Replacement posted", outcome);
        Assert.Equal(1, discord.Sends);
        Assert.Empty(discord.Controls);
        Assert.Contains("No matching", await Slash(code));
        Assert.False(await db.LifecycleEvents.AsNoTracking().AnyAsync(x =>
            x.EventType == "DISCORD_REVIEW_REQUEUE_REQUESTED" && x.Status == "OPEN"));
        var receipts = await db.LifecycleEvents.AsNoTracking().Where(x => x.EventType == post.EventType).ToListAsync();
        Assert.Contains("RequeuedAt", receipts.Single(x => x.Id == post.Id).MetadataJson);
        Assert.Equal(901UL, ExtractMetadataUlong(receipts.Single(x => x.Id != post.Id).MetadataJson, "DiscordMessageId"));
        var marker = await db.LifecycleEvents.AsNoTracking().SingleAsync(x => x.EventType == ReviewCases.ReplacedCard);
        Assert.True(LifecycleMetadataMatcher.HasIntProperty(marker.MetadataJson, "RequiredEventId", required.Id));
        Assert.True(LifecycleMetadataMatcher.HasUlongProperty(marker.MetadataJson, "HandledByDiscordUserId", 777));
        if (kind is "merge" or "temple-missing" or "wom-missing")
            Assert.False(await before.IsCurrentAsync(db, default)); // Includes web and private modal versions.
        else
            Assert.True(await before.IsCurrentAsync(db, default)); // Never rotate an arbitrary WOM anchor's own review.

        db.ChangeTracker.Clear();
        discord.State = "live"; // Access comes back on the old channel.
        using var restarted = discord.Worker(provider, gateway, http);
        Task Tick() => InvokePrivateAsync(restarted, poster, CancellationToken.None);
        await Tick();
        await Tick();
        Assert.Equal(1, discord.Sends);
        Assert.NotEmpty(discord.Controls);
        Assert.Equal(0, discord.OldEdits);
        await InvokeHandlerAsync(restarted, "ProcessButtonActionAsync", RecoveryComponent(322, 900), action.Split(':'));
        Assert.Single(discord.Responses);
        Assert.Equal("OPEN", (await db.LifecycleEvents.AsNoTracking().SingleAsync(x => x.Id == required.Id)).Status);
        Assert.Equal(0, wom.Writes);
        Assert.All(http.Methods, method => Assert.Equal(HttpMethod.Get, method));
        if (kind == "wom-rank")
        {
            var sync = Assert.Single(discord.Controls, x => x.StartsWith("womrank:sync_wom_to_db:"));
            await InvokeHandlerAsync(restarted, "ProcessButtonActionAsync", RecoveryComponent(322, 900), sync.Split(':'));
            Assert.Equal("Brassican", (await db.Players.AsNoTracking().SingleAsync()).CurrentRank);
            await InvokeHandlerAsync(restarted, "ProcessButtonActionAsync", CreateComponent(901), sync.Split(':'));
            Assert.Equal("Captain", (await db.Players.AsNoTracking().SingleAsync()).CurrentRank);
        }
        else if (kind is "merge" or "wom-only")
        {
            var fresh = Assert.Single(discord.Controls, x => x.StartsWith(kind == "merge" ? "merge:abort:" : "womonly:ignore:"));
            await InvokeHandlerAsync(restarted, "ProcessButtonActionAsync", CreateComponent(901), fresh.Split(':'));
            Assert.Equal("DONE", (await db.LifecycleEvents.AsNoTracking().SingleAsync(x => x.Id == required.Id)).Status);
        }
        else
        {
            var fresh = await VersionAsync(db, owner.Id);
            Assert.All(discord.Controls, id => Assert.EndsWith(fresh, id));
            Assert.DoesNotContain(action, discord.Controls);
        }
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("timeout-after-code")]
    [InlineData("malformed")]
    [InlineData("wrong-receipt-guild")]
    [InlineData("wrong-old-guild")]
    [InlineData("wrong-author")]
    [InlineData("wrong-destination-guild")]
    [InlineData("no-channel")]
    [InlineData("same-inaccessible")]
    [InlineData("send-refused")]
    [InlineData("lost-send")]
    [InlineData("readback-refused")]
    [InlineData("changed")]
    [InlineData("changed-while-sending")]
    [InlineData("duplicate")]
    [InlineData("alias")]
    [InlineData("duplicate-wom-only")]
    [InlineData("alias-wom-only")]
    public async Task Private_requeue_preserves_unconfirmed_receipts_and_never_arms_orphans(string scenario)
    {
        await using var db = CreateDbContext();
        var (owner, required, post, subject, _, _) = await SeedRecoveryAsync(db,
            scenario.EndsWith("wom-only") ? "wom-only" : "wom-rank");
        if (scenario == "malformed") post.MetadataJson = JsonUtil.Serialize(new { RequiredEventId = required.Id, ChannelId = 322 });
        if (scenario == "wrong-receipt-guild") post.MetadataJson = JsonUtil.Serialize(new
        {
            RequiredEventId = required.Id, ChannelId = 322, DiscordMessageId = 900, GuildId = 777
        });
        if (scenario == "same-inaccessible") post.MetadataJson = JsonUtil.Serialize(new
        {
            RequiredEventId = required.Id, ChannelId = 321, DiscordMessageId = 900
        });
        if (scenario == "alias") db.Add(new Player { Username = "Test_Player", Status = PlayerStatus.ACTIVE });
        if (scenario is "duplicate" or "duplicate-wom-only" or "alias-wom-only")
            db.Add(new LifecycleEvent
            {
                PlayerId = owner.Id, EventType = required.EventType,
                MetadataJson = scenario == "alias-wom-only" ? JsonUtil.Serialize(new { Username = "Test-Player" }) : required.MetadataJson
            });
        await db.SaveChangesAsync();
        var original = post.MetadataJson;
        var discord = new RecoveryDiscord { State = scenario };
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        using var gateway = DiscordRankAuditPrivacyTests.CreateOfflineClient();
        using var worker = discord.Worker(provider, gateway, new RecordingHttpClientFactory());
        Task<string> Slash(string? code = null) =>
            DiscordRankAuditPrivacyTests.DispatchRequeueAsync(worker, subject, code);
        var result = await Slash();
        async Task EditAsync()
        {
            required.MetadataJson = JsonUtil.Serialize(new { Username = subject, ActualWomRole = "General" });
            await db.SaveChangesAsync();
        }
        if (scenario is "timeout-after-code" or "send-refused" or "lost-send" or "readback-refused" or "changed" or "changed-while-sending")
        {
            if (scenario == "timeout-after-code") discord.State = "timeout";
            if (scenario == "changed") await EditAsync();
            if (scenario == "changed-while-sending") discord.DuringSend = EditAsync;
            result = await Slash(RecoveryCode(result));
        }
        Assert.Contains(scenario switch
        {
            "timeout" or "timeout-after-code" => "Nothing was queued",
            "wrong-destination-guild" or "send-refused" or "lost-send" or "readback-refused" or "no-channel" => "configured review channel",
            "same-inaccessible" => "Restore read",
            _ => "No matching"
        }, result);
        Assert.Equal(scenario is "send-refused" or "lost-send" or "readback-refused" or "changed-while-sending" ? 1 : 0, discord.Sends);
        Assert.Empty(discord.Controls);
        Assert.False(await db.LifecycleEvents.AnyAsync(x => x.EventType == ReviewCases.ReplacedCard));
        Assert.Equal(original, (await db.LifecycleEvents.AsNoTracking().SingleAsync(x => x.EventType == post.EventType)).MetadataJson);
        Assert.Equal("OPEN", required.Status);
    }

    [Fact]
    public async Task Private_requeue_handles_confirmed_missing_then_refreshes_its_reachable_replacement_in_place()
    {
        await using var db = CreateDbContext();
        var (_, _, _, subject, _, poster) = await SeedRecoveryAsync(db, "wom-rank");
        var discord = new RecoveryDiscord { State = "gone" };
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        using var gateway = DiscordRankAuditPrivacyTests.CreateOfflineClient();
        using var worker = discord.Worker(provider, gateway, new RecordingHttpClientFactory());
        Task<string> Slash() => DiscordRankAuditPrivacyTests.DispatchRequeueAsync(worker, subject);
        Assert.Contains("Replacement posted", await Slash());
        Assert.Contains("in-place", await Slash());
        await InvokePrivateAsync(worker, poster, CancellationToken.None);
        Assert.NotEmpty(discord.Controls);
        Assert.Equal(1, discord.Sends);
    }

    [Fact]
    public async Task Web_requeue_timeout_retries_are_bounded_and_never_retire_unverified_receipts()
    {
        await using var db = CreateDbContext();
        var (owner, _, post, _, _, _) = await SeedRecoveryAsync(db, "wom-rank");
        var request = await QueueRepostAsync(db, owner.Id);
        var discord = new RecoveryDiscord { State = "timeout" };
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        using var gateway = DiscordRankAuditPrivacyTests.CreateOfflineClient();
        using var worker = discord.Worker(provider, gateway, new RecordingHttpClientFactory());
        for (var i = 0; i < 5; i++)
            await InvokePrivateAsync(worker, "ProcessReviewCardRequeueRequests", CancellationToken.None);
        Assert.Equal("FAILED", request.Status);
        Assert.Contains("/requeue-review-card", request.MetadataJson);
        Assert.DoesNotContain("RequeuedAt", post.MetadataJson);
        Assert.Equal(3, discord.Lookups);
        Assert.Equal(0, discord.Sends);
    }

    [PostgresFact]
    public async Task Postgres_requeue_busy_case_and_overlapping_confirmations_cannot_send_twice()
    {
        await using var cluster = new DisposablePostgres();
        await cluster.StartAsync();
        await using var db = await cluster.OpenAsync();
        await db.Database.MigrateAsync();
        await using var second = await cluster.OpenAsync();
        var (_, required, _, subject, _, poster) = await SeedRecoveryAsync(db, "wom-rank");
        var discord = new RecoveryDiscord();
        await using var firstProvider = BuildProvider(db, new FakeWiseOldManClient());
        await using var secondProvider = BuildProvider(second, new FakeWiseOldManClient());
        using var gateway = DiscordRankAuditPrivacyTests.CreateOfflineClient();
        using var worker = discord.Worker(firstProvider, gateway, new RecordingHttpClientFactory());
        using var other = discord.Worker(secondProvider, gateway, new RecordingHttpClientFactory());
        var code = RecoveryCode(await DiscordRankAuditPrivacyTests.DispatchRequeueAsync(worker, subject));
        Task<string> Confirm(DiscordPromotionBotWorker who) => DiscordRankAuditPrivacyTests.DispatchRequeueAsync(who, subject, code);
        await using (var held = await second.Database.BeginTransactionAsync())
        {
            await second.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT 1 FROM "LifecycleEvents" WHERE "Id" = {required.Id} FOR UPDATE""");
            Assert.Contains("busy", await Confirm(worker));
            Assert.Equal(0, discord.Sends);
        }
        string? competitor = null;
        discord.DuringSend = async () => competitor = await Confirm(other);
        Assert.Contains("Replacement posted", await Confirm(worker));
        Assert.Contains("busy", competitor);
        Assert.Contains("No matching", await Confirm(other));
        await InvokePrivateAsync(other, poster, CancellationToken.None);
        Assert.NotEmpty(discord.Controls);
        Assert.Equal(1, discord.Sends);
        Assert.Single(await db.LifecycleEvents.Where(e => e.EventType == ReviewCases.ReplacedCard).ToListAsync());
    }

    private static string RecoveryCode(string result)
    {
        var match = Regex.Match(result, "replace:([0-9A-F]{32})");
        Assert.True(match.Success, result);
        return match.Groups[1].Value;
    }

    private static object RecoveryComponent(ulong channelId, ulong messageId)
    {
        var component = CreateComponent(messageId);
        SetField(component, "<Channel>k__BackingField", RankProxy.Create<ISocketMessageChannel>((name, _) =>
            name == "get_Id" ? channelId : throw new NotSupportedException(name)));
        return component;
    }

    private static async Task<(Player Owner, LifecycleEvent Required, LifecycleEvent Post, string Subject, string Button, string Poster)>
        SeedRecoveryAsync(TrackerDbContext db, string kind)
    {
        var subject = kind == "merge" ? "Lindal" : "Test Player";
        var owner = new Player
        {
            Username = kind == "wom-only" ? "Unrelated" : subject,
            CurrentRank = "Brassican",
            Status = kind switch
            {
                "merge" => PlayerStatus.MERGE_SUGGESTED,
                "temple-missing" or "wom-missing" => PlayerStatus.MISSING_PENDING_REVIEW,
                _ => PlayerStatus.ACTIVE
            }
        };
        var previous = new Player { Username = "Old", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        db.Add(owner);
        if (kind == "merge") db.Add(previous);
        await db.SaveChangesAsync();
        var (category, poster, control) = kind switch
        {
            "merge" => ("MERGE", "PostMergeActionMessages", "merge:abort"),
            "temple-missing" => ("TEMPLE_MISSING", "PostTempleMissingActionMessages", "missing:add"),
            "wom-missing" => ("WOM_MISSING", "PostWomMissingActionMessages", "wommissing:reinstate"),
            "wom-only" => ("WOM_ONLY", "PostWomOnlyActionMessages", "womonly:ignore"),
            _ => ("WOM_RANK_MISMATCH", "PostWomRankMismatchMessages", "womrank:dismiss")
        };
        var required = new LifecycleEvent
        {
            PlayerId = owner.Id,
            EventType = category + (kind == "wom-rank" ? "_REQUIRED" : "_ACTION_REQUIRED"),
            MetadataJson = JsonUtil.Serialize(new { Username = subject, ExpectedRank = "Brassican", ActualWomRole = "Captain" }),
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-12)
        };
        if (kind == "merge")
        {
            required = CreateMergeEvent(owner.Id, "MERGE_ACTION_REQUIRED", previous.Username, previous.Id);
            db.Add(CreateMergeEvent(owner.Id, "MERGE_SUGGESTED", previous.Username, previous.Id));
        }
        db.Add(required);
        await db.SaveChangesAsync();
        var version = await VersionAsync(db, owner.Id);
        var post = new LifecycleEvent
        {
            PlayerId = owner.Id, EventType = category + "_DISCORD_POSTED", Status = "DONE",
            MetadataJson = JsonUtil.Serialize(new
            {
                Username = subject, RequiredEventId = required.Id, ChannelId = 322UL, DiscordMessageId = 900UL,
                ReviewVersion = version, ExpectedRank = "Brassican", ActualWomRole = "Captain"
            })
        };
        db.Add(post);
        await db.SaveChangesAsync();
        var button = kind switch
        {
            "wom-only" => $"{control}:{required.Id}",
            "wom-rank" => $"{control}:{owner.Id}:{required.Id}",
            _ => $"{control}:{owner.Id}:{version}"
        };
        return (owner, required, post, subject, button, poster);
    }

    private sealed class RecoveryDiscord
    {
        public string State { get; set; } = "forbidden";
        public List<string> Responses { get; } = [];
        public string[] Controls { get; private set; } = [];
        public int Sends { get; private set; }
        public int OldEdits { get; private set; }
        public int Lookups { get; private set; }
        public Func<Task>? DuringSend { get; set; }

        public DiscordPromotionBotWorker Worker(IServiceProvider provider, DiscordSocketClient client, RecordingHttpClientFactory http)
        {
            var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
            {
                ResolveMessageChannelAsync = id => Task.FromResult<object?>(id == 321 && State == "no-channel" ? null : Channel(id)),
                RespondToComponentAsync = (_, text, _) => { Responses.Add(text); return Task.CompletedTask; },
                UpdateComponentMessageAsync = (_, _) => Task.CompletedTask
            });
            SetField(worker, "_client", client);
            SetField(worker, "_options", new DiscordBotOptions { ChannelId = 321, GuildId = 123, AdminRoleId = 991 });
            return worker;
        }

        private ITextChannel Channel(ulong id) => RankProxy.Create<ITextChannel>((method, args) => method switch
        {
            "get_Id" => id,
            "get_GuildId" => (id == 322 && State == "wrong-old-guild") || (id == 321 && State == "wrong-destination-guild") ? 777UL : 123UL,
            "GetMessageAsync" => Read(id, (ulong)args[0]!),
            "SendMessageAsync" => SendAsync(id, args),
            _ => throw new NotSupportedException(method)
        });

        private static Exception Denied() =>
            new Discord.Net.HttpException(HttpStatusCode.Forbidden, null!, DiscordErrorCode.MissingPermissions);

        private Task<IMessage> Read(ulong channel, ulong id)
        {
            Lookups++;
            if (id == 900)
            {
                if (State == "timeout") throw new TimeoutException();
                if (State == "unknown-channel") throw new Discord.Net.HttpException(HttpStatusCode.NotFound, null!, DiscordErrorCode.UnknownChannel);
                if (State == "gone") throw new Discord.Net.HttpException(HttpStatusCode.NotFound, null!, DiscordErrorCode.UnknownMessage);
                if (State is not ("live" or "wrong-author")) throw Denied();
            }
            if (id == 901 && State == "readback-refused") throw Denied();
            return Task.FromResult<IMessage>(Message(channel, id));
        }

        private async Task<IUserMessage> SendAsync(ulong channel, object?[] args)
        {
            Sends++;
            Assert.Equal(321UL, channel);
            Assert.Null(args[6]);
            if (State == "send-refused") throw Denied();
            if (State == "lost-send") throw new TimeoutException();
            if (DuringSend is not null) await DuringSend();
            return Message(channel, 901UL);
        }

        private IUserMessage Message(ulong channel, ulong id) => RankProxy.Create<IUserMessage>((method, args) =>
        {
            switch (method)
            {
                case "get_Id": return id;
                case "get_Channel": return Channel(channel);
                case "get_Author": return RankProxy.Create<IUser>((_, _) => State == "wrong-author" ? 987UL : 888UL);
                case "ModifyAsync":
                    if (id == 900) OldEdits++;
                    var props = new MessageProperties();
                    ((Action<MessageProperties>)args[0]!)(props);
                    Controls = props.Components.Value.Components.SelectMany(FlattenComponentTree).Select(x => x.CustomId).ToArray();
                    return Task.CompletedTask;
                default: throw new NotSupportedException(method);
            }
        });
    }
}
