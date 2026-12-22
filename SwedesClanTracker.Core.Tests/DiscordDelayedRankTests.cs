using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Discord;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SwedesClanTracker.Core;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public sealed partial class DiscordMissingActionBehaviorTests
{
    [Theory]
    [InlineData("fresh")]
    [InlineData("already-correct")]
    [InlineData("higher-role")]
    [InlineData("legacy")]
    [InlineData("wrong-message")]
    [InlineData("reposted")]
    [InlineData("selection-changed")]
    [InlineData("aborted-alias")]
    [InlineData("unchosen-alias")]
    [InlineData("normalized")]
    [InlineData("collapsed-space")]
    [InlineData("new-player-reserved")]
    [InlineData("exact-previous")]
    [InlineData("only-historical")]
    [InlineData("temple-reserved")]
    [InlineData("newer-approval")]
    [InlineData("merge-controlled")]
    [InlineData("inactive")]
    [InlineData("renamed")]
    [InlineData("removed")]
    [InlineData("ambiguous")]
    [InlineData("discord-renamed")]
    [InlineData("newer-rank")]
    [InlineData("changed-during-lookup")]
    [InlineData("add-fails")]
    [InlineData("remove-fails")]
    public async Task Delayed_promotion_rank_requires_the_same_approval_player_member_and_card(string change)
    {
        await using var db = CreateDbContext();
        await using var fixture = new RankFixture(db);
        var candidate = new PromotionCandidate
        {
            Player = fixture.Player, OldRank = "Commander", NewRank = "Captain", Status = PromotionStatus.APPROVED
        };
        db.Add(candidate);
        await db.SaveChangesAsync();
        await fixture.SeedRankIdentityAsync(change);
        var aliases = await (Task<List<string>>)RankWorkerMethod("GetDiscordGuessPlayerNamesAsync")
            .Invoke(fixture.Worker, [db, fixture.Player.Id, fixture.Player.Username, CancellationToken.None])!;
        var guess = DiscordMemberGuessing.Guess(aliases, [fixture.Match]);
        Assert.Equal(DiscordMemberMatchStrength.Exact, Assert.Single(guess.Matches).Strength);
        var post = new LifecycleEvent
        {
            PlayerId = fixture.Player.Id, EventType = "PROMOTION_DISCORD_POSTED", Status = "DONE",
            MetadataJson = (string)RankWorkerMethod("BuildPromotionPostedMetadata").Invoke(null, [candidate.Id, fixture.Player.Id, fixture.Player.Username, 900UL, 321UL, "test", guess])!
        };
        db.AddRange(post, new LifecycleEvent
        {
            PlayerId = fixture.Player.Id, EventType = "PROMOTION_DISCORD_ACTION_APPLIED",
            MetadataJson = JsonUtil.Serialize(new { CandidateId = candidate.Id, Action = "approve", Source = "web" })
        });
        await db.SaveChangesAsync();
        await InvokePrivateAsync(fixture.Worker, "ProcessMessageActionUpdates", CancellationToken.None);
        var buttons = ReadMessageButtons(fixture.State.Message!);
        if (change is "aborted-alias" or "unchosen-alias" or "collapsed-space")
        {
            var manual = Assert.Single(buttons).CustomId;
            Assert.StartsWith("promo:discord-user-select:", manual);
            // Even a replay of the old suggestion route cannot turn the hint into a selection.
            await InvokePrivateAsync(fixture.Worker, "HandlePromotionDiscordSelectionAsync",
                CreateSelectedRankComponent("201", 950), manual.Replace("discord-user-select", "discord-member"));
            Assert.Contains("/discord-rank-review-post", Assert.Single(fixture.Responses));
            Assert.DoesNotContain("DiscordRankActionSelectedUserId", post.MetadataJson);
            Assert.Empty(fixture.Writes);
            return;
        }
        var button = Assert.Single(buttons, x => x.CustomId.StartsWith("promo:discord-rank:")).CustomId;
        Assert.InRange(button.Length, 1, 100);

        if (change == "legacy") button = $"promo:discord-rank:{candidate.Id}";
        if (change == "reposted")
        {
            var data = JsonNode.Parse(post.MetadataJson)!;
            data["DiscordMessageId"] = 901;
            db.Add(new LifecycleEvent
            {
                PlayerId = post.PlayerId, EventType = post.EventType, Status = "DONE",
                MetadataJson = data.ToJsonString(), CreatedAt = DateTimeOffset.UtcNow
            });
        }
        if (change == "selection-changed")
        {
            var data = JsonNode.Parse(post.MetadataJson)!;
            data["DiscordRankActionSelectedUserId"] = 202;
            data["DiscordRankActionSelectionIsCustom"] = true;
            post.MetadataJson = data.ToJsonString();
        }
        fixture.Change(change);
        await fixture.AddReservationAsync(change);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var before = post.MetadataJson;
        Task Click() => InvokeHandlerAsync(fixture.Worker, "ProcessButtonActionAsync",
            CreateComponent(change == "wrong-message" ? 903UL : 900UL), button.Split(':'));
        await Click();

        var applied = await db.LifecycleEvents.AsNoTracking().Where(x => x.EventType == "PROMOTION_DISCORD_RANK_ACTION_APPLIED").ToListAsync();
        var savedPost = await db.LifecycleEvents.AsNoTracking().SingleAsync(x => x.Id == post.Id);
        if (change is "fresh" or "normalized" or "only-historical" or "already-correct")
        {
            Assert.True(LifecycleMetadataMatcher.HasStringProperty(Assert.Single(applied).MetadataJson, "Success", "true"));
            Assert.True(LifecycleMetadataMatcher.HasStringProperty(savedPost.MetadataJson, "DiscordRankActionCompleted", "true"));
            Assert.Equal(change != "already-correct" ? new[] { "+104", "-102" } : [], fixture.Writes);
            Assert.Equal(new ulong[] { 104, 999 }, fixture.RoleIds.Order());
            await Click();
            Assert.Equal(change != "already-correct" ? 2 : 0, fixture.Writes.Count);
            Assert.Single(await db.LifecycleEvents.AsNoTracking().Where(x => x.EventType == "PROMOTION_DISCORD_RANK_ACTION_APPLIED").ToListAsync());
        }
        else if (change is "add-fails" or "remove-fails")
        {
            Assert.Empty(applied);
            Assert.True(LifecycleMetadataMatcher.HasStringProperty(savedPost.MetadataJson, "DiscordRankActionSuccess", "false"));
            Assert.Contains("verify", Assert.Single(fixture.Responses), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(change == "add-fails" ? new[] { "+104" } : ["+104", "-102"], fixture.Writes);
            Assert.Contains(102UL, fixture.RoleIds);
            await Click();
            Assert.Equal(change == "add-fails" ? 1 : 2, fixture.Writes.Count);
        }
        else
        {
            Assert.Empty(fixture.Writes);
            Assert.Single(fixture.Responses);
            Assert.Empty(applied);
            Assert.Equal(before, savedPost.MetadataJson);
            if (change == "higher-role") Assert.Contains("Choose any Discord user", fixture.Responses.Single());
        }
        Assert.Equal(0, fixture.Http.RequestCount);
    }

    [Theory]
    [InlineData("fresh")]
    [InlineData("manual")]
    [InlineData("aborted-alias")]
    [InlineData("unchosen-alias")]
    [InlineData("normalized")]
    [InlineData("collapsed-space")]
    [InlineData("new-player-reserved")]
    [InlineData("exact-previous")]
    [InlineData("only-historical")]
    [InlineData("temple-reserved")]
    [InlineData("manual-remap")]
    [InlineData("manual-stale")]
    [InlineData("merge-controlled")]
    [InlineData("inactive")]
    [InlineData("legacy")]
    [InlineData("higher-role")]
    [InlineData("already-correct")]
    [InlineData("newer-rank")]
    [InlineData("changed-during-lookup")]
    [InlineData("renamed")]
    [InlineData("removed")]
    [InlineData("ambiguous")]
    [InlineData("discord-renamed")]
    [InlineData("ignored")]
    [InlineData("add-fails")]
    [InlineData("remove-fails")]
    public async Task Delayed_rank_audit_checks_the_original_suggestion_and_preserves_a_manual_choice(string change)
    {
        await using var db = CreateDbContext();
        await using var fixture = new RankFixture(db);
        await db.SaveChangesAsync();
        await fixture.SeedRankIdentityAsync(change);
        if (change == "ignored") fixture.RoleIds = [105, 999];
        var player = fixture.Player;
        var card = await (Task<DiscordRankAuditResult>)RankWorkerMethod("CheckDiscordRankForPlayerAsync").Invoke(fixture.Worker,
            [db, new DiscordRankAuditPlayer(player.Id, player.Username, player.CurrentRank, player.Status),
                new[] { fixture.Match }, CancellationToken.None])!;
        Assert.Equal("WrongRankRole", card.Verdict);
        var controls = (MessageComponent)RankWorkerMethod("BuildDiscordRankReviewComponents").Invoke(fixture.Worker, [card])!;
        var manual = change is "manual" or "manual-stale" or "manual-remap";
        var id = Assert.Single(controls.Components.SelectMany(FlattenComponentTree),
            x => x.CustomId.StartsWith(manual ? "drankreview:manual:" : "drankreview:accept:")).CustomId;
        Assert.InRange(id.Length, 1, 100);
        if (change == "legacy") id = "drankreview:accept:201:Captain";
        fixture.Change(change);
        await fixture.AddReservationAsync(change);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        if (manual)
        {
            var component = CreateSelectedRankComponent("Brassican");
            await InvokePrivateAsync(fixture.Worker, "HandleDiscordRankReviewManualSelectAsync", component, id);
        }
        else
        {
            await InvokeHandlerAsync(fixture.Worker, "ProcessButtonActionAsync", CreateComponent(), id.Split(':'));
        }
        var response = Assert.Single(fixture.Responses);
        if (change is "fresh" or "manual" or "normalized" or "only-historical")
        {
            var target = change == "manual" ? 101UL : 104UL;
            Assert.Equal(new[] { $"+{target}", "-102" }, fixture.Writes);
            Assert.Equal(new[] { target, 999UL }, fixture.RoleIds.Order());
        }
        else if (change is "add-fails" or "remove-fails")
        {
            Assert.Equal(change == "add-fails" ? new[] { "+104" } : ["+104", "-102"], fixture.Writes);
            Assert.Contains(102UL, fixture.RoleIds);
            Assert.Contains("verify", response, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            Assert.Empty(fixture.Writes);
        }
        Assert.Equal(0, fixture.Http.RequestCount);
    }

    private static async Task<LifecycleEvent> ApproveDiscordRankAsync(
        TrackerDbContext db, RankFixture fixture, string path)
    {
        var player = fixture.Player;
        player.CurrentRank = "Commander";
        player.EligibleRank = "Captain";
        player.Snapshots.Add(new PlayerSnapshot { TotalLevel = 2200, Ehb = 1000, Timestamp = DateTimeOffset.UtcNow });
        var candidate = new PromotionCandidate
        {
            Player = player, OldRank = player.CurrentRank, NewRank = player.EligibleRank,
            CandidateType = PromotionCandidateType.wom_already_at_new_rank, WomRoleAtEvaluation = "Captain"
        };
        db.Add(candidate);
        await db.SaveChangesAsync();
        if (path is "custom" or "near-match") fixture.Change("near-match");
        if (path is "ambiguous" or "missing-mapping" or "missing-role" or "missing-member" or "duplicate-mapping") fixture.Change(path);
        var guess = DiscordMemberGuessing.Guess([player.Username], path == "duplicate-at-post"
            ? new[] { fixture.Match, fixture.Match with { UserId = 202 } } : [fixture.Match]);
        var post = new LifecycleEvent
        {
            PlayerId = player.Id, EventType = "PROMOTION_DISCORD_POSTED", Status = "DONE",
            MetadataJson = (string)RankWorkerMethod("BuildPromotionPostedMetadata")
                .Invoke(null, [candidate.Id, player.Id, player.Username, 900UL, 321UL, "test", guess])!
        };
        if (path == "legacy-receipt")
        {
            var data = JsonNode.Parse(post.MetadataJson)!.AsObject();
            data.Remove("PostedPlayerId");
            post.MetadataJson = data.ToJsonString();
        }
        db.Add(post);
        await db.SaveChangesAsync();
        await fixture.ClickAsync($"promo:approve:{candidate.Id}");
        Assert.Equal(PromotionStatus.APPROVED, candidate.Status);
        Assert.Equal("Captain", player.CurrentRank);
        return post;
    }

    [Theory]
    [InlineData("automatic")]
    [InlineData("duplicate-at-post")]
    [InlineData("near-match")]
    [InlineData("ambiguous")]
    [InlineData("custom")]
    [InlineData("custom-missing")]
    [InlineData("custom-bot")]
    [InlineData("duplicate-mapping")]
    [InlineData("missing-mapping")]
    [InlineData("missing-role")]
    [InlineData("missing-member")]
    [InlineData("member-left")]
    [InlineData("legacy-receipt")]
    public async Task Delayed_promotion_rank_binds_the_public_confirmation_even_after_a_private_selection(string path)
    {
        await using var db = CreateDbContext();
        await using var fixture = new RankFixture(db);
        var post = await ApproveDiscordRankAsync(db, fixture, path);
        string Control(string name) => fixture.Control(name);
        Task Click(string id) => fixture.ClickAsync(id);
        if (path is "missing-mapping" or "missing-role" or "duplicate-mapping" or "legacy-receipt")
        {
            Assert.Null(fixture.Controls);
            await InvokePrivateAsync(fixture.Worker, "ProcessMessageActionUpdates", CancellationToken.None);
            Assert.Empty(ReadMessageButtons(fixture.State.Message!));
            var text = fixture.State.ModifiedEmbed!.Footer!.Value.Text;
            Assert.Contains(path == "legacy-receipt" ? "/discord-rank-review-post" : "RankRoleIds", text);
            Assert.Empty(fixture.Writes);
            Assert.DoesNotContain("\"DiscordRankActionAvailable\":true", post.MetadataJson);
            return;
        }
        var target = path == "custom" ? 202UL : 201UL;
        var manual = Control("discord-user-select");
        if (path is "near-match" or "duplicate-at-post" or "ambiguous" or "missing-member")
        {
            Assert.Single(fixture.Controls!.Components.SelectMany(FlattenComponentTree));
            var before = post.MetadataJson;
            var oldMenu = manual.Replace("discord-user-select", "discord-member");
            await InvokePrivateAsync(fixture.Worker, "HandlePromotionDiscordSelectionAsync", CreateSelectedRankComponent("201", 950), oldMenu);
            Assert.Contains("/discord-rank-review-post", Assert.Single(fixture.Responses));
            Assert.Equal(before, post.MetadataJson);
            await InvokePrivateAsync(fixture.Worker, "ProcessMessageActionUpdates", CancellationToken.None);
            Assert.Equal(manual, Assert.Single(ReadMessageButtons(fixture.State.Message!)).CustomId);
            Assert.Empty(fixture.Writes);
            return;
        }
        if (path is "custom" or "custom-missing" or "custom-bot")
        {
            await Click(manual);
            var menu = Control("discord-user");
            Assert.InRange(menu.Length, 1, 100);
            if (path == "custom") fixture.Change("discord-renamed"); // Deliberately select a non-match.
            else fixture.Change(path == "custom-missing" ? "missing-member" : "bot");
            Task Choose(ulong id) => InvokePrivateAsync(fixture.Worker, "HandlePromotionDiscordSelectionAsync",
                CreateSelectedRankComponent(id.ToString(), messageId: 950), menu);
            await Choose(target);
            if (path != "custom")
            {
                Assert.Contains("unavailable", Assert.Single(fixture.Responses));
                Assert.DoesNotContain("DiscordRankActionSelectedUserId", post.MetadataJson);
                Assert.Empty(fixture.Writes);
                return;
            }
            var savedSelection = post.MetadataJson;
            Assert.True(LifecycleMetadataMatcher.HasUlongProperty(savedSelection, "DiscordRankActionSelectedUserId", target));
            await Choose(target == 201 ? 202UL : 201UL); // Replaying the old private menu must not retarget it.
            Assert.Equal(savedSelection, post.MetadataJson);
        }
        var confirmation = Control("discord-rank");
        await InvokePrivateAsync(fixture.Worker, "ProcessMessageActionUpdates", CancellationToken.None);
        Assert.Contains(ReadMessageButtons(fixture.State.Message!), x => x.CustomId == confirmation);
        Assert.Empty(fixture.Writes);
        if (path == "member-left") fixture.Change("missing-member");
        await Click(confirmation);
        if (path == "member-left")
        {
            Assert.Contains("unavailable", Assert.Single(fixture.Responses));
            Assert.Empty(fixture.Writes);
            Assert.False(await db.LifecycleEvents.AsNoTracking().AnyAsync(x => x.EventType == "PROMOTION_DISCORD_RANK_ACTION_APPLIED"));
            Assert.Equal(0, fixture.Http.RequestCount);
            return;
        }
        Assert.Equal(new[] { "+104", "-102" }, fixture.Writes);
        var audit = await db.LifecycleEvents.AsNoTracking().SingleAsync(x => x.EventType == "PROMOTION_DISCORD_RANK_ACTION_APPLIED");
        Assert.True(LifecycleMetadataMatcher.HasUlongProperty(audit.MetadataJson, "DiscordUserId", target));
        Assert.Equal(0, fixture.Http.RequestCount);
    }

    [Theory]
    [InlineData("higher-role", false)]
    [InlineData("higher-role", true)]
    [InlineData("missing-prerequisite", false)]
    [InlineData("missing-prerequisite", true)]
    public async Task Delayed_promotion_rank_does_not_offer_an_ineligible_member_and_keeps_a_working_picker(
        string change, bool manual)
    {
        await using var db = CreateDbContext();
        await using var fixture = new RankFixture(db);
        if (!manual) fixture.Change(change);
        var post = await ApproveDiscordRankAsync(db, fixture, "automatic");
        var before = post.MetadataJson;
        if (!manual)
        {
            var only = Assert.Single(fixture.Controls!.Components.SelectMany(FlattenComponentTree));
            Assert.StartsWith("promo:discord-user-select:", only.CustomId);
            await fixture.ProcessAsync();
            Assert.Equal(only.CustomId, Assert.Single(ReadMessageButtons(fixture.State.Message!)).CustomId);
            Assert.Contains("Expected the previous rank", fixture.State.ModifiedEmbed!.Footer!.Value.Text);
        }

        var menu = await fixture.OpenPickerAsync();
        if (manual) fixture.Change(change);
        await fixture.ChooseAsync(menu, 201);
        Assert.Contains("Choose any Discord user", Assert.Single(fixture.Responses));
        Assert.Equal(before, post.MetadataJson);
        Assert.Empty(fixture.Writes);
        Assert.False(await db.LifecycleEvents.AnyAsync(x => x.EventType == "PROMOTION_DISCORD_RANK_ACTION_APPLIED"));

        // The rejected choice didn't invalidate the picker. Verify another account.
        fixture.RoleIds = [102, 999];
        await fixture.ChooseAsync(menu, 202);
        await fixture.ClickAsync(fixture.Control("discord-rank"));
        Assert.Equal(new[] { "+104", "-102" }, fixture.Writes);
        var audit = await db.LifecycleEvents.SingleAsync(x => x.EventType == "PROMOTION_DISCORD_RANK_ACTION_APPLIED");
        Assert.True(LifecycleMetadataMatcher.HasUlongProperty(audit.MetadataJson, "DiscordUserId", 202));
    }

    [Theory]
    [InlineData("higher-role")]
    [InlineData("missing-prerequisite")]
    [InlineData("already-correct")]
    public async Task Delayed_promotion_rank_rechecks_the_chosen_account_when_confirmed(string change)
    {
        await using var db = CreateDbContext();
        await using var fixture = new RankFixture(db);
        if (change == "already-correct") fixture.Change(change);
        var post = await ApproveDiscordRankAsync(db, fixture, "automatic");
        await fixture.ChooseAsync(await fixture.OpenPickerAsync(), 202);
        var before = post.MetadataJson;
        fixture.Change(change);
        await fixture.ClickAsync(fixture.Control("discord-rank"));
        Assert.Empty(fixture.Writes);
        var audits = db.LifecycleEvents.AsNoTracking().Where(x => x.EventType == "PROMOTION_DISCORD_RANK_ACTION_APPLIED");
        if (change == "already-correct")
        {
            Assert.True(LifecycleMetadataMatcher.HasStringProperty((await audits.SingleAsync()).MetadataJson, "AlreadyCorrect", "true"));
            return;
        }

        Assert.False(await audits.AnyAsync());
        Assert.Equal(before, post.MetadataJson);
        Assert.Contains("Choose any Discord user", fixture.Responses.Last());
        Assert.Single(fixture.Controls!.Components.SelectMany(FlattenComponentTree));
        fixture.RoleIds = [102, 999];
        await fixture.ChooseAsync(await fixture.OpenPickerAsync(), 201);
        await fixture.ClickAsync(fixture.Control("discord-rank"));
        Assert.Equal(new[] { "+104", "-102" }, fixture.Writes);
        Assert.True(LifecycleMetadataMatcher.HasUlongProperty((await audits.SingleAsync()).MetadataJson, "DiscordUserId", 201));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delayed_promotion_rank_reselecting_the_same_member_never_revives_old_controls(bool viaAnotherMember)
    {
        await using var db = CreateDbContext();
        await using var fixture = new RankFixture(db);
        var post = await ApproveDiscordRankAsync(db, fixture, "automatic");
        await fixture.ChooseAsync(await fixture.OpenPickerAsync(), 201);
        var firstConfirmation = fixture.Control("discord-rank");
        var firstPicker = await fixture.OpenPickerAsync();
        var menu = firstPicker;
        if (viaAnotherMember)
        {
            await fixture.ChooseAsync(menu, 202);
            menu = await fixture.OpenPickerAsync();
        }
        await fixture.ChooseAsync(menu, 201);
        var latest = fixture.Control("discord-rank");
        Assert.NotEqual(firstConfirmation, latest);
        var revision = post.MetadataJson;
        db.ChangeTracker.Clear();
        await fixture.ChooseAsync(firstPicker, 202);
        await fixture.ClickAsync(firstConfirmation);
        Assert.All(fixture.Responses.TakeLast(2), text => Assert.Contains("/discord-rank-review-post", text));
        Assert.Equal(latest, fixture.Control("discord-rank"));
        Assert.Equal(revision, (await db.LifecycleEvents.AsNoTracking().SingleAsync(x => x.Id == post.Id)).MetadataJson);
        Assert.Empty(fixture.Writes);

        await fixture.ProcessAsync();
        Assert.Contains(ReadMessageButtons(fixture.State.Message!), x => x.CustomId == latest);
        await fixture.ClickAsync(latest);
        Assert.Equal(new[] { "+104", "-102" }, fixture.Writes);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Delayed_promotion_rank_background_patch_cannot_finish_over_a_newer_action(bool lookup, bool confirm)
    {
        await using var db = CreateDbContext();
        await using var fixture = new RankFixture(db);
        await ApproveDiscordRankAsync(db, fixture, "automatic");
        var first = fixture.Control("discord-rank");
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Pause()
        {
            reached.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        var state = fixture.State;
        if (lookup) state.GatedLookup = async () => { await Pause(); return (IMessage)state.Message!; };
        else state.GatedEdit = Pause;

        var pending = fixture.ProcessAsync();
        try
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (confirm) await fixture.ClickAsync(first);
            else await fixture.ChooseAsync(await fixture.OpenPickerAsync(), 202);
        }
        finally
        {
            release.TrySetResult();
            await pending;
            state.GatedLookup = null;
            state.GatedEdit = null;
        }
        Assert.Equal(lookup ? 0 : 1, state.ModifyCalls);
        var approvals = db.LifecycleEvents.AsNoTracking().Where(x => x.EventType == "PROMOTION_DISCORD_ACTION_APPLIED");
        Assert.Equal("OPEN", (await approvals.SingleAsync()).Status);
        db.ChangeTracker.Clear();
        await fixture.ProcessAsync();
        Assert.Equal("DONE", (await approvals.SingleAsync()).Status);
        var latest = ReadMessageButtons(state.Message!);
        if (confirm)
        {
            Assert.Empty(latest);
            Assert.Equal(new[] { "+104", "-102" }, fixture.Writes);
        }
        else
        {
            Assert.NotEqual(first, fixture.Control("discord-rank"));
            Assert.Contains(latest, x => x.CustomId == fixture.Control("discord-rank"));
            Assert.Empty(fixture.Writes);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manual_rank_role_order_preserves_unrelated_roles_and_never_removes_before_add(bool alreadyCorrect)
    {
        await using var db = CreateDbContext();
        await using var fixture = new RankFixture(db);
        if (alreadyCorrect) fixture.RoleIds = [104, 999];
        var roles = (DiscordRankRoleConfiguration)RankWorkerMethod("BuildDiscordRankRoleConfiguration")
            .Invoke(fixture.Worker, [fixture.Guild])!;
        await (Task)RankWorkerMethod("ApplyDiscordRankRoleAsync").Invoke(null, [fixture.Member, roles.RolesByRank["Captain"], roles])!;
        Assert.Equal(alreadyCorrect ? Array.Empty<string>() : ["+104", "-102"], fixture.Writes);
        Assert.Equal(new ulong[] { 104, 999 }, fixture.RoleIds.Order());
    }

    private static MethodInfo RankWorkerMethod(string name) =>
        typeof(DiscordPromotionBotWorker).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)!;

    private static object CreateSelectedRankComponent(string selected, ulong messageId = 900)
    {
        var component = CreateComponent(messageId);
        var data = RuntimeHelpers.GetUninitializedObject(typeof(Discord.WebSocket.SocketMessageComponentData));
        SetField(data, "<Values>k__BackingField", new[] { selected });
        SetField(component, "<Data>k__BackingField", data);
        return component;
    }

    private sealed class RankFixture : IAsyncDisposable
    {
        private readonly TrackerDbContext db;
        private readonly ServiceProvider provider;
        private string scenario = "";
        private string discordName = "Synthetic";
        public Player Player { get; } = new() { Username = "Synthetic", CurrentRank = "Captain", Status = PlayerStatus.ACTIVE };
        public DiscordMemberLookupCandidate Match => new(201, discordName, null, null, discordName);
        public FakeMessageState State { get; } = new();
        public RecordingHttpClientFactory Http { get; } = new();
        public List<string> Responses { get; } = [];
        public List<string> Writes { get; } = [];
        public HashSet<ulong> RoleIds { get; set; } = [102, 999];
        public IGuildUser Member { get; }
        public IGuild Guild { get; }
        public DiscordPromotionBotWorker Worker { get; }
        public MessageComponent? Controls { get; private set; }

        public RankFixture(TrackerDbContext db)
        {
            this.db = db;
            db.Add(Player);
            provider = new ServiceCollection().AddSingleton(db)
                .AddSingleton<IPromotionApprovalService>(new PromotionApprovalService(db, new FakeWiseOldManClient()))
                .BuildServiceProvider();
            var channel = CreateFakeMessageChannel(State, 321, 900);
            Member = FakeUser(201);
            var second = FakeUser(202);
            Guild = RankProxy.Create<IGuild>((name, args) => name switch
            {
                "get_Id" => 555UL,
                "GetRole" => scenario == "missing-role" && (ulong)args[0]! == 104 ? null : FakeRole((ulong)args[0]!),
                "GetUserAsync" => ReadAsync((ulong)args[0]! == 201 ? Member : second),
                "GetUsersAsync" => Task.FromResult<IReadOnlyCollection<IGuildUser>>(
                    scenario == "ambiguous" ? [Member, second] : [Member]),
                _ => throw new NotSupportedException(name)
            });
            Worker = CreateWorker(provider, Http, new DiscordPromotionBotWorkerTestHooks
            {
                RankGuild = Guild, ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel),
                RenderPromotionControls = controls => Controls = controls,
                RespondToComponentAsync = (_, text, _) => { Responses.Add(text); return Task.CompletedTask; },
                UpdateComponentMessageAsync = (_, _) => Task.CompletedTask
            });
            SetWorkerDiscordState(Worker, 321);
            SetField(Worker, "_options", new DiscordBotOptions
            {
                GuildId = 555, ChannelId = 321,
                RankRoleIds = RankRules.AssignableClanRanks.Select((name, i) => (name, id: (101 + i).ToString())).ToDictionary(x => x.name, x => x.id)
            });
        }

        public string Control(string name) => Assert.Single(Controls!.Components.SelectMany(FlattenComponentTree),
            x => x.CustomId.StartsWith($"promo:{name}:")).CustomId;

        public Task ClickAsync(string id) => InvokeHandlerAsync(Worker, "ProcessButtonActionAsync", CreateComponent(), id.Split(':'));

        public async Task<string> OpenPickerAsync()
        {
            await ClickAsync(Control("discord-user-select"));
            return Control("discord-user");
        }

        public Task ChooseAsync(string menu, ulong id) => InvokePrivateAsync(Worker, "HandlePromotionDiscordSelectionAsync",
            CreateSelectedRankComponent(id.ToString(), messageId: 950), menu);

        public Task ProcessAsync() => InvokePrivateAsync(Worker, "ProcessMessageActionUpdates", CancellationToken.None);

        public async Task SeedRankIdentityAsync(string change)
        {
            if (change is "normalized" or "collapsed-space")
            {
                Player.Username = "Test_Player";
                discordName = change == "normalized" ? "test player" : "TestPlayer";
            }
            if (change is "aborted-alias" or "unchosen-alias")
            {
                var other = new Player { Username = "Other", Status = PlayerStatus.ACTIVE };
                discordName = other.Username;
                db.Add(other);
                db.Add(new LifecycleEvent
                {
                    PlayerId = Player.Id, Status = "DONE", EventType = "MERGE_ACTION_APPLIED",
                    MetadataJson = change == "aborted-alias"
                        ? JsonUtil.Serialize(new { Action = "abort", NewPlayer = Player.Username, SuggestedPrevious = other.Username })
                        : JsonUtil.Serialize(new
                        {
                            Action = "confirm", NewPlayer = Player.Username, SuggestedPrevious = "Chosen",
                            CandidatePreviousPlayers = new[] { new { PreviousPlayer = other.Username } }
                        })
                });
            }
            await db.SaveChangesAsync();
        }

        public async Task AddReservationAsync(string change)
        {
            if (change is not ("new-player-reserved" or "exact-previous" or "only-historical" or "temple-reserved")) return;
            if (change == "temple-reserved")
            {
                db.Add(new LifecycleEvent { PlayerId = Player.Id, EventType = TempleNameChangeReviewEventTypes.Required });
                return;
            }
            var required = new LifecycleEvent
            {
                PlayerId = 99, EventType = "MERGE_ACTION_REQUIRED",
                MetadataJson = JsonUtil.Serialize(new { NewPlayer = change == "new-player-reserved" ? Player.Username : "New" })
            };
            db.Add(required);
            await db.SaveChangesAsync();
            if (change == "new-player-reserved") return;
            // The newer, unrelated post belongs to a different requirement for the same owner.
            LifecycleEvent Post(int id, string previous) => new()
            {
                PlayerId = required.PlayerId, EventType = "MERGE_DISCORD_POSTED", Status = "DONE",
                CreatedAt = DateTimeOffset.UtcNow.AddSeconds(id),
                MetadataJson = JsonUtil.Serialize(new { RequiredEventId = id, SuggestedPrevious = previous })
            };
            db.AddRange(Post(required.Id, change == "exact-previous" ? Player.Username : "Different"),
                Post(required.Id + 1, change == "exact-previous" ? "Different" : Player.Username));
        }

        public void Change(string change)
        {
            scenario = change;
            if (change == "already-correct") RoleIds = [104, 999];
            if (change == "higher-role") RoleIds = [105, 999];
            if (change == "missing-prerequisite") RoleIds = [999];
            if (change == "duplicate-mapping")
                ((DiscordBotOptions)typeof(DiscordPromotionBotWorker).GetField("_options", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .GetValue(Worker)!).RankRoleIds["Captain"] = "102";
            if (change == "newer-rank" || change == "manual-stale") Player.CurrentRank = "General";
            if (change == "renamed") Player.Username = "Other";
            if (change == "removed") Player.Status = PlayerStatus.REMOVED_CONFIRMED;
            if (change == "discord-renamed") discordName = "Other";
            if (change == "near-match") discordName = "SyntheticX";
            if (change == "missing-mapping")
                ((DiscordBotOptions)typeof(DiscordPromotionBotWorker).GetField("_options", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .GetValue(Worker)!).RankRoleIds.Remove("Captain");
            if (change == "manual-remap")
                ((DiscordBotOptions)typeof(DiscordPromotionBotWorker).GetField("_options", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .GetValue(Worker)!).RankRoleIds["Brassican"] = "500";
            if (change == "inactive") Player.Status = PlayerStatus.MISSING_PENDING_REVIEW;
            if (change == "merge-controlled")
                db.Add(CreateMergeEvent(99, "MERGE_SUGGESTED", Player.Username, Player.Id));
            if (change == "newer-approval")
                db.Add(new LifecycleEvent
                {
                    PlayerId = Player.Id, EventType = "PROMOTION_DISCORD_ACTION_APPLIED", CreatedAt = DateTimeOffset.UtcNow,
                    MetadataJson = JsonUtil.Serialize(new { CandidateId = 9999, Action = "approve" })
                });
            if (change == "ignored") db.Add(new LifecycleEvent { PlayerId = Player.Id, EventType = "WOM_RANK_MISMATCH_IGNORED" });
        }

        private async Task<IGuildUser> ReadAsync(IGuildUser member)
        {
            if (scenario == "missing-member") return null!;
            if (scenario == "changed-during-lookup")
            {
                (await db.Players.SingleAsync()).CurrentRank = "General";
                await db.SaveChangesAsync();
            }
            return member;
        }

        private IGuildUser FakeUser(ulong id) => RankProxy.Create<IGuildUser>((name, args) => name switch
        {
            "get_Id" => id,
            "get_GuildId" => 555UL,
            "get_Username" or "get_DisplayName" => discordName,
            "get_GlobalName" or "get_Nickname" => null,
            "get_IsBot" => scenario == "bot",
            "get_Mention" => $"<@{id}>",
            "get_RoleIds" => RoleIds.ToArray(),
            "AddRoleAsync" => Write(true, (ulong)args[0]!),
            "RemoveRoleAsync" => Write(false, (ulong)args[0]!),
            _ => throw new NotSupportedException(name)
        });

        private static IRole FakeRole(ulong id) => RankProxy.Create<IRole>((name, _) => name switch
        {
            "get_Id" => id,
            "get_Name" => id switch { 999 => "Unrelated", 500 => "Brassican", _ => RankRules.AssignableClanRanks[(int)id - 101] },
            _ => throw new NotSupportedException(name)
        });

        private Task Write(bool add, ulong role)
        {
            Writes.Add((add ? "+" : "-") + role);
            if (scenario == (add ? "add-fails" : "remove-fails")) throw new InvalidOperationException("Synthetic failure");
            if (add) RoleIds.Add(role);
            else RoleIds.Remove(role);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => provider.DisposeAsync();
    }

    private class RankProxy : DispatchProxy
    {
        private Func<string, object?[], object?> invoke = null!;
        public static T Create<T>(Func<string, object?[], object?> callback) where T : class
        {
            var proxy = DispatchProxy.Create<T, RankProxy>();
            ((RankProxy)(object)proxy).invoke = callback;
            return proxy;
        }
        protected override object? Invoke(MethodInfo? method, object?[]? args) => invoke(method!.Name, args ?? []);
    }
}
