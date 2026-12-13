using System.Collections;
using System.Collections.Immutable;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SwedesClanTracker.Core;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public sealed class DiscordMissingActionBehaviorTests
{
    [Theory]
    [InlineData("temple", "add")]
    [InlineData("wom", "reinstate")]
    [InlineData("wom", "remove")]
    public async Task Controlled_previous_identity_cannot_execute_missing_action(
        string cardType,
        string action)
    {
        await using var db = CreateDbContext();
        var previous = new Player { Username = "Yntg", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var current = new Player { Username = "Lindal", Status = PlayerStatus.MERGE_SUGGESTED };
        db.Players.AddRange(previous, current);
        await db.SaveChangesAsync();
        db.LifecycleEvents.AddRange(
            new LifecycleEvent
            {
                PlayerId = previous.Id,
                EventType = cardType == "temple" ? "TEMPLE_MISSING_ACTION_REQUIRED" : "WOM_MISSING_ACTION_REQUIRED",
                MetadataJson = JsonUtil.Serialize(new { previous.Username }),
                Status = "OPEN",
                CreatedAt = DateTimeOffset.UtcNow
            },
            new LifecycleEvent
            {
                PlayerId = current.Id,
                EventType = "MERGE_ACTION_REQUIRED",
                MetadataJson = JsonUtil.Serialize(new
                {
                    NewPlayer = current.Username,
                    SuggestedPrevious = previous.Username,
                    SuggestedPreviousPlayerId = previous.Id
                }),
                Status = "OPEN",
                CreatedAt = DateTimeOffset.UtcNow
            });
        await db.SaveChangesAsync();
        var beforeEventIds = await db.LifecycleEvents
            .Select(x => x.Id)
            .ToArrayAsync();
        var responses = new List<string>();
        var http = new RecordingHttpClientFactory();
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        var worker = CreateWorker(
            provider,
            http,
            new DiscordPromotionBotWorkerTestHooks
            {
                RespondToComponentAsync = (_, text, _) =>
                {
                    responses.Add(text);
                    return Task.CompletedTask;
                }
            });
        var component = CreateComponent();

        var customParts = cardType == "temple"
            ? new[] { "missing", action, previous.Id.ToString(), await VersionAsync(db, previous.Id) }
            : new[] { "wommissing", action, previous.Id.ToString(), await VersionAsync(db, previous.Id) };
        await InvokeHandlerAsync(worker, cardType == "temple"
            ? "HandleMissingTempleButtonAsync"
            : "HandleMissingWomButtonAsync", component, customParts);

        db.ChangeTracker.Clear();
        var persistedPrevious = await db.Players.SingleAsync(x => x.Id == previous.Id);
        var persistedEvents = await db.LifecycleEvents.OrderBy(x => x.Id).ToListAsync();
        Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, persistedPrevious.Status);
        Assert.Equal(beforeEventIds.OrderBy(x => x), persistedEvents.Select(x => x.Id).OrderBy(x => x));
        Assert.Equal(0, http.RequestCount);
        Assert.Single(responses);
        Assert.Contains("controlled by an open rename review", responses[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Unrelated_missing_identity_keeps_the_existing_remove_behavior()
    {
        await using var db = CreateDbContext();
        var player = new Player { Username = "Unrelated", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        db.Players.Add(player);
        await db.SaveChangesAsync();
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = player.Id,
            EventType = "WOM_MISSING_ACTION_REQUIRED",
            MetadataJson = JsonUtil.Serialize(new { player.Username }),
            Status = "OPEN",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        var http = new RecordingHttpClientFactory();
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        var updates = 0;
        var worker = CreateWorker(
            provider,
            http,
            new DiscordPromotionBotWorkerTestHooks
            {
                UpdateComponentMessageAsync = (_, _) =>
                {
                    updates++;
                    return Task.CompletedTask;
                }
            });

        await InvokeHandlerAsync(
            worker,
            "HandleMissingWomButtonAsync",
            CreateComponent(),
            ["wommissing", "remove", player.Id.ToString(), await VersionAsync(db, player.Id)]);

        db.ChangeTracker.Clear();
        Assert.Equal(2, http.RequestCount);
        Assert.Equal(PlayerStatus.REMOVED_CONFIRMED, (await db.Players.SingleAsync(x => x.Id == player.Id)).Status);
        Assert.Equal("DONE", (await db.LifecycleEvents.SingleAsync(x => x.EventType == "WOM_MISSING_ACTION_REQUIRED")).Status);
        Assert.True(await db.LifecycleEvents.AnyAsync(x => x.EventType == "WOM_MISSING_ACTION_APPLIED"));
        Assert.Equal(1, updates);
    }

    [Theory]
    [InlineData("temple", "abort")]
    [InlineData("temple", "reassign")]
    [InlineData("wom", "abort")]
    [InlineData("wom", "reassign")]
    public async Task Restored_missing_card_restores_actual_enabled_controls(
        string cardType,
        string transition)
    {
        await using var db = CreateDbContext();
        var isWomCard = cardType == "wom";
        var requiredEventType = isWomCard
            ? "WOM_MISSING_ACTION_REQUIRED"
            : "TEMPLE_MISSING_ACTION_REQUIRED";
        var postedEventType = isWomCard
            ? "WOM_MISSING_DISCORD_POSTED"
            : "TEMPLE_MISSING_DISCORD_POSTED";
        var deleteEventType = isWomCard
            ? "WOM_MISSING_DISCORD_DELETE_SCHEDULED"
            : "TEMPLE_MISSING_DISCORD_DELETE_SCHEDULED";
        var originalPrevious = new Player
        {
            Username = "Yntg",
            CurrentRank = "Brassican",
            EligibleRank = "Brassican",
            Status = PlayerStatus.MISSING_PENDING_REVIEW,
            LastSeen = DateTimeOffset.UtcNow.AddHours(-1)
        };
        var selectedPrevious = new Player
        {
            Username = "Other Old",
            CurrentRank = "Brassican",
            EligibleRank = "Brassican",
            Status = PlayerStatus.ACTIVE,
            LastSeen = DateTimeOffset.UtcNow.AddHours(-1)
        };
        var current = new Player
        {
            Username = "Lindal",
            CurrentRank = "Brassican",
            EligibleRank = "Brassican",
            Status = PlayerStatus.MERGE_SUGGESTED,
            LastSeen = DateTimeOffset.UtcNow
        };
        db.Players.AddRange(originalPrevious, selectedPrevious, current);
        await db.SaveChangesAsync();

        var required = new LifecycleEvent
        {
            PlayerId = originalPrevious.Id,
            EventType = requiredEventType,
            MetadataJson = JsonUtil.Serialize(new { originalPrevious.Username }),
            Status = "OPEN",
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-2)
        };
        var missing = new LifecycleEvent
        {
            PlayerId = originalPrevious.Id,
            EventType = "MISSING_IN_ROSTER",
            MetadataJson = JsonUtil.Serialize(new { originalPrevious.Username }),
            Status = "OPEN",
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-2)
        };
        db.LifecycleEvents.AddRange(required, missing);
        await db.SaveChangesAsync();
        var requiredId = required.Id;

        var messageState = new FakeMessageState();
        var channel = CreateFakeMessageChannel(messageState, 321UL, 900UL);
        var templeRoster = isWomCard
            ? new[] { originalPrevious.Username }
            : Array.Empty<string>();
        var wiseOldManRoles = isWomCard
            ? new Dictionary<string, string?> { [originalPrevious.Username] = null }
            : new Dictionary<string, string?> { [originalPrevious.Username] = "member" };
        var http = new RecordingHttpClientFactory(templeRoster);
        var wiseOldMan = new FakeWiseOldManClient(wiseOldManRoles);
        await using var serviceProvider = BuildProvider(db, wiseOldMan);
        var worker = CreateWorker(
            serviceProvider,
            http,
            new DiscordPromotionBotWorkerTestHooks
            {
                ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel)
            });
        SetWorkerDiscordState(worker, 321UL);

        // Establish the original card through the normal posting path.
        await InvokePrivateAsync(
            worker,
            isWomCard ? "PostWomMissingActionMessages" : "PostTempleMissingActionMessages",
            CancellationToken.None);
        db.ChangeTracker.Clear();
        LifecycleEvent posted = await db.LifecycleEvents.SingleAsync(x =>
            x.PlayerId == originalPrevious.Id && x.EventType == postedEventType);
        var postedId = posted.Id;
        posted.CreatedAt = DateTimeOffset.UtcNow.AddHours(-2);
        await db.SaveChangesAsync();
        var originalFingerprint = JsonDocument.Parse(posted.MetadataJson)
            .RootElement.GetProperty("RenderFingerprint").GetString();
        Assert.False(string.IsNullOrWhiteSpace(originalFingerprint));
        AssertActualButtons(
            messageState,
            ExpectedMissingButtonIds(cardType, originalPrevious.Id, await VersionAsync(db, originalPrevious.Id)));

        // Open the merge review and run the same suppression path used by the
        // worker before a merge card is posted.
        db.LifecycleEvents.AddRange(
            CreateMergeEvent(current.Id, "MERGE_SUGGESTED", originalPrevious.Username, originalPrevious.Id),
            CreateMergeEvent(current.Id, "MERGE_ACTION_REQUIRED", originalPrevious.Username, originalPrevious.Id));
        await db.SaveChangesAsync();
        Assert.True(await db.LifecycleEvents.AnyAsync(x =>
            x.PlayerId == current.Id &&
            x.EventType == "MERGE_ACTION_REQUIRED" &&
            x.Status == "OPEN"));

        await InvokePrivateAsync(
            worker,
            "SuppressTempleMissingForMergeAsync",
            db,
            originalPrevious.Username,
            current.Id,
            CancellationToken.None);
        await db.SaveChangesAsync();

        Assert.True(messageState.ComponentsWereSupplied);
        Assert.Empty(ReadMessageButtons(messageState.Message!));
        var superseded = await db.LifecycleEvents.SingleAsync(x =>
            x.EventType == DiscordMergeCardRules.SupersededCardHandledEventType &&
            x.PlayerId == originalPrevious.Id);
        Assert.Equal("DONE", superseded.Status);
        var openSchedule = await db.LifecycleEvents.SingleAsync(x =>
            x.PlayerId == current.Id &&
            x.EventType == deleteEventType &&
            x.Status == "OPEN");
        Assert.Equal(900UL, ExtractMetadataUlong(openSchedule.MetadataJson, "DiscordMessageId"));

        var mergeService = new MergeReviewService(db, new FakeWiseOldManClient());
        var transitionResult = transition == "abort"
            ? await mergeService.AbortAsync(current.Id, "tester", "test", CancellationToken.None, await VersionAsync(db, current.Id))
            : await mergeService.ReassignAsync(current.Id, selectedPrevious.Username, "tester", "test", CancellationToken.None, await VersionAsync(db, current.Id));
        Assert.True(transitionResult.Success);

        await InvokePrivateAsync(
            worker,
            isWomCard ? "PostWomMissingActionMessages" : "PostTempleMissingActionMessages",
            CancellationToken.None);
        db.ChangeTracker.Clear();
        var restoredRequired = await db.LifecycleEvents.SingleAsync(x => x.Id == requiredId);
        var restoredPosted = await db.LifecycleEvents.SingleAsync(x => x.Id == postedId);
        var cancelledSchedule = await db.LifecycleEvents.SingleAsync(x => x.Id == openSchedule.Id);
        Assert.Equal(requiredId, restoredRequired.Id);
        Assert.Equal(postedId, restoredPosted.Id);
        Assert.Equal("OPEN", restoredRequired.Status);
        var restoredFingerprint = JsonDocument.Parse(restoredPosted.MetadataJson).RootElement.GetProperty("RenderFingerprint").GetString();
        // Releasing a WOM-only missing case also opens its Temple companion,
        // so the evidence set (and the enabled controls) has changed.
        if (isWomCard) Assert.NotEqual(originalFingerprint, restoredFingerprint);
        else Assert.Equal(originalFingerprint, restoredFingerprint);
        Assert.Equal("DONE", cancelledSchedule.Status);
        Assert.True(DiscordDeleteScheduleMatcher.IsCancelled(cancelledSchedule));
        AssertActualButtons(
            messageState,
            ExpectedMissingButtonIds(cardType, originalPrevious.Id, await VersionAsync(db, originalPrevious.Id)));

        var callsAfterRecovery = messageState.ModifyCalls;
        await InvokePrivateAsync(
            worker,
            isWomCard ? "PostWomMissingActionMessages" : "PostTempleMissingActionMessages",
            CancellationToken.None);
        db.ChangeTracker.Clear();
        Assert.Equal(callsAfterRecovery, messageState.ModifyCalls);
        Assert.Equal(
            1,
            await db.LifecycleEvents.CountAsync(x =>
                x.PlayerId == originalPrevious.Id &&
                x.EventType == postedEventType));
        Assert.Equal(1, await db.LifecycleEvents.CountAsync(x => x.EventType == deleteEventType));

        await InvokePrivateAsync(worker, "ProcessScheduledDeletes", CancellationToken.None);
        Assert.Equal(0, messageState.DeleteCalls);

        var restoredPlayer = await db.Players.SingleAsync(x => x.Id == originalPrevious.Id);
        var requirementToResolve = await db.LifecycleEvents.SingleAsync(x => x.Id == requiredId);
        restoredPlayer.Status = PlayerStatus.ACTIVE;
        requirementToResolve.Status = "DONE";
        await db.SaveChangesAsync();

        await InvokePrivateAsync(worker, "ReconcileCompletedMessageDeletes", CancellationToken.None);
        db.ChangeTracker.Clear();
        Assert.Equal(1, messageState.DeleteCalls);
        var cleanup = await db.LifecycleEvents.SingleAsync(x =>
            x.EventType == deleteEventType && x.Id != openSchedule.Id);
        Assert.Equal("DONE", cleanup.Status);
        Assert.False(DiscordDeleteScheduleMatcher.IsCancelled(cleanup));
    }

    [Theory]
    [InlineData(PlayerStatus.ACTIVE, false)]
    [InlineData(PlayerStatus.REMOVED_CONFIRMED, false)]
    [InlineData(PlayerStatus.MISSING_PENDING_REVIEW, true)]
    public async Task Missing_card_posting_skips_active_removed_and_suppressed_identities(
        PlayerStatus status,
        bool suppressed)
    {
        await using var db = CreateDbContext();
        var player = new Player
        {
            Username = "Yntg",
            CurrentRank = "Brassican",
            EligibleRank = "Brassican",
            Status = status,
            LastSeen = DateTimeOffset.UtcNow.AddHours(-1)
        };
        db.Players.Add(player);
        await db.SaveChangesAsync();
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = player.Id,
            EventType = "TEMPLE_MISSING_ACTION_REQUIRED",
            MetadataJson = JsonUtil.Serialize(new { player.Username }),
            Status = "OPEN",
            CreatedAt = DateTimeOffset.UtcNow
        });
        if (suppressed)
        {
            var current = new Player { Username = "Lindal", Status = PlayerStatus.MERGE_SUGGESTED };
            db.Players.Add(current);
            await db.SaveChangesAsync();
            db.LifecycleEvents.AddRange(
                CreateMergeEvent(current.Id, "MERGE_SUGGESTED", player.Username, player.Id),
                CreateMergeEvent(current.Id, "MERGE_ACTION_REQUIRED", player.Username, player.Id));
        }
        await db.SaveChangesAsync();

        var state = new FakeMessageState();
        var channel = CreateFakeMessageChannel(state, 321UL, 900UL);
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        var worker = CreateWorker(
            provider,
            new RecordingHttpClientFactory(),
            new DiscordPromotionBotWorkerTestHooks
            {
                ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel)
            });
        SetWorkerDiscordState(worker, 321UL);

        await InvokePrivateAsync(worker, "PostTempleMissingActionMessages", CancellationToken.None);

        Assert.Equal(0, state.GetCalls);
        Assert.Equal(0, state.SendCalls);
        Assert.Equal(0, state.ModifyCalls);
    }

    [Theory]
    [InlineData("missing", "remove", "replaced")]
    [InlineData("missing", "add", "restored")]
    [InlineData("missing", "remove", "legacy")]
    [InlineData("wommissing", "remove", "renamed")]
    [InlineData("wommissing", "reinstate", "closed")]
    [InlineData("wommissing", "remove", "wrong-type")]
    [InlineData("missingrename", "choose", "replaced")]
    public async Task Old_Discord_action_cannot_operate_on_a_new_case(string prefix, string action, string change)
    {
        await using var db = CreateDbContext();
        var player = new Player { Username = "Old", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        db.Add(player);
        await db.SaveChangesAsync();
        var required = new LifecycleEvent
        {
            PlayerId = player.Id,
            EventType = prefix == "wommissing" ? "WOM_MISSING_ACTION_REQUIRED" : "TEMPLE_MISSING_ACTION_REQUIRED",
            MetadataJson = JsonUtil.Serialize(new { player.Username })
        };
        db.Add(required);
        await db.SaveChangesAsync();
        var parts = new[] { prefix, action, player.Id.ToString(), await VersionAsync(db, player.Id) };
        switch (change)
        {
            case "replaced":
                required.Status = "DONE";
                db.Add(new LifecycleEvent { PlayerId = player.Id, EventType = required.EventType, MetadataJson = required.MetadataJson });
                break;
            case "restored": player.Status = PlayerStatus.ACTIVE; break;
            case "legacy": parts = parts[..3]; break;
            case "renamed": player.Username = "Canonical"; break;
            case "closed": required.Status = "DONE"; break;
            case "wrong-type": required.EventType = "TEMPLE_MISSING_ACTION_REQUIRED"; break;
        }
        await db.SaveChangesAsync();
        var status = player.Status;
        var responses = new List<string>();
        var http = new RecordingHttpClientFactory();
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            RespondToComponentAsync = (_, text, _) => { responses.Add(text); return Task.CompletedTask; }
        });
        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(), parts);
        Assert.Equal(0, http.RequestCount);
        Assert.Equal(status, player.Status);
        Assert.Equal(ReviewCases.Stale, Assert.Single(responses));
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.False(await db.LifecycleEvents.AnyAsync(x => x.EventType.EndsWith("_APPLIED")));
    }

    [Fact]
    public async Task Legacy_merge_card_is_updated_in_place_and_old_buttons_cannot_follow_a_changed_suggestion()
    {
        await using var db = CreateDbContext();
        var old = new Player { Username = "Old", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var other = new Player { Username = "Other", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var current = new Player { Username = "Lindal", Status = PlayerStatus.MERGE_SUGGESTED };
        db.AddRange(old, other, current);
        await db.SaveChangesAsync();
        var suggested = CreateMergeEvent(current.Id, "MERGE_SUGGESTED", old.Username, old.Id);
        var required = CreateMergeEvent(current.Id, "MERGE_ACTION_REQUIRED", old.Username, old.Id);
        db.AddRange(suggested, required);
        await db.SaveChangesAsync();
        db.Add(new LifecycleEvent
        {
            PlayerId = current.Id, EventType = "MERGE_DISCORD_POSTED", Status = "DONE",
            MetadataJson = JsonUtil.Serialize(new { RequiredEventId = required.Id, ChannelId = 321UL, DiscordMessageId = 900UL })
        });
        await db.SaveChangesAsync();
        var state = new FakeMessageState();
        var channel = CreateFakeMessageChannel(state, 321UL, 900UL);
        var responses = new List<string>();
        var http = new RecordingHttpClientFactory();
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel),
            RespondToComponentAsync = (_, text, _) => { responses.Add(text); return Task.CompletedTask; }
        });
        SetWorkerDiscordState(worker, 321UL);
        await InvokePrivateAsync(worker, "PostMergeActionMessages", CancellationToken.None);
        var originalVersion = await VersionAsync(db, current.Id);
        var original = ReadMessageButtons(state.Message!).First().CustomId;
        Assert.Equal($"merge:confirm:{current.Id}:{originalVersion}", original);
        await InvokePrivateAsync(worker, "PostMergeActionMessages", CancellationToken.None);
        Assert.Equal(1, state.ModifyCalls);

        required.MetadataJson = suggested.MetadataJson =
            CreateMergeEvent(current.Id, required.EventType, other.Username, other.Id).MetadataJson;
        await db.SaveChangesAsync();
        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(), original.Split(':'));
        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(), ["merge", "abort", current.Id.ToString()]);
        Assert.Equal([ReviewCases.Stale, ReviewCases.Stale], responses);
        Assert.Equal("OPEN", required.Status);
        Assert.Equal(3, await db.Players.CountAsync());
        Assert.Equal(0, http.RequestCount);

        await InvokePrivateAsync(worker, "PostMergeActionMessages", CancellationToken.None);
        var newVersion = await VersionAsync(db, current.Id);
        Assert.NotEqual(originalVersion, newVersion);
        Assert.Equal(2, state.ModifyCalls);
        Assert.Equal(0, state.SendCalls);
        AssertActualButtons(state, new[] { "confirm", "choose", "manual", "abort" }
            .Select(action => $"merge:{action}:{current.Id}:{newVersion}").ToArray());
        Assert.Single(await db.LifecycleEvents.Where(x => x.EventType == "MERGE_DISCORD_POSTED").ToListAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Delayed_cleanup_never_closes_new_review_or_edits_its_card(bool merge, bool legacy)
    {
        await using var db = CreateDbContext();
        var player = new Player { Username = "NewCase", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        db.Add(player);
        await db.SaveChangesAsync();
        var prefix = merge ? "MERGE" : "TEMPLE_MISSING";
        var newer = new LifecycleEvent { PlayerId = player.Id, EventType = prefix + "_ACTION_REQUIRED", MetadataJson = JsonUtil.Serialize(new { player.Username }) };
        db.Add(newer);
        await db.SaveChangesAsync();
        var update = new LifecycleEvent
        {
            PlayerId = player.Id, EventType = prefix + "_ACTION_APPLIED",
            MetadataJson = legacy ? "{}" : JsonUtil.Serialize(new { RequiredEventId = 100, ReviewVersion = "earlier" })
        };
        db.AddRange(update,
            new LifecycleEvent
            {
                PlayerId = player.Id, EventType = prefix + "_DISCORD_POSTED", Status = "DONE", CreatedAt = DateTimeOffset.UtcNow,
                MetadataJson = JsonUtil.Serialize(new { RequiredEventId = newer.Id, ReviewVersion = "now", ChannelId = 322UL, DiscordMessageId = 901UL })
            },
            new LifecycleEvent
            {
                PlayerId = player.Id, EventType = prefix + "_DISCORD_POSTED", Status = "DONE",
                MetadataJson = JsonUtil.Serialize(new { RequiredEventId = 100, ReviewVersion = "earlier", ChannelId = 321UL, DiscordMessageId = 900UL })
            });
        await db.SaveChangesAsync();
        var oldCard = new FakeMessageState();
        var newCard = new FakeMessageState();
        var originalChannel = CreateFakeMessageChannel(oldCard, 321UL, 900UL);
        var newChannel = CreateFakeMessageChannel(newCard, 322UL, 901UL);
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        var worker = CreateWorker(provider, new RecordingHttpClientFactory(), new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = id => Task.FromResult<object?>(id == 321UL ? originalChannel : newChannel)
        });
        SetWorkerDiscordState(worker, 321UL);
        await InvokePrivateAsync(worker, merge ? "ProcessMergeActionUpdates" : "ProcessTempleMissingActionUpdates", CancellationToken.None);
        Assert.Equal(legacy ? 0 : 1, oldCard.ModifyCalls);
        Assert.Equal(0, newCard.GetCalls);
        Assert.Equal("OPEN", newer.Status);
        Assert.Equal("DONE", update.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Temple_name_change_honors_the_displayed_evidence_and_cannot_be_consumed_twice(bool changed)
    {
        await using var db = CreateDbContext();
        var player = new Player { Username = "Old", CurrentRank = "Lieutenant", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        db.Add(player);
        await db.SaveChangesAsync();
        var missing = new LifecycleEvent
        {
            PlayerId = player.Id, EventType = "TEMPLE_MISSING_ACTION_REQUIRED", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-3),
            MetadataJson = JsonUtil.Serialize(new { player.Username })
        };
        var wom = new LifecycleEvent
        {
            PlayerId = player.Id, EventType = "WOM_ONLY_ACTION_REQUIRED", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            MetadataJson = JsonUtil.Serialize(new { Username = "New", ActualWomRole = "Lieutenant" })
        };
        db.AddRange(missing, wom);
        await db.SaveChangesAsync();
        var state = new FakeMessageState();
        var channel = CreateFakeMessageChannel(state, 321UL, 900UL);
        var responses = new List<string>();
        var http = new RecordingHttpClientFactory();
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel),
            RespondToComponentAsync = (_, text, _) => { responses.Add(text); return Task.CompletedTask; },
            UpdateComponentMessageAsync = (_, _) => Task.CompletedTask
        });
        SetWorkerDiscordState(worker, 321UL);
        await InvokePrivateAsync(worker, "PostTempleNameChangeNeededMessages", CancellationToken.None);
        var button = ReadMessageButtons(state.Message!).First().CustomId.Split(':');
        Assert.Equal("templename", button[0]);
        Assert.Equal("confirm", button[1]);
        Assert.Equal(4, button.Length);
        if (changed)
        {
            wom.Status = "DONE";
            await db.SaveChangesAsync();
        }
        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(), button);
        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(), button);
        Assert.Equal(changed ? 2 : 1, responses.Count);
        Assert.All(responses, x => Assert.Equal(ReviewCases.Stale, x));
        Assert.Equal(changed ? 0 : 1, await db.LifecycleEvents.CountAsync(x => x.EventType == TempleNameChangeReviewEventTypes.ActionApplied));
        Assert.Equal(changed ? "OPEN" : "DONE", missing.Status);
        Assert.Equal(0, http.RequestCount);
    }

    private static DiscordPromotionBotWorker CreateWorker(
        IServiceProvider provider,
        IHttpClientFactory httpClientFactory,
        DiscordPromotionBotWorkerTestHooks hooks)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TempleOsrs:GroupId"] = "449",
                ["TempleOsrs:ApiKey"] = "temple-key",
                ["WiseOldMan:GroupId"] = "7173",
                ["WiseOldMan:VerificationCode"] = "wom-code"
            })
            .Build();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var reporter = new AppStatusReporter(scopeFactory, NullLogger<AppStatusReporter>.Instance);
        return new DiscordPromotionBotWorker(
            scopeFactory,
            configuration,
            httpClientFactory,
            new TempleRosterCache(),
            new PlayerUpdateQueue(),
            reporter,
            NullLogger<DiscordPromotionBotWorker>.Instance,
            hooks);
    }

    private static ServiceProvider BuildProvider(TrackerDbContext db, IWiseOldManClient wiseOldManClient)
    {
        return new ServiceCollection()
            .AddSingleton(db)
            .AddSingleton(wiseOldManClient)
            .AddScoped<IMergeReviewService, MergeReviewService>()
            .BuildServiceProvider();
    }

    private static async Task InvokeHandlerAsync(
        DiscordPromotionBotWorker worker,
        string methodName,
        object component,
        string[] parts)
    {
        var method = typeof(DiscordPromotionBotWorker).GetMethod(
            methodName,
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var task = method!.Invoke(worker, [component, parts]);
        await Assert.IsAssignableFrom<Task>(task);
    }

    private static async Task InvokePrivateAsync(
        DiscordPromotionBotWorker worker,
        string methodName,
        params object?[] args)
    {
        var method = typeof(DiscordPromotionBotWorker).GetMethod(
            methodName,
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var task = method!.Invoke(worker, args);
        await Assert.IsAssignableFrom<Task>(task);
    }

    private static void SetWorkerDiscordState(DiscordPromotionBotWorker worker, ulong channelId)
    {
        var clientType = Type.GetType("Discord.WebSocket.DiscordSocketClient, Discord.Net.WebSocket")!;
        var client = RuntimeHelpers.GetUninitializedObject(clientType);
        SetField(worker, "_client", client);
        SetField(worker, "_options", new DiscordBotOptions { ChannelId = channelId });
    }

    private static object CreateFakeMessageChannel(FakeMessageState state, ulong channelId, ulong messageId)
    {
        var channelType = Type.GetType("Discord.IMessageChannel, Discord.Net.Core")!;
        var userMessageType = Type.GetType("Discord.IUserMessage, Discord.Net.Core")!;
        var channel = (FakeMessageChannelProxy)DispatchProxy.Create(channelType, typeof(FakeMessageChannelProxy));
        var message = (FakeUserMessageProxy)DispatchProxy.Create(userMessageType, typeof(FakeUserMessageProxy));
        state.Channel = channel;
        state.Message = message;
        channel.State = state;
        channel.ChannelId = channelId;
        message.State = state;
        message.Channel = channel;
        message.MessageId = messageId;
        return channel;
    }

    private static object? CreateTaskResult(Type returnType, object? value)
    {
        if (returnType == typeof(Task)) return Task.CompletedTask;
        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var resultType = returnType.GetGenericArguments()[0];
            var result = value is not null && resultType.IsInstanceOfType(value)
                ? value
                : resultType.IsValueType ? Activator.CreateInstance(resultType) : null;
            return typeof(Task)
                .GetMethod(nameof(Task.FromResult))!
                .MakeGenericMethod(resultType)
                .Invoke(null, [result]);
        }

        return returnType == typeof(void)
            ? null
            : returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
    }

    private static async Task<string> VersionAsync(TrackerDbContext db, int playerId) =>
        (await ReviewCases.ReadAsync(db, CancellationToken.None)).Get(playerId)!.Version;

    private static string[] ExpectedMissingButtonIds(string cardType, int playerId, string version) =>
        cardType == "wom"
            ? [$"wommissing:reinstate:{playerId}:{version}", $"missingrename:choose:{playerId}:{version}", $"wommissing:remove:{playerId}:{version}"]
            : [$"missing:add:{playerId}:{version}", $"missingrename:choose:{playerId}:{version}", $"missing:remove:{playerId}:{version}"];

    private static void AssertActualButtons(FakeMessageState state, IReadOnlyCollection<string> expectedIds)
    {
        Assert.True(state.ComponentsWereSupplied);
        var buttons = ReadMessageButtons(state.Message!);
        Assert.Equal(expectedIds, buttons.Select(x => x.CustomId));
        Assert.All(buttons, button => Assert.False(button.IsDisabled));
    }

    private static IReadOnlyList<DiscordButtonState> ReadMessageButtons(object message)
    {
        var components = message.GetType().GetProperty("Components")!.GetValue(message) as IEnumerable;
        if (components is null) return [];

        return components
            .Cast<object>()
            .SelectMany(FlattenComponentTree)
            .ToArray();
    }

    private static IEnumerable<DiscordButtonState> FlattenComponentTree(object component)
    {
        var customIdProperty = component.GetType().GetProperty("CustomId");
        if (customIdProperty?.GetValue(component) is string customId && !string.IsNullOrWhiteSpace(customId))
        {
            var disabled = component.GetType().GetProperty("IsDisabled")?.GetValue(component) is bool value && value;
            yield return new DiscordButtonState(customId, disabled);
        }

        var childrenProperty = component.GetType().GetProperty("Components");
        if (childrenProperty?.GetValue(component) is not IEnumerable children) yield break;
        foreach (var child in children)
        {
            if (child is null) continue;
            foreach (var button in FlattenComponentTree(child)) yield return button;
        }
    }

    private static ulong ExtractMetadataUlong(string metadataJson, string propertyName)
    {
        using var document = JsonDocument.Parse(metadataJson);
        return document.RootElement.GetProperty(propertyName).GetUInt64();
    }

    private sealed record DiscordButtonState(string CustomId, bool IsDisabled);

    private static void CaptureComponentCollection(FakeMessageState state, object? messageComponent, bool supplied)
    {
        state.ComponentsWereSupplied = supplied;
        state.ComponentCollection = supplied
            ? messageComponent?.GetType().GetProperty("Components")?.GetValue(messageComponent)
            : null;
    }

    private static object? ReadOptionalValue(object? optional)
    {
        if (optional is null) return null;
        try
        {
            return optional.GetType().GetProperty("Value")?.GetValue(optional);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static object CreateComponent()
    {
        var userType = Type.GetType("Discord.WebSocket.SocketGlobalUser, Discord.Net.WebSocket")!;
        var messageType = Type.GetType("Discord.WebSocket.SocketUserMessage, Discord.Net.WebSocket")!;
        var componentType = Type.GetType("Discord.WebSocket.SocketMessageComponent, Discord.Net.WebSocket")!;
        var channelType = Type.GetType("Discord.WebSocket.ISocketMessageChannel, Discord.Net.WebSocket")!;
        var user = RuntimeHelpers.GetUninitializedObject(userType);
        SetField(user, "<Username>k__BackingField", "tester");
        SetField(user, "<Id>k__BackingField", 77UL);

        var channel = DispatchProxy.Create(channelType, typeof(SocketMessageChannelProxy));
        var message = RuntimeHelpers.GetUninitializedObject(messageType);
        SetField(message, "<Id>k__BackingField", 900UL);
        SetField(message, "<Channel>k__BackingField", channel);
        SetField(message, "<Author>k__BackingField", user);
        var embedType = Type.GetType("Discord.Embed, Discord.Net.Core")!;
        var componentInterfaceType = Type.GetType("Discord.IMessageComponent, Discord.Net.Core")!;
        var emptyEmbeds = typeof(ImmutableArray<>).MakeGenericType(embedType)
            .GetField("Empty", BindingFlags.Public | BindingFlags.Static)!
            .GetValue(null)!;
        SetField(message, "_embeds", emptyEmbeds);
        SetField(message, "<Components>k__BackingField", Array.CreateInstance(componentInterfaceType, 0));

        var component = RuntimeHelpers.GetUninitializedObject(componentType);
        SetField(component, "<Channel>k__BackingField", channel);
        SetField(component, "<User>k__BackingField", user);
        SetField(component, "<Message>k__BackingField", message);
        SetField(component, "<HasResponded>k__BackingField", true);
        return component;
    }

    private static void SetField(object target, string name, object value)
    {
        var fields = new List<FieldInfo>();
        for (var type = target.GetType(); type is not null; type = type.BaseType)
        {
            fields.AddRange(type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly));
        }

        var field = fields.FirstOrDefault(x => x.Name == name);
        Assert.NotNull(field);
        field!.SetValue(target, value);
    }

    private static TrackerDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new TrackerDbContext(options);
    }

    private static LifecycleEvent CreateMergeEvent(
        int playerId,
        string eventType,
        string suggestedPrevious,
        int? suggestedPreviousPlayerId = null) => new()
    {
        PlayerId = playerId,
        EventType = eventType,
        MetadataJson = JsonUtil.Serialize(new
        {
            NewPlayer = "Lindal",
            SuggestedPrevious = suggestedPrevious,
            SuggestedPreviousPlayerId = suggestedPreviousPlayerId
        }),
        Status = "OPEN",
        CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
    };

    private class SocketMessageChannelProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "get_Id") return 321UL;
            return targetMethod is null || targetMethod.ReturnType == typeof(void)
                ? null
                : targetMethod.ReturnType.IsValueType
                    ? Activator.CreateInstance(targetMethod.ReturnType)
                    : null;
        }
    }

    private sealed class FakeMessageState
    {
        public object? Channel { get; set; }
        public object? Message { get; set; }
        public object? ComponentCollection { get; set; }
        public bool ComponentsWereSupplied { get; set; }
        public int GetCalls { get; set; }
        public int SendCalls { get; set; }
        public int ModifyCalls { get; set; }
        public int DeleteCalls { get; set; }
    }

    private class FakeMessageChannelProxy : DispatchProxy
    {
        public FakeMessageState State { get; set; } = null!;
        public ulong ChannelId { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null) return null;
            if (targetMethod.Name == "get_Id") return ChannelId;
            if (targetMethod.Name == "GetMessageAsync")
            {
                State.GetCalls++;
                return CreateTaskResult(targetMethod.ReturnType, State.Message);
            }
            if (targetMethod.Name == "SendMessageAsync")
            {
                State.SendCalls++;
                if (args is { Length: > 6 })
                {
                    CaptureComponentCollection(State, args[6], supplied: args[6] is not null);
                }
                return CreateTaskResult(targetMethod.ReturnType, State.Message);
            }
            if (targetMethod.Name == "DeleteMessageAsync")
            {
                State.DeleteCalls++;
                return Task.CompletedTask;
            }

            return CreateTaskResult(targetMethod.ReturnType, null);
        }
    }

    private class FakeUserMessageProxy : DispatchProxy
    {
        public FakeMessageState State { get; set; } = null!;
        public object? Channel { get; set; }
        public ulong MessageId { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null) return null;
            if (targetMethod.Name == "get_Id") return MessageId;
            if (targetMethod.Name == "get_Channel") return Channel;
            if (targetMethod.Name == "get_Embeds")
            {
                var embedType = Type.GetType("Discord.Embed, Discord.Net.Core")!;
                return Array.CreateInstance(embedType, 0);
            }
            if (targetMethod.Name == "get_Components")
            {
                var componentType = Type.GetType("Discord.IMessageComponent, Discord.Net.Core")!;
                if (State.ComponentCollection is object components)
                {
                    return components;
                }

                return Array.CreateInstance(componentType, 0);
            }
            if (targetMethod.Name == "ModifyAsync")
            {
                State.ModifyCalls++;
                if (args is { Length: > 0 } && args[0] is Delegate callback)
                {
                    var propertiesType = Type.GetType("Discord.MessageProperties, Discord.Net.Core")!;
                    var properties = Activator.CreateInstance(propertiesType)!;
                    callback.DynamicInvoke(properties);
                    var optionalComponents = propertiesType.GetProperty("Components")!.GetValue(properties);
                    var componentValue = ReadOptionalValue(optionalComponents);
                    CaptureComponentCollection(State, componentValue, componentValue is not null);
                }
                return Task.CompletedTask;
            }
            if (targetMethod.Name == "DeleteAsync")
            {
                State.DeleteCalls++;
                return Task.CompletedTask;
            }

            return CreateTaskResult(targetMethod.ReturnType, null);
        }
    }

    private sealed class RecordingHttpClientFactory : IHttpClientFactory
    {
        private readonly IReadOnlyCollection<string> templeRoster;

        public RecordingHttpClientFactory(IEnumerable<string>? templeRoster = null)
        {
            this.templeRoster = templeRoster?.ToArray() ?? [];
        }

        public int RequestCount { get; private set; }

        public HttpClient CreateClient(string name) => new(new RecordingHandler(this));

        private sealed class RecordingHandler(RecordingHttpClientFactory owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                owner.RequestCount++;
                var response = new HttpResponseMessage(HttpStatusCode.OK);
                if (request.Method == HttpMethod.Get)
                {
                    response.Content = new StringContent(JsonSerializer.Serialize(owner.templeRoster));
                }
                return Task.FromResult(response);
            }
        }
    }

    private sealed class FakeWiseOldManClient : IWiseOldManClient
    {
        private readonly IReadOnlyDictionary<string, string?> roles;

        public FakeWiseOldManClient(IReadOnlyDictionary<string, string?>? roles = null)
        {
            this.roles = roles is null
                ? new Dictionary<string, string?>()
                : new Dictionary<string, string?>(roles, StringComparer.OrdinalIgnoreCase);
        }

        public Task<string?> GetMemberRoleAsync(string username, CancellationToken ct) =>
            Task.FromResult(roles.TryGetValue(username, out var role) ? role : "member");

        public Task<string?> GetMemberRoleFreshAsync(string username, CancellationToken ct) =>
            GetMemberRoleAsync(username, ct);

        public Task<IReadOnlyDictionary<string, string>> GetMemberRolesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(
                roles
                    .Where(x => !string.IsNullOrWhiteSpace(x.Value))
                    .ToDictionary(x => x.Key, x => x.Value!, StringComparer.OrdinalIgnoreCase));
        public Task<bool> IsImpAccountAsync(string username, CancellationToken ct) => Task.FromResult(false);
        public Task<WomRoleUpdateResult> UpdateMemberRoleAsync(string username, string role, CancellationToken ct, bool invalidateCache = true) =>
            Task.FromResult(new WomRoleUpdateResult(true, 200, "ok", role, null, username));
        public Task<(bool Success, string Details)> RemoveMemberAsync(string username, CancellationToken ct) =>
            Task.FromResult((true, "ok"));
        public Task InvalidateCacheAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
