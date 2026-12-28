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

public sealed partial class DiscordMissingActionBehaviorTests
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

    [Theory]
    [InlineData(PlayerStatus.MISSING_PENDING_REVIEW, false)]
    [InlineData(PlayerStatus.MISSING_PENDING_REVIEW, true)]
    [InlineData(PlayerStatus.REMOVED_CONFIRMED, true)]
    public async Task Rename_card_uses_only_open_wom_only_evidence(
        PlayerStatus previousStatus,
        bool hasFreshCandidate)
    {
        await using var db = CreateDbContext();
        var now = DateTimeOffset.UtcNow;
        var previous = new Player { Username = "Old Name", CurrentRank = "Lieutenant", Status = previousStatus };
        db.Players.Add(previous);
        await db.SaveChangesAsync();

        LifecycleEvent WomOnly(string username, string status, DateTimeOffset createdAt) => new()
        {
            PlayerId = previous.Id,
            EventType = "WOM_ONLY_ACTION_REQUIRED",
            MetadataJson = JsonUtil.Serialize(new { Username = username, ActualWomRole = "Lieutenant" }),
            Status = status,
            CreatedAt = createdAt
        };

        // A different rename already consumed this same-rank requirement inside the six-hour window.
        db.LifecycleEvents.Add(WomOnly("Prior Name", "DONE", now.AddHours(-3)));
        var removed = previousStatus == PlayerStatus.REMOVED_CONFIRMED;
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = previous.Id,
            EventType = "TEMPLE_MISSING_ACTION_REQUIRED",
            MetadataJson = JsonUtil.Serialize(new { previous.Username }),
            Status = removed ? "DONE" : "OPEN",
            CreatedAt = now.AddMinutes(-10)
        });
        if (removed)
        {
            db.LifecycleEvents.Add(new LifecycleEvent
            {
                PlayerId = previous.Id,
                EventType = "TEMPLE_MISSING_ACTION_APPLIED",
                MetadataJson = JsonUtil.Serialize(new { Action = "remove" }),
                Status = "DONE",
                CreatedAt = now.AddMinutes(-5)
            });
        }
        var fresh = WomOnly("Fresh Name", "OPEN", now.AddMinutes(-2));
        if (hasFreshCandidate) db.LifecycleEvents.Add(fresh);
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

        await InvokePrivateAsync(worker, "PostTempleNameChangeNeededMessages", CancellationToken.None);

        db.ChangeTracker.Clear();
        var reviews = await db.LifecycleEvents
            .Where(x => x.EventType == TempleNameChangeReviewEventTypes.Required)
            .ToListAsync();
        if (!hasFreshCandidate)
        {
            Assert.Empty(reviews);
            Assert.Equal(0, state.SendCalls);
            return;
        }

        Assert.Equal(1, state.SendCalls);
        var review = Assert.Single(reviews);
        Assert.Equal(previous.Id, review.PlayerId);
        using var metadata = JsonDocument.Parse(review.MetadataJson);
        Assert.Equal("Fresh Name", metadata.RootElement.GetProperty("NewUsername").GetString());
        Assert.Equal(fresh.Id, metadata.RootElement.GetProperty("WomOnlyEventId").GetInt32());
    }

    [Theory]
    [InlineData("[]", true)]
    [InlineData("[null]", false)]
    [InlineData("[\"Someone\", \"___\"]", false)]
    [InlineData("[\"Someone\", 4]", false)]
    public async Task Unrelated_missing_identity_requires_valid_temple_absence_for_removal(string json, bool confirmed)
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
        var http = new RecordingHttpClientFactory { RosterJson = json };
        await using var provider = BuildProvider(db,
            new FakeWiseOldManClient(new Dictionary<string, string?> { [player.Username] = null }));
        var updates = 0;
        var responses = new List<string>();
        var worker = CreateWorker(
            provider,
            http,
            new DiscordPromotionBotWorkerTestHooks
            {
                RespondToComponentAsync = (_, text, _) => { responses.Add(text); return Task.CompletedTask; },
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
        if (!confirmed)
        {
            Assert.Contains("could not be verified", Assert.Single(responses));
            Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, (await db.Players.SingleAsync()).Status);
            Assert.Equal("OPEN", (await db.LifecycleEvents.SingleAsync()).Status);
            Assert.Equal(0, updates);
            return;
        }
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

        var remove = Assert.Single(ReadMessageButtons(messageState.Message!), x => x.CustomId.Contains(":remove:"));
        Assert.Equal(isWomCard ? "Remove from Temple (keep history)" : "Remove from WOM (keep history)", remove.Label);
        Assert.Equal("Danger", remove.Style);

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
    [InlineData("heartbeat")]
    [InlineData("closed")]
    [InlineData("rank")]
    [InlineData("role")]
    [InlineData("partial-merge")]
    public async Task Temple_name_change_honors_the_displayed_evidence_and_cannot_be_consumed_twice(string update)
    {
        await using var db = CreateDbContext();
        var player = new Player
        {
            Username = "Old", CurrentRank = "Lieutenant", Status = PlayerStatus.MISSING_PENDING_REVIEW,
            Snapshots = { new PlayerSnapshot { TotalLevel = 2000, Timestamp = DateTimeOffset.UtcNow } }
        };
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
        var http = new RecordingHttpClientFactory(["New"]);
        await using var provider = BuildProvider(db, new FakeWiseOldManClient(), new FixedTempleStats(new(2000, 0, 0, 0)));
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
        var changed = update != "heartbeat";
        switch (update)
        {
            case "closed": wom.Status = "DONE"; break;
            case "rank": player.CurrentRank = "Captain"; break;
            case "role": wom.MetadataJson = JsonUtil.Serialize(new { Username = "New", ActualWomRole = "Captain" }); break;
            case "heartbeat": player.LastSeen = DateTimeOffset.UtcNow; break;
            case "partial-merge":
                var competitor = new Player { Username = "Lindal", Status = PlayerStatus.MERGE_SUGGESTED };
                db.Add(competitor);
                await db.SaveChangesAsync();
                db.Add(CreateMergeEvent(competitor.Id, "MERGE_SUGGESTED", player.Username, player.Id));
                break;
        }
        await db.SaveChangesAsync();
        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(), button);
        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(), button);
        Assert.Equal(changed ? 2 : 1, responses.Count);
        Assert.All(responses, x => Assert.Equal(changed ? ReviewCases.Stale : "This rename review was already handled.", x));
        Assert.Equal(changed ? 0 : 1, await db.LifecycleEvents.CountAsync(x => x.EventType == TempleNameChangeReviewEventTypes.ActionApplied));
        Assert.Equal(changed ? "OPEN" : "DONE", missing.Status);
        if (update == "partial-merge")
        {
            await InvokePrivateAsync(worker, "PostTempleNameChangeNeededMessages", CancellationToken.None);
            Assert.False(await db.LifecycleEvents.AnyAsync(x =>
                x.EventType == TempleNameChangeReviewEventTypes.Required && x.Status == "OPEN"));
            Assert.Equal("OPEN", wom.Status);
            Assert.Equal("OPEN", missing.Status);
        }
        // Only a press on current evidence reads Temple, and only once.
        Assert.Equal(changed ? 0 : 1, http.RequestCount);
        Assert.Equal(changed ? "Old" : "New", player.Username);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Temple_guarded_review_posts_once_even_when_two_disjoint_pairs_prevent_global_discovery(
        bool expireGuarded, bool expireOther)
    {
        await using var db = CreateDbContext();
        var guarded = new Player { Username = "Old One", CurrentRank = "Lieutenant", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var other = new Player { Username = "Old Two", CurrentRank = "General", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var anchor = new Player { Username = "Anchor", Status = PlayerStatus.ACTIVE };
        db.AddRange(guarded, other, anchor);
        await db.SaveChangesAsync();

        LifecycleEvent[] Pair(Player old, string next) =>
        [
            new()
            {
                PlayerId = old.Id, EventType = "TEMPLE_MISSING_ACTION_REQUIRED", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-3),
                MetadataJson = JsonUtil.Serialize(new { old.Username })
            },
            new()
            {
                PlayerId = anchor.Id, EventType = "WOM_ONLY_ACTION_REQUIRED", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                MetadataJson = JsonUtil.Serialize(new { Username = next, ActualWomRole = old.CurrentRank })
            }
        ];
        var first = Pair(guarded, "New One");
        var second = Pair(other, "New Two");
        db.LifecycleEvents.AddRange(first.Concat(second));
        await db.SaveChangesAsync();
        var state = new FakeMessageState();
        var channel = CreateFakeMessageChannel(state, 321UL, 900UL);
        var http = new RecordingHttpClientFactory();
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel)
        });
        SetWorkerDiscordState(worker, 321UL);
        Task Tick() => InvokePrivateAsync(worker, "PostTempleNameChangeNeededMessages", CancellationToken.None);
        var reservations = db.LifecycleEvents.Where(e => e.EventType == TempleNameChangeReviewEventTypes.Required);

        // A poll alone must not pick between the two independent candidates.
        await Tick();
        Assert.Empty(await reservations.ToArrayAsync());
        await InvokePrivateAsync(worker, "TryPrepareRenameReviewForCommandAsync", new[] { guarded.Username }, CancellationToken.None);
        var reserved = await reservations.SingleAsync();
        Assert.Equal(guarded.Id, reserved.PlayerId);
        Assert.True(LifecycleMetadataMatcher.TryGetIntProperty(reserved.MetadataJson, "WomOnlyEventId", out var womId));
        Assert.Equal(first[1].Id, womId);
        Assert.Equal(0, state.SendCalls);

        // The six-hour limit governs new discovery, never delivery of a valid reservation.
        if (expireGuarded) foreach (var e in first) e.CreatedAt = e.CreatedAt.AddDays(-1);
        if (expireOther) foreach (var e in second) e.CreatedAt = e.CreatedAt.AddDays(-1);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await Tick();
        Assert.Equal(1, state.SendCalls);
        Assert.Equal(reserved.Id.ToString(), ReadMessageButtons(state.Message!).First().CustomId.Split(':')[2]);

        await Tick();
        Assert.Equal(1, state.SendCalls);
        Assert.Equal(reserved.Id, (await reservations.SingleAsync(e => e.Status == "OPEN")).Id);
        Assert.Equal(1, await db.LifecycleEvents.CountAsync(e => e.EventType == TempleNameChangeReviewEventTypes.DiscordPosted));
        Assert.Equal(4, await db.LifecycleEvents.CountAsync(e => e.Status == "OPEN" &&
            (e.EventType == "TEMPLE_MISSING_ACTION_REQUIRED" || e.EventType == "WOM_ONLY_ACTION_REQUIRED")));
        Assert.Equal(0, http.RequestCount);
    }

    [Theory]
    [InlineData("closed-only")]
    [InlineData("closed-reserved")]
    [InlineData("old-open")]
    [InlineData("old-unreserved")]
    [InlineData("removed-recovery")]
    [InlineData("old-open-in-place")]
    [InlineData("old-open-slash")]
    [InlineData("old-open-priority")]
    public async Task Temple_poll_reserves_current_evidence_and_refreshes_valid_persisted_cases_only(string scenario)
    {
        await using var db = CreateDbContext();
        var now = DateTimeOffset.UtcNow;
        var aged = scenario.StartsWith("old-", StringComparison.Ordinal);
        var closed = scenario.StartsWith("closed-", StringComparison.Ordinal);
        var removed = scenario == "removed-recovery";
        var old = new Player
        {
            Username = "Old", CurrentRank = "Lieutenant",
            Status = removed ? PlayerStatus.REMOVED_CONFIRMED : PlayerStatus.MISSING_PENDING_REVIEW
        };
        var anchor = new Player { Username = "Anchor", Status = PlayerStatus.ACTIVE };
        db.AddRange(old, anchor);
        await db.SaveChangesAsync();
        var when = aged ? now.AddDays(-2) : now.AddMinutes(-4);
        var missing = new LifecycleEvent
        {
            PlayerId = old.Id, EventType = "TEMPLE_MISSING_ACTION_REQUIRED", CreatedAt = when,
            MetadataJson = JsonUtil.Serialize(new { old.Username }), Status = removed ? "DONE" : "OPEN"
        };
        if (removed)
            db.Add(new LifecycleEvent
            {
                PlayerId = old.Id, EventType = "TEMPLE_MISSING_ACTION_APPLIED", CreatedAt = when.AddSeconds(5),
                MetadataJson = JsonUtil.Serialize(new { Action = "remove" }), Status = "DONE"
            });
        var wom = new LifecycleEvent
        {
            PlayerId = anchor.Id, EventType = "WOM_ONLY_ACTION_REQUIRED", CreatedAt = when.AddSeconds(10),
            MetadataJson = JsonUtil.Serialize(new { Username = "New", ActualWomRole = "Lieutenant" }),
            Status = closed ? "DONE" : "OPEN"
        };
        db.AddRange(missing, wom);
        await db.SaveChangesAsync();

        if (scenario == "closed-reserved" || scenario.StartsWith("old-open", StringComparison.Ordinal))
        {
            var required = new LifecycleEvent
            {
                PlayerId = old.Id, EventType = TempleNameChangeReviewEventTypes.Required, CreatedAt = when.AddSeconds(20),
                MetadataJson = JsonUtil.Serialize(new
                {
                    PreviousPlayerId = old.Id, PreviousUsername = old.Username, NewUsername = "New",
                    Rank = old.CurrentRank, WomRole = old.CurrentRank,
                    TempleMissingEventId = missing.Id, WomOnlyEventId = wom.Id
                })
            };
            db.Add(required);
            await db.SaveChangesAsync();
            db.Add(new LifecycleEvent
            {
                PlayerId = old.Id, EventType = TempleNameChangeReviewEventTypes.DiscordPosted,
                CreatedAt = when.AddSeconds(30), Status = "DONE",
                MetadataJson = JsonUtil.Serialize(new { RequiredEventId = required.Id, ChannelId = 321UL, DiscordMessageId = 900UL })
            });
            await db.SaveChangesAsync();
        }
        var state = new FakeMessageState();
        var channel = CreateFakeMessageChannel(state, 321UL, 900UL);
        var responses = new List<string>();
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        var worker = CreateWorker(provider, new RecordingHttpClientFactory(["Old"]), new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel),
            RespondToComponentAsync = (_, text, _) => { responses.Add(text); return Task.CompletedTask; },
            UpdateComponentMessageAsync = (_, _) => Task.CompletedTask
        });
        SetWorkerDiscordState(worker, 321UL);
        await InvokePrivateAsync(worker, "PostTempleNameChangeNeededMessages", CancellationToken.None);
        var requirements = await db.LifecycleEvents.Where(x => x.EventType == TempleNameChangeReviewEventTypes.Required).ToListAsync();
        if (closed || scenario == "old-unreserved")
        {
            if (scenario == "closed-reserved") Assert.Equal("DONE", Assert.Single(requirements).Status);
            else Assert.Empty(requirements);
            Assert.Equal(0, state.SendCalls);
            Assert.Equal("OPEN", missing.Status);
            // A closed review must not leave a card with working buttons behind.
            var leftBehind = scenario == "closed-reserved" ? 1 : 0;
            Assert.Equal(leftBehind, state.ModifyCalls);
            if (leftBehind == 1) Assert.Empty(ReadMessageButtons(state.Message!));
            Assert.Equal(leftBehind, await db.LifecycleEvents.CountAsync(x => x.EventType == "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED"));
            var cases = await ReviewCases.ReadAsync(db, default);
            Assert.False(cases.IsControlled(cases.Get(old.Id)!.Player));
            Assert.Equal(leftBehind, await db.LifecycleEvents.CountAsync(x => x.EventType == TempleNameChangeReviewEventTypes.SuppressedCard));
            return;
        }

        var open = Assert.Single(requirements);
        Assert.Equal("OPEN", open.Status);
        Assert.Equal(aged ? 1 : 0, state.ModifyCalls);
        Assert.Equal(aged ? 0 : 1, state.SendCalls);
        var button = ReadMessageButtons(state.Message!).First().CustomId.Split(':');
        Assert.Equal(4, button.Length);
        Assert.Equal(open.Id.ToString(), button[2]);
        var unchanged = open.MetadataJson;
        await InvokePrivateAsync(worker, "PostTempleNameChangeNeededMessages", CancellationToken.None);
        Assert.Equal(unchanged, open.MetadataJson);
        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(), button[..3]);
        Assert.Equal(ReviewCases.Stale, Assert.Single(responses));
        Assert.Equal("OPEN", wom.Status);
        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(), button);
        // Temple still has the old name, so the press settles nothing.
        Assert.StartsWith("<@77> Temple still shows `Old`", responses[1]);
        Assert.Equal(("OPEN", removed ? "DONE" : "OPEN", "OPEN"), (wom.Status, missing.Status, open.Status));
        Assert.DoesNotContain("ConfirmedAt", open.MetadataJson);
        Assert.Equal(PlayerStatus.ACTIVE, anchor.Status);

        if (!aged) return;
        // Reviews confirmed before Temple was checked first are still waiting.
        var legacy = System.Text.Json.Nodes.JsonNode.Parse(open.MetadataJson)!;
        legacy["ConfirmedAt"] = now;
        open.MetadataJson = legacy.ToJsonString();
        wom.Status = missing.Status = "DONE";
        await db.SaveChangesAsync();
        // A normal self-heal and a routine sync may both run while a human
        // changes Temple. Neither should manufacture a new missing episode.
        await InvokePrivateAsync(worker, "PostTempleMissingActionMessages", CancellationToken.None);
        await InvokePrivateAsync(worker, "PostWomMissingActionMessages", CancellationToken.None);
        var roles = new FakeWiseOldManClient(new Dictionary<string, string?>
        {
            ["Anchor"] = "Brassican", ["New"] = "Lieutenant"
        });
        if (scenario == "old-open-slash")
        {
            await MissingReviewLifecycle.EnsureOpenPairAsync(db, old, "discord-slash-update", default);
            await db.SaveChangesAsync();
        }
        if (scenario == "old-open-priority")
            Assert.Equal("Anchor", await ProcessQueuedPriorityRequestAsync(db, old, roles));
        else
            await new TrackerSyncService(db, new FakeTempleRoster(["Anchor"]), roles).SyncRosterAndQueueAsync(default);
        Assert.False((await ReviewCases.ReadAsync(db, default)).Get(old.Id)!.HasMissingEvidence);
        Assert.Equal("OPEN", open.Status);

        var inPlace = scenario == "old-open-in-place";
        if (!inPlace)
            await new TrackerSyncService(db, new FakeTempleRoster(["Anchor", "New"]), roles).SyncRosterAndQueueAsync(default);
        var verified = CreateWorker(provider, new RecordingHttpClientFactory(["Anchor", "New"]), new DiscordPromotionBotWorkerTestHooks());
        await InvokePrivateAsync(verified, "ReconcileConfirmedTempleNameChangesAsync", db, CancellationToken.None);
        Assert.Equal("DONE", open.Status);
        Assert.Equal("DONE", missing.Status);
        if (inPlace)
        {
            Assert.Equal("New", old.Username);
            Assert.Equal(PlayerStatus.ACTIVE, old.Status);
        }
        else
        {
            var target = await db.Players.SingleAsync(x => x.Username == "New");
            var review = (await ReviewCases.ReadAsync(db, default)).Get(target.Id)!;
            Assert.Equal(old.Id, review.SuggestedPrevious?.Id);
            Assert.NotNull(review.MergeRequiredId);
        }
    }

    [Theory]
    [InlineData("new")]
    [InlineData("same-pair")]
    [InlineData("other-pair")]
    [InlineData("closed")]
    [InlineData("replaced")]
    [InlineData("new-episode")]
    [InlineData("partial-merge")]
    [InlineData("same-pair-plus-partial")]
    [InlineData("unrelated-partial")]
    public async Task Confirmed_handoff_rereads_the_case_after_roster_wait_and_never_overwrites_a_competing_pair(string scenario)
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new TrackerDbContext(options);
        var old = new Player { Username = "Old", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var other = new Player { Username = "Other", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var current = new Player { Username = "Lindal", Status = PlayerStatus.NEW_PENDING_REVIEW };
        db.AddRange(old, other, current);
        await db.SaveChangesAsync();
        var pending = new LifecycleEvent
        {
            PlayerId = old.Id, EventType = TempleNameChangeReviewEventTypes.Required, CreatedAt = DateTimeOffset.UtcNow.AddDays(-1),
            MetadataJson = JsonUtil.Serialize(new
            {
                PreviousUsername = old.Username, PreviousPlayerId = old.Id, NewUsername = current.Username,
                Rank = old.CurrentRank, ConfirmedAt = DateTimeOffset.UtcNow.AddMinutes(-10)
            })
        };
        db.Add(pending);
        await db.SaveChangesAsync();
        var displayed = pending.MetadataJson;
        var http = new RecordingHttpClientFactory([current.Username]);
        string? pair = null;
        LifecycleEvent? partial = null;
        http.DuringRequest = async () =>
        {
            await using var otherDb = new TrackerDbContext(options);
            var observed = await otherDb.LifecycleEvents.SingleAsync();
            switch (scenario)
            {
                case "closed": observed.Status = "DONE"; break;
                case "replaced":
                    observed.Status = "DONE";
                    otherDb.Add(new LifecycleEvent
                    {
                        PlayerId = old.Id, EventType = pending.EventType,
                        MetadataJson = displayed, CreatedAt = DateTimeOffset.UtcNow
                    });
                    break;
                case "new-episode":
                    otherDb.Add(new LifecycleEvent
                    {
                        PlayerId = old.Id, EventType = "TEMPLE_MISSING_ACTION_REQUIRED",
                        MetadataJson = JsonUtil.Serialize(new { old.Username })
                    });
                    break;
                case "same-pair":
                case "same-pair-plus-partial":
                case "other-pair":
                    var owner = scenario == "other-pair" ? other : old;
                    (await otherDb.Players.SingleAsync(x => x.Id == current.Id)).Status = PlayerStatus.MERGE_SUGGESTED;
                    var suggested = CreateMergeEvent(current.Id, "MERGE_SUGGESTED", owner.Username, owner.Id);
                    pair = suggested.MetadataJson;
                    otherDb.AddRange(suggested, CreateMergeEvent(current.Id, "MERGE_ACTION_REQUIRED", owner.Username, owner.Id));
                    break;
            }
            if (scenario is "partial-merge" or "same-pair-plus-partial" or "unrelated-partial")
            {
                var competitor = new Player { Username = "Competitor", Status = PlayerStatus.MERGE_SUGGESTED };
                otherDb.Add(competitor);
                await otherDb.SaveChangesAsync();
                partial = new LifecycleEvent
                {
                    PlayerId = competitor.Id, EventType = "MERGE_SUGGESTED",
                    MetadataJson = JsonUtil.Serialize(new
                    {
                        NewPlayer = competitor.Username,
                        SuggestedPrevious = scenario == "unrelated-partial" ? other.Username : old.Username
                    })
                };
                otherDb.Add(partial);
            }
            await otherDb.SaveChangesAsync();
        };
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks());
        await InvokePrivateAsync(worker, "ReconcileConfirmedTempleNameChangesAsync", db, CancellationToken.None);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(1, http.RequestCount);
        var reviews = await db.LifecycleEvents.Where(x => x.EventType == pending.EventType).OrderBy(x => x.Id).ToListAsync();
        Assert.Equal(scenario is "new" or "same-pair" or "closed" or "replaced" or "unrelated-partial" ? "DONE" : "OPEN", reviews[0].Status);
        Assert.Equal(displayed, reviews[0].MetadataJson);
        if (scenario == "replaced") Assert.Equal("OPEN", reviews[1].Status);
        if (partial is not null)
        {
            var untouched = await db.LifecycleEvents.SingleAsync(x => x.Id == partial.Id);
            Assert.Equal(partial.MetadataJson, untouched.MetadataJson);
            Assert.Equal("OPEN", untouched.Status);
        }
        var merges = await db.LifecycleEvents.Where(x => x.PlayerId == current.Id && x.EventType.StartsWith("MERGE_")).ToListAsync();
        if (pair is not null)
        {
            Assert.Equal(2, merges.Count);
            Assert.All(merges, x => { Assert.Equal(pair, x.MetadataJson); Assert.Equal("OPEN", x.Status); });
        }
        else if (scenario is "new" or "unrelated-partial")
        {
            Assert.Equal(2, merges.Count);
            Assert.All(merges, x => Assert.True(LifecycleMetadataMatcher.HasIntProperty(x.MetadataJson, "PreviousPlayerId", old.Id)));
        }
        else Assert.Empty(merges);
        if (scenario == "new-episode")
            Assert.True(await db.LifecycleEvents.AnyAsync(x => x.EventType == "TEMPLE_MISSING_ACTION_REQUIRED" && x.Status == "OPEN"));
        Assert.Equal("Old", (await db.Players.SingleAsync(x => x.Id == old.Id)).Username);
        if (scenario == "same-pair-plus-partial")
        {
            // Posting the pair's Discord controls must not bypass live reconciliation.
            var channel = CreateFakeMessageChannel(new FakeMessageState(), 321UL, 900UL);
            var poster = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
            {
                ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel)
            });
            SetWorkerDiscordState(poster, 321UL);
            await InvokePrivateAsync(poster, "PostMergeActionMessages", CancellationToken.None);
            Assert.Equal("OPEN", (await db.LifecycleEvents.AsNoTracking().SingleAsync(x => x.Id == pending.Id)).Status);
        }
    }

    [Fact]
    public async Task Missing_removal_during_provider_call_cannot_consume_a_new_episode()
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new TrackerDbContext(options);
        var player = new Player { Username = "Missing", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        db.Add(player);
        await db.SaveChangesAsync();
        var missing = new LifecycleEvent
        {
            PlayerId = player.Id, EventType = "TEMPLE_MISSING_ACTION_REQUIRED",
            MetadataJson = JsonUtil.Serialize(new { player.Username })
        };
        db.Add(missing);
        await db.SaveChangesAsync();
        var calls = 0;
        var http = new RecordingHttpClientFactory
        {
            DuringRequest = async () =>
            {
                if (++calls == 1) return; // The Temple origin read precedes the WOM deletion.
                await using var other = new TrackerDbContext(options);
                other.Add(new LifecycleEvent
                {
                    PlayerId = player.Id, EventType = "WOM_MISSING_ACTION_REQUIRED", MetadataJson = missing.MetadataJson
                });
                await other.SaveChangesAsync();
            }
        };
        var responses = new List<string>();
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            RespondToComponentAsync = (_, text, _) => { responses.Add(text); return Task.CompletedTask; }
        });
        await InvokeHandlerAsync(worker, "HandleMissingTempleButtonAsync", CreateComponent(),
            ["missing", "remove", player.Id.ToString(), await VersionAsync(db, player.Id)]);
        Assert.Equal(new[] { HttpMethod.Get, HttpMethod.Delete }, http.Methods);
        var conflict = Assert.Single(responses);
        Assert.StartsWith(ReviewCases.ChangedDuringRequest, conflict);
        Assert.Contains("Wise Old Man: request accepted; membership not checked", conflict);
        Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, player.Status);
        Assert.Equal(2, await db.LifecycleEvents.CountAsync(x => x.Status == "OPEN"));
        Assert.False(db.ChangeTracker.HasChanges());
    }

    [Theory]
    [InlineData("fresh")]
    [InlineData("replaced")]
    [InlineData("legacy")]
    public async Task Requeue_deletes_only_the_displayed_card_and_allows_its_repost(string scenario)
    {
        await using var db = CreateDbContext();
        var old = new Player { Username = "Old", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var current = new Player { Username = "Lindal", Status = PlayerStatus.MERGE_SUGGESTED };
        db.AddRange(old, current);
        await db.SaveChangesAsync();
        var required = CreateMergeEvent(current.Id, "MERGE_ACTION_REQUIRED", old.Username, old.Id);
        db.AddRange(required, CreateMergeEvent(current.Id, "MERGE_SUGGESTED", old.Username, old.Id));
        await db.SaveChangesAsync();
        var review = (await ReviewCases.ReadAsync(db, default)).Get(current.Id)!;
        string Metadata(ulong id) => JsonUtil.Serialize(new
        {
            RequiredEventId = required.Id, ReviewVersion = review.Version,
            ChannelId = 321UL, DiscordMessageId = id
        });
        var posted = new LifecycleEvent
        {
            PlayerId = current.Id, EventType = "MERGE_DISCORD_POSTED", Status = "DONE", MetadataJson = Metadata(900)
        };
        db.Add(posted);
        await db.SaveChangesAsync();
        var request = new LifecycleEvent
        {
            PlayerId = current.Id, EventType = "DISCORD_REVIEW_REQUEUE_REQUESTED",
            MetadataJson = scenario == "legacy" ? "{}" :
                JsonUtil.Serialize(new { PostsVersion = (await review.CapturePostsAsync(db, default)).Version })
        };
        db.Add(request);
        if (scenario == "replaced") posted.MetadataJson = Metadata(901);
        await db.SaveChangesAsync();
        var state = new FakeMessageState();
        var channel = CreateFakeMessageChannel(state, 321UL, 900UL, guildId: 123);
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        var worker = CreateWorker(provider, new RecordingHttpClientFactory(), new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel)
        });
        using var gateway = SetOfflineGuild(worker, 321);
        await InvokePrivateAsync(worker, "ProcessReviewCardRequeueRequests", CancellationToken.None);
        Assert.Equal("DONE", request.Status);
        Assert.Equal(scenario == "fresh" ? 1 : 0, state.DeleteCalls);
        await InvokePrivateAsync(worker, "PostMergeActionMessages", CancellationToken.None);
        Assert.Equal(scenario == "fresh" ? 1 : 0, state.SendCalls);
        Assert.Equal("OPEN", required.Status);
    }

    [Fact]
    public async Task Inline_abort_restores_quoted_candidate_and_cancels_only_its_own_pending_deletion()
    {
        await using var db = CreateDbContext();
        var owner = new Player { Username = "Current", Status = PlayerStatus.ACTIVE };
        db.Add(owner);
        await db.SaveChangesAsync();
        var candidate = new PromotionCandidate
        {
            PlayerId = owner.Id, Status = PromotionStatus.PENDING, CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-3)
        };
        db.Add(candidate);
        await db.SaveChangesAsync();
        var post = new LifecycleEvent
        {
            PlayerId = owner.Id, EventType = "PROMOTION_DISCORD_POSTED", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
            MetadataJson = JsonUtil.Serialize(new
            {
                CandidateId = candidate.Id.ToString(), ChannelId = "321", DiscordMessageId = "900", SupersededByMerge = "true"
            })
        };
        var abort = new LifecycleEvent
        {
            PlayerId = owner.Id, EventType = "MERGE_ACTION_APPLIED", CreatedAt = DateTimeOffset.UtcNow
        };
        LifecycleEvent Schedule(ulong id) => new()
        {
            PlayerId = owner.Id, EventType = "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED",
            MetadataJson = JsonUtil.Serialize(new { ChannelId = 321UL, DiscordMessageId = id, Extra = new { Reason = "merge-action-handled" } })
        };
        var own = Schedule(900);
        var other = Schedule(901);
        db.AddRange(post, abort, own, other);
        await db.SaveChangesAsync();
        var responses = new List<string>();
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        var worker = CreateWorker(provider, new RecordingHttpClientFactory(), new DiscordPromotionBotWorkerTestHooks
        {
            RespondToComponentAsync = (_, text, _) => { responses.Add(text); return Task.CompletedTask; }
        });
        await InvokePrivateAsync(worker, "RestorePromotionCardsAfterMergeAbortAsync", db, abort, CancellationToken.None);
        await db.SaveChangesAsync();
        Assert.Equal("DONE", own.Status);
        Assert.True(DiscordDeleteScheduleMatcher.IsCancelled(own));
        Assert.Equal("OPEN", other.Status);
        Assert.True(LifecycleMetadataMatcher.HasStringProperty(post.MetadataJson, "ReenableAfterMergeAbort", "true"));
        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(), ["promo", "rename", candidate.Id.ToString()]);
        Assert.Equal(ReviewCases.Stale, Assert.Single(responses));
        Assert.False(db.ChangeTracker.HasChanges());
    }

    [Theory]
    [InlineData("Member", "Brassican", true)]
    [InlineData("  mEmBeR ", "Captain", true)]
    [InlineData("Member", "Member")]
    [InlineData("Member", "Imp")]
    [InlineData("Member", "Unknown")]
    [InlineData("Imp")]
    [InlineData("Recruit")]
    [InlineData("Unknown")]
    [InlineData("")]
    [InlineData(null)]
    public async Task Wom_rank_card_hides_non_clan_import_but_keeps_review_actions(
        string? role, string rank = "Brassican", bool export = false)
    {
        await using var db = CreateDbContext();
        var (_, required) = await SeedMismatchAsync(db, rank, role);
        var state = new FakeMessageState();
        var channel = CreateFakeMessageChannel(state, 321UL, 900UL);
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        var worker = CreateWorker(provider, new RecordingHttpClientFactory(), new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel)
        });
        SetWorkerDiscordState(worker, 321UL);

        await InvokePrivateAsync(worker, "PostWomRankMismatchMessages", CancellationToken.None);

        var suffix = $"{required.PlayerId}:{required.Id}";
        var expected = new List<string> { $"womrank:dismiss:{suffix}", $"womrank:ignore:{suffix}" };
        if (export)
        {
            var button = Assert.Single(ReadMessageButtons(state.Message!), b => b.CustomId.StartsWith($"womrank:sync_db_to_wom:{suffix}:"));
            Assert.Equal($"Set WOM to {rank}", button.Label);
            Assert.Contains(button.Label!, state.Description);
            expected.Insert(0, button.CustomId);
        }
        else Assert.DoesNotContain("Set WOM to", state.Description);
        AssertActualButtons(state, expected);
        Assert.Contains("can't be imported", state.Description);
        Assert.DoesNotContain("Set tracker to", state.Description);
        Assert.Equal("OPEN", required.Status);
    }

    [Theory]
    [InlineData("timestamp", "Brassican", true)]
    [InlineData("timestamp", "Member", true)]
    [InlineData("timestamp", "General", true)]
    [InlineData("patched", "Brassican", false)]
    [InlineData("different-message", "Brassican", false)]
    [InlineData("missing-expected", "Brassican", false)]
    [InlineData("role", "Brassican", false)]
    [InlineData("member", "Brassican", false)]
    [InlineData("expected", "Brassican", false)]
    [InlineData("standing", "Brassican", false)]
    [InlineData("name", "Brassican", false)]
    [InlineData("renamed", "Brassican", false)]
    [InlineData("inactive", "Brassican", false)]
    [InlineData("closed", "Brassican", false)]
    [InlineData("legacy", "Brassican", false)]
    [InlineData("legacy-member", "Brassican", false)]
    [InlineData("wrong-event", "Brassican", false)]
    public async Task Wom_rank_import_requires_current_card_and_assignable_role(string change, string rank, bool accepted)
    {
        await using var db = CreateDbContext();
        var (player, required) = await SeedMismatchAsync(db, rank, " cApTaIn ");
        var state = new FakeMessageState();
        var channel = CreateFakeMessageChannel(state, 321UL, 900UL);
        var responses = new List<string>();
        var http = new RecordingHttpClientFactory();
        var wom = new FakeWiseOldManClient();
        var edits = 0;
        await using var provider = BuildProvider(db, wom);
        var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel),
            RespondToComponentAsync = (_, text, _) => { responses.Add(text); return Task.CompletedTask; },
            UpdateComponentMessageAsync = (_, _) => { edits++; return Task.CompletedTask; }
        });
        SetWorkerDiscordState(worker, 321UL);
        await InvokePrivateAsync(worker, "PostWomRankMismatchMessages", CancellationToken.None);
        var import = Assert.Single(ReadMessageButtons(state.Message!), x => x.CustomId.StartsWith("womrank:sync_wom_to_db:"));
        Assert.InRange(import.CustomId.Length, 1, 100);
        var parts = import.CustomId.Split(':');

        // Roster sync rewrites metadata in place, even if only DetectedAt changed.
        if (change == "standing") player.CurrentRank = "General";
        if (change == "renamed") player.Username = "Other";
        if (change == "inactive") player.Status = PlayerStatus.MISSING_PENDING_REVIEW;
        if (change == "closed") required.Status = "DONE";
        required.MetadataJson = JsonUtil.Serialize(new
        {
            Username = change == "name" ? "Other" : "test_player",
            ExpectedRank = change switch { "expected" => "General", "missing-expected" => null, _ => rank },
            ActualWomRole = change switch { "member" or "legacy-member" => "Member", "role" or "patched" => "General", _ => " cApTaIn " },
            DetectedAt = DateTimeOffset.UtcNow
        });
        if (change == "patched")
        {
            // Even the stored post now describes the new role. A queued click on the old button must still fail.
            await db.SaveChangesAsync();
            var poster = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
            {
                ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel)
            });
            SetWorkerDiscordState(poster, 321UL);
            await InvokePrivateAsync(poster, "PostWomRankMismatchMessages", CancellationToken.None);
            Assert.Equal(1, state.ModifyCalls);
            Assert.DoesNotContain(ReadMessageButtons(state.Message!), x => x.CustomId == import.CustomId);
        }
        if (change == "different-message")
        {
            var post = await db.LifecycleEvents.SingleAsync(x => x.EventType == "WOM_RANK_MISMATCH_DISCORD_POSTED");
            post.MetadataJson = post.MetadataJson.Replace("\"DiscordMessageId\":900", "\"DiscordMessageId\":901");
        }
        var unrelated = new LifecycleEvent
        {
            PlayerId = player.Id, EventType = required.EventType, MetadataJson = required.MetadataJson, Status = "OPEN"
        };
        db.LifecycleEvents.Add(unrelated);
        await db.SaveChangesAsync();
        if (change == "legacy") parts = parts[..3];
        if (change == "legacy-member") parts = parts[..4];
        if (change == "wrong-event") parts[3] = unrelated.Id.ToString();
        var rankBefore = player.CurrentRank;
        var saves = 0;
        db.SavingChanges += (_, _) => saves++;
        db.ChangeTracker.Clear();

        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(), parts);

        Assert.Equal(0, http.RequestCount);
        Assert.Equal(accepted ? 1 : 0, wom.Invalidations);
        Assert.Equal(accepted ? 1 : 0, edits);
        Assert.Equal(accepted ? 0 : 1, responses.Count);
        if (!accepted)
        {
            Assert.Equal(0, saves);
            Assert.False(db.ChangeTracker.HasChanges());
        }
        db.ChangeTracker.Clear();
        Assert.Equal(accepted ? "Captain" : rankBefore, (await db.Players.SingleAsync()).CurrentRank);
        Assert.Equal(accepted ? "DONE" : required.Status, (await db.LifecycleEvents.SingleAsync(x => x.Id == required.Id)).Status);
        Assert.Equal("OPEN", (await db.LifecycleEvents.SingleAsync(x => x.Id == unrelated.Id)).Status);
        var actions = await db.LifecycleEvents.Where(x => x.EventType == "WOM_RANK_MISMATCH_ACTION_APPLIED").ToListAsync();
        if (!accepted) Assert.Empty(actions);
        else
        {
            using var audit = JsonDocument.Parse(Assert.Single(actions).MetadataJson);
            Assert.Equal("Captain", audit.RootElement.GetProperty("DbRankAfter").GetString());
            Assert.Equal(required.Id, audit.RootElement.GetProperty("RequiredEventId").GetInt32());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Wom_rank_card_recovery_rejects_retired_click_and_allows_current_card(bool requeue)
    {
        await using var db = CreateDbContext();
        var (player, required) = await SeedMismatchAsync(db, "Brassican", "Captain");
        var state = new FakeMessageState();
        var channel = CreateFakeMessageChannel(state, 321UL, 900UL, guildId: 123);
        var responses = new List<string>();
        var http = new RecordingHttpClientFactory();
        var wom = new FakeWiseOldManClient();
        await using var provider = BuildProvider(db, wom);
        var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel),
            RespondToComponentAsync = (_, text, _) => { responses.Add(text); return Task.CompletedTask; },
            UpdateComponentMessageAsync = (_, _) => Task.CompletedTask
        });
        using var gateway = SetOfflineGuild(worker, 321);
        Task Post() => InvokePrivateAsync(worker, "PostWomRankMismatchMessages", CancellationToken.None);
        string[] Button() => Assert.Single(ReadMessageButtons(state.Message!),
            x => x.CustomId.StartsWith("womrank:sync_wom_to_db:")).CustomId.Split(':');
        await Post();
        var old = Button();
        var posted = await db.LifecycleEvents.SingleAsync(x => x.EventType == "WOM_RANK_MISMATCH_DISCORD_POSTED");
        if (requeue)
        {
            var review = (await ReviewCases.ReadAsync(db, default)).Get(player.Id)!;
            db.Add(new LifecycleEvent
            {
                PlayerId = player.Id, EventType = "DISCORD_REVIEW_REQUEUE_REQUESTED",
                MetadataJson = JsonUtil.Serialize(new { PostsVersion = (await review.CapturePostsAsync(db, default)).Version })
            });
            await db.SaveChangesAsync();
            await InvokePrivateAsync(worker, "ProcessReviewCardRequeueRequests", CancellationToken.None);
            Assert.Equal(1, state.DeleteCalls);
            await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(), old);
            Assert.Single(responses);
            Assert.Equal(0, wom.Invalidations);
            Assert.Equal("OPEN", required.Status);
            state = new FakeMessageState();
            channel = CreateFakeMessageChannel(state, 321UL, 901UL, guildId: 123);
            await Post();
            Assert.Equal(1, state.SendCalls);
            // Equal timestamps must still select the newer post, as CapturePostsAsync does.
            var replacement = await db.LifecycleEvents.SingleAsync(x =>
                x.EventType == posted.EventType && x.Id != posted.Id);
            replacement.CreatedAt = posted.CreatedAt;
            await db.SaveChangesAsync();
        }
        else
        {
            required.MetadataJson = JsonUtil.Serialize(new { player.Username, ExpectedRank = "Brassican", ActualWomRole = "General" });
            await db.SaveChangesAsync();
            // Start the patch with a cold cache, then retry with the same worker after a failed save.
            typeof(DiscordPromotionBotWorker).GetMethod("InvalidateMessagePatchFingerprint",
                BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(worker, [900UL]);
            void FailOnce(object? _, SavingChangesEventArgs args) => throw new DbUpdateException("Synthetic write failure");
            db.SavingChanges += FailOnce;
            await Assert.ThrowsAsync<DbUpdateException>(Post);
            db.SavingChanges -= FailOnce;
            Assert.Equal(1, state.ModifyCalls);
            db.ChangeTracker.Clear();
            await Post();
            var durable = await db.LifecycleEvents.AsNoTracking().SingleAsync(x => x.Id == posted.Id);
            Assert.True(LifecycleMetadataMatcher.HasStringProperty(durable.MetadataJson, "ActualWomRole", "General"));
        }
        db.ChangeTracker.Clear();
        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(requeue ? 901UL : 900UL), Button());
        db.ChangeTracker.Clear();
        Assert.Equal(requeue ? "Captain" : "General", (await db.Players.SingleAsync()).CurrentRank);
        Assert.Equal("DONE", (await db.LifecycleEvents.SingleAsync(x => x.Id == required.Id)).Status);
        Assert.Equal(1, wom.Invalidations);
        Assert.Equal(0, http.RequestCount);
    }

    private static async Task<(Player, LifecycleEvent)> SeedMismatchAsync(TrackerDbContext db, string rank, string? role)
    {
        var player = new Player { Username = "Test Player", CurrentRank = rank, Status = PlayerStatus.ACTIVE };
        db.Players.Add(player);
        await db.SaveChangesAsync();
        var required = new LifecycleEvent
        {
            PlayerId = player.Id,
            EventType = "WOM_RANK_MISMATCH_REQUIRED",
            MetadataJson = JsonUtil.Serialize(new { player.Username, ExpectedRank = rank, ActualWomRole = role }),
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.LifecycleEvents.Add(required);
        await db.SaveChangesAsync();
        return (player, required);
    }

    private static DiscordPromotionBotWorker CreateWorker(
        IServiceProvider provider,
        IHttpClientFactory httpClientFactory,
        DiscordPromotionBotWorkerTestHooks hooks,
        IPlayerUpdateQueue? priorityQueue = null,
        bool disableWomWrites = false)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TempleOsrs:GroupId"] = "449",
                ["TempleOsrs:ApiKey"] = "temple-key",
                ["WiseOldMan:GroupId"] = "7173",
                ["WiseOldMan:VerificationCode"] = disableWomWrites ? null : "wom-code"
            })
            .Build();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var reporter = new AppStatusReporter(scopeFactory, NullLogger<AppStatusReporter>.Instance);
        return new DiscordPromotionBotWorker(
            scopeFactory,
            configuration,
            httpClientFactory,
            new TempleRosterCache(),
            priorityQueue ?? new PlayerUpdateQueue(),
            reporter,
            NullLogger<DiscordPromotionBotWorker>.Instance,
            hooks);
    }

    private static ServiceProvider BuildProvider(TrackerDbContext db, IWiseOldManClient wiseOldManClient, ITempleProbeClient? temple = null)
    {
        return new ServiceCollection()
            .AddSingleton(db)
            .AddSingleton(wiseOldManClient)
            .AddSingleton(temple ?? new FixedTempleStats(null))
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

    private static Discord.WebSocket.DiscordSocketClient SetOfflineGuild(DiscordPromotionBotWorker worker, ulong channelId)
    {
        var client = DiscordRankAuditPrivacyTests.CreateOfflineClient();
        SetField(worker, "_client", client);
        SetField(worker, "_options", new DiscordBotOptions { ChannelId = channelId, GuildId = 123 });
        return client;
    }

    private static void SetWorkerDiscordState(DiscordPromotionBotWorker worker, ulong channelId)
    {
        var clientType = Type.GetType("Discord.WebSocket.DiscordSocketClient, Discord.Net.WebSocket")!;
        var client = RuntimeHelpers.GetUninitializedObject(clientType);
        SetField(worker, "_client", client);
        SetField(worker, "_options", new DiscordBotOptions { ChannelId = channelId });
    }

    private static object CreateFakeMessageChannel(FakeMessageState state, ulong channelId, ulong messageId, ulong guildId = 0)
    {
        var channelType = guildId == 0 ? typeof(Discord.IMessageChannel) : typeof(Discord.ITextChannel);
        var userMessageType = Type.GetType("Discord.IUserMessage, Discord.Net.Core")!;
        var channel = (FakeMessageChannelProxy)DispatchProxy.Create(channelType, typeof(FakeMessageChannelProxy));
        var message = (FakeUserMessageProxy)DispatchProxy.Create(userMessageType, typeof(FakeUserMessageProxy));
        state.Channel = channel;
        state.Message = message;
        channel.State = state;
        channel.ChannelId = channelId;
        channel.GuildId = guildId;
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
            var label = component.GetType().GetProperty("Label")?.GetValue(component) as string;
            var style = component.GetType().GetProperty("Style")?.GetValue(component)?.ToString();
            yield return new DiscordButtonState(customId, disabled, label, style);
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

    private sealed record DiscordButtonState(string CustomId, bool IsDisabled, string? Label, string? Style);

    private static void CaptureComponentCollection(FakeMessageState state, object? messageComponent, bool supplied)
    {
        state.ComponentsWereSupplied = supplied;
        state.ComponentCollection = supplied
            ? messageComponent?.GetType().GetProperty("Components")?.GetValue(messageComponent)
            : null;
    }

    private static object? ReadOptionalValue(object? optional)
    {
        if (optional is null || optional.GetType().GetProperty("IsSpecified")?.GetValue(optional) is false) return null;
        try
        {
            return optional.GetType().GetProperty("Value")?.GetValue(optional);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static object CreateComponent(ulong messageId = 900UL, Discord.Embed? sourceEmbed = null, ulong userId = 77UL)
    {
        var userType = Type.GetType("Discord.WebSocket.SocketGlobalUser, Discord.Net.WebSocket")!;
        var messageType = Type.GetType("Discord.WebSocket.SocketUserMessage, Discord.Net.WebSocket")!;
        var componentType = Type.GetType("Discord.WebSocket.SocketMessageComponent, Discord.Net.WebSocket")!;
        var channelType = Type.GetType("Discord.WebSocket.ISocketMessageChannel, Discord.Net.WebSocket")!;
        var user = RuntimeHelpers.GetUninitializedObject(userType);
        SetField(user, "<Username>k__BackingField", "tester");
        SetField(user, "<Id>k__BackingField", userId);

        var channel = DispatchProxy.Create(channelType, typeof(SocketMessageChannelProxy));
        var message = RuntimeHelpers.GetUninitializedObject(messageType);
        SetField(message, "<Id>k__BackingField", messageId);
        SetField(message, "<Channel>k__BackingField", channel);
        SetField(message, "<Author>k__BackingField", user);
        var componentInterfaceType = Type.GetType("Discord.IMessageComponent, Discord.Net.Core")!;
        SetField(message, "_embeds", sourceEmbed is { } source ? ImmutableArray.Create(source) : ImmutableArray<Discord.Embed>.Empty);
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
        public string? SentText { get; set; }
        public string? Content { get; set; }
        public bool FailNextEdit { get; set; }
        public object? Channel { get; set; }
        public object? Message { get; set; }
        public object? ComponentCollection { get; set; }
        public bool ComponentsWereSupplied { get; set; }
        public int GetCalls { get; set; }
        public Func<Task<Discord.IMessage>>? GatedLookup { get; set; }
        public Func<Task>? GatedEdit { get; set; }
        public Discord.Embed? SourceEmbed { get; init; }
        public Discord.Embed? SentEmbed { get; set; }
        public Discord.Embed? ModifiedEmbed { get; set; }
        public string Description { get; set; } = "";
        public int SendCalls { get; set; }
        public int ModifyCalls { get; set; }
        public int DeleteCalls { get; set; }
    }

    private class FakeMessageChannelProxy : DispatchProxy
    {
        public FakeMessageState State { get; set; } = null!;
        public ulong ChannelId { get; set; }
        public ulong GuildId { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null) return null;
            if (targetMethod.Name == "get_Id") return ChannelId;
            if (targetMethod.Name == "get_GuildId") return GuildId;
            if (targetMethod.Name == "GetMessageAsync")
            {
                State.GetCalls++;
                if (State.GatedLookup is { } lookup) return lookup();
                return CreateTaskResult(targetMethod.ReturnType, State.Message);
            }
            if (targetMethod.Name == "SendMessageAsync")
            {
                State.SendCalls++;
                State.SentText = State.Content = args?[0] as string;
                if (args is { Length: > 2 } && args[2] is Discord.Embed embed)
                {
                    State.SentEmbed = embed;
                    State.Description = embed.Description;
                }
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
                return State.SourceEmbed is { } source ? new[] { source } : Array.Empty<Discord.Embed>();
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
                if (State.FailNextEdit)
                {
                    State.FailNextEdit = false;
                    return Task.FromException(new HttpRequestException("Temporary Discord edit failure"));
                }
                if (args is { Length: > 0 } && args[0] is Delegate callback)
                {
                    var propertiesType = Type.GetType("Discord.MessageProperties, Discord.Net.Core")!;
                    var properties = Activator.CreateInstance(propertiesType)!;
                    callback.DynamicInvoke(properties);
                    if (properties is Discord.MessageProperties { Content.IsSpecified: true } text) State.Content = text.Content.Value;
                    if (properties is Discord.MessageProperties { Embed.IsSpecified: true } changed)
                        State.ModifiedEmbed = changed.Embed.Value;
                    var optionalComponents = propertiesType.GetProperty("Components")!.GetValue(properties);
                    var componentValue = ReadOptionalValue(optionalComponents);
                    CaptureComponentCollection(State, componentValue, componentValue is not null);
                }
                return State.GatedEdit?.Invoke() ?? Task.CompletedTask;
            }
            if (targetMethod.Name == "DeleteAsync")
            {
                State.DeleteCalls++;
                return Task.CompletedTask;
            }

            return CreateTaskResult(targetMethod.ReturnType, null);
        }
    }

    [Theory]
    [InlineData("Test Name", " TEST_name ", PlayerStatus.ACTIVE)]
    [InlineData("Test_Name", "test NAME", PlayerStatus.NEW_PENDING_REVIEW)]
    [InlineData("Test_Name", "test name", PlayerStatus.MERGE_SUGGESTED)]
    [InlineData("Test Name", "test__name", PlayerStatus.ACTIVE, false)]
    public async Task Priority_roster_uses_same_name_as_regular_sync(
        string stored, string observed, PlayerStatus status, bool present = true)
    {
        await using var db = CreateDbContext();
        var player = new Player { Username = stored, Status = status };
        db.AddRange(player, new Player { Username = "Anchor", Status = PlayerStatus.ACTIVE });
        await db.SaveChangesAsync();
        if (status == PlayerStatus.MERGE_SUGGESTED)
        {
            foreach (var type in new[] { "MERGE_SUGGESTED", "MERGE_ACTION_REQUIRED" })
                db.Add(new LifecycleEvent { PlayerId = player.Id, EventType = type,
                    MetadataJson = JsonUtil.Serialize(new { NewPlayer = stored, SuggestedPrevious = "Old" }) });
        }
        if (status == PlayerStatus.NEW_PENDING_REVIEW)
            db.Add(new LifecycleEvent { PlayerId = player.Id, EventType = "NEW_PLAYER" });
        await db.SaveChangesAsync();
        var originalReviews = await db.LifecycleEvents.Select(x => x.Id).ToArrayAsync();
        var observedName = UsernameRules.NormalizeUsername(observed);
        var roles = new FakeWiseOldManClient(new Dictionary<string, string?>
        {
            ["Anchor"] = "Brassican", [observedName] = "Brassican"
        });

        var firstLookups = new List<string>();
        for (var scan = 0; scan < 2; scan++)
            firstLookups.Add(await ProcessQueuedPriorityRequestAsync(db, player, roles, ["Anchor", observed]));

        db.ChangeTracker.Clear();
        var persisted = await db.Players.SingleAsync(x => x.Id == player.Id);
        Assert.Equal(stored, persisted.Username);
        Assert.Equal(present ? status : PlayerStatus.MISSING_PENDING_REVIEW, persisted.Status);
        Assert.Equal(present ? 2 : 3, await db.Players.CountAsync());
        var events = await db.LifecycleEvents.Where(x => x.PlayerId == player.Id).ToListAsync();
        // The fake returns no stats: a present player still needs a retry.
        Assert.Equal(2, events.Count(x => x.EventType == "PRIORITY_UPDATE_REQUEST" && x.Status == (present ? "OPEN" : "DONE")));
        Assert.All(originalReviews, id => Assert.Equal("OPEN", events.Single(x => x.Id == id).Status));
        foreach (var type in new[] { "MISSING_IN_ROSTER", "TEMPLE_MISSING_ACTION_REQUIRED" })
        {
            // A regular scan can repair ACTIVE in the same cycle. Even a closed
            // false episode would be evidence that the priority pass got it wrong.
            var rows = events.Where(x => x.EventType == type);
            if (present) Assert.Empty(rows);
            else
            {
                var row = Assert.Single(rows);
                Assert.Equal("OPEN", row.Status);
                Assert.True(LifecycleMetadataMatcher.HasStringProperty(row.MetadataJson, "Source", "PRIORITY_UPDATE_REQUEST"));
            }
        }
        if (!present)
            Assert.Equal(PlayerStatus.NEW_PENDING_REVIEW, (await db.Players.SingleAsync(x => x.Username == observedName)).Status);
        Assert.All(firstLookups, name => Assert.Equal(present ? stored : observedName, name));
    }

    [Theory]
    [InlineData("Test_A B", null, "test a_b", "Test_A B")]
    [InlineData("Test A B", null, "TEST_A_B", "Test A B")]
    [InlineData("Test_A B", "Test A_B", "test_a_b", null)]
    [InlineData("Test_A B", "test_a b", "TEST_A B", null)]
    [InlineData("Test_A B", "Test A_B", "test a_b", "Test A_B")]
    [InlineData("Test_A B", "Test A_B", "Test_A B", "Test_A B")]
    [InlineData("Test_A B", null, "test__a_b", null)]
    public async Task Priority_update_command_requires_a_unique_target(
        string first, string? second, string input, string? expected)
    {
        await using var db = CreateDbContext();
        db.Add(new Player { Username = first, Status = PlayerStatus.ACTIVE });
        if (second is not null) db.Add(new Player { Username = second, Status = PlayerStatus.ACTIVE });
        await db.SaveChangesAsync();
        var http = new RecordingHttpClientFactory(["test_a_b"]);
        var queue = new PlayerUpdateQueue();
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks(), queue);
        var method = typeof(DiscordPromotionBotWorker).GetMethod("QueuePriorityUpdateAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var response = await (Task<string>)method.Invoke(worker, [input, "Tester"])!;

        db.ChangeTracker.Clear();
        var rows = await db.LifecycleEvents.ToListAsync();
        Assert.All(await db.Players.ToListAsync(), x => Assert.Equal(PlayerStatus.ACTIVE, x.Status));
        if (expected is null)
        {
            Assert.Contains(second is null ? "No player found" : "Multiple players", response);
            Assert.Empty(rows);
            Assert.Equal(0, http.RequestCount);
            Assert.False(queue.TryDequeue(out _));
            return;
        }

        var target = await db.Players.SingleAsync(x => x.Username == expected);
        Assert.Contains(expected, response);
        Assert.Equal(1, http.RequestCount);
        Assert.True(queue.TryDequeue(out var queuedId, out var requestIds));
        Assert.Equal(target.Id, queuedId);
        Assert.Equal(Assert.Single(rows, x => x.EventType == "PRIORITY_UPDATE_REQUEST").Id, Assert.Single(requestIds));
        Assert.Equal(2, rows.Count);
        foreach (var type in new[] { "PRIORITY_UPDATE_REQUEST", RenameReviewEventTypes.RecheckRequested })
        {
            var row = Assert.Single(rows, x => x.EventType == type);
            Assert.Equal(target.Id, row.PlayerId);
            Assert.True(LifecycleMetadataMatcher.HasStringProperty(row.MetadataJson, "Player", expected, StringComparison.Ordinal));
        }
    }

    private static async Task<string> ProcessQueuedPriorityRequestAsync(TrackerDbContext db, Player old, IWiseOldManClient roles,
        string[]? rosterNames = null)
    {
        var request = new LifecycleEvent { PlayerId = old.Id, EventType = "PRIORITY_UPDATE_REQUEST" };
        db.Add(request);
        await db.SaveChangesAsync();
        var roster = new FakeTempleRoster(rosterNames ?? ["Anchor"]);
        await using var services = new ServiceCollection()
            .AddSingleton(db)
            .AddSingleton(roles)
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<ITempleClient>(roster)
            .AddScoped<ITrackerSyncService, TrackerSyncService>()
            .BuildServiceProvider();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var status = new AppStatusReporter(factory, NullLogger<AppStatusReporter>.Instance);
        using var tracker = new TrackerWorker(factory, new PlayerUpdateQueue(), status, NullLogger<TrackerWorker>.Instance);
        await tracker.StartAsync(default);
        try
        {
            // The first player lookup occurs after processing the priority batch
            // and the subsequent regular roster sync. Don't depend on a sleep.
            var firstLookup = await roster.FirstLookup.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(firstLookup == old.Username ? "OPEN" : "DONE", request.Status);
            return firstLookup;
        }
        finally
        {
            await tracker.StopAsync(default);
        }
    }

    private sealed class FakeTempleRoster(IReadOnlyList<string> names) : ITempleClient
    {
        public TaskCompletionSource<string> FirstLookup { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IReadOnlyList<string>> GetRosterAsync(CancellationToken ct) => Task.FromResult(names);
        public Task<PlayerStatsDto?> GetPlayerStatsAsync(string username, CancellationToken ct)
        {
            FirstLookup.TrySetResult(username);
            return Task.FromResult<PlayerStatsDto?>(null);
        }
        public Task<int?> GetPetsAsync(string username, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class FixedTempleStats(PlayerStatsDto? stats) : ITempleProbeClient
    {
        public PlayerStatsDto? Stats { get; set; } = stats;
        public int Reads { get; private set; }
        public Task<PlayerStatsDto?> GetPlayerStatsOnceAsync(string username, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(Stats);
        }
        public Task<int?> GetPetsOnceAsync(string username, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class RecordingHttpClientFactory : IHttpClientFactory
    {
        private readonly IReadOnlyCollection<string> templeRoster;
        public string? RosterJson { get; set; }
        public List<HttpMethod> Methods { get; } = [];
        public Func<HttpRequestMessage, HttpStatusCode>? StatusFor { get; set; }

        public RecordingHttpClientFactory(IEnumerable<string>? templeRoster = null)
        {
            this.templeRoster = templeRoster?.ToArray() ?? [];
        }

        public Func<Task>? DuringRequest { get; set; }
        public int RequestCount { get; private set; }

        public HttpClient CreateClient(string name) => new(new RecordingHandler(this));

        private sealed class RecordingHandler(RecordingHttpClientFactory owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                owner.RequestCount++;
                owner.Methods.Add(request.Method);
                if (owner.DuringRequest is not null) await owner.DuringRequest();
                var response = new HttpResponseMessage(owner.StatusFor?.Invoke(request) ?? HttpStatusCode.OK)
                {
                    Content = new StringContent("private-response")
                };
                if (request.Method == HttpMethod.Get)
                {
                    response.Content = new StringContent(owner.RosterJson ?? JsonSerializer.Serialize(owner.templeRoster));
                }
                return response;
            }
        }
    }

    private sealed class FakeWiseOldManClient : IWiseOldManClient
    {
        private readonly IReadOnlyDictionary<string, string?> roles;

        public bool ReconciliationFailure { get; set; }
        public Task<IReadOnlyDictionary<string, string>> GetMemberRolesForReconciliationAsync(CancellationToken ct) =>
            ReconciliationFailure ? throw new HttpRequestException() : GetMemberRolesAsync(ct);

        public FakeWiseOldManClient(IReadOnlyDictionary<string, string?>? roles = null)
        {
            this.roles = roles is null
                ? new Dictionary<string, string?>()
                : new Dictionary<string, string?>(roles, StringComparer.OrdinalIgnoreCase);
        }

        public Func<string, Task>? DuringRoleRead { get; set; }
        public async Task<string?> GetMemberRoleAsync(string username, CancellationToken ct)
        {
            if (DuringRoleRead is not null) await DuringRoleRead(username);
            return roles.TryGetValue(username, out var role) ? role : "member";
        }

        public Func<Task<IReadOnlyDictionary<string, string>>>? FreshRolesRead { get; set; }
        public Task<IReadOnlyDictionary<string, string>> GetMemberRolesFreshAsync(CancellationToken ct) =>
            FreshRolesRead?.Invoke() ?? GetMemberRolesAsync(ct);
        public int FreshRoleReads { get; private set; }
        public Task<string?> GetMemberRoleFreshAsync(string username, CancellationToken ct)
        {
            FreshRoleReads++;
            return GetMemberRoleAsync(username, ct);
        }

        public Task<IReadOnlyDictionary<string, string>> GetMemberRolesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(
                roles
                    .Where(x => !string.IsNullOrWhiteSpace(x.Value))
                    .ToDictionary(x => x.Key, x => x.Value!, StringComparer.OrdinalIgnoreCase));
        public Task<bool> IsImpAccountAsync(string username, CancellationToken ct) => Task.FromResult(false);
        public int Writes { get; private set; }
        public string? LastUpdatedRole { get; private set; }
        public Task<WomRoleUpdateResult> UpdateMemberRoleAsync(string username, string role, CancellationToken ct, bool invalidateCache = true)
        {
            LastUpdatedRole = role;
            Writes++;
            return Task.FromResult(new WomRoleUpdateResult(true, 200, "ok", role, null, username));
        }
        public Task<(bool Success, string Details)> RemoveMemberAsync(string username, CancellationToken ct)
        {
            Writes++;
            return Task.FromResult((true, "ok"));
        }
        public int Invalidations { get; private set; }
        public Task InvalidateCacheAsync(CancellationToken ct)
        {
            Invalidations++;
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData(12, 8)]
    [InlineData(12, 12)]
    [InlineData(8, 12)]
    public async Task Manual_pet_reevaluation_and_promotion_card_use_the_same_effective_count(int stored, int manual)
    {
        await using var db = CreateDbContext();
        var syncedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        var player = new Player
        {
            Username = "Synthetic", Status = PlayerStatus.ACTIVE, StoredPetCount = stored, LastSynced = syncedAt,
            Snapshots = { new PlayerSnapshot { Timestamp = syncedAt, TotalLevel = 2100, PetCount = stored } }
        };
        db.Add(player);
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?> { [player.Username] = "Brassican" });
        var state = new FakeMessageState();
        var channel = CreateFakeMessageChannel(state, 321UL, 900UL);
        await using var provider = BuildProvider(db, wom);
        var worker = CreateWorker(provider, new RecordingHttpClientFactory(), new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel)
        });
        SetWorkerDiscordState(worker, 321UL);

        player.ManualPetOverride = manual;
        await InvokePrivateAsync(worker, "ReevaluatePlayerForManualPetsAsync", db, wom, player);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var current = await db.Players.SingleAsync();
        Assert.Equal("Captain", current.EligibleRank);
        Assert.Equal("Brassican", current.CurrentRank);
        Assert.Equal(syncedAt, current.LastSynced);
        Assert.Equal(stored, current.StoredPetCount);
        Assert.Equal(manual, current.ManualPetOverride);
        var history = await db.PlayerSnapshots.OrderBy(x => x.Timestamp).Select(x => x.PetCount).ToArrayAsync();
        Assert.Equal(stored == 12 ? new[] { 12 } : new[] { 8, 12 }, history);
        Assert.Equal("Captain", (await db.PromotionCandidates.SingleAsync()).NewRank);

        await InvokePrivateAsync(worker, "PostPendingPromotionCandidates", CancellationToken.None);
        Assert.Equal(1, state.SendCalls);
        var stats = Assert.Single(state.SentEmbed!.Fields, field => field.Name == "Stats Summary");
        Assert.Contains("Pets: 12", stats.Value);
    }

    [Fact]
    public async Task An_older_card_for_an_alt_with_a_higher_wom_rank_shows_and_applies_a_database_only_approval()
    {
        await using var db = CreateDbContext();
        var player = new Player
        {
            Username = "Alt", CurrentRank = "Captain", EligibleRank = "General", Status = PlayerStatus.ACTIVE,
            Snapshots = { new PlayerSnapshot { Timestamp = DateTimeOffset.UtcNow, Ehb = 1250 } }
        };
        // Stored before higher WOM ranks counted as database only.
        var candidate = new PromotionCandidate
        {
            Player = player, OldRank = "Captain", NewRank = "General", Reason = "EHB", CreatedAt = DateTimeOffset.UtcNow,
            CandidateType = PromotionCandidateType.needs_wom_rank_update, WomRoleAtEvaluation = "colonel"
        };
        db.Add(candidate);
        await db.SaveChangesAsync();
        db.Add(new LifecycleEvent { PlayerId = player.Id, EventType = "WOM_RANK_MISMATCH_IGNORED" });
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?> { [player.Username] = "colonel" });
        var state = new FakeMessageState();
        var channel = CreateFakeMessageChannel(state, 321UL, 900UL);
        await using var provider = new ServiceCollection()
            .AddSingleton(db)
            .AddSingleton<IPromotionApprovalService>(new PromotionApprovalService(db, wom))
            .BuildServiceProvider();
        var worker = CreateWorker(provider, new RecordingHttpClientFactory(), new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel),
            RespondToComponentAsync = (_, _, _) => Task.CompletedTask,
            UpdateComponentMessageAsync = (_, _) => Task.CompletedTask
        });
        SetWorkerDiscordState(worker, 321UL);

        await InvokePrivateAsync(worker, "PostPendingPromotionCandidates", CancellationToken.None);
        Assert.Equal("Database only", Assert.Single(state.SentEmbed!.Fields, x => x.Name == "Update Target").Value);

        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(), ["promo", "approve", candidate.Id.ToString()]);

        db.ChangeTracker.Clear();
        Assert.Equal(0, wom.Writes);
        Assert.Equal("General", (await db.Players.SingleAsync()).CurrentRank);
        Assert.Equal(PromotionStatus.APPROVED, (await db.PromotionCandidates.SingleAsync()).Status);
        Assert.Equal("OPEN", (await db.LifecycleEvents.SingleAsync(x => x.EventType == "WOM_RANK_MISMATCH_IGNORED")).Status);
    }

    [Fact]
    public async Task Manual_pets_reproposes_a_target_from_the_new_standing_without_waiting_for_sync()
    {
        await using var db = CreateDbContext();
        var player = new Player { Username = "Synthetic", Status = PlayerStatus.ACTIVE };
        player.Snapshots.Add(new PlayerSnapshot { TotalLevel = 2200, Timestamp = DateTimeOffset.UtcNow.AddMinutes(-1) });
        db.Players.Add(player);
        await db.SaveChangesAsync();

        var wom = new FakeWiseOldManClient(new Dictionary<string, string?> { [player.Username] = "Brassican" });
        var approvals = new PromotionApprovalService(db, wom);
        await using var provider = BuildProvider(db, wom);
        var worker = CreateWorker(provider, new RecordingHttpClientFactory(), new DiscordPromotionBotWorkerTestHooks());
        async Task SetPetsAsync(int count)
        {
            player.ManualPetOverride = count;
            await InvokePrivateAsync(worker, "ReevaluatePlayerForManualPetsAsync", db, wom, player);
            await db.SaveChangesAsync();
        }

        await SetPetsAsync(10);
        var stale = await db.PromotionCandidates.SingleAsync();
        Assert.Equal("Captain", stale.NewRank);
        await SetPetsAsync(9);
        var commander = await db.PromotionCandidates.SingleAsync(x => x.NewRank == "Commander");
        Assert.True((await approvals.ApproveAsync(commander, player, "tester", "discord", CancellationToken.None)).Approved);
        Assert.Equal(PromotionStatus.PENDING, stale.Status);

        var unrelated = new PromotionCandidate { Player = player, OldRank = "Brassican", NewRank = "General" };
        db.PromotionCandidates.Add(unrelated);
        await db.SaveChangesAsync();
        await SetPetsAsync(10);
        await SetPetsAsync(10);

        var current = await db.PromotionCandidates.SingleAsync(x => x.Status == PromotionStatus.PENDING && x.NewRank == "Captain");
        Assert.NotEqual(stale.Id, current.Id);
        Assert.Equal("Commander", current.OldRank);
        Assert.Equal(PromotionStatus.DISMISSED, stale.Status);
        Assert.Equal(PromotionStatus.PENDING, unrelated.Status);
        Assert.Equal(PromotionStatus.APPROVED, commander.Status);
        var superseded = await db.LifecycleEvents.SingleAsync(x => x.EventType == "PROMOTION_CANDIDATE_SUPERSEDED");
        using var metadata = JsonDocument.Parse(superseded.MetadataJson);
        Assert.Equal(stale.Id, metadata.RootElement.GetProperty("CandidateId").GetInt32());
        Assert.Equal("manual-pets", metadata.RootElement.GetProperty("Source").GetString());
        Assert.True((await approvals.ApproveAsync(current, player, "tester", "discord", CancellationToken.None)).Approved);
        Assert.Equal("Captain", player.CurrentRank);
    }

    [Fact]
    public async Task Manual_pets_can_update_removed_history_but_cannot_propose_a_new_promotion()
    {
        await using var db = CreateDbContext();
        var player = new Player { Username = "Synthetic", Status = PlayerStatus.REMOVED_CONFIRMED, ManualPetOverride = 10 };
        player.Snapshots.Add(new PlayerSnapshot { Timestamp = DateTimeOffset.UtcNow.AddMinutes(-1) });
        db.Players.Add(player);
        await db.SaveChangesAsync();

        var wom = new FakeWiseOldManClient();
        await using var provider = BuildProvider(db, wom);
        var worker = CreateWorker(provider, new RecordingHttpClientFactory(), new DiscordPromotionBotWorkerTestHooks());
        await InvokePrivateAsync(worker, "ReevaluatePlayerForManualPetsAsync", db, wom, player);
        await db.SaveChangesAsync();

        Assert.Equal("Captain", player.EligibleRank);
        Assert.Equal("Brassican", player.CurrentRank);
        Assert.Equal(PlayerStatus.REMOVED_CONFIRMED, player.Status);
        Assert.Empty(await db.PromotionCandidates.ToArrayAsync());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Stale_promotion_button_does_not_record_an_action_or_offer_a_discord_rank_change(
        bool legacy, bool validTrackerRank)
    {
        await using var db = CreateDbContext();
        var player = new Player { Username = "Synthetic", CurrentRank = "Captain", EligibleRank = "Captain", Status = PlayerStatus.ACTIVE };
        if (validTrackerRank)
        {
            player.CurrentRank = "Brassican";
            player.EligibleRank = "Commander";
            player.Snapshots.Add(new PlayerSnapshot { TotalLevel = 2200, Timestamp = DateTimeOffset.UtcNow });
        }
        var candidate = new PromotionCandidate
        {
            Player = player, OldRank = "Brassican", NewRank = "Commander",
            CandidateType = PromotionCandidateType.needs_wom_rank_update, WomRoleAtEvaluation = "Member"
        };
        db.PromotionCandidates.Add(candidate);
        await db.SaveChangesAsync();
        var metadata = legacy
            ? JsonUtil.Serialize(new { CandidateId = candidate.Id, DiscordMessageId = 900UL })
            : JsonUtil.Serialize(new { CandidateId = candidate.Id, DiscordMessageId = 900UL, DiscordMatchCandidates = Array.Empty<object>() });
        db.LifecycleEvents.Add(new LifecycleEvent { PlayerId = player.Id, EventType = "PROMOTION_DISCORD_POSTED", MetadataJson = metadata });
        await db.SaveChangesAsync();

        var responses = new List<string>();
        var http = new RecordingHttpClientFactory();
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?> { [player.Username] = "iMp" });
        await using var provider = new ServiceCollection()
            .AddSingleton(db)
            .AddSingleton<IPromotionApprovalService>(new PromotionApprovalService(db, wom))
            .BuildServiceProvider();
        var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            RespondToComponentAsync = (_, text, _) =>
            {
                responses.Add(text);
                return Task.CompletedTask;
            }
        });

        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(), ["promo", "approve", candidate.Id.ToString()]);

        var reason = validTrackerRank ? "protected" : "upward promotion";
        Assert.Contains(reason, Assert.Single(responses), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, wom.Writes);
        Assert.Equal(0, http.RequestCount);
        Assert.False(db.ChangeTracker.HasChanges());
        db.ChangeTracker.Clear();
        Assert.Equal(validTrackerRank ? "Brassican" : "Captain", (await db.Players.SingleAsync()).CurrentRank);
        Assert.Equal(PromotionStatus.PENDING, (await db.PromotionCandidates.SingleAsync()).Status);
        Assert.Equal(metadata, (await db.LifecycleEvents.SingleAsync()).MetadataJson);
    }
}
