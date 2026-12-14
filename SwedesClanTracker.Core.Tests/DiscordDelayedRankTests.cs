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
        var guess = DiscordMemberGuessing.Guess([fixture.Player.Username], [fixture.Match]);
        var post = new LifecycleEvent
        {
            PlayerId = fixture.Player.Id, EventType = "PROMOTION_DISCORD_POSTED", Status = "DONE",
            MetadataJson = (string)RankWorkerMethod("BuildPromotionPostedMetadata").Invoke(null, [candidate.Id, fixture.Player.Username, 900UL, 321UL, "test", guess])!
        };
        db.AddRange(post, new LifecycleEvent
        {
            PlayerId = fixture.Player.Id, EventType = "PROMOTION_DISCORD_ACTION_APPLIED",
            MetadataJson = JsonUtil.Serialize(new { CandidateId = candidate.Id, Action = "approve", Source = "web" })
        });
        await db.SaveChangesAsync();
        await InvokePrivateAsync(fixture.Worker, "ProcessMessageActionUpdates", CancellationToken.None);
        var button = Assert.Single(ReadMessageButtons(fixture.State.Message!), x => x.CustomId.StartsWith("promo:discord-rank:")).CustomId;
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
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var before = post.MetadataJson;
        Task Click() => InvokeHandlerAsync(fixture.Worker, "ProcessButtonActionAsync",
            CreateComponent(change == "wrong-message" ? 903UL : 900UL), button.Split(':'));
        await Click();

        var applied = await db.LifecycleEvents.AsNoTracking().Where(x => x.EventType == "PROMOTION_DISCORD_RANK_ACTION_APPLIED").ToListAsync();
        var savedPost = await db.LifecycleEvents.AsNoTracking().SingleAsync(x => x.Id == post.Id);
        if (change is "fresh" or "already-correct")
        {
            Assert.True(LifecycleMetadataMatcher.HasStringProperty(Assert.Single(applied).MetadataJson, "Success", "true"));
            Assert.True(LifecycleMetadataMatcher.HasStringProperty(savedPost.MetadataJson, "DiscordRankActionCompleted", "true"));
            Assert.Equal(change == "fresh" ? new[] { "+104", "-102" } : [], fixture.Writes);
            Assert.Equal(new ulong[] { 104, 999 }, fixture.RoleIds.Order());
            await Click();
            Assert.Equal(change == "fresh" ? 2 : 0, fixture.Writes.Count);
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
            if (change == "higher-role")
                Assert.True(LifecycleMetadataMatcher.HasStringProperty(Assert.Single(applied).MetadataJson, "Success", "false"));
            else
            {
                Assert.Empty(applied);
                Assert.Equal(before, savedPost.MetadataJson);
            }
        }
        Assert.Equal(0, fixture.Http.RequestCount);
    }

    [Theory]
    [InlineData("fresh")]
    [InlineData("manual")]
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
        if (change == "ignored") fixture.RoleIds = [105, 999];
        var player = fixture.Player;
        var card = await (Task<DiscordRankAuditResult>)RankWorkerMethod("CheckDiscordRankForPlayerAsync").Invoke(fixture.Worker,
            [db, new DiscordRankAuditPlayer(player.Id, player.Username, player.CurrentRank, player.Status),
                new[] { fixture.Match }, CancellationToken.None])!;
        Assert.Equal("WrongRankRole", card.Verdict);
        var controls = (MessageComponent)RankWorkerMethod("BuildDiscordRankReviewComponents").Invoke(null, [card])!;
        var manual = change is "manual" or "manual-stale";
        var id = Assert.Single(controls.Components.SelectMany(FlattenComponentTree),
            x => x.CustomId.StartsWith(manual ? "drankreview:manual:" : "drankreview:accept:")).CustomId;
        Assert.InRange(id.Length, 1, 100);
        if (change == "legacy") id = "drankreview:accept:201:Captain";
        fixture.Change(change);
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
        if (change is "fresh" or "manual")
        {
            var target = change == "fresh" ? 104UL : 101UL;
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

    [Theory]
    [InlineData("automatic")]
    [InlineData("suggested")]
    [InlineData("custom")]
    public async Task Delayed_promotion_rank_binds_the_public_confirmation_even_after_a_private_selection(string path)
    {
        await using var db = CreateDbContext();
        await using var fixture = new RankFixture(db);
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
        if (path != "automatic") fixture.Change("near-match");
        var guess = DiscordMemberGuessing.Guess([player.Username], [fixture.Match]);
        var post = new LifecycleEvent
        {
            PlayerId = player.Id, EventType = "PROMOTION_DISCORD_POSTED", Status = "DONE",
            MetadataJson = (string)RankWorkerMethod("BuildPromotionPostedMetadata")
                .Invoke(null, [candidate.Id, player.Username, 900UL, 321UL, "test", guess])!
        };
        db.Add(post);
        await db.SaveChangesAsync();
        string Control(string name) => Assert.Single(fixture.Controls!.Components.SelectMany(FlattenComponentTree),
            x => x.CustomId.StartsWith($"promo:{name}:")).CustomId;
        Task Click(string id) => InvokeHandlerAsync(fixture.Worker, "ProcessButtonActionAsync", CreateComponent(), id.Split(':'));
        await Click($"promo:approve:{candidate.Id}");
        Assert.Equal(PromotionStatus.APPROVED, candidate.Status);
        Assert.Equal("Captain", player.CurrentRank);
        var target = path == "custom" ? 202UL : 201UL;
        if (path != "automatic")
        {
            await Click(Control(path == "custom" ? "discord-user-select" : "discord-select"));
            var menu = Control(path == "custom" ? "discord-user" : "discord-member");
            if (path == "custom") fixture.Change("discord-renamed"); // Deliberately select a non-match.
            Task Choose(ulong id) => InvokePrivateAsync(fixture.Worker, "HandlePromotionDiscordSelectionAsync",
                CreateSelectedRankComponent(id.ToString(), messageId: 950), menu);
            await Choose(target);
            var savedSelection = post.MetadataJson;
            Assert.True(LifecycleMetadataMatcher.HasUlongProperty(savedSelection, "DiscordRankActionSelectedUserId", target));
            await Choose(target == 201 ? 202UL : 201UL); // Replaying the old private menu must not retarget it.
            Assert.Equal(savedSelection, post.MetadataJson);
        }
        var confirmation = Control("discord-rank");
        await InvokePrivateAsync(fixture.Worker, "ProcessMessageActionUpdates", CancellationToken.None);
        Assert.Contains(ReadMessageButtons(fixture.State.Message!), x => x.CustomId == confirmation);
        Assert.Empty(fixture.Writes);
        await Click(confirmation);
        Assert.Equal(new[] { "+104", "-102" }, fixture.Writes);
        var audit = await db.LifecycleEvents.AsNoTracking().SingleAsync(x => x.EventType == "PROMOTION_DISCORD_RANK_ACTION_APPLIED");
        Assert.True(LifecycleMetadataMatcher.HasUlongProperty(audit.MetadataJson, "DiscordUserId", target));
        Assert.Equal(0, fixture.Http.RequestCount);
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
                "GetRole" => FakeRole((ulong)args[0]!),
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

        public void Change(string change)
        {
            scenario = change;
            if (change == "already-correct") RoleIds = [104, 999];
            if (change == "higher-role") RoleIds = [105, 999];
            if (change == "newer-rank" || change == "manual-stale") Player.CurrentRank = "General";
            if (change == "renamed") Player.Username = "Other";
            if (change == "removed") Player.Status = PlayerStatus.REMOVED_CONFIRMED;
            if (change == "discord-renamed") discordName = "Other";
            if (change == "near-match") discordName = "SyntheticX";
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
            "get_IsBot" => false,
            "get_Mention" => $"<@{id}>",
            "get_RoleIds" => RoleIds.ToArray(),
            "AddRoleAsync" => Write(true, (ulong)args[0]!),
            "RemoveRoleAsync" => Write(false, (ulong)args[0]!),
            _ => throw new NotSupportedException(name)
        });

        private static IRole FakeRole(ulong id) => RankProxy.Create<IRole>((name, _) => name switch
        {
            "get_Id" => id,
            "get_Name" => id == 999 ? "Unrelated" : RankRules.AssignableClanRanks[(int)id - 101],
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
