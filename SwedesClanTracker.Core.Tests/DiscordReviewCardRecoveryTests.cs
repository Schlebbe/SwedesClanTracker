using System.Net;
using System.Text.RegularExpressions;
using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SwedesClanTracker.Core.Tests.Postgres;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public sealed partial class DiscordMissingActionBehaviorTests
{
    [Theory]
    [InlineData("wom-rank", "forbidden")]
    [InlineData("wom-rank", "unknown-channel")]
    [InlineData("wom-rank", "live")]
    [InlineData("wom-only", "moved-anchor")]
    [InlineData("wom-rank", "sdk-null")]
    [InlineData("wom-rank", "sdk-null-here")]
    [InlineData("temple-missing", "successor")]
    [InlineData("wom-missing", "successor")]
    [InlineData("wom-rank", "successor")]
    [InlineData("temple-missing", "reused")]
    [InlineData("wom-missing", "reused")]
    [InlineData("wom-rank", "reused")]
    [InlineData("wom-only", "forbidden")]
    [InlineData("temple-missing", "forbidden")]
    [InlineData("wom-missing", "unknown-channel")]
    [InlineData("merge", "forbidden")]
    public async Task Private_requeue_replaces_one_card_and_rejects_the_original_after_restart(string kind, string state)
    {
        await using var db = CreateDbContext();
        var (owner, required, post, subject, action, poster) = await SeedRecoveryAsync(db, kind);
        if (state == "moved-anchor")
        {
            var next = new Player { Username = "Another", Status = PlayerStatus.ACTIVE };
            db.Add(next);
            await db.SaveChangesAsync();
            required.PlayerId = next.Id;
        }
        if (state is "successor" or "reused")
        {
            required.Status = "DONE";
            required = new LifecycleEvent
            {
                PlayerId = owner.Id, EventType = required.EventType, MetadataJson = required.MetadataJson
            };
            db.Add(required);
        }
        if (state == "sdk-null-here")
            post.MetadataJson = JsonUtil.Serialize(new { RequiredEventId = required.Id, ChannelId = 321, DiscordMessageId = 900 });
        await db.SaveChangesAsync();
        var discord = new RecoveryDiscord { State = state };
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?>
        {
            [subject] = kind == "wom-missing" ? null : "Captain"
        });
        var http = new RecordingHttpClientFactory(kind == "wom-missing" ? [subject] : []);
        await using var provider = BuildProvider(db, wom);
        using var gateway = DiscordRankAuditPrivacyTests.CreateOfflineClient();
        if (state == "reused")
        {
            // A -> B edits A's receipt in place while it is still reachable.
            var live = new RecoveryDiscord { State = "live" };
            using var earlier = live.Worker(provider, gateway, http);
            await InvokePrivateAsync(earlier, poster, CancellationToken.None);
            Assert.Equal(1, live.OldEdits);
            Assert.Equal(0, live.Sends);
            var edited = await db.LifecycleEvents.AsNoTracking().SingleAsync(x => x.EventType == post.EventType);
            Assert.Equal(post.Id, edited.Id);
            Assert.True(edited.Id < required.Id);
            Assert.True(LifecycleMetadataMatcher.HasIntProperty(edited.MetadataJson, "RequiredEventId", required.Id));
            var prefix = action[..action.LastIndexOf(':')];
            action = Assert.Single(live.Controls, id => id.StartsWith(prefix));

            // B closes and C opens after access to that old channel is lost.
            required.Status = "DONE";
            required = new LifecycleEvent
            {
                PlayerId = owner.Id, EventType = required.EventType, MetadataJson = required.MetadataJson
            };
            db.Add(required);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }
        var before = (await ReviewCases.ReadAsync(db, default)).Get(owner.Id)!;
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
        if (state is "successor" or "reused" or "moved-anchor" or "sdk-null" or "sdk-null-here")
        {
            await InvokePrivateAsync(worker, poster, CancellationToken.None);
            Assert.True(discord.Lookups > 0);
            Assert.Equal(0, discord.Sends);
            Assert.Empty(discord.Controls);
        }
        var code = RecoveryCode(await Slash());
        Assert.Equal(0, discord.Sends);
        Assert.Contains("No matching", await Slash(code + "x"));
        Assert.Equal(0, discord.Sends);

        var outcome = await Slash(code);
        Assert.Contains("Replacement posted", outcome);
        Assert.Equal(1, discord.Sends);
        Assert.Empty(discord.Controls);
        var usage = await db.LifecycleEvents.AsNoTracking().Where(x => x.EventType == "DISCORD_SLASH_COMMAND_USED").ToListAsync();
        Assert.NotEmpty(usage);
        Assert.All(usage, row => Assert.DoesNotContain(code, row.MetadataJson));
        Assert.Contains("No matching", await Slash(code));
        Assert.False(await db.LifecycleEvents.AsNoTracking().AnyAsync(x =>
            x.EventType == "DISCORD_REVIEW_REQUEUE_REQUESTED" && x.Status == "OPEN"));
        var receipts = await db.LifecycleEvents.AsNoTracking().Where(x => x.EventType == post.EventType).ToListAsync();
        Assert.Contains("RequeuedAt", receipts.Single(x => x.Id == post.Id).MetadataJson);
        Assert.Equal(901UL, ExtractMetadataUlong(receipts.Single(x => x.Id != post.Id).MetadataJson, "DiscordMessageId"));
        var marker = await db.LifecycleEvents.AsNoTracking().SingleAsync(x => x.EventType == ReviewCases.ReplacedCard);
        Assert.True(LifecycleMetadataMatcher.HasStringProperty(marker.MetadataJson, "Player", subject));
        if (kind == "wom-only") Assert.True(LifecycleMetadataMatcher.HasStringProperty(marker.MetadataJson, "Kind", "WOM only"));
        Assert.Equal(required.PlayerId, receipts.Single(x => x.Id != post.Id).PlayerId);
        Assert.True(LifecycleMetadataMatcher.HasIntProperty(receipts.Single(x => x.Id != post.Id).MetadataJson, "RequiredEventId", required.Id));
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
            var code = RecoveryCode(result);
            result = await Slash(code);
            var usage = await db.LifecycleEvents.AsNoTracking().Where(x => x.EventType == "DISCORD_SLASH_COMMAND_USED").ToListAsync();
            Assert.NotEmpty(usage);
            Assert.All(usage, row => Assert.DoesNotContain(code, row.MetadataJson));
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

    [Theory]
    [InlineData("temple-missing")]
    [InlineData("wom-missing")]
    [InlineData("wom-rank")]
    [InlineData("wom-only")]
    [InlineData("merge")]
    public async Task Automatic_requeue_cannot_send_a_replacement_to_a_foreign_guild(string kind)
    {
        await using var db = CreateDbContext();
        var (_, _, original, subject, _, poster) = await SeedRecoveryAsync(db, kind);
        var data = System.Text.Json.Nodes.JsonNode.Parse(original.MetadataJson)!;
        data["RequeuedAt"] = DateTimeOffset.UtcNow; // A prior web requeue explicitly retired the receipt.
        original.MetadataJson = data.ToJsonString();
        await db.SaveChangesAsync();
        var discord = new RecoveryDiscord { State = "wrong-destination-guild" };
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?> { [subject] = kind == "wom-missing" ? null : "Captain" });
        var http = new RecordingHttpClientFactory(kind == "wom-missing" ? [subject] : []);
        await using var provider = BuildProvider(db, wom);
        using var gateway = DiscordRankAuditPrivacyTests.CreateOfflineClient();
        using var worker = discord.Worker(provider, gateway, http);
        await InvokePrivateAsync(worker, poster, CancellationToken.None);
        Assert.Equal(0, discord.Sends);
        Assert.Equal(original.Id, (await db.LifecycleEvents.AsNoTracking().SingleAsync(x => x.EventType == original.EventType)).Id);
        // Same pending case, same channel ID, now resolved in the configured guild.
        discord.State = "live";
        await InvokePrivateAsync(worker, poster, CancellationToken.None);
        Assert.Equal(1, discord.Sends);
        Assert.NotEmpty(discord.Controls);
    }

    [Theory]
    [InlineData("unknown-owner")]
    [InlineData("different-name")]
    [InlineData("different-type")]
    [InlineData("unknown-episode")]
    [InlineData("still-open")]
    [InlineData("duplicate-successor")]
    public async Task Private_requeue_cannot_link_unproven_predecessors_to_a_successor(string scenario)
    {
        await using var db = CreateDbContext();
        var (owner, previous, post, subject, _, _) = await SeedRecoveryAsync(db, "wom-rank");
        previous.Status = scenario == "still-open" ? "OPEN" : "DONE";
        var next = new LifecycleEvent
        {
            PlayerId = owner.Id, EventType = previous.EventType, MetadataJson = previous.MetadataJson
        };
        db.Add(next);
        if (scenario == "unknown-owner") previous.PlayerId = 999;
        if (scenario == "different-name") previous.MetadataJson = JsonUtil.Serialize(new { Username = "Unrelated" });
        if (scenario == "different-type") previous.EventType = "WOM_MISSING_ACTION_REQUIRED";
        if (scenario == "unknown-episode")
            post.MetadataJson = JsonUtil.Serialize(new { RequiredEventId = 999, Player = subject, ChannelId = 322, DiscordMessageId = 900 });
        if (scenario == "duplicate-successor")
            db.Add(new LifecycleEvent { PlayerId = owner.Id, EventType = next.EventType, MetadataJson = next.MetadataJson });
        await db.SaveChangesAsync();

        var discord = new RecoveryDiscord();
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        using var gateway = DiscordRankAuditPrivacyTests.CreateOfflineClient();
        using var worker = discord.Worker(provider, gateway, new RecordingHttpClientFactory());
        var result = await DiscordRankAuditPrivacyTests.DispatchRequeueAsync(worker, subject);
        Assert.Contains("No matching", result);
        Assert.Equal(0, discord.Lookups);
        Assert.Equal(0, discord.Sends);
    }

    [Theory]
    [InlineData("merge")]
    [InlineData("wom-only")]
    [InlineData("temple-missing")]
    [InlineData("wom-missing")]
    [InlineData("wom-rank")]
    [InlineData("changed-during-lookup")]
    public async Task Private_requeue_cannot_activate_in_a_previous_destination_or_over_changed_evidence(string kind)
    {
        await using var db = CreateDbContext();
        var (_, required, _, subject, _, poster) = await SeedRecoveryAsync(db, kind == "changed-during-lookup" ? "wom-rank" : kind);
        var discord = new RecoveryDiscord();
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?> { [subject] = kind == "wom-missing" ? null : "Captain" });
        var http = new RecordingHttpClientFactory(kind == "wom-missing" ? [subject] : []);
        await using var provider = BuildProvider(db, wom);
        using var gateway = DiscordRankAuditPrivacyTests.CreateOfflineClient();
        using var worker = discord.Worker(provider, gateway, http);
        var code = RecoveryCode(await DiscordRankAuditPrivacyTests.DispatchRequeueAsync(worker, subject));
        Assert.Contains("Replacement posted", await DiscordRankAuditPrivacyTests.DispatchRequeueAsync(worker, subject, code));

        using var restarted = discord.Worker(provider, gateway, http);
        if (kind == "changed-during-lookup")
        {
            discord.DuringRead = async () =>
            {
                required.Status = "DONE";
                await db.SaveChangesAsync();
            };
        }
        else SetField(restarted, "_options", new DiscordBotOptions { ChannelId = 323, GuildId = 123, AdminRoleId = 991 });
        await InvokePrivateAsync(restarted, poster, CancellationToken.None);
        Assert.Empty(discord.Controls);
        Assert.Equal(1, discord.Sends);
        if (kind == "changed-during-lookup") Assert.Equal("DONE", required.Status);
        else
        {
            var next = RecoveryCode(await DiscordRankAuditPrivacyTests.DispatchRequeueAsync(restarted, subject));
            Assert.NotEqual(code, next);
        }
    }

    [Theory]
    [InlineData("temple-missing", false)]
    [InlineData("wom-missing", false)]
    [InlineData("merge", false)]
    [InlineData("temple-missing", true)]
    [InlineData("wom-missing", true)]
    [InlineData("merge", true)]
    [InlineData("wom-only", true)]
    [InlineData("wom-rank", true)]
    public async Task Automatic_requeue_does_not_arm_an_unregistered_replacement_or_replay_a_failed_save(
        string kind, bool saveFailure)
    {
        await using var db = CreateDbContext();
        var (_, _, original, subject, _, poster) = await SeedRecoveryAsync(db, kind);
        if (kind == "merge")
        {
            // A re-render is needed for this version; a current live merge
            // normally skips the remote lookup until explicitly refreshed.
            var data = System.Text.Json.Nodes.JsonNode.Parse(original.MetadataJson)!;
            data["RefreshRequested"] = true;
            original.MetadataJson = data.ToJsonString();
            await db.SaveChangesAsync();
        }
        var discord = new RecoveryDiscord { State = "gone", LoseSendResponse = !saveFailure };
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?> { [subject] = kind == "wom-missing" ? null : "Captain" });
        var http = new RecordingHttpClientFactory(kind == "wom-missing" ? [subject] : []);
        await using var provider = BuildProvider(db, wom);
        using var gateway = DiscordRankAuditPrivacyTests.CreateOfflineClient();
        using var worker = discord.Worker(provider, gateway, http);
        var saves = 0;
        db.SavingChanges += (_, _) =>
        {
            if (db.ChangeTracker.Entries<LifecycleEvent>().Any(e => e.State == EntityState.Added &&
                    e.Entity.EventType == original.EventType) && ++saves == 1 && saveFailure)
                throw new InvalidOperationException("simulated failed receipt");
        };
        Task Tick() => InvokePrivateAsync(worker, poster, CancellationToken.None);
        if (saveFailure) Assert.Contains("simulated failed receipt", (await Assert.ThrowsAsync<InvalidOperationException>(Tick)).Message);
        else await Assert.ThrowsAsync<TimeoutException>(Tick);
        Assert.Equal(saveFailure ? 1 : 0, saves);
        Assert.Equal(1, discord.Sends);
        if (kind is "merge" or "temple-missing" or "wom-missing") Assert.Empty(discord.Controls);
        db.ChangeTracker.Clear();
        var posts = db.LifecycleEvents.AsNoTracking().Where(x => x.EventType == original.EventType);
        Assert.Equal(original.Id, (await posts.SingleAsync()).Id);
        if (!saveFailure)
        {
            discord.LoseSendResponse = false;
            await Tick();
            Assert.Equal(2, discord.Sends);
            Assert.NotEmpty(discord.Controls);
            Assert.Equal(902UL, ExtractMetadataUlong((await posts.SingleAsync(x => x.Id != original.Id)).MetadataJson, "DiscordMessageId"));
        }
    }

    [Theory]
    [InlineData("forbidden")]
    [InlineData("live")]
    public async Task Private_requeue_of_an_inline_merge_never_restores_the_retired_promotion_after_abort(string access)
    {
        await using var db = CreateDbContext();
        var incoming = new Player { Username = "Fresh", Status = PlayerStatus.ACTIVE, CurrentRank = "Brassican", EligibleRank = "Commander" };
        incoming.Snapshots.Add(new PlayerSnapshot { TotalLevel = 2200, Timestamp = DateTimeOffset.UtcNow });
        var previous = new Player { Username = "Previous", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var candidate = new PromotionCandidate
        {
            Player = incoming, OldRank = "Brassican", NewRank = "Commander", WomRoleAtEvaluation = "Commander",
            CandidateType = PromotionCandidateType.wom_already_at_new_rank, Reason = "Verified total level"
        };
        db.AddRange(candidate, previous);
        await db.SaveChangesAsync();
        var promotion = new LifecycleEvent
        {
            PlayerId = incoming.Id, EventType = "PROMOTION_DISCORD_POSTED", Status = "DONE",
            MetadataJson = JsonUtil.Serialize(new { CandidateId = candidate.Id, PostedPlayerId = incoming.Id,
                PlayerName = incoming.Username, ChannelId = 322, DiscordMessageId = 900 })
        };
        db.Add(promotion);
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient();
        var discord = new RecoveryDiscord();
        await using var provider = new ServiceCollection()
            .AddSingleton(db)
            .AddSingleton<IWiseOldManClient>(wom)
            .AddScoped<IMergeReviewService, MergeReviewService>()
            .AddSingleton<IPromotionApprovalService>(new PromotionApprovalService(db, wom))
            .BuildServiceProvider();
        using var gateway = DiscordRankAuditPrivacyTests.CreateOfflineClient();
        using var worker = discord.Worker(provider, gateway, new RecordingHttpClientFactory());
        var menu = $"promo:rename-select:{candidate.Id}:{await VersionAsync(db, incoming.Id)}";
        var choice = RenameChoice($"{previous.Id}:{await VersionAsync(db, previous.Id)}", 900);
        SetField(choice, "<Channel>k__BackingField", RankProxy.Create<ISocketMessageChannel>((name, _) =>
            name == "get_Id" ? 322UL : throw new NotSupportedException(name)));
        await InvokePrivateAsync(worker, "HandlePromotionRenameSelectAsync", choice, menu);
        Assert.Equal(PlayerStatus.MERGE_SUGGESTED, incoming.Status);
        Assert.True(LifecycleMetadataMatcher.HasStringProperty(promotion.MetadataJson, "SupersededByMerge", "true"));
        var code = RecoveryCode(await DiscordRankAuditPrivacyTests.DispatchRequeueAsync(worker, incoming.Username));
        var result = await DiscordRankAuditPrivacyTests.DispatchRequeueAsync(worker, incoming.Username, code);
        Assert.Contains("Replacement posted", result);

        discord.State = access;
        db.ChangeTracker.Clear();
        await InvokePrivateAsync(worker, "PostMergeActionMessages", CancellationToken.None);
        var abort = Assert.Single(discord.Controls, x => x.StartsWith("merge:abort:"));
        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(901), abort.Split(':'));
        await InvokePrivateAsync(worker, "ProcessMergeActionUpdates", CancellationToken.None);
        var posts = await db.LifecycleEvents.AsNoTracking().Where(x => x.EventType == promotion.EventType).ToListAsync();
        Assert.True(LifecycleMetadataMatcher.HasStringProperty(posts.Single(x => x.Id == promotion.Id).MetadataJson, "SupersededByMerge", "true"));
        var current = Assert.Single(posts, x => x.Id != promotion.Id);
        Assert.Equal(321UL, ExtractMetadataUlong(current.MetadataJson, "ChannelId"));
        Assert.Equal(902UL, ExtractMetadataUlong(current.MetadataJson, "DiscordMessageId"));
        Assert.Equal(2, discord.Sends);
        Assert.Equal(0, discord.OldEdits);

        discord.Responses.Clear();
        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", RecoveryComponent(322, 900),
            ["promo", "approve", candidate.Id.ToString()]);
        Assert.Equal(ReviewCases.Stale, Assert.Single(discord.Responses));
        Assert.Equal(PromotionStatus.PENDING, (await db.PromotionCandidates.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(0, wom.Writes);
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
        public Func<Task>? DuringRead { get; set; }
        public bool LoseSendResponse { get; set; }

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

        private async Task<IMessage> Read(ulong channel, ulong id)
        {
            Lookups++;
            if (id == 900)
            {
                if (State is "sdk-null" or "sdk-null-here") return null!;
                if (State == "timeout") throw new TimeoutException();
                if (State == "unknown-channel") throw new Discord.Net.HttpException(HttpStatusCode.NotFound, null!, DiscordErrorCode.UnknownChannel);
                if (State == "gone") throw new Discord.Net.HttpException(HttpStatusCode.NotFound, null!, DiscordErrorCode.UnknownMessage);
                if (State is not ("live" or "wrong-author")) throw Denied();
            }
            if (id == 901 && State == "readback-refused") throw Denied();
            if (DuringRead is not null) await DuringRead();
            return Message(channel, id);
        }

        private async Task<IUserMessage> SendAsync(ulong channel, object?[] args)
        {
            Sends++;
            Assert.Equal(321UL, channel);
            Controls = args[6] is MessageComponent components
                ? components.Components.SelectMany(FlattenComponentTree).Select(x => x.CustomId).ToArray() : [];
            if (State == "send-refused") throw Denied();
            if (State == "lost-send" || LoseSendResponse) throw new TimeoutException();
            if (DuringSend is not null) await DuringSend();
            return Message(channel, (ulong)(900 + Sends));
        }

        private IUserMessage Message(ulong channel, ulong id) => RankProxy.Create<IUserMessage>((method, args) =>
        {
            switch (method)
            {
                case "get_Id": return id;
                case "get_Channel": return Channel(channel);
                case "get_Embeds": return Array.Empty<IEmbed>();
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
