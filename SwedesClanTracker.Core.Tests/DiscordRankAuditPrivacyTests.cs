using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Discord;
using Discord.Net.Rest;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public sealed class DiscordRankAuditPrivacyTests
{
    [Fact]
    public async Task Invoking_admin_receives_one_private_summary_with_the_original_csv()
    {
        var trace = await DispatchAsync();

        Assert.Equal(2, trace.Packets.Count);
        var defer = trace.Packets[0];
        Assert.Equal((int)InteractionResponseType.DeferredChannelMessageWithSource, defer.GetProperty("type").GetInt32());
        Assert.True(IsPrivate(defer.GetProperty("data")));
        var report = trace.Packets[1];
        Assert.True(IsPrivate(report));
        Assert.Equal("Discord Rank Audit", report.GetProperty("embeds")[0].GetProperty("title").GetString());
        Assert.Matches(@"^discord-rank-audit-\d{8}-\d{6}\.csv$", trace.FileName);
        Assert.Equal(trace.FileName, Assert.Single(report.GetProperty("attachments").EnumerateArray()).GetProperty("filename").GetString());
        Assert.StartsWith("Verdict,Username,Database Rank,Expected Role,", trace.Csv);
        Assert.Contains("\"SkippedRecruit\",\"Fixture\",\"Recruit\"", trace.Csv);
        Assert.Equal(["DISCORD_SLASH_COMMAND_USED", "DISCORD_INTERACTION_RESPONSE_DELETE_SCHEDULED"], trace.Events);
    }

    [Theory]
    [InlineData(0, true)]   // No admin role configured
    [InlineData(992, true)] // Member holds a different role
    [InlineData(991, false)] // Non-guild user
    public async Task Denied_request_gets_only_a_private_denial(int configuredRole, bool member)
    {
        var trace = await DispatchAsync(configuredRole: (ulong)configuredRole, member: member);

        var denial = Assert.Single(trace.Packets).GetProperty("data");
        Assert.True(IsPrivate(denial));
        Assert.Contains("admin Discord role", denial.GetProperty("content").GetString());
        Assert.Null(trace.Csv);
        Assert.Equal(["DISCORD_SLASH_COMMAND_USED"], trace.Events);
    }

    [Theory]
    [InlineData(991)] // Admin
    [InlineData(992)] // Denied member
    public async Task Previously_acknowledged_interaction_never_inherits_a_potentially_public_deferral(int configuredRole)
    {
        var trace = await DispatchAsync(configuredRole: (ulong)configuredRole, scenario: Scenario.PublicDeferral);

        Assert.Empty(trace.Packets);
        Assert.Null(trace.Csv);
        Assert.Equal(["DISCORD_SLASH_COMMAND_USED"], trace.Events);
        Assert.Equal((true, configuredRole == 991), trace.Decision);
    }

    [Theory]
    [InlineData(991, InteractionResponseType.DeferredChannelMessageWithSource)]
    [InlineData(992, InteractionResponseType.ChannelMessageWithSource)]
    public async Task Lost_acknowledgement_never_sends_a_followup(int configuredRole, InteractionResponseType expected)
    {
        var trace = await DispatchAsync(configuredRole: (ulong)configuredRole, scenario: Scenario.LostAcknowledgement);

        var request = Assert.Single(trace.Packets);
        Assert.Equal((int)expected, request.GetProperty("type").GetInt32());
        Assert.True(IsPrivate(request.GetProperty("data")));
        Assert.Equal(1, trace.FirstDatabaseUse?.Packets);
        Assert.Equal((true, configuredRole == 991), trace.Decision);
        Assert.Null(trace.Csv);
        Assert.Equal(["DISCORD_SLASH_COMMAND_USED"], trace.Events);
    }

    [Fact]
    public async Task Failed_attachment_does_not_fall_back_to_a_public_report()
    {
        var trace = await DispatchAsync(scenario: Scenario.RejectedUpload);

        Assert.Equal(3, trace.Packets.Count);
        Assert.True(IsPrivate(trace.Packets[0].GetProperty("data")));
        Assert.True(IsPrivate(trace.Packets[1]));
        Assert.NotNull(trace.Csv);
        Assert.True(IsPrivate(trace.Packets[2]));
        Assert.Equal("Command failed.", trace.Packets[2].GetProperty("content").GetString());
        Assert.DoesNotContain("Fixture", trace.Packets[2].ToString());
    }

    [Fact]
    public async Task Neighboring_single_player_rank_check_still_uses_the_channel()
    {
        var trace = await DispatchAsync(name: "discord-rank-check");

        Assert.Equal(2, trace.Packets.Count);
        Assert.False(IsPrivate(trace.Packets[0].GetProperty("data")));
        Assert.False(IsPrivate(trace.Packets[1]));
        Assert.Equal("Discord Rank Check: Fixture", trace.Packets[1].GetProperty("embeds")[0].GetProperty("title").GetString());
        Assert.Null(trace.Csv);
        Assert.Equal(["DISCORD_SLASH_COMMAND_USED", "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED"], trace.Events);
    }

    [Theory]
    [InlineData("discord-rank-audit", 991, true, true, true)]
    [InlineData("discord-rank-audit", 992, true, false, true)]
    [InlineData("discord-rank-check", 991, true, true, false)]
    [InlineData("rank-conditions", 992, false, true, true)]
    [InlineData("wom-cache-refresh", 991, true, true, true)]
    [InlineData("wom-cache-refresh", 992, true, false, true)]
    public async Task Initial_response_precedes_database_access_and_slow_audit_is_awaited(
        string name, int configuredRole, bool adminLocked, bool allowed, bool ephemeral)
    {
        var saving = new TaskCompletionSource<Recorder>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatch = DispatchAsync(name, (ulong)configuredRole, onAuditSave: (trace, ct) =>
        {
            saving.TrySetResult(trace);
            return release.Task.WaitAsync(ct);
        });

        Recorder completed;
        try
        {
            var pending = await saving.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal((true, 1), pending.FirstDatabaseUse);
            var callback = Assert.Single(pending.Packets);
            var response = allowed ? InteractionResponseType.DeferredChannelMessageWithSource : InteractionResponseType.ChannelMessageWithSource;
            Assert.Equal((int)response, callback.GetProperty("type").GetInt32());
            Assert.Equal(ephemeral, IsPrivate(callback.GetProperty("data")));
            Assert.False(dispatch.IsCompleted);
            Assert.Empty(pending.Wom.Calls);
            Assert.Null(pending.Csv);
        }
        finally
        {
            release.TrySetResult();
            completed = await dispatch;
        }

        Assert.Equal((adminLocked, allowed), completed.Decision);
        Assert.Equal(allowed ? 2 : 1, completed.Packets.Count);
        if (allowed && name == "wom-cache-refresh")
            Assert.Equal(["invalidate", "read"], completed.Wom.Calls);
        else
            Assert.Empty(completed.Wom.Calls);
    }

    [Theory]
    [InlineData(991)]
    [InlineData(992)]
    public async Task Lost_callback_still_records_permission_but_cannot_refresh_WOM(int configuredRole)
    {
        var trace = await DispatchAsync("wom-cache-refresh", (ulong)configuredRole, scenario: Scenario.LostAcknowledgement);

        Assert.Single(trace.Packets);
        Assert.Equal(1, trace.FirstDatabaseUse?.Packets);
        Assert.Equal((true, configuredRole == 991), trace.Decision);
        Assert.Equal(["DISCORD_SLASH_COMMAND_USED"], trace.Events);
        Assert.Empty(trace.Wom.Calls);
    }

    [Theory]
    [InlineData(991)]
    [InlineData(992)]
    public async Task Already_responded_ordinary_command_only_sends_its_existing_followup(int configuredRole)
    {
        var trace = await DispatchAsync("discord-rank-check", (ulong)configuredRole, scenario: Scenario.PublicDeferral);

        var followup = Assert.Single(trace.Packets);
        Assert.False(followup.TryGetProperty("type", out _));
        Assert.Equal((true, configuredRole == 991), trace.Decision);
        if (configuredRole == 991)
            Assert.Equal("Discord Rank Check: Fixture", followup.GetProperty("embeds")[0].GetProperty("title").GetString());
        else
            Assert.Contains("admin Discord role", followup.GetProperty("content").GetString());
    }

    [Theory]
    [InlineData(991)]
    [InlineData(992)]
    public async Task Failing_audit_does_not_change_permissions_or_duplicate_the_response(int configuredRole)
    {
        var attempts = 0;
        var trace = await DispatchAsync("wom-cache-refresh", (ulong)configuredRole, onAuditSave: (_, _) =>
        {
            attempts++;
            throw new InvalidOperationException("Synthetic audit failure.");
        });

        Assert.Equal(1, attempts);
        Assert.Null(trace.Decision);
        Assert.True(IsPrivate(trace.Packets[0].GetProperty("data")));
        if (configuredRole == 991)
        {
            Assert.Equal(["invalidate", "read"], trace.Wom.Calls);
            Assert.Equal(2, trace.Packets.Count);
            Assert.Contains("cache refreshed", trace.Packets[1].GetProperty("content").GetString());
        }
        else
        {
            Assert.Empty(trace.Wom.Calls);
            Assert.Contains("admin Discord role", Assert.Single(trace.Packets).GetProperty("data").GetProperty("content").GetString());
        }
    }

    [Fact]
    public async Task Audit_timeout_does_not_cancel_or_publish_the_private_rank_report()
    {
        CancellationToken auditToken = default;
        var trace = await DispatchAsync(onAuditSave: (_, ct) =>
        {
            auditToken = ct;
            return ct.CanBeCanceled ? Task.Delay(TimeSpan.FromSeconds(8), ct) : Task.CompletedTask;
        });

        Assert.True(auditToken.IsCancellationRequested);
        Assert.Equal(["DISCORD_INTERACTION_RESPONSE_DELETE_SCHEDULED"], trace.Events);
        Assert.Equal(2, trace.Packets.Count);
        Assert.True(IsPrivate(trace.Packets[0].GetProperty("data")));
        Assert.True(IsPrivate(trace.Packets[1]));
        Assert.NotNull(trace.Csv);
    }

    [Theory]
    [InlineData(" meMber ", "captain", true)]
    [InlineData("Member", "brassican", true)]
    [InlineData("Imp", "commander", false)]
    [InlineData("Member", "imp", false)]
    [InlineData("Goblin", "commander", false)]
    [InlineData("unknown", "captain", false)]
    [InlineData(null, "captain", false)]
    [InlineData("offline", "captain", false)]
    [InlineData("Brassican", "captain", true)]
    [InlineData("Commander", "imp", true)]
    public async Task Manual_role_command_cannot_override_a_protected_WOM_role(string? current, string target, bool allowed)
    {
        var trace = await DispatchAsync("wom-role-update", current: current, target: target);
        Assert.Equal((true, true), trace.Decision);
        Assert.Equal(allowed ? ["fresh", $"put:{target}"] : new[] { "fresh" }, trace.Wom.Calls);
        var embed = trace.Packets[1].GetProperty("embeds")[0];
        Assert.Equal(allowed ? "WiseOldMan Role Update Completed" : "WiseOldMan Role Update Failed", embed.GetProperty("title").GetString());
        var audit = trace.RoleAudit!.Value;
        Assert.Equal(allowed, audit.GetProperty("Success").GetBoolean());
        Assert.Equal(allowed ? target : null, audit.GetProperty("UpdatedRole").GetString());
    }

    [Fact]
    public async Task Help_fits_in_one_discord_message()
    {
        var trace = await DispatchAsync("help");
        var text = trace.Packets[1].GetProperty("embeds")[0].GetProperty("description").GetString()!;
        Assert.Contains("**/outside <players>**", text);
        Assert.Contains("**/outside-list**", text);
        Assert.Contains("**/plugin-check**", text);
        Assert.InRange(text.Length, 1, EmbedBuilder.MaxDescriptionLength);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Outside_command_is_for_admins(bool member)
    {
        var trace = await DispatchAsync("outside", member: member);
        Assert.Equal((true, member), trace.Decision);
        Assert.Equal(member ? "`Fixture` will be marked as outside the in-game clan in a moment. The new Always Included list follows." : null,
            member ? trace.Packets[1].GetProperty("content").GetString() : null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Outside_list_command_is_for_admins_and_its_public_reply_is_deleted(bool member)
    {
        var trace = await DispatchAsync("outside-list", member: member);
        Assert.Equal((true, member), trace.Decision);
        // A refusal is only for the person who tried.
        Assert.Equal(!member, IsPrivate(trace.Packets[0].GetProperty("data")));
        if (!member)
        {
            Assert.DoesNotContain("Always Included", Assert.Single(trace.Packets).ToString());
            return;
        }
        Assert.False(IsPrivate(trace.Packets[1]));
        Assert.Equal("Always Included list", trace.Packets[1].GetProperty("embeds")[0].GetProperty("title").GetString());
        Assert.Contains("DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED", trace.Events);
        // Everyone in the channel can read it, but nobody is notified.
        Assert.True(!trace.Packets[1].TryGetProperty("content", out var content) || string.IsNullOrEmpty(content.GetString()));
        Assert.DoesNotContain("@", trace.Packets[1].GetProperty("embeds").ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Plugin_check_command_is_for_admins(bool member)
    {
        var trace = await DispatchAsync("plugin-check", member: member);
        Assert.Equal((true, member), trace.Decision);
        Assert.Equal(member ? "Wise Old Man didn't say how much XP the members have. Try again later." : null,
            member ? trace.Packets[1].GetProperty("content").GetString() : null);
    }

    [Fact]
    public async Task Manual_role_command_rejects_Member_as_a_target_before_reading_the_roster()
    {
        var trace = await DispatchAsync("wom-role-update", current: "Brassican", target: "member");
        Assert.Empty(trace.Wom.Calls);
        Assert.Null(trace.RoleAudit);
        Assert.Equal("WiseOldMan Role Update Failed", trace.Packets[1].GetProperty("embeds")[0].GetProperty("title").GetString());
    }

    [Fact]
    public async Task Manual_role_command_refuses_ambiguous_names_but_allows_a_unique_untracked_WOM_member()
    {
        var ambiguous = await DispatchAsync("wom-role-update", current: "Brassican", identity: "duplicate");
        Assert.Empty(ambiguous.Wom.Calls);
        Assert.False(ambiguous.RoleAudit!.Value.GetProperty("Success").GetBoolean());
        Assert.Equal(0, ambiguous.RoleAudit!.Value.GetProperty("TrackerSubjectId").GetInt32());
        var untracked = await DispatchAsync("wom-role-update", current: "Brassican", identity: "untracked");
        Assert.Equal(["fresh", "put:captain"], untracked.Wom.Calls);
        Assert.True(untracked.RoleAudit!.Value.GetProperty("Success").GetBoolean());
    }

    [Theory]
    [InlineData("temple-destination")]
    [InlineData("merge-destination")]
    public async Task Manual_role_command_cannot_write_an_untracked_reserved_name(string reservation)
    {
        var trace = await DispatchAsync("wom-role-update", current: "Brassican", identity: reservation);
        Assert.Empty(trace.Wom.Calls);
        Assert.False(trace.RoleAudit!.Value.GetProperty("Success").GetBoolean());
    }

    [Theory]
    [InlineData("posted-tracked", false)]
    [InlineData("posted-untracked", false)]
    [InlineData("posted-other-review", true)]
    public async Task Manual_role_command_honors_the_matching_merge_post_by_WOM_alias(string reservation, bool allowed)
    {
        var trace = await DispatchAsync("wom-role-update", current: "Brassican", identity: reservation);
        Assert.Equal(allowed ? ["fresh", "put:captain"] : Array.Empty<string>(), trace.Wom.Calls);
        Assert.Equal(allowed, trace.RoleAudit!.Value.GetProperty("Success").GetBoolean());
    }

    [Fact]
    public async Task Manual_role_command_audits_the_proven_tracker_owner_not_the_fallback_anchor()
    {
        var trace = await DispatchAsync("wom-role-update", current: "Brassican", identity: "owner-alias");
        Assert.Equal(["fresh", "put:captain"], trace.Wom.Calls);
        Assert.Equal(2, trace.RoleAuditPlayerId);
        Assert.Equal(2, trace.RoleAudit!.Value.GetProperty("TrackerSubjectId").GetInt32());
        Assert.Equal("Test_Player", trace.RoleAudit!.Value.GetProperty("Player").GetString());
    }

    [Theory]
    [InlineData("open-attempt", false)]
    [InlineData("open-alias", false)]
    [InlineData("reconciled", true)]
    [InlineData("resolved", true)]
    public async Task Manual_role_command_cannot_bypass_an_unresolved_promotion(string attempt, bool allowed)
    {
        var trace = await DispatchAsync("wom-role-update", current: attempt == "reconciled" ? "Commander" : "Brassican", identity: attempt);
        if (attempt == "reconciled") Assert.Equal(["fresh", "fresh", "put:captain"], trace.Wom.Calls);
        Assert.Equal(allowed, trace.Wom.Calls.Contains("put:captain"));
        var audit = trace.RoleAudit!.Value;
        Assert.Equal(allowed, audit.GetProperty("Success").GetBoolean());
        if (!allowed) Assert.Contains("promotion", audit.GetProperty("Details").GetString());
    }

    private static bool IsPrivate(JsonElement payload) =>
        payload.TryGetProperty("flags", out var flags) && (flags.GetInt32() & (int)MessageFlags.Ephemeral) != 0;

    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;

    private enum Scenario { Normal, PublicDeferral, LostAcknowledgement, RejectedUpload }

    private static async Task<Recorder> DispatchAsync(
        string name = "discord-rank-audit", ulong configuredRole = 991, bool member = true, Scenario scenario = Scenario.Normal,
        Func<Recorder, CancellationToken, Task>? onAuditSave = null, string? current = null, string target = "captain",
        string identity = "unique")
    {
        var recorder = new Recorder(scenario);
        recorder.Wom.Current = current;
        SocketSlashCommand? command = null;
        var database = Guid.NewGuid().ToString();
        await using var services = new ServiceCollection()
            .AddSingleton<IWiseOldManClient>(recorder.Wom)
            .AddDbContext<TrackerDbContext>(o =>
            {
                o.UseInMemoryDatabase(database);
                if (command is null) return; // Fixture setup, not the dispatch.
                recorder.FirstDatabaseUse ??= (command.HasResponded, recorder.Packets.Count);
                if (onAuditSave is not null)
                    o.AddInterceptors(new ObserveAudit(ct => onAuditSave(recorder, ct)));
            })
            .BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        bool posted = identity?.StartsWith("posted-", StringComparison.Ordinal) == true;
        var useAnchor = posted || identity is "untracked" or "open-alias" or "temple-destination" or "merge-destination" or "owner-alias";
        db.Players.Add(new Player { Username = useAnchor ? "Anchor" : "Fixture", CurrentRank = "Recruit", Status = PlayerStatus.ACTIVE });
        if (identity == "owner-alias" || posted)
        {
            if (identity != "posted-untracked")
                db.Players.Add(new Player { Username = "Test_Player", Status = PlayerStatus.ACTIVE });
            recorder.Wom.ExpectedName = "Test Player";
        }
        if (identity == "duplicate") db.Players.Add(new Player { Username = "fixture", Status = PlayerStatus.ACTIVE });
        await db.SaveChangesAsync();
        if (posted)
        {
            var owner = await db.Players.SingleAsync(x => x.Username == "Anchor");
            var merge = new LifecycleEvent { PlayerId = owner.Id, EventType = "MERGE_ACTION_REQUIRED" };
            db.Add(merge);
            await db.SaveChangesAsync();
            void Post(int id, string previous, int age) => db.Add(new LifecycleEvent
            {
                PlayerId = owner.Id, EventType = "MERGE_DISCORD_POSTED", Status = "DONE",
                MetadataJson = JsonUtil.Serialize(new { RequiredEventId = id, SuggestedPrevious = previous }),
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-age)
            });
            var unrelated = identity == "posted-other-review";
            Post(merge.Id, unrelated ? "Other" : "Test-Player", 2);
            Post(merge.Id + 1, unrelated ? "Test-Player" : "Other", 1);
            await db.SaveChangesAsync();
        }
        if (identity is "temple-destination" or "merge-destination")
        {
            var previous = await db.Players.SingleAsync();
            db.Add(new LifecycleEvent
            {
                PlayerId = previous.Id,
                EventType = identity == "temple-destination" ? TempleNameChangeReviewEventTypes.Required : "MERGE_ACTION_REQUIRED",
                MetadataJson = identity == "temple-destination"
                    ? JsonUtil.Serialize(new { PreviousPlayerId = previous.Id, PreviousUsername = previous.Username, NewUsername = "Fixture", WomOnlyEventId = 99 })
                    : JsonUtil.Serialize(new { NewPlayer = "Fixture", SuggestedPrevious = previous.Username })
            });
            await db.SaveChangesAsync();
        }
        if (identity is "open-attempt" or "open-alias" or "resolved" or "reconciled")
        {
            var ownerId = identity == "open-alias" ? 99 : (await db.Players.SingleAsync()).Id;
            db.Add(new LifecycleEvent
            {
                PlayerId = ownerId, EventType = "PROMOTION_WOM_WRITE_ATTEMPT",
                Status = identity == "resolved" ? "DONE" : "OPEN",
                MetadataJson = JsonUtil.Serialize(new
                {
                    CandidateId = 123, PlayerId = ownerId, Player = identity == "open-alias" ? "fixture-" : "Fixture",
                    OldRank = "Brassican", RequestedRole = identity == "reconciled" ? "Commander" : "General", Outcome = "Unknown"
                })
            });
            await db.SaveChangesAsync();
        }

        if (identity == "reconciled")
        {
            var recovery = new PromotionWomRecovery(db, recorder.Wom);
            var review = Assert.Single(await recovery.ListAsync(default));
            Assert.True((await recovery.ReconcileAsync(review.AttemptId, review.ReviewVersion!, "operator", default)).Reconciled);
        }
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var worker = new DiscordPromotionBotWorker(
            scopes, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WiseOldMan:GroupId"] = "883", ["WiseOldMan:VerificationCode"] = "test-only"
            }).Build(), null!, new TempleRosterCache(), new PlayerUpdateQueue(),
            new AppStatusReporter(scopes, NullLogger<AppStatusReporter>.Instance),
            NullLogger<DiscordPromotionBotWorker>.Instance);
        typeof(DiscordPromotionBotWorker).GetField("_options", Instance)!.SetValue(worker,
            new DiscordBotOptions { GuildId = 123, ChannelId = 456, AdminRoleId = configuredRole });
        using var client = new DiscordSocketClient(new DiscordSocketConfig { RestClientProvider = _ => recorder });
        // No gateway connection: only the local IRestClient recorder is installed.
        await client.LoginAsync(TokenType.Bot, "fixture-only");
        command = CreateCommand(client, name, member, target, recorder.Wom.ExpectedName);
        Assert.Equal(456UL, command.ChannelId);
        if (scenario == Scenario.PublicDeferral)
        {
            await command.DeferAsync(ephemeral: false);
            recorder.Packets.Clear();
        }
        var dispatch = typeof(DiscordPromotionBotWorker).GetMethod("HandleSlashCommandAsync", Instance)!;
        await (Task)dispatch.Invoke(worker, [command])!;
        if (identity == "reconciled")
            Assert.Equal("DONE", (await db.LifecycleEvents.AsNoTracking()
                .SingleAsync(e => e.EventType == PromotionWomRecovery.ReconciledEvent)).Status);
        Assert.All(recorder.Endpoints, endpoint =>
        {
            Assert.Contains("/synthetic-interaction", endpoint);
            Assert.DoesNotContain("channels/", endpoint);
        });
        var events = await db.LifecycleEvents.OrderBy(x => x.Id).ToArrayAsync();
        recorder.Events = events.Select(x => x.EventType).ToArray();
        if (events.SingleOrDefault(x => x.EventType == "WOM_ROLE_UPDATE_APPLIED") is { } roleAudit)
        {
            recorder.RoleAudit = System.Text.Json.JsonSerializer.Deserialize<JsonElement>(roleAudit.MetadataJson);
            recorder.RoleAuditPlayerId = roleAudit.PlayerId;
        }
        if (events.SingleOrDefault(x => x.EventType == "DISCORD_SLASH_COMMAND_USED") is { } audit)
        {
            using var metadata = JsonDocument.Parse(audit.MetadataJson);
            var root = metadata.RootElement;
            Assert.Equal(name, root.GetProperty("Command").GetString());
            recorder.Decision = (root.GetProperty("AdminLocked").GetBoolean(), root.GetProperty("Allowed").GetBoolean());
        }
        return recorder;
    }

    internal static DiscordSocketClient CreateOfflineClient() =>
        new(new DiscordSocketConfig { RestClientProvider = _ => new Recorder(Scenario.Normal) });

    // For a command that keeps working after it has answered.
    internal static async Task<(IReadOnlyList<JsonElement> Packets, IReadOnlyList<string> Endpoints)> DispatchOnWorkerAsync(
        DiscordPromotionBotWorker worker, string name, Func<Func<IReadOnlyList<JsonElement>>, Task>? afterwards = null)
    {
        var recorder = new Recorder(Scenario.Normal) { NextId = 1000 };
        using var client = new DiscordSocketClient(new DiscordSocketConfig { RestClientProvider = _ => recorder });
        await client.LoginAsync(TokenType.Bot, "fixture-only");
        await (Task)typeof(DiscordPromotionBotWorker).GetMethod("HandleSlashCommandAsync", Instance)!
            .Invoke(worker, [CreateCommand(client, name, true, "", "Fixture")])!;
        if (afterwards is not null) await afterwards(() => recorder.Packets);
        Assert.All(recorder.Endpoints.Where(x => !x.StartsWith("DELETE")), endpoint => Assert.Contains("/synthetic-interaction", endpoint));
        return (recorder.Packets, recorder.Endpoints);
    }

    internal static async Task<string> DispatchRequeueAsync(
        DiscordPromotionBotWorker worker, string player, string? code = null, bool admin = true)
    {
        var recorder = new Recorder(Scenario.Normal);
        using var client = new DiscordSocketClient(new DiscordSocketConfig { RestClientProvider = _ => recorder });
        await client.LoginAsync(TokenType.Bot, "fixture-only");
        var command = CreateCommand(client, "requeue-review-card", admin, code ?? "", player);
        var dispatch = typeof(DiscordPromotionBotWorker).GetMethod("HandleSlashCommandAsync", Instance)!;
        await (Task)dispatch.Invoke(worker, [command])!;
        Assert.All(recorder.Endpoints, endpoint => Assert.Contains("/synthetic-interaction", endpoint));
        var acknowledgement = recorder.Packets[0];
        Assert.True(IsPrivate(acknowledgement.GetProperty("data")));
        if (!admin) return Assert.Single(recorder.Packets).GetProperty("data").GetProperty("content").GetString()!;
        Assert.Equal((int)InteractionResponseType.DeferredChannelMessageWithSource, acknowledgement.GetProperty("type").GetInt32());
        Assert.Equal(2, recorder.Packets.Count);
        Assert.True(IsPrivate(recorder.Packets[1]));
        return recorder.Packets[1].GetProperty("content").GetString()!;
    }

    // Discord.Net's gateway entities have internal constructors. Feed their real command parser
    // a synthetic payload so we test the slash dispatcher, role gate and serialized REST flags together.
    private static SocketSlashCommand CreateCommand(DiscordSocketClient client, string name, bool member, string target, string player)
    {
        static object New(Type type, params object[] args) =>
            Activator.CreateInstance(type, Instance, null, args, null)!;
        var global = (SocketUser)New(typeof(SocketUser).Assembly.GetType("Discord.WebSocket.SocketGlobalUser")!, client, 777UL);
        global.GetType().GetProperty("Username")!.SetValue(global, "TestInvoker");
        SocketUser user = global;
        SocketTextChannel? channel = null;
        if (member)
        {
            var guild = (SocketGuild)New(typeof(SocketGuild), client, 123UL);
            channel = (SocketTextChannel)New(typeof(SocketTextChannel), client, 456UL, guild);
            var roles = new ConcurrentDictionary<ulong, SocketRole> { [991] = (SocketRole)New(typeof(SocketRole), guild, 991UL) };
            typeof(SocketGuild).GetField("_roles", Instance)!.SetValue(guild, roles);
            user = (SocketGuildUser)New(typeof(SocketGuildUser), guild, global);
            typeof(SocketGuildUser).GetField("_roleIds", Instance)!.SetValue(user, ImmutableArray.Create(991UL));
        }

        var create = typeof(SocketSlashCommand).GetMethod("Create", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)!;
        var options = name switch
        {
            "discord-rank-check" => """[{"name":"player","type":3,"value":"Fixture"}]""",
            "outside" => """[{"name":"players","type":3,"value":"fixture"}]""",
            "wom-role-update" => $$"""[{"name":"player","type":3,"value":"{{player}}"},{"name":"rank","type":3,"value":"{{target}}"}]""",
            "requeue-review-card" when target.Length == 0 => $$"""[{"name":"player","type":3,"value":"{{player}}"}]""",
            "requeue-review-card" => $$"""[{"name":"player","type":3,"value":"{{player}}"},{"name":"replace","type":3,"value":"{{target}}"}]""",
            _ => "[]"
        };
        var json = $$"""
            {"id":"{{SnowflakeUtils.ToSnowflake(DateTimeOffset.UtcNow)}}","application_id":"888","type":2,
             "token":"synthetic-interaction","version":1,"channel_id":"456","guild_id":"123",
             "channel":{"id":"456","type":0,"name":"fixture","guild_id":"123"},
             "data":{"id":"987","name":"{{name}}","type":1,"options":{{options}} },"entitlements":[],"authorizing_integration_owners":{} }
            """;
        var api = typeof(DiscordSocketClient).GetProperty("ApiClient", Instance | BindingFlags.DeclaredOnly)!.GetValue(client)!;
        var serializer = (Newtonsoft.Json.JsonSerializer)api.GetType().GetProperty("Serializer", Instance)!.GetValue(api)!;
        using var reader = new JsonTextReader(new StringReader(json));
        var data = serializer.Deserialize(reader, create.GetParameters()[1].ParameterType);
        return (SocketSlashCommand)create.Invoke(null, [client, data, channel, user])!;
    }

    private sealed class ObserveAudit(Func<CancellationToken, Task> onSave) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<LifecycleEvent>()
                .Any(x => x.State == EntityState.Added && x.Entity.EventType == "DISCORD_SLASH_COMMAND_USED"))
                await onSave(cancellationToken);
            return result;
        }
    }

    private sealed class WomRecorder : IWiseOldManClient
    {
        public List<string> Calls { get; } = [];

        public Task InvalidateCacheAsync(CancellationToken ct)
        {
            Calls.Add("invalidate");
            return Task.CompletedTask;
        }

        public Task<IReadOnlyDictionary<string, string>> GetMemberRolesAsync(CancellationToken ct)
        {
            Calls.Add("read");
            return Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());
        }

        public Task<string?> GetMemberRoleAsync(string username, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> IsImpAccountAsync(string username, CancellationToken ct) => throw new NotSupportedException();
        public string? Current { get; set; }
        public string ExpectedName { get; set; } = "Fixture";
        public Task<string?> GetMemberRoleFreshAsync(string username, CancellationToken ct)
        {
            Assert.Equal(ExpectedName, username);
            Calls.Add("fresh");
            return Current == "offline" ? throw new HttpRequestException() : Task.FromResult(Current);
        }

        public Task<WomRoleUpdateResult> UpdateMemberRoleAsync(string username, string role, CancellationToken ct, bool invalidateCache = true)
        {
            Assert.Equal(ExpectedName, username);
            Calls.Add($"put:{role}");
            return Task.FromResult(new WomRoleUpdateResult(true, 200, "ok", role, null, username));
        }
        public Task<(bool Success, string Details)> RemoveMemberAsync(string username, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Recorder(Scenario scenario) : IRestClient
    {
        public List<JsonElement> Packets { get; } = [];
        public List<string> Endpoints { get; } = [];
        public string? Csv { get; private set; }
        public string? FileName { get; private set; }
        public string[] Events { get; set; } = [];
        public WomRecorder Wom { get; } = new();
        public JsonElement? RoleAudit { get; set; }
        public int? RoleAuditPlayerId { get; set; }
        public (bool Responded, int Packets)? FirstDatabaseUse { get; set; }
        public (bool AdminLocked, bool Allowed)? Decision { get; set; }
        // Gives every message its own id, for tests that need to tell them apart.
        public int? NextId { get; set; }

        public void SetHeader(string key, string value) { }
        public void SetCancelToken(CancellationToken cancelToken) { }
        public void Dispose() { }

        public Task<RestResponse> SendAsync(string method, string endpoint, CancellationToken token, bool headerOnly,
            string reason, IEnumerable<KeyValuePair<string, IEnumerable<string>>> requestHeaders)
        {
            if (method != "DELETE") throw new InvalidOperationException("Unexpected empty request.");
            Endpoints.Add($"{method} {endpoint}");
            return Task.FromResult(new RestResponse(HttpStatusCode.NoContent, [], new MemoryStream()));
        }

        public Task<RestResponse> SendAsync(string method, string endpoint, IReadOnlyDictionary<string, object> parts,
            CancellationToken token, bool headerOnly, string reason, IEnumerable<KeyValuePair<string, IEnumerable<string>>> requestHeaders)
        {
            var file = parts.Single(x => x.Key != "payload_json").Value;
            var stream = (Stream)file.GetType().GetProperty("Stream")!.GetValue(file)!;
            FileName = (string)file.GetType().GetProperty("Filename")!.GetValue(file)!;
            using var reader = new StreamReader(stream, leaveOpen: true);
            Csv = reader.ReadToEnd();
            return SendAsync(method, endpoint, (string)parts["payload_json"], token, headerOnly, reason, requestHeaders);
        }

        public Task<RestResponse> SendAsync(string method, string endpoint, string json, CancellationToken token, bool headerOnly,
            string reason, IEnumerable<KeyValuePair<string, IEnumerable<string>>> requestHeaders)
        {
            Endpoints.Add(endpoint);
            Packets.Add(System.Text.Json.JsonSerializer.Deserialize<JsonElement>(json));
            var status = HttpStatusCode.OK;
            var response = """
                {"id":"333","channel_id":"456","author":{"id":"888","username":"FakeBot","discriminator":"0000","bot":true},
                 "content":"","type":0,"timestamp":"2026-01-01T00:00:00Z","embeds":[],"attachments":[],"mentions":[],"mention_roles":[]}
                """;
            if (NextId is { } id && !endpoint.Contains("/callback"))
            {
                response = response.Replace("\"333\"", $"\"{id}\"");
                NextId = id + 1;
            }
            if (endpoint.Contains("/callback"))
            {
                if (scenario == Scenario.LostAcknowledgement)
                    throw new InvalidOperationException("Synthetic failure after the callback was sent.");
                status = HttpStatusCode.NoContent;
            }
            else if (scenario == Scenario.RejectedUpload && Packets[^1].TryGetProperty("attachments", out _))
            {
                status = HttpStatusCode.BadRequest;
                response = """{"code":50035,"message":"synthetic rejection"}""";
            }
            return Task.FromResult(new RestResponse(status, [], new MemoryStream(Encoding.UTF8.GetBytes(response))));
        }
    }
}
