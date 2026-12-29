using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using System.Security.Cryptography;
using System.Collections.Concurrent;
using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Worker;

public partial class DiscordPromotionBotWorker(
    IServiceScopeFactory scopeFactory,
    IConfiguration configuration,
    IHttpClientFactory httpClientFactory,
    TempleRosterCache templeRosterCache,
    IPlayerUpdateQueue queue,
    AppStatusReporter statusReporter,
    ILogger<DiscordPromotionBotWorker> logger,
    DiscordPromotionBotWorkerTestHooks? testHooks = null,
    TimeProvider? cleanupClock = null,
    IHostEnvironment? environment = null) : BackgroundService
{
    private readonly TimeProvider _cleanupClock = cleanupClock ?? TimeProvider.System;
    private DiscordSocketClient? _client;
    private DiscordBotOptions _options = new();
    private int _discordDeleteDelayMinutes = 5;
    private int _discordDeleteHardCapMinutes = 10;
    private readonly TimeZoneInfo _swedishTimeZone = ResolveSwedishTimeZone();
    private static readonly IReadOnlyList<WomRoleChoice> WomRoleChoices = RankRules.AssignableClanRanks
        .Select(rank => new WomRoleChoice(rank, RankRules.ToWomRoleValue(rank)))
        .Append(new WomRoleChoice("Imp", "imp"))
        .ToArray();
    private static readonly IReadOnlyList<string> DiscordRankNames = RankRules.AssignableClanRanks;
    private const string RenameSearchOptionValue = "__rename_search__";
    private const string DiscordRankAuditCommandName = "discord-rank-audit";
    private enum TrackedMessageState
    {
        Found,
        Missing,
        Unknown
    }
    private enum PostedMessageLookupState
    {
        Found,
        Missing,
        Malformed,
        Unknown
    }
    private sealed record RenameCandidateOption(
        int Id,
        string Username,
        string CurrentRank,
        PlayerStatus Status,
        DateTimeOffset LastSeen);

    private static bool IsDiscordMessageMissingOrInaccessible(Discord.Net.HttpException ex)
    {
        return ex.HttpCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Forbidden ||
               ex.DiscordCode is DiscordErrorCode.UnknownMessage or
                   DiscordErrorCode.UnknownChannel or
                   DiscordErrorCode.UnknownWebhook or
                   DiscordErrorCode.UnknownInteraction or
                   DiscordErrorCode.MissingPermissions or
                   DiscordErrorCode.InsufficientPermissions;
    }

    private readonly ConcurrentDictionary<string, DateTimeOffset> _lookupBackoffUntilByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<ulong, MessagePatchState> _messagePatchStateByMessageId = new();
    private static readonly TimeSpan MessagePatchMinInterval = TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim _discordMemberCacheLock = new(1, 1);
    private readonly SemaphoreSlim _discordClearCommandLock = new(1, 1);
    private IReadOnlyList<DiscordMemberLookupCandidate>? _discordMemberCache;
    private DateTimeOffset _discordMemberCacheValidUntil = DateTimeOffset.MinValue;
    private static readonly TimeSpan DiscordGuessCommandTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan DiscordMemberCacheLockTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DiscordMemberDownloadTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan DiscordMemberWarmupDownloadTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DiscordMemberSearchTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DiscordMemberSearchTotalTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan DiscordBulkDeleteMaxAge = TimeSpan.FromDays(14);
    private const int DiscordClearPageSize = 100;
    internal static readonly TimeSpan TempleNameChangeDetectionWindow = TimeSpan.FromHours(6);
    private static readonly TimeSpan WomOnlyPostGracePeriod = TimeSpan.FromMinutes(5);
    private const string TempleNameChangeResolvedByLiveCheckEventType = "TEMPLE_NAME_CHANGE_RESOLVED_BY_LIVE_CHECK";
    private static readonly string[] AdminHistoryEventTypes =
    [
        "PROMOTION_CANDIDATE_CREATED",
        LifecycleActionHistory.PromotionWriteAttempt,
        PromotionWomRecovery.ReconciledEvent,
        "PROMOTION_DISCORD_ACTION_APPLIED",
        "PROMOTION_DISCORD_RANK_ACTION_APPLIED",
        "NEW_PLAYER",
        "MISSING_IN_ROSTER",
        "STATUS_UPDATED",
        "MERGE_SUGGESTED",
        "RENAME_RECHECK_REQUESTED",
        "TEMPLE_NAME_CHANGE_ACTION_APPLIED",
        DiscordMergeCardRules.SupersededCardHandledEventType,
        "MERGE_ACTION_APPLIED",
        "TEMPLE_MISSING_ACTION_APPLIED",
        "WOM_MISSING_ACTION_APPLIED",
        "WOM_ONLY_ACTION_APPLIED",
        "WOM_RANK_MISMATCH_REQUIRED",
        "WOM_RANK_MISMATCH_ACTION_APPLIED",
        "WOM_ROLE_UPDATE_APPLIED",
        "PLAYER_SNAPSHOT_CONTAMINATION_REQUIRED"
    ];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!DiscordBotOptions.TryLoad(configuration, environment?.IsProduction() == true, out _options, out var error))
        {
            if (error is null)
                logger.LogInformation("Discord bot disabled.");
            else
                logger.LogWarning("Discord bot not started: {ConfigurationError}", error);

            await statusReporter.ReportAsync("Discord", error is null ? "Disabled" : "Misconfigured",
                error ?? "Discord bot is disabled.", stoppingToken);
            return;
        }
        _discordDeleteDelayMinutes = Math.Max(1, configuration.GetValue<int?>("Tracker:DiscordDeleteDelayMinutes") ?? 5);
        _discordDeleteHardCapMinutes = Math.Max(1, configuration.GetValue<int?>("Tracker:DiscordDeleteHardCapMinutes") ?? 10);

        await statusReporter.ReportAsync("Discord", "Starting", "Discord worker is logging in.", stoppingToken);
        _client = new DiscordSocketClient(new DiscordSocketConfig
        {
            GatewayIntents = GatewayIntents.Guilds | GatewayIntents.GuildMessages | GatewayIntents.GuildMembers,
            AlwaysDownloadUsers = true,
            LargeThreshold = 250
        });

        _client.Log += msg =>
        {
            logger.LogInformation("Discord: {Msg}", msg.Message);
            return Task.CompletedTask;
        };
        _client.Ready += OnReadyAsync;
        _client.ButtonExecuted += HandleButtonAsync;
        _client.SelectMenuExecuted += HandleSelectMenuAsync;
        _client.ModalSubmitted += HandleModalSubmittedAsync;
        _client.SlashCommandExecuted += HandleSlashCommandAsync;

        await _client.LoginAsync(TokenType.Bot, _options.Token);
        await _client.StartAsync();
        await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        await statusReporter.ReportAsync("Discord", "Online", "Discord worker is connected.", stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            // Process admin/button actions first so user feedback updates are not delayed behind posting/reconciliation work.
            await RunDiscordStep("ProcessMessageActionUpdates", () => ProcessMessageActionUpdates(stoppingToken), stoppingToken);
            await RunDiscordStep("ProcessTempleMissingActionUpdates", () => ProcessTempleMissingActionUpdates(stoppingToken), stoppingToken);
            await RunDiscordStep("ProcessMergeActionUpdates", () => ProcessMergeActionUpdates(stoppingToken), stoppingToken);
            await RunDiscordStep("ProcessScheduledDeletes", () => ProcessScheduledDeletes(stoppingToken), stoppingToken);
            await RunDiscordStep("PostPendingPromotionCandidates", () => PostPendingPromotionCandidates(stoppingToken), stoppingToken);
            await RunDiscordStep("PostTempleNameChangeNeededMessages", () => PostTempleNameChangeNeededMessages(stoppingToken), stoppingToken);
            await RunDiscordStep("PostTempleMissingActionMessages", () => PostTempleMissingActionMessages(stoppingToken), stoppingToken);
            await RunDiscordStep("PostWomMissingActionMessages", () => PostWomMissingActionMessages(stoppingToken), stoppingToken);
            await RunDiscordStep("PostWomOnlyActionMessages", () => PostWomOnlyActionMessages(stoppingToken), stoppingToken);
            await RunDiscordStep("PostWomRankMismatchMessages", () => PostWomRankMismatchMessages(stoppingToken), stoppingToken);
            await RunDiscordStep("PostMergeActionMessages", () => PostMergeActionMessages(stoppingToken), stoppingToken);
            await RunDiscordStep("ProcessReviewCardRequeueRequests", () => ProcessReviewCardRequeueRequests(stoppingToken), stoppingToken);
            await RunDiscordStep("UpdatePetHiscoresMessages", () => UpdatePetHiscoresMessages(stoppingToken), stoppingToken);
            await RunDiscordStep("ReconcileCompletedMessageDeletes", () => ReconcileCompletedMessageDeletes(stoppingToken), stoppingToken);
            await RunDiscordStep("ReconcileOrphanTrackerCards", () => ReconcileOrphanTrackerCards(stoppingToken), stoppingToken);
            await statusReporter.ReportAsync("Discord", "Waiting", "Waiting for the next Discord maintenance cycle.", stoppingToken);
            await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
        }
    }

    private async Task RunDiscordStep(string stepName, Func<Task> action, CancellationToken ct)
    {
        var friendlyStep = FriendlyStepName(stepName);
        try
        {
            await statusReporter.ReportAsync("Discord", "Working", friendlyStep, ct, new { Step = stepName });
            await action();
            await statusReporter.ReportAsync("Discord", "Online", $"Finished: {friendlyStep}", ct, new { Step = stepName });
        }
        catch (Exception ex)
        {
            await statusReporter.ReportAsync("Discord", "Error", $"Discord step failed: {friendlyStep}", ct, new { Step = stepName, Error = ex.GetType().Name });
            logger.LogError(ex, "Discord worker step failed: {Step}", stepName);
        }
    }

    private static async Task CloseOpenLifecycleEventsAsync(TrackerDbContext db, int playerId, params string[] eventTypes)
    {
        var events = await db.LifecycleEvents
            .Where(x => x.PlayerId == playerId && x.Status == "OPEN" && eventTypes.Contains(x.EventType))
            .ToListAsync();
        foreach (var ev in events)
        {
            ev.Status = "DONE";
        }
    }

    private async Task<bool> IsMissingReviewCurrentAsync(
        TrackerDbContext db, ReviewCase review, SocketMessageComponent component, MissingProviderOutcomes providers,
        bool removing = false, DateTimeOffset? templeSighting = null)
    {
        if (removing ? await MissingReviewLifecycle.IsObservationCurrentAsync(db, review, CancellationToken.None, templeSighting)
                     : await review.IsCurrentAsync(db, CancellationToken.None)) return true;
        await RespondToComponentAsync(component, $"{ReviewCases.ChangedDuringRequest} {providers.Describe()}", ephemeral: true);
        return false;
    }

    private Task ReportUnresolvedMissingAsync(SocketMessageComponent component, MissingProviderOutcomes providers) =>
        RespondToComponentAsync(component,
            $"No review was resolved. {providers.Describe()} Check membership before retrying.", ephemeral: true);

    private async Task<bool> MissingWomConditionMetAsync(
        IWiseOldManClient client, string username, MissingProviderOutcomes providers, bool add)
    {
        // The existing remove path permits an unconfigured WOM write. Add and
        // reinstate still need acceptance or fresh proof of membership.
        if (providers.Wom.Request == MissingWrite.Accepted ||
            (!add && providers.Wom.Request == MissingWrite.SkippedUnconfigured)) return true;

        var member = await ReadFreshWomMembershipAsync(client, username, CancellationToken.None);
        providers.Wom = providers.Wom.WithMembership(member);
        return member == add;
    }

    private async Task<bool?> ReadFreshWomMembershipAsync(IWiseOldManClient client, string username, CancellationToken ct)
    {
        try
        {
            var groupId = configuration.GetValue<int?>("WiseOldMan:GroupId") ?? 0;
            if (groupId <= 0) return null;
            return MissingReviewLifecycle.WomMembership(await client.GetMemberRolesFreshAsync(ct), username);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or WiseOldManRateLimitException
            or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    private static async Task CloseReviewedEventsAsync(TrackerDbContext db, ReviewCase review, CancellationToken ct)
    {
        var events = await db.LifecycleEvents.Where(x => x.PlayerId == review.Player.Id &&
            x.Status == "OPEN" && review.EventIds.Contains(x.Id)).ToListAsync(ct);
        foreach (var ev in events) ev.Status = "DONE";
    }

    private static async Task EnsureOpenMergeSuggestedEventAsync(TrackerDbContext db, int playerId, string username, string handledBy)
    {
        var hasOpenMerge = await db.LifecycleEvents.AnyAsync(x =>
            x.PlayerId == playerId &&
            x.EventType == "MERGE_SUGGESTED" &&
            x.Status == "OPEN");
        if (hasOpenMerge) return;

        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = playerId,
            EventType = "MERGE_SUGGESTED",
            MetadataJson = JsonUtil.Serialize(new { Username = username, Source = "discord", HandledBy = handledBy }),
            Status = "OPEN",
            CreatedAt = DateTimeOffset.UtcNow
        });
    }

    private static string FriendlyStepName(string stepName)
    {
        return stepName switch
        {
            "PostPendingPromotionCandidates" => "Checking pending promotions for Discord posts.",
            "PostTempleNameChangeNeededMessages" => "Checking possible Temple name-change setup.",
            "PostTempleMissingActionMessages" => "Checking Temple missing-player review messages.",
            "PostWomMissingActionMessages" => "Checking Wise Old Man missing-player review messages.",
            "PostWomOnlyActionMessages" => "Checking Wise Old Man only-player review messages.",
            "PostWomRankMismatchMessages" => "Checking Wise Old Man rank mismatch alerts.",
            "PostMergeActionMessages" => "Checking rename review cards.",
            "ProcessMessageActionUpdates" => "Applying Discord promotion button actions.",
            "ProcessTempleMissingActionUpdates" => "Applying Temple missing-player actions.",
            "ProcessMergeActionUpdates" => "Applying rename review actions.",
            "ProcessReviewCardRequeueRequests" => "Processing manual review-card repost requests.",
            "UpdatePetHiscoresMessages" => "Updating pet hiscore Discord messages.",
            "ReconcileCompletedMessageDeletes" => "Reconciling completed Discord cleanup.",
            "ReconcileOrphanTrackerCards" => "Reconciling orphaned Discord tracker cards.",
            "ProcessScheduledDeletes" => "Processing scheduled Discord message deletes.",
            _ => stepName
        };
    }

    private async Task PostPendingPromotionCandidates(CancellationToken ct)
    {
        if (_client is null) return;
        var channel = testHooks?.ResolveMessageChannelAsync is null
            ? _client.GetChannel(_options.ChannelId) as IMessageChannel
            : await ResolveMessageChannelAsync(_options.ChannelId);
        if (channel?.Id != _options.ChannelId) return;

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();

        var pending = await db.PromotionCandidates
            .Where(x => x.Status == PromotionStatus.PENDING && x.Player.Status != PlayerStatus.REMOVED_CONFIRMED)
            .OrderBy(x => x.CreatedAt)
            .Select(x => new
            {
                x.Id,
                x.PlayerId,
                x.OldRank,
                x.NewRank,
                x.Reason,
                x.CandidateType,
                x.WomRoleAtEvaluation,
                PlayerStatus = x.Player.Status,
                PlayerName = x.Player.Username,
                CurrentRank = x.Player.CurrentRank,
                LastSynced = x.Player.LastSynced,
                StoredPetCount = x.Player.StoredPetCount,
                ManualPetOverride = x.Player.ManualPetOverride,
                Latest = x.Player.Snapshots
                    .OrderByDescending(s => s.Timestamp)
                    .Select(s => new
                    {
                        s.Ehb,
                        s.Ehp,
                        s.Collections
                    })
                    .FirstOrDefault()
            })
            .ToListAsync(ct);

        var openMergeEvents = await db.LifecycleEvents
            .Where(x => x.EventType == "MERGE_ACTION_REQUIRED" && x.Status == "OPEN")
            .OrderBy(x => x.CreatedAt)
            .ToListAsync(ct);

        var reviewCases = pending.Count == 0 ? null : await ReviewCases.ReadAsync(db, ct);
        foreach (var c in pending)
        {
            var postedEvents = await ReadPromotionPostsAsync(db.LifecycleEvents, c.PlayerId, c.PlayerName, ct);
            postedEvents = postedEvents
                .Where(x => MetadataIntEquals(x.MetadataJson, "CandidateId", c.Id))
                .ToList();
            var postedEvent = postedEvents.FirstOrDefault(x => !IsPromotionPostedSupersededByMerge(x));

            // Revalidate candidate status at loop-time to avoid stale snapshots re-opening handled cards.
            var currentStatus = await GetCurrentPromotionCandidateStatusAsync(db, c.Id, ct);
            if (currentStatus != PromotionStatus.PENDING)
            {
                if (postedEvent is not null)
                {
                    await SchedulePromotionCandidateCleanupAsync(
                        db,
                        c.PlayerId,
                        c.Id,
                        postedEvent,
                        null,
                        null,
                        "candidate-no-longer-pending-loop",
                        ct);
                    logger.LogInformation(
                        "Skipping promotion card patch for candidate {CandidateId}; latest status is {CandidateStatus}.",
                        c.Id,
                        currentStatus?.ToString() ?? "MISSING");
                }
                continue;
            }

            if (RankRules.RankOrder(c.NewRank) <= RankRules.RankOrder(c.CurrentRank))
            {
                await DismissPromotionCandidateAlreadyCurrentRankAsync(
                    db,
                    c.PlayerId,
                    c.Id,
                    c.PlayerName,
                    c.CurrentRank,
                    c.NewRank,
                    "discord-promotion-post-guard",
                    ct);
                if (postedEvent is not null)
                {
                    await SchedulePromotionCandidateCleanupAsync(
                        db,
                        c.PlayerId,
                        c.Id,
                        postedEvent,
                        null,
                        null,
                        "candidate-already-current-rank",
                        ct);
                }
                continue;
            }

            var isMergePending = c.PlayerStatus == PlayerStatus.MERGE_SUGGESTED ||
                openMergeEvents.Any(x => MergeReviewPolicy.RelatesToPromotion(x, c.PlayerId, c.PlayerName));
            if (isMergePending)
            {
                if (postedEvent is not null)
                {
                    await SupersedePromotionCardForMergeAsync(
                        db,
                        postedEvent,
                        c.Id,
                        c.PlayerId,
                        "merge-review-pending",
                        null,
                        ct);
                    await db.SaveChangesAsync(ct);
                }
                continue;
            }

            var womRole = c.WomRoleAtEvaluation;
            // Match approval: a proposal stored before this rule can still say otherwise.
            var candidateType = RankRules.IsWomRankAbove(womRole, c.NewRank)
                ? PromotionCandidateType.wom_already_at_new_rank
                : c.CandidateType;
            var updateTarget = candidateType != PromotionCandidateType.wom_already_at_new_rank &&
                (await db.LifecycleEvents.AsNoTracking().Where(x => x.PlayerId == c.PlayerId &&
                    x.EventType == OutsidePlayers.IgnoredEventType && x.Status == "OPEN").ToListAsync(ct)).Any(OutsidePlayers.IsMarked)
                ? "Database only (outside the in-game clan)" : ToPromotionUpdateTargetLabel(candidateType);
            var discordGuess = await GuessDiscordMemberForPlayerAsync(db, c.PlayerId, c.PlayerName, ct);
            var exactDiscordMatch = PromotionDiscordActionRules.FindUniqueExactMatch(discordGuess);
            var renameCandidates = await GetRenameCandidateOptionsAsync(
                db,
                c.PlayerId,
                searchTerm: null,
                maxOptions: 24,
                ct);

            var statsSummary = BuildStatsSummary(c.Latest?.Ehb, c.Latest?.Ehp, c.Latest?.Collections,
                RankRules.EffectivePetCount(c.StoredPetCount, c.ManualPetOverride));
            var embed = BuildPromotionEmbed(
                c.PlayerName,
                c.OldRank,
                c.NewRank,
                string.IsNullOrWhiteSpace(womRole) ? "Unknown" : womRole,
                updateTarget,
                discordGuess,
                statsSummary,
                c.Reason,
                FormatSwedishTime(c.LastSynced));
            var owner = reviewCases!.Get(c.PlayerId);
            if (owner?.Player.Username != c.PlayerName || owner.Player.Status != c.PlayerStatus) continue;
            var renderFingerprint = ComputeRenderFingerprint(new
            {
                Type = "promotion-card",
                CandidateId = c.Id,
                PlayerId = c.PlayerId,
                c.PlayerName,
                c.OldRank,
                c.NewRank,
                WomRole = string.IsNullOrWhiteSpace(womRole) ? "Unknown" : womRole,
                CandidateType = candidateType.ToString(),
                UpdateTarget = updateTarget,
                DiscordGuess = FormatDiscordGuessForFingerprint(discordGuess),
                DiscordRankActionTargetUserId = exactDiscordMatch?.UserId,
                ReviewVersion = owner.Version,
                RenameCandidates = renameCandidates.Select(x => new { x.Id, x.Username, x.CurrentRank, x.Status, Version = reviewCases.Get(x.Id)?.Version }).ToArray(),
                Stats = statsSummary,
                c.Reason,
                LastSynced = FormatSwedishTime(c.LastSynced)
            });

            var builder = BuildPromotionCandidateComponents(c.Id, renameCandidates, reviewCases, owner.Version);

            if (postedEvent is not null)
            {
                var lookupKey = $"promotion:{c.Id}";
                if (IsLookupBackoffActive(lookupKey)) continue;

                var (lookupState, liveDiscordMessage, channelId, messageId) =
                    await TryGetPostedUserMessageAsync(postedEvent, lookupKey, requireConfirmedMissing: true);
                if (lookupState == PostedMessageLookupState.Unknown)
                {
                    SetLookupBackoff(lookupKey);
                    continue;
                }
                if (lookupState == PostedMessageLookupState.Malformed)
                {
                    postedEvent.Status = "DONE";
                    await db.SaveChangesAsync(ct);
                    continue;
                }
                if (lookupState == PostedMessageLookupState.Missing)
                {
                    await RecordMissingTrackedMessageEventAsync(
                        db,
                        c.PlayerId,
                        "promotion",
                        postedEvent.Id,
                        null,
                        channelId,
                        messageId,
                        "post-promotion",
                        ct);
                }

                if (lookupState == PostedMessageLookupState.Found && liveDiscordMessage is not null)
                {
                    var latestStatusBeforePatch = await GetCurrentPromotionCandidateStatusAsync(db, c.Id, ct);
                    var reenableRequested = IsPromotionReenableRequested(postedEvent);
                    var patchDecision = PromotionCardPatchGuard.Decide(
                        latestStatusBeforePatch ?? PromotionStatus.APPROVED,
                        HasPromotionActionButtons(liveDiscordMessage));
                    if (patchDecision == PromotionCardPatchDecision.SkipCandidateNotPending)
                    {
                        await SchedulePromotionCandidateCleanupAsync(
                            db,
                            c.PlayerId,
                            c.Id,
                            postedEvent,
                            channelId,
                            messageId,
                            "candidate-no-longer-pending-before-patch",
                            ct);
                        logger.LogInformation(
                            "Skipping promotion card patch for candidate {CandidateId}; latest status is {CandidateStatus} before patch.",
                            c.Id,
                            latestStatusBeforePatch?.ToString() ?? "MISSING");
                        continue;
                    }

                    if (patchDecision == PromotionCardPatchDecision.SkipMessageNotActionable && !reenableRequested)
                    {
                        logger.LogInformation(
                            "Skipping promotion card patch for candidate {CandidateId}; message {MessageId} has no actionable promotion buttons.",
                            c.Id,
                            liveDiscordMessage.Id);
                        continue;
                    }

                    if (!reenableRequested && ShouldSkipMessagePatch(liveDiscordMessage.Id, renderFingerprint))
                    {
                        continue;
                    }

                    await liveDiscordMessage.ModifyAsync(props =>
                    {
                        props.Embed = embed;
                        props.Components = builder;
                    });
                    RecordMessagePatched(liveDiscordMessage.Id, renderFingerprint);
                    postedEvent.MetadataJson = BuildPromotionPostedMetadata(
                        c.Id,
                        c.PlayerId,
                        c.PlayerName,
                        liveDiscordMessage.Id,
                        liveDiscordMessage.Channel.Id,
                        renderFingerprint,
                        discordGuess);
                    await db.SaveChangesAsync(ct);
                    continue;
                }
            }

            // A merge can move a still-pending candidate, including while Discord
            // is accepting the card. Do not relabel an old render as the new owner's.
            async Task<(int? PlayerId, bool Current)> ReadDeliveryAsync(TrackerDbContext store, CancellationToken token)
            {
                var live = await store.PromotionCandidates.AsNoTracking().Where(x => x.Id == c.Id)
                    .Select(x => new
                    {
                        x.PlayerId,
                        Matches = x.Status == PromotionStatus.PENDING && x.PlayerId == c.PlayerId &&
                            x.Player.Username == c.PlayerName && x.Player.Status == c.PlayerStatus &&
                            x.Player.CurrentRank == c.CurrentRank && x.OldRank == c.OldRank && x.NewRank == c.NewRank &&
                            x.CandidateType == c.CandidateType && x.WomRoleAtEvaluation == c.WomRoleAtEvaluation
                    }).SingleOrDefaultAsync(token);
                return (live?.PlayerId, live?.Matches == true &&
                    !await MergeReviewPolicy.BlocksPromotionAsync(store, c.PlayerId, c.PlayerName, token) &&
                    await PromotionPostSlotAvailableAsync(store, c.PlayerId, c.PlayerName, c.Id, postedEvent, token));
            }

            // A retry can outlive the lease. A definite denial is terminal: the
            // unregistered card stays inert but must not hide a valid replacement.
            var discards = await db.LifecycleEvents.AsNoTracking()
                .Where(x => x.EventType == "PROMOTION_DISCORD_DELETE_SCHEDULED" && x.Status != "DONE" &&
                    x.MetadataJson.Contains(StalePromotionDelivery))
                .Select(x => new { x.Status, x.MetadataJson }).ToListAsync(ct);
            if (discards.Any(x => !(x.Status == "FAILED" && MetadataStringEquals(x.MetadataJson, "DeletionOutcome", "REJECTED")) &&
                LifecycleMetadataMatcher.TryGetStringProperty(x.MetadataJson, "Extra", out var extra) &&
                MetadataStringEquals(extra, "Reason", StalePromotionDelivery) &&
                MetadataIntEquals(extra, "CandidateId", c.Id))) continue;

            var lease = await TryAcquirePostLeaseAsync(db, c.PlayerId, $"promotion:{c.Id}", ct);
            if (lease is null) continue;
            var sent = false;
            try
            {
                if (!(await ReadDeliveryAsync(db, ct)).Current) continue;
                var msg = await channel.SendMessageAsync(embed: embed, components: builder);
                sent = true;
                if (msg.Id == 0 || msg.Channel.Id != channel.Id)
                    throw new InvalidOperationException("Discord acknowledged an unexpected promotion message.");

                // Discord acknowledged the send. Keep its coordinates through a
                // shutdown request, with a separate bounded local finalization.
                // Match the decision lock order; never hold locks over Discord.
                using var finish = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                async Task<bool> SaveReceiptAsync(TrackerDbContext store, bool retry)
                {
                    await using var tx = await ReviewCases.LockAsync(store, finish.Token, c.PlayerId);
                    if (tx is not null)
                        await store.Database.ExecuteSqlAsync(
                            $"""SELECT 1 FROM "PromotionCandidates" WHERE "Id" = {c.Id} FOR UPDATE""", finish.Token);
                    var receiptLease = lease;
                    if (retry)
                    {
                        receiptLease = await store.LifecycleEvents
                            .FromSqlInterpolated($"""SELECT * FROM "LifecycleEvents" WHERE "Id" = {lease.Id} FOR UPDATE""")
                            .SingleAsync(finish.Token);
                        if (receiptLease.EventType != "DISCORD_POST_LEASE" || receiptLease.Status != "OPEN" ||
                            receiptLease.MetadataJson != lease.MetadataJson ||
                            PickLifecycleDateTimeOffset(ReadLifecycleMetadata(receiptLease.MetadataJson), "LeaseUntilUtc")
                                is not { } until || until <= DateTimeOffset.UtcNow)
                            throw new InvalidOperationException("Promotion delivery no longer owns its post lease.");
                    }
                    var delivery = await ReadDeliveryAsync(store, finish.Token);
                    if (retry && delivery.PlayerId.HasValue && receiptLease.PlayerId != delivery.PlayerId)
                        throw new InvalidOperationException("Promotion delivery lease belongs to a different player.");
                    if (delivery.Current)
                    {
                        store.LifecycleEvents.Add(new LifecycleEvent
                        {
                            PlayerId = c.PlayerId,
                            EventType = "PROMOTION_DISCORD_POSTED",
                            MetadataJson = BuildPromotionPostedMetadata(
                                c.Id,
                                c.PlayerId,
                                c.PlayerName,
                                msg.Id,
                                channel.Id,
                                renderFingerprint,
                                discordGuess),
                            Status = "DONE",
                            CreatedAt = DateTimeOffset.UtcNow
                        });
                    }
                    else
                    {
                        // A merge also transfers the lease. It identifies the original
                        // history even if sync has since removed the candidate entirely.
                        var ownerId = delivery.PlayerId ?? await store.LifecycleEvents.AsNoTracking()
                            .Where(x => x.Id == receiptLease.Id).Select(x => x.PlayerId).SingleAsync(finish.Token);
                        ScheduleChannelMessageDelete(store, ownerId, channel.Id, msg.Id, "PROMOTION_DISCORD_DELETE_SCHEDULED",
                            new { CandidateId = c.Id, Reason = StalePromotionDelivery }, _cleanupClock.GetUtcNow());
                    }
                    receiptLease.Status = "DONE";
                    await store.SaveChangesAsync(finish.Token);
                    if (tx is not null) await tx.CommitAsync(finish.Token);
                    return delivery.Current;
                }

                bool registered;
                try
                {
                    registered = await SaveReceiptAsync(db, retry: false);
                }
                catch (Exception ex) when (!finish.IsCancellationRequested &&
                    ex.GetBaseException() is Npgsql.PostgresException
                    {
                        SqlState: Npgsql.PostgresErrorCodes.SerializationFailure or Npgsql.PostgresErrorCodes.DeadlockDetected
                    })
                {
                    // PostgreSQL explicitly aborted this transaction. Never replay a
                    // send, an uncertain commit or a failed retry. Start clean and
                    // take the same locks before reassessing this exact delivery.
                    db.ChangeTracker.Clear();
                    logger.LogWarning("Retrying aborted promotion receipt for candidate {CandidateId}, message {MessageId}.",
                        c.Id, msg.Id);
                    await using var retryScope = scopeFactory.CreateAsyncScope();
                    registered = await SaveReceiptAsync(retryScope.ServiceProvider.GetRequiredService<TrackerDbContext>(), retry: true);
                }
                if (registered) RecordMessagePatched(msg.Id, renderFingerprint);
                ct.ThrowIfCancellationRequested();
            }
            finally
            {
                // Never retry a failed finalization outside its transaction.
                if (!sent)
                {
                    lease.Status = "DONE";
                    await db.SaveChangesAsync(ct);
                }
            }
        }
    }

    private const string StalePromotionDelivery = "stale-promotion-delivery";

    private static async Task<bool> PromotionPostSlotAvailableAsync(
        TrackerDbContext db, int playerId, string playerName, int candidateId, LifecycleEvent? replacing, CancellationToken ct)
    {
        // A slow send can outlive a lease. Another poster may already have won
        // the race to replace a missing card.
        var rows = await ReadPromotionPostsAsync(db.LifecycleEvents.AsNoTracking(), playerId, playerName, ct);
        var latest = rows.FirstOrDefault(x =>
            MetadataIntEquals(x.MetadataJson, "CandidateId", candidateId) && !IsPromotionPostedSupersededByMerge(x));
        return latest?.Id == replacing?.Id && latest?.MetadataJson == replacing?.MetadataJson;
    }

    private async Task OnReadyAsync()
    {
        if (_client is null) return;
        if (_options.GuildId == 0)
        {
            logger.LogWarning("DiscordBot:GuildId is not configured, slash command registration skipped.");
            return;
        }

        try
        {
            var socketGuild = _client.GetGuild(_options.GuildId);
            if (socketGuild is null)
            {
                logger.LogWarning("Could not resolve guild {GuildId} for slash command registration.", _options.GuildId);
                return;
            }

            var lookup = new SlashCommandBuilder()
                .WithName("lookup")
                .WithDescription("Lookup a specific player in SwedesClanTracker.")
                .AddOption("player", ApplicationCommandOptionType.String, "Player username", isRequired: true);
            var discordGuess = new SlashCommandBuilder()
                .WithName("discord-guess")
                .WithDescription("Guess the Discord member for a tracked player.")
                .AddOption("player", ApplicationCommandOptionType.String, "Player username", isRequired: true);
            var discordRankCheck = new SlashCommandBuilder()
                .WithName("discord-rank-check")
                .WithDescription("Check one exact-matched Discord member's rank role against the tracker.")
                .AddOption("player", ApplicationCommandOptionType.String, "Player username", isRequired: true);
            var discordRankAudit = new SlashCommandBuilder()
                .WithName(DiscordRankAuditCommandName)
                .WithDescription("Audit exact Discord matches for rank-role mismatches and return a CSV.");
            var womSpecialRankAudit = new SlashCommandBuilder()
                .WithName("ungnomify")
                .WithDescription("List special WOM roles with each player's current tracker rank.");
            var discordRankSet = new SlashCommandBuilder()
                .WithName("discord-rank-set")
                .WithDescription("Replace a Discord member's clan rank role with the selected rank.")
                .AddOption("user", ApplicationCommandOptionType.User, "Discord member to update", isRequired: true)
                .AddOption(BuildDiscordRankRoleOption());
            var discordRankReviewPost = new SlashCommandBuilder()
                .WithName("discord-rank-review-post")
                .WithDescription("Post actionable Discord rank role review cards for current mismatches.");
            var history = new SlashCommandBuilder()
                .WithName("history")
                .WithDescription("Show recent tracker history.")
                .AddOption("rows", ApplicationCommandOptionType.Integer, "Number of recent rows to show (1-25).", isRequired: true)
                .AddOption("everything", ApplicationCommandOptionType.Boolean, "Include bot/system diagnostic events.", isRequired: false);
            var clear = new SlashCommandBuilder()
                .WithName("clear")
                .WithDescription("Clear user messages in the configured rank-up channel, keeping the quickguide.");
            var help = new SlashCommandBuilder()
                .WithName("help")
                .WithDescription("Shows all available commands and what they do.");
            var rankConditions = new SlashCommandBuilder()
                .WithName("rank-conditions")
                .WithDescription("Show the current tracker rank requirements.");
            var update = new SlashCommandBuilder()
                .WithName("update")
                .WithDescription("Prioritize a player for immediate stats update.")
                .AddOption("player", ApplicationCommandOptionType.String, "Player username", isRequired: true);
            var templeAdd = new SlashCommandBuilder()
                .WithName("temple-add")
                .WithDescription("Add one or more players to the TempleOSRS group.")
                .AddOption("players", ApplicationCommandOptionType.String, "Comma-separated player names", isRequired: true);
            var add = new SlashCommandBuilder()
                .WithName("add")
                .WithDescription("Add one or more players to both TempleOSRS and WiseOldMan.")
                .AddOption("players", ApplicationCommandOptionType.String, "Comma-separated player names", isRequired: true);
            var outside = new SlashCommandBuilder()
                .WithName(OutsideCommand)
                .WithDescription("Mark players who aren't in the in-game clan, so WiseOldMan keeps them as Member.")
                .AddOption("players", ApplicationCommandOptionType.String, "Comma-separated player names", isRequired: true);
            var outsideList = new SlashCommandBuilder()
                .WithName(OutsideListCommand)
                .WithDescription("Show the Always Included list for the WiseOldMan plugin, ready to copy.");
            var pluginCheck = new SlashCommandBuilder()
                .WithName(PluginCheckCommand)
                .WithDescription("List members whose XP doesn't reach WiseOldMan. Takes a few minutes.");
            var remove = new SlashCommandBuilder()
                .WithName("remove")
                .WithDescription("Remove one or more players from both TempleOSRS and WiseOldMan.")
                .AddOption("players", ApplicationCommandOptionType.String, "Comma-separated player names", isRequired: true);
            var templeRemove = new SlashCommandBuilder()
                .WithName("temple-remove")
                .WithDescription("Remove one or more players from the TempleOSRS group.")
                .AddOption("players", ApplicationCommandOptionType.String, "Comma-separated player names", isRequired: true);
            var womAdd = new SlashCommandBuilder()
                .WithName("wom-add")
                .WithDescription("Add one or more players to the WiseOldMan group.")
                .AddOption("players", ApplicationCommandOptionType.String, "Comma-separated player names", isRequired: true);
            var womRemove = new SlashCommandBuilder()
                .WithName("wom-remove")
                .WithDescription("Remove one or more players from the WiseOldMan group.")
                .AddOption("players", ApplicationCommandOptionType.String, "Comma-separated player names", isRequired: true);
            var womRoleUpdate = new SlashCommandBuilder()
                .WithName("wom-role-update")
                .WithDescription("Update a player's WiseOldMan group role.")
                .AddOption("player", ApplicationCommandOptionType.String, "Player username", isRequired: true)
                .AddOption(BuildWomRoleOption());
            var womCacheRefresh = new SlashCommandBuilder()
                .WithName("wom-cache-refresh")
                .WithDescription("Refresh the local WiseOldMan roster cache now.");
            var unignore = new SlashCommandBuilder()
                .WithName("unignore")
                .WithDescription("Remove ignore flags for WiseOldMan-only and WOM rank mismatch tracking.")
                .AddOption("player", ApplicationCommandOptionType.String, "Player username", isRequired: true);
            var showIgnored = new SlashCommandBuilder()
                .WithName("show-ignored")
                .WithDescription("Show all currently ignored players for WOM-only and WOM rank mismatch.");
            var requeueReviewCard = BuildRequeueCommand();
            var setPets = new SlashCommandBuilder()
                .WithName("set-pets")
                .WithDescription("Manually set a player's pet count override.")
                .AddOption("player", ApplicationCommandOptionType.String, "Player username", isRequired: true)
                .AddOption("count", ApplicationCommandOptionType.Integer, "Manual pet count (0 or higher)", isRequired: true);

            await socketGuild.CreateApplicationCommandAsync(lookup.Build());
            await socketGuild.CreateApplicationCommandAsync(discordGuess.Build());
            await socketGuild.CreateApplicationCommandAsync(discordRankCheck.Build());
            await socketGuild.CreateApplicationCommandAsync(discordRankAudit.Build());
            await socketGuild.CreateApplicationCommandAsync(womSpecialRankAudit.Build());
            await socketGuild.CreateApplicationCommandAsync(discordRankSet.Build());
            await socketGuild.CreateApplicationCommandAsync(discordRankReviewPost.Build());
            await socketGuild.CreateApplicationCommandAsync(history.Build());
            await socketGuild.CreateApplicationCommandAsync(clear.Build());
            await socketGuild.CreateApplicationCommandAsync(help.Build());
            await socketGuild.CreateApplicationCommandAsync(rankConditions.Build());
            await socketGuild.CreateApplicationCommandAsync(update.Build());
            await socketGuild.CreateApplicationCommandAsync(add.Build());
            await socketGuild.CreateApplicationCommandAsync(outside.Build());
            await socketGuild.CreateApplicationCommandAsync(outsideList.Build());
            await socketGuild.CreateApplicationCommandAsync(pluginCheck.Build());
            await socketGuild.CreateApplicationCommandAsync(remove.Build());
            await socketGuild.CreateApplicationCommandAsync(templeAdd.Build());
            await socketGuild.CreateApplicationCommandAsync(templeRemove.Build());
            await socketGuild.CreateApplicationCommandAsync(womAdd.Build());
            await socketGuild.CreateApplicationCommandAsync(womRemove.Build());
            await socketGuild.CreateApplicationCommandAsync(womRoleUpdate.Build());
            await socketGuild.CreateApplicationCommandAsync(womCacheRefresh.Build());
            await socketGuild.CreateApplicationCommandAsync(unignore.Build());
            await socketGuild.CreateApplicationCommandAsync(showIgnored.Build());
            await socketGuild.CreateApplicationCommandAsync(requeueReviewCard.Build());
            await socketGuild.CreateApplicationCommandAsync(setPets.Build());

            logger.LogInformation("Registered Discord slash commands in guild {GuildId}.", _options.GuildId);
            _ = Task.Run(() => WarmDiscordMemberCacheAsync(CancellationToken.None));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Slash command registration failed (may already exist).");
        }
    }

    private static SlashCommandOptionBuilder BuildWomRoleOption()
    {
        var option = new SlashCommandOptionBuilder()
            .WithName("rank")
            .WithDescription("WiseOldMan rank to set")
            .WithType(ApplicationCommandOptionType.String)
            .WithRequired(true);

        foreach (var role in WomRoleChoices)
        {
            option.AddChoice(role.Label, role.Value);
        }

        return option;
    }

    private static SlashCommandOptionBuilder BuildDiscordRankRoleOption()
    {
        var option = new SlashCommandOptionBuilder()
            .WithName("rank")
            .WithDescription("Discord rank role to assign")
            .WithType(ApplicationCommandOptionType.String)
            .WithRequired(true);

        foreach (var rank in DiscordRankNames)
        {
            option.AddChoice(rank, rank);
        }

        return option;
    }

    private async Task HandleButtonAsync(SocketMessageComponent component)
    {
        var sw = Stopwatch.StartNew();
        logger.LogInformation("Discord button start: {CustomId} by {User}", component.Data.CustomId, component.User.Username);
        try
        {
            var parts = component.Data.CustomId.Split(':');
            var isMergeManual = parts.Length >= 2 &&
                string.Equals(parts[0], "merge", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(parts[1], "manual", StringComparison.OrdinalIgnoreCase);
            var isMissingRenameManual = parts.Length >= 2 &&
                string.Equals(parts[0], "missingrename", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(parts[1], "manual", StringComparison.OrdinalIgnoreCase);
            var isPromoButton = parts.Length >= 3 &&
                string.Equals(parts[0], "promo", StringComparison.OrdinalIgnoreCase);

            // Acknowledge every non-manual interaction before any database, Discord, or WOM work.
            // The promotion card is updated afterward through ModifyAsync.
            if (DiscordPromotionInteractionRules.ShouldDefer(component.HasResponded, isMergeManual || isMissingRenameManual))
            {
                await component.DeferAsync();
            }

            if (IsAdminLockedButton(parts.FirstOrDefault()) && !HasDiscordAdminRole(component.User))
            {
                await DenyComponentAsync(component);
                return;
            }

            if (isMergeManual || isMissingRenameManual)
            {
                await ProcessButtonActionAsync(component, parts);
                return;
            }

            if (isPromoButton)
            {
                await ProcessButtonActionAsync(component, parts);
                logger.LogInformation("Discord button end: {CustomId} in {ElapsedMs}ms", component.Data.CustomId, sw.ElapsedMilliseconds);
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await ProcessButtonActionAsync(component, parts);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed handling Discord button.");
                    await RespondToComponentAsync(
                        component,
                        DiscordCommandErrorMessages.Format(ex, "Failed to handle action."),
                        ephemeral: true);
                }
                finally
                {
                    logger.LogInformation("Discord button end: {CustomId} in {ElapsedMs}ms", component.Data.CustomId, sw.ElapsedMilliseconds);
                }
            });
            return;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed handling Discord button.");
            await RespondToComponentAsync(
                component,
                DiscordCommandErrorMessages.Format(ex, "Failed to handle action."),
                ephemeral: true);
        }
        finally
        {
            if (sw.IsRunning)
            {
                logger.LogInformation("Discord button handler scheduled: {CustomId} in {ElapsedMs}ms", component.Data.CustomId, sw.ElapsedMilliseconds);
            }
        }
    }

    private async Task ProcessButtonActionAsync(SocketMessageComponent component, string[] parts)
    {
        if (parts.Length < 3)
        {
            await RespondToComponentAsync(component, "Unknown action.", ephemeral: true);
            return;
        }
        if (parts[0] == "missingrename")
        {
            await HandleMissingRenameButtonAsync(component, parts);
            return;
        }
        if (parts[0] == "missing")
        {
            await HandleMissingTempleButtonAsync(component, parts);
            return;
        }
        if (parts[0] == "wommissing")
        {
            await HandleMissingWomButtonAsync(component, parts);
            return;
        }
        if (parts[0] == "womrank")
        {
            await HandleWomRankMismatchButtonAsync(component, parts);
            return;
        }
        if (parts[0] == "womonly")
        {
            if (parts.Length != 3)
            {
                await RespondToComponentAsync(component, "Unknown action.", ephemeral: true);
                return;
            }
            await HandleWomOnlyButtonAsync(component, parts);
            return;
        }
        if (parts[0] == "templename")
        {
            await HandleTempleNameChangeButtonAsync(component, parts);
            return;
        }
        if (parts[0] == "womlist")
        {
            // Open to the people named on the card, who need not have the admin role.
            await HandleWomListButtonAsync(component, parts);
            return;
        }
        if (parts[0] == "merge")
        {
            await HandleMergeButtonAsync(component, parts);
            return;
        }
        if (parts[0] == "drankreview")
        {
            if (parts.Length < 2)
            {
                await RespondToComponentAsync(component, "Unknown action.", ephemeral: true);
                return;
            }
            await HandleDiscordRankReviewButtonAsync(component, parts);
            return;
        }
        if (parts[0] != "promo" || !int.TryParse(parts[2], out var candidateId)) return;
        var action = parts[1];
        if (action is "discord-rank" or "discord-select" or "discord-user-select")
        {
            if (action == "discord-select" || parts.Length != 4 || parts[3].Length != 32)
                await RespondToComponentAsync(component, StaleDiscordRank, ephemeral: true);
            else if (action == "discord-rank")
                await HandlePromotionDiscordRankButtonAsync(component, candidateId, parts[3]);
            else
                await HandlePromotionDiscordPickerButtonAsync(component, candidateId, parts[3]);
            return;
        }
        if (parts.Length != 3) return;

        if (string.Equals(action, "rename", StringComparison.OrdinalIgnoreCase))
        {
            await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
            return;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var promotionApprovalService = scope.ServiceProvider.GetRequiredService<IPromotionApprovalService>();
        var candidate = await db.PromotionCandidates.FirstOrDefaultAsync(x => x.Id == candidateId);
        if (candidate is null)
        {
            await RespondToComponentAsync(component, "Candidate not found.", ephemeral: true);
            return;
        }

        var player = await db.Players.FirstOrDefaultAsync(x => x.Id == candidate.PlayerId);
        if (player is null)
        {
            await RespondToComponentAsync(component, "Player not found.", ephemeral: true);
            return;
        }

        if (candidate.Status != PromotionStatus.PENDING)
        {
            var now = DateTimeOffset.UtcNow;
            ScheduleChannelMessageDelete(
                db,
                player.Id,
                component.Channel.Id,
                component.Message.Id,
                "PROMOTION_DISCORD_DELETE_SCHEDULED",
                new { CandidateId = candidate.Id, Reason = "promotion-already-handled" },
                now.AddMinutes(_discordDeleteDelayMinutes),
                now.AddMinutes(_discordDeleteHardCapMinutes),
                extendExistingSchedule: true);
            await db.SaveChangesAsync();
            var alreadyHandledAction = candidate.Status == PromotionStatus.APPROVED ? "approve" : "dismiss";
            var alreadyHandledText = $"Already handled ({candidate.Status})";
            await TryUpdatePromotionCardHandledAsync(component, alreadyHandledText, alreadyHandledAction);
            await RespondToComponentAsync(component, $"This promotion was already handled ({candidate.Status}).", ephemeral: true);
            return;
        }

        if ((action is "approve" or "dismiss") &&
            await MergeReviewPolicy.BlocksPromotionAsync(db, candidate.PlayerId, player.Username, CancellationToken.None))
        {
            var postedEvent = await db.LifecycleEvents
                .Where(x => x.EventType == "PROMOTION_DISCORD_POSTED")
                .OrderByDescending(x => x.CreatedAt)
                .ToListAsync();
            postedEvent = postedEvent
                .Where(x => MetadataIntEquals(x.MetadataJson, "CandidateId", candidate.Id))
                .ToList();
            var clickedPostedEvent = FindLifecycleEventByDiscordMessageId(postedEvent, component.Message.Id);
            if (clickedPostedEvent is not null)
            {
                await SupersedePromotionCardForMergeAsync(
                    db,
                    clickedPostedEvent,
                    candidate.Id,
                    candidate.PlayerId,
                    "merge-review-pending-action-guard",
                    null,
                    CancellationToken.None);
                await db.SaveChangesAsync();
            }

            await RespondToComponentAsync(
                component,
                "Promotion paused while the rename review is open. No promotion action was applied.",
                ephemeral: true);
            return;
        }

        // A send may be in flight or awaiting cleanup after a transfer. Its
        // candidate ID alone must not approve or dismiss the replacement card.
        var displayedName = player.Username;
        var decisionCard = await FindPromotionPostedEventAsync(
            db.LifecycleEvents, player.Id, displayedName, candidate.Id, component.Message.Id, CancellationToken.None);
        if ((action is "approve" or "dismiss") &&
            (decisionCard is null || IsPromotionPostedSupersededByMerge(decisionCard) ||
             !MatchesPromotionCard(decisionCard, component, displayedName, allowLegacyChannel: true)))
        {
            await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
            return;
        }
        // A click can wait behind a rename of the canonical player without
        // changing either the candidate ID or its owner ID. Recheck the exact
        // receipt under the decision lock, not the pre-lock tracked instance.
        async Task<bool> IsCurrentDeliveryAsync(CancellationToken ct)
        {
            // Temple can rename one player in place without a merge event.
            var liveName = await db.Players.AsNoTracking().Where(x => x.Id == player.Id)
                .Select(x => x.Username).SingleOrDefaultAsync(ct);
            if (liveName is null || liveName != displayedName) return false;
            var current = await FindPromotionPostedEventAsync(
                db.LifecycleEvents.AsNoTracking(), player.Id, liveName, candidate.Id, component.Message.Id, ct);
            return current is not null && decisionCard is not null && current.Id == decisionCard.Id &&
                current.MetadataJson == decisionCard.MetadataJson;
        }
        var promotionPostedEvent = action == "approve" ? decisionCard : null;
        if (promotionPostedEvent is not null &&
            (!MetadataStringEquals(promotionPostedEvent.MetadataJson, "PlayerName", player.Username, StringComparison.Ordinal) ||
             !MetadataUlongEquals(promotionPostedEvent.MetadataJson, "ChannelId", component.Channel.Id)))
            promotionPostedEvent = null;
        // Discovery guesses can include old names. Only enable the separate
        // role action on an owner-bound current card with a usable role map.
        var rankAvailable = promotionPostedEvent is not null &&
            MetadataIntEquals(promotionPostedEvent.MetadataJson, "PostedPlayerId", player.Id) &&
            PromotionRankConfigurationIssue(candidate) is null;

        void RecordAction(SwedesClanTracker.Core.WomRoleUpdateResult? promotionWomUpdate)
        {
            if (promotionPostedEvent is not null)
            {
                SetPromotionDiscordRankActionMetadata(
                    promotionPostedEvent,
                    available: rankAvailable,
                    completed: false,
                    success: null,
                    details: null);
            }

            db.LifecycleEvents.Add(new LifecycleEvent
            {
                PlayerId = player.Id,
                EventType = "PROMOTION_DISCORD_ACTION_APPLIED",
                MetadataJson = JsonUtil.Serialize(new
                {
                    CandidateId = candidate.Id,
                    Action = action,
                    PreviousRank = candidate.OldRank,
                    NewRank = candidate.NewRank,
                    AcceptedRank = action == "approve" ? candidate.NewRank : null,
                    HandledBy = component.User.Username,
                    HandledByDiscordUserId = component.User.Id,
                    WomUpdateSuccess = promotionWomUpdate?.Success,
                    WomUpdateDetails = promotionWomUpdate?.Details,
                    WomUpdatedRole = promotionWomUpdate?.UpdatedRole,
                    Source = "discord",
                    ChannelId = component.Channel.Id,
                    DiscordMessageId = component.Message.Id
                }),
                Status = "OPEN",
                CreatedAt = DateTimeOffset.UtcNow
            });
        }

        if (action == "approve")
        {
            var approval = await promotionApprovalService.ApproveAsync(
                candidate,
                player,
                component.User.Username,
                "discord",
                CancellationToken.None,
                result => RecordAction(result.WomUpdate), IsCurrentDeliveryAsync);
            if (!approval.Approved)
            {
                await RespondToComponentAsync(component, approval.Details, ephemeral: true);
                return;
            }
        }
        else if (action == "dismiss")
        {
            if (!await promotionApprovalService.DismissAsync(
                    candidate, () => RecordAction(null), CancellationToken.None, IsCurrentDeliveryAsync))
            {
                await RespondToComponentAsync(component, "This promotion changed, was already handled, or is paused for rename review.", ephemeral: true);
                return;
            }
        }
        else
        {
            await RespondToComponentAsync(component, "Unknown action.", ephemeral: true);
            return;
        }

        ScheduleDelete(candidate.Id, player.Id);
        var handledText = $"Handled by {component.User.Username} ({action}) via discord";
        MessageComponent? handledComponents = null;
        if (action == "approve")
        {
            var offer = await PromotionRankOfferAsync(db, candidate, promotionPostedEvent);
            handledText += ". " + offer.Hint;
            handledComponents = offer.Controls;
        }
        await TryUpdatePromotionCardHandledAsync(component, handledText, action, handledComponents);
        // Background reconciliation still runs for web/admin-originated updates and retry/delete scheduling.
    }

    private string PromotionRankVersion(PromotionCandidate candidate, string playerName, LifecycleEvent post)
    {
        TryGetConfiguredRankRoleId(candidate.NewRank, out var roleId);
        TryGetConfiguredRankRoleId(candidate.OldRank, out var oldRoleId);
        // Includes the exact public message, available/completed state and member
        // selection. Selecting another member invalidates every earlier confirmation.
        return ReviewCases.Fingerprint(new
        {
            Policy = "current-rsn-or-explicit-v3", _options.GuildId,
            candidate.Id, candidate.PlayerId, candidate.OldRank, candidate.NewRank, playerName,
            PostId = post.Id, post.MetadataJson, roleId, oldRoleId
        });
    }

    private sealed record PromotionRankAction(PromotionCandidate Candidate, Player Player, LifecycleEvent Post);

    private async Task<PromotionRankAction?> ReadPromotionRankActionAsync(
        TrackerDbContext db, int candidateId, string? version, ulong channelId, ulong publicMessageId,
        int? initializingApproval = null)
    {
        var candidate = await db.PromotionCandidates.AsNoTracking().SingleOrDefaultAsync(x => x.Id == candidateId);
        if (candidate?.Status != PromotionStatus.APPROVED) return null;
        var player = await ReadRankPlayerAsync(db, candidate.PlayerId);
        if (player is null || !RankRules.IsExactKnownClanRankMatch(candidate.NewRank, player.CurrentRank) ||
            (RankRules.IsKnownClanRank(candidate.OldRank) &&
             RankRules.RankOrder(candidate.OldRank) >= RankRules.RankOrder(candidate.NewRank))) return null;

        var history = await db.LifecycleEvents.AsNoTracking()
            .Where(x => x.PlayerId == player.Id && (x.EventType == "PROMOTION_DISCORD_POSTED" ||
                x.EventType == "MERGE_ACTION_APPLIED" || x.EventType == "PROMOTION_DISCORD_ACTION_APPLIED" ||
                x.EventType == "PROMOTION_DISCORD_RANK_ACTION_APPLIED"))
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .ToListAsync();
        var approval = history.FirstOrDefault(x => x.EventType == "PROMOTION_DISCORD_ACTION_APPLIED" &&
            MetadataStringEquals(x.MetadataJson, "Action", "approve"));
        if (approval is null || (initializingApproval.HasValue && approval.Id != initializingApproval) ||
            !MetadataIntEquals(approval.MetadataJson, "CandidateId", candidate.Id) ||
            history.Any(x => x.EventType == "PROMOTION_DISCORD_RANK_ACTION_APPLIED" &&
                MetadataIntEquals(x.MetadataJson, "CandidateId", candidate.Id))) return null;

        // Both the public confirmation and the private picker bind the same
        // owner and receipt. A later post must never revive an older approval.
        var post = CurrentPromotionPosts(history, player.Id, player.Username)
            .FirstOrDefault(x => MetadataIntEquals(x.MetadataJson, "CandidateId", candidate.Id));
        if (post is null || post.Id >= approval.Id || IsPromotionPostedSupersededByMerge(post) ||
            !MetadataIntEquals(post.MetadataJson, "PostedPlayerId", player.Id) ||
            !MetadataUlongEquals(post.MetadataJson, "ChannelId", channelId) ||
            !MetadataUlongEquals(post.MetadataJson, "DiscordMessageId", publicMessageId) ||
            !MetadataStringEquals(post.MetadataJson, "PlayerName", player.Username, StringComparison.Ordinal) ||
            !MetadataStringEquals(post.MetadataJson, "DiscordRankActionCompleted", "false") ||
            (MetadataStringEquals(approval.MetadataJson, "Source", "discord") &&
             (!MetadataUlongEquals(approval.MetadataJson, "ChannelId", channelId) ||
              !MetadataUlongEquals(approval.MetadataJson, "DiscordMessageId", publicMessageId))) ||
            (!initializingApproval.HasValue &&
             (!MetadataStringEquals(post.MetadataJson, "DiscordRankActionAvailable", "true") ||
              PromotionRankVersion(candidate, player.Username, post) != version))) return null;
        return new(candidate, player, post);
    }

    private async Task HandlePromotionDiscordPickerButtonAsync(
        SocketMessageComponent component, int candidateId, string version)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var action = await ReadPromotionRankActionAsync(db, candidateId, version, component.Channel.Id, component.Message.Id);
        if (action is null)
        {
            await RespondToComponentAsync(component, StaleDiscordRank, ephemeral: true);
            return;
        }

        var rank = RankRules.NormalizeRankName(action.Candidate.NewRank);
        if (PromotionRankConfigurationIssue(action.Candidate) is { } problem)
        {
            await RespondToComponentAsync(component, problem, ephemeral: true);
            return;
        }

        var picker = BuildPromotionDiscordUserPickerMenu(candidateId, rank, version, component.Message.Id);
        var text = $"Verify the account yourself. Choose the Discord member for {action.Player.Username}, then confirm the {rank} role on the original card.";
        if (testHooks?.RenderPromotionControls is { } render)
            render(picker);
        else if (component.HasResponded)
            await component.FollowupAsync(text: text, components: picker, ephemeral: true);
        else
            await component.RespondAsync(text: text, components: picker, ephemeral: true);
    }

    private async Task HandlePromotionDiscordSelectionAsync(SocketMessageComponent component, string customId)
    {
        var parts = customId.Split(':');
        if (parts.Length != 5 || parts[0] != "promo" || parts[1] != "discord-user" ||
            !int.TryParse(parts[2], out var candidateId) || !ulong.TryParse(parts[4], out var messageId) ||
            component.Data.Values.Count != 1 || !ulong.TryParse(component.Data.Values.Single(), out var selectedUserId))
        {
            await RespondToComponentAsync(component, StaleDiscordRank, ephemeral: true);
            return;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var shown = await ReadPromotionRankActionAsync(db, candidateId, parts[3], component.Channel.Id, messageId);
        if (shown is null)
        {
            await RespondToComponentAsync(component, StaleDiscordRank, ephemeral: true);
            return;
        }
        if (PromotionRankConfigurationIssue(shown.Candidate) is { } problem)
        {
            await RespondToComponentAsync(component, problem, ephemeral: true);
            return;
        }
        var guild = testHooks?.RankGuild ?? _client?.GetGuild(_options.GuildId);
        if (guild is null || await ReadRankMemberAsync(guild, selectedUserId) is not { IsBot: false } member)
        {
            await RespondToComponentAsync(component, MissingRankUser, ephemeral: true);
            return;
        }
        await using var tx = await ReviewCases.LockAsync(db, CancellationToken.None, shown.Player.Id);
        var action = await ReadPromotionRankActionAsync(db, candidateId, parts[3], component.Channel.Id, messageId);
        if (action is null || action.Player.Id != shown.Player.Id)
        {
            await RespondToComponentAsync(component, StaleDiscordRank, ephemeral: true);
            return;
        }

        var (decision, _) = EvaluatePromotionRole(member, action.Candidate, BuildDiscordRankRoleConfiguration(guild), guild);
        if (!decision.CanApply)
        {
            await RespondToComponentAsync(component, IncompatiblePromotionRole(decision.Details), ephemeral: true);
            return;
        }

        var post = await db.LifecycleEvents.SingleAsync(x => x.Id == action.Post.Id);
        if (post.MetadataJson != action.Post.MetadataJson)
        {
            await RespondToComponentAsync(component, StaleDiscordRank, ephemeral: true);
            return;
        }
        var label = $"{FormatPromotionDiscordUserLabel(member)} (ID {member.Id})";
        SetPromotionDiscordRankActionSelectionMetadata(post, selectedUserId, label);
        await db.SaveChangesAsync();
        if (tx is not null) await tx.CommitAsync();

        var rank = RankRules.NormalizeRankName(action.Candidate.NewRank);
        var version = PromotionRankVersion(action.Candidate, action.Player.Username, post);
        var updated = await TryUpdatePromotionCardHandledAsync(component.Channel, messageId,
            $"Discord member selected: {label}. Use the button below to set the {rank} role.",
            "approve", BuildPromotionDiscordRankActionComponents(candidateId, rank, version, canConfirm: true));
        await RespondToComponentAsync(component, updated
            ? $"Selected {label}. Confirm the {rank} role update with the button on the promotion card."
            : "Selection saved, but I couldn't refresh the card. No roles changed. Run /discord-rank-review-post.",
            ephemeral: true);
    }

    private async Task HandlePromotionDiscordRankButtonAsync(SocketMessageComponent component, int candidateId, string version)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var shown = await ReadPromotionRankActionAsync(db, candidateId, version, component.Channel.Id, component.Message.Id);
        if (shown is null)
        {
            await RespondToComponentAsync(component, StaleDiscordRank, ephemeral: true);
            return;
        }

        // Serialize the fresh member read with other decisions on this player.
        // Another click may have completed while waiting for the lock.
        await using var tx = await ReviewCases.LockAsync(db, CancellationToken.None, shown.Player.Id);
        var selected = ExtractUlong(shown.Post.MetadataJson, "DiscordRankActionSelectedUserId");
        var custom = selected.HasValue && MetadataStringEquals(shown.Post.MetadataJson, "DiscordRankActionSelectionIsCustom", "true");
        var target = custom ? selected : ExactPromotionTarget(shown.Player, shown.Post);
        if (PromotionRankConfigurationIssue(shown.Candidate) is { } problem)
        {
            await RespondToComponentAsync(component, problem, ephemeral: true);
            return;
        }
        var guild = testHooks?.RankGuild ?? _client?.GetGuild(_options.GuildId);
        if (guild is null || target is null || await ReadRankMemberAsync(guild, target.Value) is not { IsBot: false } guildUser)
        {
            await RespondToComponentAsync(component, MissingRankUser, ephemeral: true);
            return;
        }

        // Re-read untracked evidence after the external lookup, before any role write.
        var current = await ReadPromotionRankActionAsync(db, candidateId, version, component.Channel.Id, component.Message.Id);
        if (current is null)
        {
            await RespondToComponentAsync(component, StaleDiscordRank, ephemeral: true);
            return;
        }
        var (candidate, player, post) = current;
        if (!custom && await CurrentRankMatchAsync(player, guild, guildUser) is null)
        {
            await RespondToComponentAsync(component, StaleDiscordRank, ephemeral: true);
            return;
        }

        var postedEvent = await db.LifecycleEvents.SingleAsync(x => x.Id == post.Id);
        var rankRoles = BuildDiscordRankRoleConfiguration(guild);
        var normalizedNewRank = RankRules.NormalizeRankName(candidate.NewRank);
        if (postedEvent.MetadataJson != post.MetadataJson ||
            !rankRoles.RolesByRank.TryGetValue(normalizedNewRank, out var selectedRole) || guild.GetRole(selectedRole.RoleId) is null)
        {
            await RespondToComponentAsync(component, StaleDiscordRank, ephemeral: true);
            return;
        }

        PromotionDiscordRankRoleUpdateResult update;
        try
        {
            update = await ApplyPromotionDiscordRankRoleAsync(
                guildUser, candidate, selectedRole, rankRoles, guild);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed applying automatic Discord rank action for promotion candidate {CandidateId}.", candidateId);
            var failure = $"Discord rank update for {player.Username} to {normalizedNewRank} did not complete. Verify the member's rank roles before retrying, then use /discord-rank-set manually if needed.";
            SetPromotionDiscordRankActionMetadata(postedEvent, available: false, completed: true, success: false, details: failure);
            await db.SaveChangesAsync();
            if (tx is not null) await tx.CommitAsync();
            await TryUpdatePromotionCardHandledAsync(component, failure, "approve");
            await RespondToComponentAsync(component, failure, ephemeral: true);
            return;
        }

        // A policy rejection made no Discord writes. Keep the receipt and a
        // working picker, rather than recording a completed role operation.
        if (!update.Success)
        {
            var reason = IncompatiblePromotionRole(update.Details);
            if (tx is not null) await tx.CommitAsync();
            await TryUpdatePromotionCardHandledAsync(component, reason, "approve",
                BuildPromotionDiscordRankActionComponents(candidate.Id, candidate.NewRank, version, canConfirm: false));
            await RespondToComponentAsync(component, reason, ephemeral: true);
            return;
        }

        var roleName = string.IsNullOrWhiteSpace(selectedRole.RoleName)
            ? normalizedNewRank
            : selectedRole.RoleName;
        var removedText = update.RemovedRoles.Count == 0
            ? "none"
            : string.Join(", ", update.RemovedRoles.Select(x => x.RoleName));
        var details = update.AlreadyCorrect
            ? $"{player.Username} already has the {roleName} role. No role changes were needed."
            : $"Set {player.Username} to the {roleName} role. Removed: {removedText}.";

        SetPromotionDiscordRankActionMetadata(
            postedEvent,
            available: false,
            completed: true,
            success: true,
            details: details);
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = player.Id,
            EventType = "PROMOTION_DISCORD_RANK_ACTION_APPLIED",
            MetadataJson = JsonUtil.Serialize(new
            {
                CandidateId = candidate.Id,
                DiscordUserId = target.Value,
                Action = "set",
                RequestedRank = candidate.NewRank,
                AcceptedRank = candidate.NewRank,
                PreviousRank = candidate.OldRank,
                Success = true,
                AlreadyCorrect = update.AlreadyCorrect,
                Details = update.Details,
                RemovedRoles = update.RemovedRoles.Select(x => x.Rank).ToArray(),
                HandledBy = component.User.Username,
                HandledByDiscordUserId = component.User.Id,
                Source = "discord",
                ChannelId = component.Channel.Id,
                DiscordMessageId = component.Message.Id
            }),
            Status = "DONE",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        if (tx is not null) await tx.CommitAsync();

        await TryUpdatePromotionCardHandledAsync(component, details, "approve");
        await RespondToComponentAsync(component, $"Discord rank action completed: {details}", ephemeral: true);
    }

    private sealed record PromotionDiscordRankRoleUpdateResult(
        bool Success,
        bool AlreadyCorrect,
        string Details,
        IReadOnlyList<DiscordRankRole> RemovedRoles);

    private static string IncompatiblePromotionRole(string details) =>
        $"No roles were changed. {details} Check the account and use Choose any Discord user to select a different member.";

    private static (DiscordPromotionRankRoleDecision Decision, IReadOnlyList<DiscordRankRole> Existing)
        EvaluatePromotionRole(
        IGuildUser guildUser,
        PromotionCandidate candidate,
        DiscordRankRoleConfiguration rankRoles,
        IGuild guild)
    {
        var existingRankRoles = GetDiscordRankRolesForUser(guildUser, rankRoles);
        var existingRoleNames = existingRankRoles
            .Select(x => x.Rank)
            .Concat(GetDiscordRoleNamesForUser(guildUser, guild).Where(x =>
                string.Equals(x, PromotionDiscordActionRules.GuestRoleName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(x, "Recruit", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        return (PromotionDiscordActionRules.EvaluateRankRoleState(
            candidate.OldRank, candidate.NewRank, existingRoleNames), existingRankRoles);
    }

    private static async Task<PromotionDiscordRankRoleUpdateResult> ApplyPromotionDiscordRankRoleAsync(
        IGuildUser guildUser,
        PromotionCandidate candidate,
        DiscordRankRole selectedRole,
        DiscordRankRoleConfiguration rankRoles,
        IGuild guild)
    {
        var (decision, existingRankRoles) = EvaluatePromotionRole(guildUser, candidate, rankRoles, guild);
        if (!decision.CanApply)
        {
            return new PromotionDiscordRankRoleUpdateResult(false, false, decision.Details, []);
        }

        var guestRoles = GetDiscordGuestRolesForUser(guildUser, guild, rankRoles);
        var userRoleIds = guildUser is SocketGuildUser socketUser
            ? socketUser.Roles.Select(x => x.Id).ToHashSet()
            : guildUser.RoleIds.ToHashSet();
        var removedRoles = new List<DiscordRankRole>();

        if (decision.Action != DiscordPromotionRankRoleAction.AlreadyCorrect &&
            !userRoleIds.Contains(selectedRole.RoleId))
        {
            await guildUser.AddRoleAsync(selectedRole.RoleId);
        }

        if (decision.Action == DiscordPromotionRankRoleAction.Replace)
        {
            var previousRole = existingRankRoles.Single();
            await guildUser.RemoveRoleAsync(previousRole.RoleId);
            removedRoles.Add(previousRole);
        }

        foreach (var guestRole in guestRoles)
        {
            await guildUser.RemoveRoleAsync(guestRole.RoleId);
            removedRoles.Add(guestRole);
        }

        var alreadyCorrect = decision.Action == DiscordPromotionRankRoleAction.AlreadyCorrect &&
            guestRoles.Count == 0;
        var details = guestRoles.Count == 0
            ? decision.Details
            : $"{decision.Details} The Guest role was removed.";
        return new PromotionDiscordRankRoleUpdateResult(true, alreadyCorrect, details, removedRoles);
    }

    private static MessageComponent BuildPromotionCandidateComponents(
        int candidateId,
        IReadOnlyList<RenameCandidateOption> renameCandidates,
        ReviewCases cases,
        string version)
    {
        var builder = new ComponentBuilder()
            .WithButton("Approve", $"promo:approve:{candidateId}", ButtonStyle.Success)
            .WithButton("Dismiss", $"promo:dismiss:{candidateId}", ButtonStyle.Danger);

        if (renameCandidates.Count == 0)
        {
            return builder.Build();
        }

        var menu = BuildRenameCandidateSelectMenu(
            candidateId,
            renameCandidates, cases, version,
            "Mark rename suspect: select previous player");
        return builder.WithSelectMenu(menu).Build();
    }

    private static MessageComponent BuildInlineMergeReviewComponents(int playerId, string version) =>
        new ComponentBuilder()
            .WithButton("Confirm rename", $"merge:confirm:{playerId}:{version}", ButtonStyle.Success)
            .WithButton("Choose other candidate", $"merge:choose:{playerId}:{version}", ButtonStyle.Primary)
            .WithButton("Manual previous name", $"merge:manual:{playerId}:{version}", ButtonStyle.Secondary)
            .WithButton("Abort rename", $"merge:abort:{playerId}:{version}", ButtonStyle.Danger)
            .Build();

    private static MessageComponent BuildInlineMergeReviewComponents(
        int playerId,
        int candidateId,
        IReadOnlyList<RenameCandidateOption> renameCandidates,
        ReviewCases cases,
        string version)
    {
        var builder = new ComponentBuilder()
            .WithButton("Confirm rename", $"merge:confirm:{playerId}:{version}", ButtonStyle.Success)
            .WithButton("Abort rename", $"merge:abort:{playerId}:{version}", ButtonStyle.Danger);
        if (renameCandidates.Count == 0)
        {
            return builder.Build();
        }

        return builder
            .WithSelectMenu(BuildRenameCandidateSelectMenu(candidateId, renameCandidates, cases, version, "Change previous player"))
            .Build();
    }

    private static SelectMenuBuilder BuildRenameCandidateSelectMenu(
        int candidateId,
        IReadOnlyList<RenameCandidateOption> renameCandidates,
        ReviewCases cases,
        string version,
        string placeholder)
    {
        var menu = new SelectMenuBuilder()
            .WithCustomId($"promo:rename-select:{candidateId}:{version}")
            .WithPlaceholder(placeholder)
            .WithMinValues(1)
            .WithMaxValues(1);
        foreach (var candidate in renameCandidates.Take(24))
        {
            var choice = cases.Get(candidate.Id);
            if (choice?.Player.Username != candidate.Username || choice.Player.Status != candidate.Status) continue;
            var label = ShortenHistoryText($"{candidate.Username} ({candidate.CurrentRank})", 100);
            var description = candidate.Status == PlayerStatus.REMOVED_CONFIRMED
                ? "Marked removed; history kept"
                : "Missing from current roster";
            menu.AddOption(
                label,
                $"{candidate.Id}:{choice.Version}",
                description);
        }

        menu.AddOption(
            "Search previous players...",
            RenameSearchOptionValue,
            "Search by part of the previous username; results stay on this card.");
        return menu;
    }

    private static bool TryReadReviewSelection(string? value, out int id, out string version)
    {
        id = 0;
        var parts = value?.Split(':');
        version = parts is { Length: 2 } ? parts[1] : "";
        return version.Length == 32 && int.TryParse(parts![0], out id);
    }

    private static Embed BuildPromotionRenameReviewEmbed(
        string newPlayer,
        string previousPlayer,
        string currentRank,
        string eligibleRank,
        string handledBy)
    {
        return new EmbedBuilder()
            .WithTitle("Possible Rename Review")
            .WithColor(new Color(234, 179, 8))
            .WithDescription("A previous player was selected from the promotion card. Confirm the rename to transfer the historical timeline safely.")
            .AddField("New Player", newPlayer, true)
            .AddField("Suggested Previous", previousPlayer, true)
            .AddField("Current Rank", currentRank, true)
            .AddField("Eligible Rank", eligibleRank, true)
            .WithFooter($"Previous player selected by {handledBy}")
            .WithTimestamp(DateTimeOffset.Now)
            .Build();
    }

    private static MessageComponent BuildPromotionDiscordRankActionComponents(
        int candidateId,
        string newRank,
        string version,
        bool canConfirm)
    {
        var builder = new ComponentBuilder();
        if (canConfirm)
            builder.WithButton($"Set Discord rank: {RankRules.NormalizeRankName(newRank)}",
                $"promo:discord-rank:{candidateId}:{version}", ButtonStyle.Primary);
        return builder.WithButton("Choose any Discord user",
            $"promo:discord-user-select:{candidateId}:{version}", ButtonStyle.Secondary).Build();
    }

    private static MessageComponent BuildPromotionDiscordUserPickerMenu(int candidateId, string newRank, string version, ulong messageId) =>
        new ComponentBuilder()
            .WithSelectMenu(
                new SelectMenuBuilder()
                    .WithCustomId($"promo:discord-user:{candidateId}:{version}:{messageId}")
                    .WithType(ComponentType.UserSelect)
                    .WithPlaceholder($"Choose any Discord user for {RankRules.NormalizeRankName(newRank)}")
                    .WithMinValues(1)
                    .WithMaxValues(1))
            .Build();

    private static string FormatPromotionDiscordUserLabel(IGuildUser user)
    {
        var displayName = string.IsNullOrWhiteSpace(user.DisplayName)
            ? user.Username
            : user.DisplayName;
        return string.Equals(displayName, user.Username, StringComparison.OrdinalIgnoreCase)
            ? displayName
            : $"{displayName} (@{user.Username})";
    }

    private static bool MatchesPromotionCard(
        LifecycleEvent post, SocketMessageComponent component, string username, bool allowLegacyChannel = false)
    {
        var metadata = ReadLifecycleMetadata(post.MetadataJson);
        return MetadataUlongEquals(post.MetadataJson, "DiscordMessageId", component.Message.Id) &&
            (allowLegacyChannel && !metadata.ContainsKey("ChannelId") ||
                MetadataUlongEquals(post.MetadataJson, "ChannelId", component.Channel.Id)) &&
            (!metadata.ContainsKey("PlayerName") ||
                MetadataStringEquals(post.MetadataJson, "PlayerName", username, StringComparison.Ordinal));
    }

    // Merge transfers the candidate AND its delivery history. The name can stay
    // identical, and a delayed Discord edit cannot revoke an already sent click.
    // Read both event kinds in one snapshot, including completed merge actions.
    // Receipt registration and merge take the same player lock: earlier posts
    // (also legacy ones without a rendered player ID) cannot cross that boundary.
    private static async Task<List<LifecycleEvent>> ReadPromotionPostsAsync(
        IQueryable<LifecycleEvent> events, int playerId, string? playerName, CancellationToken ct)
    {
        var history = await events
            .Where(x => x.PlayerId == playerId &&
                (x.EventType == "PROMOTION_DISCORD_POSTED" || x.EventType == "MERGE_ACTION_APPLIED"))
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .ToListAsync(ct);
        return CurrentPromotionPosts(history, playerId, playerName).ToList();
    }

    private static IEnumerable<LifecycleEvent> CurrentPromotionPosts(
        IReadOnlyList<LifecycleEvent> history, int playerId, string? playerName)
    {
        var boundary = history.Where(x => x.PlayerId == playerId && x.EventType == "MERGE_ACTION_APPLIED" &&
                LifecycleMetadataMatcher.TryGetStringProperty(x.MetadataJson, "Action", out var action) &&
                IsIdentityMerge(action))
            .Select(x => x.Id).DefaultIfEmpty().Max();
        foreach (var post in history)
        {
            if (post.PlayerId != playerId || post.EventType != "PROMOTION_DISCORD_POSTED" || post.Id <= boundary)
                continue;
            var metadata = ReadLifecycleMetadata(post.MetadataJson);
            var bound = metadata.ContainsKey("PostedPlayerId");
            if (bound && !MetadataIntEquals(post.MetadataJson, "PostedPlayerId", playerId)) continue;
            if (playerName is not null && (bound || metadata.ContainsKey("PlayerName")) &&
                !MetadataStringEquals(post.MetadataJson, "PlayerName", playerName, StringComparison.Ordinal)) continue;
            yield return post;
        }
    }

    private static bool IsIdentityMerge(string action) =>
        action.Trim().ToLowerInvariant() is "confirm" or "reassign" or "manual-reassign" or "merge";

    private static async Task<LifecycleEvent?> FindPromotionPostedEventAsync(
        IQueryable<LifecycleEvent> events, int playerId, string playerName, int candidateId,
        ulong messageId, CancellationToken ct)
    {
        var postedEvents = await ReadPromotionPostsAsync(events, playerId, playerName, ct);

        var current = postedEvents.FirstOrDefault(x => MetadataIntEquals(x.MetadataJson, "CandidateId", candidateId));
        return current is not null && !IsPromotionPostedSupersededByMerge(current) &&
            MetadataUlongEquals(current.MetadataJson, "DiscordMessageId", messageId) ? current : null;
    }

    private const string MissingRankUser =
        "This account is unavailable or not a human member of this guild. No roles changed. Choose any Discord user on the current card or run /discord-rank-review-post.";

    private string? PromotionRankConfigurationIssue(PromotionCandidate candidate)
    {
        if (_options.GuildId == 0) return "Discord rank updates require a configured guild.";
        var guild = testHooks?.RankGuild ?? _client?.GetGuild(_options.GuildId);
        var mapped = new HashSet<ulong>();
        foreach (var rank in DiscordRankNames)
            if (TryGetConfiguredRankRoleId(rank, out var mappedId) && !mapped.Add(mappedId))
                return "Multiple ranks share a Discord role. Correct RankRoleIds, then run /discord-rank-review-post.";
        foreach (var rank in new[] { candidate.NewRank, candidate.OldRank })
        {
            if (rank == candidate.OldRank && rank.Equals("Recruit", StringComparison.OrdinalIgnoreCase)) continue;
            if (!TryGetConfiguredRankRoleId(rank, out var roleId))
                return $"Discord rank updates are unavailable. Configure RankRoleIds for {rank}, then run /discord-rank-review-post.";
            if (guild?.Id != _options.GuildId || guild.GetRole(roleId) is null)
                return $"The configured Discord role for {rank} is unavailable. Check guild access and RankRoleIds, then run /discord-rank-review-post.";
        }
        return null;
    }

    private static ulong? ExactPromotionTarget(Player player, LifecycleEvent post)
    {
        if (ExtractUlong(post.MetadataJson, "DiscordRankActionSelectedUserId").HasValue ||
            !MetadataStringEquals(post.MetadataJson, "DiscordMatchIsUniqueExact", "true")) return null;
        var match = PromotionDiscordActionRules.FindUniqueExactMatch(new(ReadPromotionDiscordMatchCandidates(post.MetadataJson)));
        return match is not null && SameRankUsername(player.Username, match.PlayerAlias) &&
            SameRankUsername(player.Username, match.MatchedValue) &&
            MetadataUlongEquals(post.MetadataJson, "DiscordMatchUserId", match.UserId) ? match.UserId : null;
    }

    // One eligible suggestion at most. A fuzzy/previous/ambiguous name is a
    // discovery hint, never a choice that will become a dead confirmation.
    private async Task<(string Hint, MessageComponent? Controls)> PromotionRankOfferAsync(
        TrackerDbContext db, PromotionCandidate candidate, LifecycleEvent? post, int? initializingApproval = null)
    {
        if (PromotionRankConfigurationIssue(candidate) is { } issue)
            return (issue, null);
        if (post is null || ExtractUlong(post.MetadataJson, "ChannelId") is not ulong channelId ||
            ExtractUlong(post.MetadataJson, "DiscordMessageId") is not ulong messageId ||
            await ReadPromotionRankActionAsync(db, candidate.Id,
                PromotionRankVersion(candidate, ExtractString(post.MetadataJson, "PlayerName") ?? "", post),
                channelId, messageId, initializingApproval)
                is not { } current || current.Post.Id != post.Id || current.Post.MetadataJson != post.MetadataJson)
            return (StaleDiscordRank, null);

        var selected = ExtractUlong(post.MetadataJson, "DiscordRankActionSelectedUserId");
        var custom = selected.HasValue && MetadataStringEquals(post.MetadataJson, "DiscordRankActionSelectionIsCustom", "true");
        var target = custom ? selected : ExactPromotionTarget(current.Player, post);
        var guild = testHooks?.RankGuild ?? _client?.GetGuild(_options.GuildId);
        var hint = "No unique current-name match. Verify the account with Choose any Discord user, then confirm here.";
        var canConfirm = false;
        if (target.HasValue && guild is not null)
        {
            try
            {
                var member = await ReadRankMemberAsync(guild, target.Value);
                if (member is { IsBot: false } && (custom || await CurrentRankMatchAsync(current.Player, guild, member) is not null))
                {
                    var (decision, _) = EvaluatePromotionRole(member, current.Candidate, BuildDiscordRankRoleConfiguration(guild), guild);
                    canConfirm = decision.CanApply;
                    hint = canConfirm
                        ? $"{(custom ? "Chosen Discord member" : "Exact Discord match")}: {FormatPromotionDiscordUserLabel(member)} (ID {member.Id}). Confirm the rank role below."
                        : IncompatiblePromotionRole(decision.Details);
                }
                else if (custom) hint = MissingRankUser;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Unable to verify Discord member for promotion {CandidateId}.", candidate.Id);
                hint = "Could not verify the Discord member. Check the account with Choose any Discord user, then confirm here.";
            }
        }

        if (initializingApproval.HasValue)
            SetPromotionDiscordRankActionMetadata(post, available: true, completed: false, success: null, details: null);
        return (hint, BuildPromotionDiscordRankActionComponents(candidate.Id, candidate.NewRank,
            PromotionRankVersion(current.Candidate, current.Player.Username, post), canConfirm));
    }

    private static string BuildPromotionPostedMetadata(
        int candidateId,
        int playerId,
        string playerName,
        ulong messageId,
        ulong channelId,
        string renderFingerprint,
        DiscordMemberGuessResult discordGuess)
    {
        var exactDiscordMatch = PromotionDiscordActionRules.FindUniqueExactMatch(discordGuess);
        return JsonUtil.Serialize(new
        {
            CandidateId = candidateId,
            PostedPlayerId = playerId,
            PlayerName = playerName,
            DiscordMessageId = messageId,
            ChannelId = channelId,
            RenderFingerprint = renderFingerprint,
            DiscordMatchIsUniqueExact = exactDiscordMatch is not null,
            DiscordMatchUserId = exactDiscordMatch?.UserId,
            DiscordMatchStrength = exactDiscordMatch?.Strength.ToString(),
            DiscordMatchCandidates = discordGuess.Matches.Select(BuildPromotionDiscordMatchCandidateMetadata).ToArray(),
            DiscordRankActionAvailable = false,
            DiscordRankActionCompleted = false
        });
    }

    private static object BuildPromotionDiscordMatchCandidateMetadata(DiscordMemberGuessMatch match) =>
        new
        {
            match.UserId,
            match.DisplayLabel,
            match.Mention,
            match.Score,
            Strength = match.Strength.ToString(),
            match.MatchedField,
            match.MatchedValue,
            match.PlayerAlias,
            match.FromDiscordSearch
        };

    private static IReadOnlyList<DiscordMemberGuessMatch> ReadPromotionDiscordMatchCandidates(string metadataJson)
    {
        var matches = new List<DiscordMemberGuessMatch>();
        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            if (!document.RootElement.TryGetProperty("DiscordMatchCandidates", out var candidates) ||
                candidates.ValueKind != JsonValueKind.Array)
            {
                return matches;
            }

            foreach (var candidate in candidates.EnumerateArray())
            {
                if (candidate.ValueKind != JsonValueKind.Object ||
                    !TryReadUlong(candidate, "UserId", out var userId))
                {
                    continue;
                }

                var displayLabel = ReadStringProperty(candidate, "DisplayLabel") ?? $"Discord user {userId}";
                var mention = ReadStringProperty(candidate, "Mention") ?? $"<@{userId}>";
                var score = candidate.TryGetProperty("Score", out var scoreProperty) &&
                            scoreProperty.TryGetInt32(out var parsedScore)
                    ? parsedScore
                    : 0;
                var strength = Enum.TryParse<DiscordMemberMatchStrength>(
                    ReadStringProperty(candidate, "Strength"),
                    ignoreCase: true,
                    out var parsedStrength)
                    ? parsedStrength
                    : DiscordMemberMatchStrength.Possible;
                var matchedField = ReadStringProperty(candidate, "MatchedField") ?? "match";
                var matchedValue = ReadStringProperty(candidate, "MatchedValue") ?? displayLabel;
                var playerAlias = ReadStringProperty(candidate, "PlayerAlias") ?? "";
                var fromDiscordSearch = candidate.TryGetProperty("FromDiscordSearch", out var searchProperty) &&
                                        searchProperty.ValueKind == JsonValueKind.True;

                matches.Add(new DiscordMemberGuessMatch(
                    userId,
                    displayLabel,
                    mention,
                    score,
                    strength,
                    matchedField,
                    matchedValue,
                    playerAlias,
                    fromDiscordSearch));
            }
        }
        catch
        {
            // Best-effort parsing for lifecycle metadata from older or malformed cards.
        }

        return matches;
    }

    private static void SetPromotionDiscordRankActionSelectionMetadata(
        LifecycleEvent postedEvent,
        ulong selectedUserId,
        string selectedLabel)
    {
        var metadata = ParseLifecycleMetadataObject(postedEvent.MetadataJson);
        metadata["DiscordRankActionSelectedUserId"] = selectedUserId;
        metadata["DiscordRankActionSelectedLabel"] = selectedLabel;
        metadata["DiscordRankActionSelectionIsCustom"] = true;
        // Even A -> A and A -> B -> A are fresh choices. Reconstruction
        // preserves this revision; only an accepted private selection mints it.
        metadata["DiscordRankActionSelectionRevision"] = Guid.NewGuid().ToString("N");
        postedEvent.MetadataJson = metadata.ToJsonString();
    }

    private static void SetPromotionDiscordRankActionMetadata(
        LifecycleEvent postedEvent,
        bool available,
        bool completed,
        bool? success,
        string? details)
    {
        var metadata = ParseLifecycleMetadataObject(postedEvent.MetadataJson);
        metadata["DiscordRankActionAvailable"] = available;
        metadata["DiscordRankActionCompleted"] = completed;
        if (success.HasValue)
        {
            metadata["DiscordRankActionSuccess"] = success.Value;
        }
        else
        {
            metadata.Remove("DiscordRankActionSuccess");
        }

        if (details is null)
        {
            metadata.Remove("DiscordRankActionDetails");
        }
        else
        {
            metadata["DiscordRankActionDetails"] = details;
        }

        postedEvent.MetadataJson = metadata.ToJsonString();
    }

    private static JsonObject ParseLifecycleMetadataObject(string metadataJson)
    {
        try
        {
            return JsonNode.Parse(metadataJson) as JsonObject ?? new JsonObject();
        }
        catch
        {
            return new JsonObject();
        }
    }

    private async Task UpdateComponentMessageAsync(
        SocketMessageComponent component, Embed embed, MessageComponent? controls = null)
    {
        if (testHooks?.UpdateComponentMessageAsync is not null)
        {
            await testHooks.UpdateComponentMessageAsync(component, embed);
            return;
        }

        if (component.Message is IUserMessage userMessage)
        {
            await userMessage.ModifyAsync(props =>
            {
                props.Components = controls ?? new ComponentBuilder().Build();
                props.Embed = embed;
            });
        }
    }

    private static Embed HandledPromotionEmbed(IEmbed? source, string handledText, string action)
    {
        var builder = BuildHandledEmbed(source, handledText, action).ToEmbedBuilder();
        // Don't leave a discovery-only name beside a verified selection.
        builder.Fields.RemoveAll(field => field.Name is "Discord Match" or "Possible Discord Matches");
        return builder.Build();
    }

    private async Task TryUpdatePromotionCardHandledAsync(
        SocketMessageComponent component,
        string handledText,
        string action,
        MessageComponent? components = null)
    {
        var embed = HandledPromotionEmbed(component.Message.Embeds.FirstOrDefault(), handledText, action);
        if (components is null && testHooks?.UpdateComponentMessageAsync is { } update)
        {
            await update(component, embed);
            return;
        }
        var resolvedComponents = components ?? new ComponentBuilder().Build();
        if (testHooks?.RenderPromotionControls is { } render)
        {
            render(resolvedComponents);
            return;
        }
        try
        {
            if (!component.HasResponded)
            {
                await component.UpdateAsync(props =>
                {
                    props.Components = resolvedComponents;
                    props.Embed = embed;
                });
                return;
            }

            if (component.Message is IUserMessage userMessage)
            {
                await userMessage.ModifyAsync(props =>
                {
                    props.Components = resolvedComponents;
                    props.Embed = embed;
                });
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to apply immediate promotion card handled update for message {MessageId}.", component.Message.Id);
        }
    }

    private async Task<bool> TryUpdatePromotionCardHandledAsync(
        IMessageChannel channel,
        ulong messageId,
        string handledText,
        string action,
        MessageComponent? components = null)
    {
        var resolvedComponents = components ?? new ComponentBuilder().Build();
        if (testHooks?.RenderPromotionControls is { } render)
        {
            render(resolvedComponents);
            return true;
        }
        try
        {
            var message = await channel.GetMessageAsync(messageId);
            if (message is not IUserMessage userMessage || message.Id != messageId) return false;

            await userMessage.ModifyAsync(props =>
            {
                props.Components = resolvedComponents;
                props.Embed = HandledPromotionEmbed(userMessage.Embeds.FirstOrDefault(), handledText, action);
            });
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to update promotion card message {MessageId} after Discord member selection.", messageId);
            return false;
        }
    }

    private async Task<ReviewCase?> PrepareMissingActionAsync(
        TrackerDbContext db, SocketMessageComponent component, string[] parts, int playerId,
        IWiseOldManClient womClient, MissingProviderOutcomes providers, bool womOrigin)
    {
        var cases = await ReviewCases.ReadAsync(db, CancellationToken.None);
        var review = cases.Get(playerId);
        if (review is null || parts.Length != 4 || !review.Matches(parts[3]) || !review.IsMissing ||
            (womOrigin ? review.WomRequiredId : review.TempleRequiredId) is null)
        {
            await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
            return null;
        }
        if (cases.IsControlled(review.Player))
        {
            await RespondToComponentAsync(component,
                "This identity is controlled by an open rename review. No missing-player action was applied.",
                ephemeral: true);
            return null;
        }
        if (await WhyMissingActionIsWrongAsync(db, playerId, adding: parts[1] != "remove", CancellationToken.None) is { } wrong)
        {
            await RespondToComponentAsync(component, wrong, ephemeral: true);
            return null;
        }
        if (parts[1] != "remove") return review;
        if (!MissingReviewLifecycle.HasSingleOwner(cases, review))
        {
            await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
            return null;
        }

        // Verify the originating roster before locking or touching the other
        // provider. A stale card or passive cache is never evidence of absence.
        bool? present;
        if (womOrigin)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            present = await ReadFreshWomMembershipAsync(womClient, review.Player.Username, timeout.Token);
            providers.Wom = providers.Wom.WithMembership(present);
        }
        else
        {
            var groupId = TempleRoster.GetGroupId(configuration);
            await templeRosterCache.InvalidateAsync(groupId, CancellationToken.None);
            present = await IsPlayerInTempleGroupAsync(review.Player.Username, groupId, forceRefresh: true);
            providers.Temple = providers.Temple.WithMembership(present);
        }
        if (present is false) return review;
        await RespondToComponentAsync(component,
            $"{MissingReviewLifecycle.RemovalBlocked} {providers.Describe()}", ephemeral: true);
        return null;
    }

    private async Task<Player?> ReadLockedMissingPlayerAsync(
        TrackerDbContext db, ReviewCase review, SocketMessageComponent component, MissingProviderOutcomes providers,
        bool removing, DateTimeOffset? templeSighting = null)
    {
        var player = await db.Players.SingleOrDefaultAsync(p => p.Id == review.Player.Id);
        if (player is not null && player.Status == review.Player.Status && player.Username == review.Player.Username &&
            (removing ? await MissingReviewLifecycle.IsObservationCurrentAsync(db, review, CancellationToken.None, templeSighting)
                      : await review.IsCurrentAsync(db, CancellationToken.None))) return player;

        await RespondToComponentAsync(component,
            removing ? $"{ReviewCases.ChangedDuringRequest} {providers.Describe()}" : ReviewCases.Stale, ephemeral: true);
        return null;
    }

    private async Task HandleMissingTempleButtonAsync(SocketMessageComponent component, string[] parts)
    {
        var action = parts[1];
        if (!int.TryParse(parts[2], out var playerId)) return;
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var wiseOldManClient = scope.ServiceProvider.GetRequiredService<IWiseOldManClient>();
        var providers = new MissingProviderOutcomes();
        DateTimeOffset? sighting = action == "remove"
            ? await MissingReviewLifecycle.LastSightingAsync(db, playerId, CancellationToken.None) : null;
        var review = await PrepareMissingActionAsync(db, component, parts, playerId, wiseOldManClient, providers, womOrigin: false);
        if (review is null) return;
        var gate = await ReviewCases.LockMissingAsync(db, playerId, CancellationToken.None, wait: action != "remove");
        if (!gate.Acquired)
        {
            await RespondToComponentAsync(component, MissingReviewLifecycle.Busy, ephemeral: true);
            return;
        }
        await using var tx = gate.Transaction;
        var player = await ReadLockedMissingPlayerAsync(db, review, component, providers, action == "remove", sighting);
        if (player is null) return;
        var renameDetection = await TryPrepareRenameReviewBeforeSensitiveActionAsync(
            db,
            expectedPreviousPlayerId: player.Id,
            expectedNewUsername: null,
            expectedEitherUsername: null,
            ct: CancellationToken.None);
        if (renameDetection is not null)
        {
            await BlockSensitiveActionForRenameAsync(db, component, renameDetection, player.Id, CancellationToken.None);
            if (tx is not null) await tx.CommitAsync();
            return;
        }
        if (action == "add")
        {
            var templeGroupId = TempleRoster.GetGroupId(configuration);
            if (templeGroupId <= 0)
            {
                await RespondToComponentAsync(component, "Temple group ID is invalid. No changes were made.", ephemeral: true);
                return;
            }
            providers.Temple = await AddPlayerToTempleAsync(player.Username);
            await templeRosterCache.InvalidateAsync(templeGroupId, CancellationToken.None);
            if (!await IsMissingReviewCurrentAsync(db, review, component, providers)) return;
            // Keep the existing Discord order: WOM is attempted even if Temple did not accept the request.
            providers.Wom = await AddPlayerToWomAsync(player.Username);
            if (providers.Temple.Request != MissingWrite.Accepted ||
                !await MissingWomConditionMetAsync(wiseOldManClient, player.Username, providers, add: true))
            {
                await ReportUnresolvedMissingAsync(component, providers);
                return;
            }

            var templeMembership = await IsPlayerInTempleGroupAsync(
                player.Username,
                templeGroupId,
                CancellationToken.None,
                forceRefresh: true);
            providers.Temple = providers.Temple.WithMembership(templeMembership);
            if (templeMembership is not true)
            {
                await ReportUnresolvedMissingAsync(component, providers);
                return;
            }

            if (!await IsMissingReviewCurrentAsync(db, review, component, providers)) return;
            player.Status = PlayerStatus.ACTIVE;
            await CloseReviewedEventsAsync(db, review, CancellationToken.None);
        }
        else if (action == "remove")
        {
            var womOnlyIds = await db.LifecycleEvents.AsNoTracking()
                .Where(x => x.EventType == "WOM_ONLY_ACTION_REQUIRED" && x.Status == "OPEN")
                .Select(x => x.Id).ToArrayAsync();
            providers.Wom = await RemovePlayerFromWomAsync(player.Username);
            if (!await MissingWomConditionMetAsync(wiseOldManClient, player.Username, providers, add: false))
            {
                await ReportUnresolvedMissingAsync(component, providers);
                return;
            }
            if (!await IsMissingReviewCurrentAsync(db, review, component, providers, removing: true, templeSighting: sighting)) return;
            player.Status = PlayerStatus.REMOVED_CONFIRMED;
            await CloseReviewedEventsAsync(db, review, CancellationToken.None);
            await CloseOpenWomOnlyRequiredEventsAsync(db, NormalizeUsername(player.Username), womOnlyIds);
            var pendingPromotions = await db.PromotionCandidates
                .Where(x => x.PlayerId == player.Id && x.Status == PromotionStatus.PENDING)
                .ToListAsync();
            foreach (var pendingPromotion in pendingPromotions)
            {
                pendingPromotion.Status = PromotionStatus.DISMISSED;
            }
        }
        else
        {
            await RespondToComponentAsync(component, "Unknown action.", ephemeral: true);
            return;
        }

        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = playerId,
            EventType = "TEMPLE_MISSING_ACTION_APPLIED",
            MetadataJson = JsonUtil.Serialize(new
            {
                Player = player.Username,
                RequiredEventId = review.TempleRequiredId,
                ReviewVersion = review.Version,
                Action = action,
                Providers = providers,
                HandledBy = component.User.Username,
                HandledByDiscordUserId = component.User.Id,
                Source = "discord",
                ChannelId = component.Channel.Id,
                DiscordMessageId = component.Message.Id
            }),
            Status = "DONE",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        if (tx is not null) await tx.CommitAsync();

        await UpdateComponentMessageAsync(component,
            MissingReviewOutcomeEmbed.FromDiscord(player.Username, action, component.User.Username, providers));

        ScheduleChannelMessageDelete(
            db,
            playerId,
            component.Channel.Id,
            component.Message.Id,
            "TEMPLE_MISSING_DISCORD_DELETE_SCHEDULED",
            new { Reason = "temple-missing-action-handled", Action = action });
        await db.SaveChangesAsync();
    }

    private async Task HandleMissingWomButtonAsync(SocketMessageComponent component, string[] parts)
    {
        var action = parts[1];
        if (!int.TryParse(parts[2], out var playerId)) return;
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var wiseOldManClient = scope.ServiceProvider.GetRequiredService<IWiseOldManClient>();
        var providers = new MissingProviderOutcomes();
        var review = await PrepareMissingActionAsync(db, component, parts, playerId, wiseOldManClient, providers, womOrigin: true);
        if (review is null) return;
        var gate = await ReviewCases.LockMissingAsync(db, playerId, CancellationToken.None, wait: action != "remove");
        if (!gate.Acquired)
        {
            await RespondToComponentAsync(component, MissingReviewLifecycle.Busy, ephemeral: true);
            return;
        }
        await using var tx = gate.Transaction;
        var player = await ReadLockedMissingPlayerAsync(db, review, component, providers, action == "remove");
        if (player is null) return;

        var renameDetection = await TryPrepareRenameReviewBeforeSensitiveActionAsync(
            db,
            expectedPreviousPlayerId: player.Id,
            expectedNewUsername: null,
            expectedEitherUsername: null,
            ct: CancellationToken.None);
        if (renameDetection is not null)
        {
            await BlockSensitiveActionForRenameAsync(db, component, renameDetection, player.Id, CancellationToken.None);
            if (tx is not null) await tx.CommitAsync();
            return;
        }

        if (action == "reinstate")
        {
            providers.Wom = await AddPlayerToWomAsync(player.Username);
            if (!await MissingWomConditionMetAsync(wiseOldManClient, player.Username, providers, add: true))
            {
                await ReportUnresolvedMissingAsync(component, providers);
                return;
            }
            if (!await IsMissingReviewCurrentAsync(db, review, component, providers)) return;
            player.Status = PlayerStatus.ACTIVE;
            await CloseReviewedEventsAsync(db, review, CancellationToken.None);
        }
        else if (action == "remove")
        {
            var womOnlyIds = await db.LifecycleEvents.AsNoTracking()
                .Where(x => x.EventType == "WOM_ONLY_ACTION_REQUIRED" && x.Status == "OPEN")
                .Select(x => x.Id).ToArrayAsync();
            var templeGroupId = TempleRoster.GetGroupId(configuration);
            providers.Temple = await RemovePlayerFromTempleAsync(player.Username);
            await templeRosterCache.InvalidateAsync(templeGroupId, CancellationToken.None);
            var stillInTemple = await IsPlayerInTempleGroupAsync(
                player.Username,
                templeGroupId,
                CancellationToken.None,
                forceRefresh: true);
            providers.Temple = providers.Temple.WithMembership(stillInTemple);
            if (stillInTemple is not false)
            {
                await ReportUnresolvedMissingAsync(component, providers);
                return;
            }

            if (!await IsMissingReviewCurrentAsync(db, review, component, providers, removing: true)) return;
            player.Status = PlayerStatus.REMOVED_CONFIRMED;
            await CloseReviewedEventsAsync(db, review, CancellationToken.None);
            await CloseOpenWomOnlyRequiredEventsAsync(db, NormalizeUsername(player.Username), womOnlyIds);
            var pendingPromotions = await db.PromotionCandidates
                .Where(x => x.PlayerId == player.Id && x.Status == PromotionStatus.PENDING)
                .ToListAsync();
            foreach (var pendingPromotion in pendingPromotions)
            {
                pendingPromotion.Status = PromotionStatus.DISMISSED;
            }
        }
        else
        {
            await RespondToComponentAsync(component, "Unknown action.", ephemeral: true);
            return;
        }

        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = playerId,
            EventType = "WOM_MISSING_ACTION_APPLIED",
            MetadataJson = JsonUtil.Serialize(new
            {
                Player = player.Username,
                RequiredEventId = review.WomRequiredId,
                ReviewVersion = review.Version,
                Action = action,
                Providers = providers,
                HandledBy = component.User.Username,
                HandledByDiscordUserId = component.User.Id,
                Source = "discord",
                ChannelId = component.Channel.Id,
                DiscordMessageId = component.Message.Id
            }),
            Status = "DONE",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        if (tx is not null) await tx.CommitAsync();

        await UpdateComponentMessageAsync(component,
            MissingReviewOutcomeEmbed.FromDiscord(player.Username, action, component.User.Username, providers));

        ScheduleChannelMessageDelete(
            db,
            playerId,
            component.Channel.Id,
            component.Message.Id,
            "WOM_MISSING_DISCORD_DELETE_SCHEDULED",
            new { Reason = "wom-missing-action-handled", Action = action });
        await db.SaveChangesAsync();
    }

    private async Task HandleMissingRenameButtonAsync(SocketMessageComponent component, string[] parts)
    {
        var action = parts[1];
        if (parts.Length != 4 || !int.TryParse(parts[2], out var previousPlayerId))
        {
            await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
            return;
        }

        if (action == "manual")
        {
            var modal = new ModalBuilder()
                .WithTitle("Select Current Name")
                .WithCustomId($"missingrename:manual:{previousPlayerId}:{parts[3]}")
                .AddTextInput(
                    "Current player username",
                    "current",
                    TextInputStyle.Short,
                    placeholder: "e.g. Zhulu",
                    maxLength: 64,
                    required: true);
            await component.RespondWithModalAsync(modal.Build());
            return;
        }

        if (action != "choose")
        {
            await RespondToComponentAsync(component, "Unknown rename review action.", ephemeral: true);
            return;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var cases = await ReviewCases.ReadAsync(db, CancellationToken.None);
        var previousReview = cases.Get(previousPlayerId);
        if (previousReview is null || !previousReview.IsMissing || !previousReview.Matches(parts[3]))
        {
            await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
            return;
        }

        var previousPlayer = previousReview.Player;
        if (cases.IsControlled(previousPlayer))
        {
            await RespondToComponentAsync(component, "This identity is already controlled by an open rename review.", ephemeral: true);
            return;
        }

        var options = await GetMissingRenameTargetOptionsAsync(db, previousPlayerId, CancellationToken.None);
        var picker = BuildMissingRenameTargetPicker(previousPlayerId, options, cases, previousReview.Version);
        var prompt = options.Count == 0
            ? $"No recently discovered current names are available for `{previousPlayer.Username}`. Enter the current name manually."
            : $"Select the current name that replaced `{previousPlayer.Username}`. The merge will still require confirmation on a rename review card.";
        if (component.HasResponded)
        {
            await component.FollowupAsync(text: prompt, components: picker, ephemeral: true);
        }
        else
        {
            await component.RespondAsync(text: prompt, components: picker, ephemeral: true);
        }
    }

    private static MessageComponent BuildMissingRenameTargetPicker(
        int previousPlayerId,
        IReadOnlyList<RenameCandidateOption> options,
        ReviewCases cases,
        string version)
    {
        var builder = new ComponentBuilder();
        if (options.Count > 0)
        {
            var menu = new SelectMenuBuilder()
                .WithCustomId($"missingrename:select:{previousPlayerId}:{version}")
                .WithPlaceholder("Select the current/new player")
                .WithMinValues(1)
                .WithMaxValues(1);
            foreach (var option in options.Take(24))
            {
                var choice = cases.Get(option.Id);
                if (choice?.Player.Username != option.Username || choice.Player.Status != option.Status) continue;
                menu.AddOption(
                    ShortenHistoryText($"{option.Username} ({option.CurrentRank})", 100),
                    $"{option.Id}:{choice.Version}",
                    "Recently discovered current player");
            }

            builder.WithSelectMenu(menu);
        }

        return builder
            .WithButton("Enter current name", $"missingrename:manual:{previousPlayerId}:{version}", ButtonStyle.Secondary)
            .Build();
    }

    private async Task HandleMissingRenameSelectAsync(SocketMessageComponent component, string customId)
    {
        var parts = customId.Split(':');
        if (parts.Length != 4 || !int.TryParse(parts[2], out var previousPlayerId))
        {
            await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
            return;
        }

        var selected = component.Data.Values.FirstOrDefault();
        if (!TryReadReviewSelection(selected, out var newPlayerId, out var currentVersion))
        {
            await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
            return;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var result = await CreateManualMissingRenameReviewAsync(
            db,
            previousPlayerId,
            newPlayerId,
            parts[3],
            currentVersion,
            component.User.Username,
            component.User.Id,
            CancellationToken.None);
        await RespondToComponentAsync(component, result.Message, ephemeral: true);
    }

    private async Task HandleMissingRenameManualModalAsync(SocketModal modal, string customId)
    {
        var parts = customId.Split(':');
        if (parts.Length != 4 || !int.TryParse(parts[2], out var previousPlayerId))
        {
            await RespondModalAsync(modal, ReviewCases.Stale, true);
            return;
        }

        var username = modal.Data.Components
            .FirstOrDefault(x => string.Equals(x.CustomId, "current", StringComparison.OrdinalIgnoreCase))
            ?.Value?
            .Trim();
        if (string.IsNullOrWhiteSpace(username))
        {
            await RespondModalAsync(modal, "Enter the current player username.", true);
            return;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var cases = await ReviewCases.ReadAsync(db, CancellationToken.None);
        var match = cases.Find(username);
        var newPlayer = match is null ? null : cases.Get(match.Id);
        if (newPlayer is null)
        {
            await RespondModalAsync(modal, $"No tracked current player named `{username}` was found.", true);
            return;
        }

        var result = await CreateManualMissingRenameReviewAsync(
            db,
            previousPlayerId,
            newPlayer.Player.Id,
            parts[3],
            newPlayer.Version,
            modal.User.Username,
            modal.User.Id,
            CancellationToken.None);
        await RespondModalAsync(modal, result.Message, true);
    }

    private async Task<MergeActionResult> CreateManualMissingRenameReviewAsync(
        TrackerDbContext db,
        int previousPlayerId,
        int newPlayerId,
        string previousVersion,
        string currentVersion,
        string handledBy,
        ulong handledByDiscordUserId,
        CancellationToken ct)
    {
        if (previousPlayerId == newPlayerId)
        {
            return new(false, "The previous and current player must be different records.");
        }

        await using var tx = await ReviewCases.LockAsync(db, ct, previousPlayerId, newPlayerId);
        var cases = await ReviewCases.ReadAsync(db, ct);
        var previousReview = cases.Get(previousPlayerId);
        var currentReview = cases.Get(newPlayerId);
        if (previousReview is null || !previousReview.Matches(previousVersion) || !previousReview.IsMissing ||
            currentReview is null || !currentReview.Matches(currentVersion) ||
            cases.IsControlled(previousReview.Player) || cases.IsControlled(currentReview.Player))
            return MergeActionResult.Changed;

        var previousPlayer = await db.Players.FirstOrDefaultAsync(x => x.Id == previousPlayerId, ct);
        var newPlayer = await db.Players.FirstOrDefaultAsync(x => x.Id == newPlayerId, ct);
        if (previousPlayer is null || newPlayer is null)
        {
            return new(false, "The selected player record could not be found.");
        }

        if (previousPlayer.Status != PlayerStatus.MISSING_PENDING_REVIEW)
        {
            return new(false, $"`{previousPlayer.Username}` is no longer an active missing-player review.");
        }

        if (newPlayer.Status is PlayerStatus.MISSING_PENDING_REVIEW or PlayerStatus.REMOVED_CONFIRMED)
        {
            return new(false, $"`{newPlayer.Username}` is not an active current-name target.");
        }

        if (currentReview.MergeRequiredId.HasValue || newPlayer.Status == PlayerStatus.MERGE_SUGGESTED)
        {
            return new(false, $"`{newPlayer.Username}` already has an open rename review.");
        }

        var now = DateTimeOffset.UtcNow;
        var metadata = JsonUtil.Serialize(new
        {
            NewPlayer = newPlayer.Username,
            SuggestedPrevious = previousPlayer.Username,
            SuggestedPreviousPlayerId = previousPlayer.Id,
            PreviousPlayerId = previousPlayer.Id,
            NewPlayerId = newPlayer.Id,
            Source = "discord-missing-card-rename-selector",
            HandledBy = handledBy,
            HandledByDiscordUserId = handledByDiscordUserId,
            DetectedAt = now
        });

        newPlayer.Status = PlayerStatus.MERGE_SUGGESTED;
        await CloseOpenLifecycleEventsAsync(db, newPlayer.Id, "NEW_PLAYER");
        await UpsertOpenMergeEventAsync(db, newPlayer.Id, "MERGE_SUGGESTED", metadata, now);
        await UpsertOpenMergeEventAsync(db, newPlayer.Id, "MERGE_ACTION_REQUIRED", metadata, now);
        await CloseOpenTempleNameChangeForMergeAsync(db, previousPlayer.Username, newPlayer.Username, newPlayer.Id, ct);
        await SuppressTempleMissingForMergeAsync(db, previousPlayer.Username, newPlayer.Id, ct);

        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = newPlayer.Id,
            EventType = "DISCORD_MARK_RENAME_SUSPECT",
            MetadataJson = metadata,
            Status = "DONE",
            CreatedAt = now
        });

        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return new(
            true,
            $"Rename review created: `{previousPlayer.Username}` → `{newPlayer.Username}`. A confirmation card will be posted; no merge has been applied yet.");
    }

    private static async Task<List<RenameCandidateOption>> GetMissingRenameTargetOptionsAsync(
        TrackerDbContext db,
        int previousPlayerId,
        CancellationToken ct)
    {
        var recentCutoff = DateTimeOffset.UtcNow.AddDays(-14);
        var recentNewPlayerIds = await db.LifecycleEvents
            .AsNoTracking()
            .Where(x => x.EventType == "NEW_PLAYER" && x.CreatedAt >= recentCutoff)
            .Select(x => x.PlayerId)
            .Distinct()
            .ToListAsync(ct);

        if (recentNewPlayerIds.Count == 0) return [];

        return await db.Players
            .AsNoTracking()
            .Where(x =>
                x.Id != previousPlayerId &&
                recentNewPlayerIds.Contains(x.Id) &&
                (x.Status == PlayerStatus.ACTIVE || x.Status == PlayerStatus.NEW_PENDING_REVIEW))
            .Select(x => new RenameCandidateOption(x.Id, x.Username, x.CurrentRank, x.Status, x.LastSeen))
            .OrderByDescending(x => x.LastSeen)
            .ThenBy(x => x.Username)
            .Take(24)
            .ToListAsync(ct);
    }

    private async Task HandleSelectMenuAsync(SocketMessageComponent component)
    {
        try
        {
            var customId = component.Data.CustomId ?? "";
            if (customId.StartsWith("missingrename:select:", StringComparison.OrdinalIgnoreCase))
            {
                if (!HasDiscordAdminRole(component.User))
                {
                    await DenyComponentAsync(component);
                    return;
                }

                if (!component.HasResponded) await component.DeferAsync(ephemeral: true);
                await HandleMissingRenameSelectAsync(component, customId);
                return;
            }

            if (customId.StartsWith("promo:rename-select:", StringComparison.OrdinalIgnoreCase))
            {
                if (!HasDiscordAdminRole(component.User))
                {
                    await DenyComponentAsync(component);
                    return;
                }

                var renameSelection = component.Data.Values.FirstOrDefault();
                if (string.Equals(renameSelection, RenameSearchOptionValue, StringComparison.Ordinal))
                {
                    await HandlePromotionRenameSearchSelectAsync(component, customId);
                    return;
                }

                if (!component.HasResponded) await component.DeferAsync(ephemeral: true);
                await HandlePromotionRenameSelectAsync(component, customId);
                return;
            }

            if (!component.HasResponded) await component.DeferAsync(ephemeral: true);
            if (customId.StartsWith("promo:", StringComparison.OrdinalIgnoreCase))
            {
                if (!HasDiscordAdminRole(component.User))
                {
                    await RespondToComponentAsync(component, "You need the admin role for this action.", ephemeral: true);
                    return;
                }

                await HandlePromotionDiscordSelectionAsync(component, customId);
                return;
            }

            if (customId.StartsWith("drankreview:", StringComparison.OrdinalIgnoreCase))
            {
                if (!HasDiscordAdminRole(component.User))
                {
                    await RespondToComponentAsync(component, "You need the admin role for this action.", ephemeral: true);
                    return;
                }

                await HandleDiscordRankReviewManualSelectAsync(component, customId);
                return;
            }

            if (!customId.StartsWith("mergepick:", StringComparison.OrdinalIgnoreCase)) return;
            if (!HasDiscordAdminRole(component.User))
            {
                await RespondToComponentAsync(component, "You need the admin role for this action.", ephemeral: true);
                return;
            }

            var parts = customId.Split(':');
            if (parts.Length != 3 || !int.TryParse(parts[1], out var playerId))
            {
                await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
                return;
            }

            var selected = component.Data.Values.FirstOrDefault();
            if (!TryReadReviewSelection(selected, out var previousId, out var previousVersion))
            {
                await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
                return;
            }
            await using var selectionScope = scopeFactory.CreateAsyncScope();
            var snapshot = await ReviewCases.ReadAsync(selectionScope.ServiceProvider.GetRequiredService<TrackerDbContext>(), CancellationToken.None);
            var choice = snapshot.Get(previousId);
            if (choice is null || !choice.IsSelectablePrevious || !choice.Matches(previousVersion))
            {
                await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
                return;
            }
            await ApplyMergeActionAsync(component, playerId, "reassign", choice.Player.Username, parts[2], previousVersion);
            try
            {
                await component.Message.DeleteAsync();
            }
            catch
            {
                // best effort cleanup of one-off candidate picker prompt
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed handling merge select menu.");
        }
    }

    private async Task HandleModalSubmittedAsync(SocketModal modal)
    {
        try
        {
            if (!modal.HasResponded) await modal.DeferAsync(ephemeral: true);
            if (modal.Data.CustomId.StartsWith("missingrename:manual:", StringComparison.OrdinalIgnoreCase))
            {
                if (!HasDiscordAdminRole(modal.User))
                {
                    await RespondModalAsync(modal, "You need the admin role for this action.", true);
                    return;
                }

                await HandleMissingRenameManualModalAsync(modal, modal.Data.CustomId);
                return;
            }

            if (modal.Data.CustomId.StartsWith("promo:rename-search:", StringComparison.OrdinalIgnoreCase))
            {
                if (!HasDiscordAdminRole(modal.User))
                {
                    await RespondModalAsync(modal, "You need the admin role for this action.", true);
                    return;
                }

                await HandlePromotionRenameSearchModalAsync(modal, modal.Data.CustomId);
                return;
            }

            if (!modal.Data.CustomId.StartsWith("mergemanual:", StringComparison.OrdinalIgnoreCase)) return;
            if (!HasDiscordAdminRole(modal.User))
            {
                await RespondModalAsync(modal, "You need the admin role for this action.", true);
                return;
            }
            var parts = modal.Data.CustomId.Split(':');
            if (parts.Length != 3 || !int.TryParse(parts[1], out var playerId))
            {
                await RespondModalAsync(modal, ReviewCases.Stale, true);
                return;
            }
            var previous = modal.Data.Components.FirstOrDefault(x => x.CustomId == "previous")?.Value?.Trim();
            await ApplyMergeActionAsync(modal, playerId, "manual", previous ?? "", parts[2]);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed handling merge modal.");
        }
    }

    private async Task HandlePromotionRenameSearchSelectAsync(SocketMessageComponent component, string customId)
    {
        var parts = customId.Split(':');
        if (parts.Length != 4 || !int.TryParse(parts[2], out var candidateId))
        {
            await component.RespondAsync(ReviewCases.Stale, ephemeral: true);
            return;
        }

        var modal = new ModalBuilder()
            .WithTitle("Search Previous Players")
            .WithCustomId($"promo:rename-search:{candidateId}:{component.Message.Id}:{parts[3]}")
            .AddTextInput(
                "Player name contains",
                "query",
                TextInputStyle.Short,
                placeholder: "e.g. G I R L Y",
                maxLength: 64,
                required: false);
        await component.RespondWithModalAsync(modal.Build());
    }

    private async Task HandlePromotionRenameSearchModalAsync(SocketModal modal, string customId)
    {
        var parts = customId.Split(':');
        if (parts.Length != 5 ||
            !int.TryParse(parts[2], out var candidateId) ||
            !ulong.TryParse(parts[3], out var messageId))
        {
            await RespondModalAsync(modal, ReviewCases.Stale, true);
            return;
        }

        var searchTerm = modal.Data.Components
            .FirstOrDefault(x => string.Equals(x.CustomId, "query", StringComparison.OrdinalIgnoreCase))
            ?.Value?
            .Trim();

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var candidate = await db.PromotionCandidates
            .Where(x => x.Id == candidateId)
            .Select(x => new { x.Id, x.PlayerId, x.Status, PlayerStatus = x.Player.Status })
            .FirstOrDefaultAsync();
        if (candidate is null)
        {
            await RespondModalAsync(modal, "Promotion candidate not found.", true);
            return;
        }

        if (candidate.Status != PromotionStatus.PENDING)
        {
            await RespondModalAsync(modal, $"This promotion was already handled ({candidate.Status}).", true);
            return;
        }

        var cases = await ReviewCases.ReadAsync(db, CancellationToken.None);
        var owner = cases.Get(candidate.PlayerId);
        if (owner is null || !owner.Matches(parts[4]) || cases.IsControlled(owner.Player))
        {
            await RespondModalAsync(modal, ReviewCases.Stale, true);
            return;
        }

        var options = await GetRenameCandidateOptionsAsync(
            db,
            candidate.PlayerId,
            searchTerm,
            maxOptions: 24,
            CancellationToken.None);
        if (options.Count == 0)
        {
            await RespondModalAsync(modal, "No previous players matched that search.", true);
            return;
        }

        var postedEvents = await ReadPromotionPostsAsync(
            db.LifecycleEvents, candidate.PlayerId, owner.Player.Username, CancellationToken.None);
        var postedEvent = postedEvents.FirstOrDefault(x => MetadataIntEquals(x.MetadataJson, "CandidateId", candidateId));
        if (postedEvent is null || !MetadataUlongEquals(postedEvent.MetadataJson, "DiscordMessageId", messageId))
        {
            await RespondModalAsync(modal, ReviewCases.Stale, true);
            return;
        }
        var channelId = ExtractUlong(postedEvent.MetadataJson, "ChannelId");
        if (!channelId.HasValue)
        {
            await RespondModalAsync(modal, "The promotion card could not be located.", true);
            return;
        }

        var channel = await ResolveMessageChannelAsync(channelId.Value);
        var message = channel is null ? null : await channel.GetMessageAsync(messageId);
        if (message is not IUserMessage userMessage)
        {
            await RespondModalAsync(modal, "The promotion card is no longer available.", true);
            return;
        }

        await userMessage.ModifyAsync(props =>
        {
            props.Components = candidate.PlayerStatus == PlayerStatus.MERGE_SUGGESTED
                ? BuildInlineMergeReviewComponents(candidate.PlayerId, candidate.Id, options, cases, owner.Version)
                : BuildPromotionCandidateComponents(candidateId, options, cases, owner.Version);
        });
        await RespondModalAsync(modal, $"Showing {options.Count} matching previous player(s) on the promotion card.", true);
    }

    private async Task HandlePromotionRenameSelectAsync(SocketMessageComponent component, string customId)
    {
        var parts = customId.Split(':');
        if (parts.Length != 4 || !int.TryParse(parts[2], out var candidateId))
        {
            await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
            return;
        }

        var selectedValue = component.Data.Values.FirstOrDefault();
        if (!TryReadReviewSelection(selectedValue, out var previousPlayerId, out var previousVersion))
        {
            await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
            return;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var ownerId = await db.PromotionCandidates.AsNoTracking().Where(x => x.Id == candidateId)
            .Select(x => (int?)x.PlayerId).SingleOrDefaultAsync();
        if (!ownerId.HasValue)
        {
            await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
            return;
        }
        await using var tx = await ReviewCases.LockAsync(db, CancellationToken.None, ownerId.Value, previousPlayerId);
        var cases = await ReviewCases.ReadAsync(db, CancellationToken.None);
        var owner = cases.Get(ownerId.Value);
        var selected = cases.Get(previousPlayerId);
        if (owner is null || !owner.Matches(parts[3]) || cases.IsControlled(owner.Player) ||
            owner.Player.Status == PlayerStatus.REMOVED_CONFIRMED ||
            selected is null || !selected.Matches(previousVersion) || cases.IsControlled(selected.Player, ownerId.Value))
        {
            await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
            return;
        }
        var candidate = await db.PromotionCandidates.FirstOrDefaultAsync(x => x.Id == candidateId);
        if (candidate is null || candidate.PlayerId != ownerId.Value)
        {
            await RespondToComponentAsync(component, "Promotion candidate not found.", ephemeral: true);
            return;
        }

        if (candidate.Status != PromotionStatus.PENDING)
        {
            await RespondToComponentAsync(component, $"This promotion was already handled ({candidate.Status}).", ephemeral: true);
            return;
        }

        var newPlayer = await db.Players.FirstOrDefaultAsync(x => x.Id == candidate.PlayerId);
        var previousPlayer = await db.Players.FirstOrDefaultAsync(x =>
            x.Id == previousPlayerId &&
            x.Id != candidate.PlayerId &&
            (x.Status == PlayerStatus.MISSING_PENDING_REVIEW || x.Status == PlayerStatus.REMOVED_CONFIRMED));
        if (newPlayer is null || previousPlayer is null)
        {
            await RespondToComponentAsync(component, "That previous player is no longer available for rename review.", ephemeral: true);
            return;
        }

        // A case version identifies the decision, not its delivery. A discarded
        // send can have the same menu and version as a later replacement.
        var postedEvents = await ReadPromotionPostsAsync(
            db.LifecycleEvents, candidate.PlayerId, newPlayer.Username, CancellationToken.None);
        var promotionPosted = postedEvents.FirstOrDefault(x => MetadataIntEquals(x.MetadataJson, "CandidateId", candidate.Id));
        if (promotionPosted is null || !MatchesPromotionCard(promotionPosted, component, newPlayer.Username) ||
            IsPromotionPostedSupersededByMerge(promotionPosted) != owner.MergeRequiredId.HasValue)
        {
            await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
            return;
        }

        // Re-selecting a previous identity is valid only on the current inline
        // merge card, not on another superseded promotion or an old requeue.
        LifecycleEvent? mergePosted = null;
        if (owner.MergeRequiredId is { } mergeId)
        {
            var mergePosts = await db.LifecycleEvents
                .Where(x => x.PlayerId == candidate.PlayerId && x.EventType == "MERGE_DISCORD_POSTED")
                .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
                .ToListAsync();
            mergePosted = mergePosts.FirstOrDefault(x => MetadataIntEquals(x.MetadataJson, "RequiredEventId", mergeId));
            if (!MetadataStringEquals(promotionPosted.MetadataJson, "InlineMergeCard", "true") ||
                !MetadataIntEquals(promotionPosted.MetadataJson, "MergeActionRequiredEventId", mergeId) ||
                mergePosted is null || WasRequeued(mergePosted) || !IsInlineMergePost(mergePosted) ||
                !MatchesPromotionCard(mergePosted, component, newPlayer.Username) ||
                !MetadataStringEquals(mergePosted.MetadataJson, "ReviewVersion", owner.Version, StringComparison.Ordinal))
            {
                await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
                return;
            }
        }

        var now = DateTimeOffset.UtcNow;
        var metadata = JsonUtil.Serialize(new
        {
            NewPlayer = newPlayer.Username,
            SuggestedPrevious = previousPlayer.Username,
            PreviousPlayerId = previousPlayer.Id,
            NewPlayerId = newPlayer.Id,
            CandidateId = candidate.Id,
            Source = "discord-promotion-rename-selector",
            HandledBy = component.User.Username,
            HandledByDiscordUserId = component.User.Id,
            DetectedAt = now
        });

        newPlayer.Status = PlayerStatus.MERGE_SUGGESTED;
        await CloseOpenLifecycleEventsAsync(db, newPlayer.Id, "NEW_PLAYER");
        await UpsertOpenMergeEventAsync(db, newPlayer.Id, "MERGE_SUGGESTED", metadata, now);
        var requiredEvent = await UpsertOpenMergeEventAsync(db, newPlayer.Id, "MERGE_ACTION_REQUIRED", metadata, now);

        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = newPlayer.Id,
            EventType = "DISCORD_MARK_RENAME_SUSPECT",
            MetadataJson = metadata,
            Status = "DONE",
            CreatedAt = now
        });
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = newPlayer.Id,
            EventType = "PROMOTION_DISCORD_ACTION_APPLIED",
            MetadataJson = JsonUtil.Serialize(new
            {
                CandidateId = candidate.Id,
                Action = "rename",
                PreviousPlayerId = previousPlayer.Id,
                PreviousPlayer = previousPlayer.Username,
                HandledBy = component.User.Username,
                HandledByDiscordUserId = component.User.Id,
                Source = "discord",
                ChannelId = component.Channel.Id,
                DiscordMessageId = component.Message.Id
            }),
            Status = "DONE",
            CreatedAt = now
        });

        await db.SaveChangesAsync();
        var refreshed = await ReviewCases.ReadAsync(db, CancellationToken.None);
        var review = refreshed.Get(newPlayer.Id);
        if (review?.MergeRequiredId != requiredEvent.Id)
        {
            await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
            return;
        }

        var promotionMetadata = ReadLifecycleMetadata(promotionPosted.MetadataJson);
        promotionMetadata["SupersededByMerge"] = "true";
        promotionMetadata["InlineMergeCard"] = "true";
        promotionMetadata["SuggestedPrevious"] = previousPlayer.Username;
        promotionMetadata["PreviousPlayerId"] = previousPlayer.Id.ToString(CultureInfo.InvariantCulture);
        promotionMetadata["MergeActionRequiredEventId"] = requiredEvent.Id.ToString(CultureInfo.InvariantCulture);
        promotionMetadata["SupersededAt"] = now.ToString("O", CultureInfo.InvariantCulture);
        promotionPosted.MetadataJson = JsonUtil.Serialize(promotionMetadata);


        string PostedMetadata(string? version) => JsonUtil.Serialize(new
        {
            RequiredEventId = requiredEvent.Id,
            ReviewVersion = version,
            NewPlayer = newPlayer.Username,
            SuggestedPrevious = previousPlayer.Username,
            PreviousPlayerId = previousPlayer.Id,
            ChannelId = component.Channel.Id,
            DiscordMessageId = component.Message.Id,
            InlinePromotionCard = true
        });
        if (mergePosted is null)
        {
            mergePosted = new LifecycleEvent
            {
                PlayerId = newPlayer.Id,
                EventType = "MERGE_DISCORD_POSTED",
                MetadataJson = PostedMetadata(null),
                Status = "DONE",
                CreatedAt = now
            };
            db.LifecycleEvents.Add(mergePosted);
        }
        else
        {
            mergePosted.MetadataJson = PostedMetadata(null);
        }

        await db.SaveChangesAsync();
        if (tx is not null) await tx.CommitAsync();

        var inlineRenameCandidates = await GetRenameCandidateOptionsAsync(
            db,
            newPlayer.Id,
            searchTerm: null,
            maxOptions: 24,
            CancellationToken.None);

        await UpdateComponentMessageAsync(component,
            BuildPromotionRenameReviewEmbed(newPlayer.Username, previousPlayer.Username,
                newPlayer.CurrentRank, newPlayer.EligibleRank, component.User.Username),
            BuildInlineMergeReviewComponents(newPlayer.Id, candidate.Id, inlineRenameCandidates, refreshed, review.Version));
        // A failed Discord edit must remain eligible for the regular refresh.
        mergePosted.MetadataJson = PostedMetadata(review.Version);
        await db.SaveChangesAsync();
        await RespondToComponentAsync(
            component,
            $"Rename review set: {newPlayer.Username} → {previousPlayer.Username}. Confirm the rename to merge the histories.",
            ephemeral: true);
    }

    private async Task HandleWomOnlyButtonAsync(SocketMessageComponent component, string[] parts)
    {
        var action = parts[1];
        if (action is not ("add" or "ignore"))
        {
            await RespondToComponentAsync(component, "Unknown action.", ephemeral: true);
            return;
        }

        if (!int.TryParse(parts[2], out var requiredEventId))
        {
            await RespondToComponentAsync(component, "Unknown action.", ephemeral: true);
            return;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();

        var requiredEvent = await db.LifecycleEvents
            .FirstOrDefaultAsync(x => x.Id == requiredEventId && x.EventType == "WOM_ONLY_ACTION_REQUIRED");
        if (requiredEvent is null)
        {
            await RespondToComponentAsync(component, "This alert is no longer valid.", ephemeral: true);
            return;
        }

        var latest = await LatestReviewPostAsync(db, requiredEvent, "WOM_ONLY_DISCORD_POSTED", default);
        if (latest is null || WasRequeued(latest) || IsPendingActivation(latest) || !SameWomOnlyCard(requiredEvent, latest) ||
            !MetadataUlongEquals(latest.MetadataJson, "ChannelId", component.Channel.Id) ||
            !MetadataUlongEquals(latest.MetadataJson, "DiscordMessageId", component.Message.Id))
        {
            await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
            return;
        }

        var metadata = ReadLifecycleMetadata(requiredEvent.MetadataJson);
        var username = PickLifecycleValue(metadata, "Username", "Player");
        var actualWomRole = PickLifecycleValue(metadata, "ActualWomRole") ?? "Unknown";
        if (string.IsNullOrWhiteSpace(username))
        {
            await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
            return;
        }

        var normalizedUsername = NormalizeUsername(username);
        if (requiredEvent.Status != "OPEN")
        {
            await RespondToComponentAsync(component, "This alert was already handled.", ephemeral: true);
            return;
        }
        if ((await ReadStaleWomListNamesAsync(db, default)).Any(x => WomNameChanges.SameName(x.Previous, normalizedUsername)))
        {
            await RespondToComponentAsync(component, StaleListAction, ephemeral: true);
            return;
        }

        var renameDetection = await TryPrepareRenameReviewBeforeSensitiveActionAsync(
            db,
            expectedPreviousPlayerId: null,
            expectedNewUsername: normalizedUsername,
            expectedEitherUsername: null,
            ct: CancellationToken.None);
        if (renameDetection is not null)
        {
            await BlockSensitiveActionForRenameAsync(db, component, renameDetection, requiredEvent.PlayerId, CancellationToken.None);
            return;
        }

        var (current, transaction) = await LockReviewSlotAsync(db, requiredEvent, latest.EventType, latest, default);
        await using var tx = transaction;
        if (!current)
        {
            await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
            return;
        }

        if (action == "add")
        {
            var templeGroupId = TempleRoster.GetGroupId(configuration);
            var templeRequestAccepted = (await AddPlayerToTempleAsync(normalizedUsername)).Request == MissingWrite.Accepted;
            await templeRosterCache.InvalidateAsync(templeGroupId, CancellationToken.None);
            var templeAdded = await IsPlayerInTempleGroupAsync(
                normalizedUsername,
                templeGroupId,
                CancellationToken.None,
                forceRefresh: true);

            if (templeAdded is not true)
            {
                var failureText = templeRequestAccepted
                    ? templeAdded is null
                        ? "Temple add request was accepted, but membership could not be verified yet. Try again shortly."
                        : "Temple add request was accepted, but membership could not be confirmed yet. Try again shortly."
                    : templeAdded is null
                        ? "Temple add failed or membership could not be verified. No review was resolved."
                        : "Failed to add player to Temple and membership could not be confirmed.";
                await RespondToComponentAsync(component, failureText, ephemeral: true);
                return;
            }
        }

        requiredEvent.Status = "DONE";

        if (action == "ignore")
        {
            await EnsureOpenWomOnlyIgnoredEventAsync(db, requiredEvent.PlayerId, normalizedUsername, actualWomRole);
        }

        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = requiredEvent.PlayerId,
            EventType = "WOM_ONLY_ACTION_APPLIED",
            MetadataJson = JsonUtil.Serialize(new
            {
                Username = normalizedUsername,
                ActualWomRole = actualWomRole,
                Action = action,
                RequiredEventId = requiredEvent.Id,
                HandledBy = component.User.Username,
                HandledByDiscordUserId = component.User.Id,
                Source = "discord",
                ChannelId = component.Channel.Id,
                DiscordMessageId = component.Message.Id
            }),
            Status = "DONE",
            CreatedAt = DateTimeOffset.UtcNow
        });

        var handledText = action switch
        {
            "add" => $"Added to Temple by {component.User.Username}",
            "ignore" => $"Ignored by {component.User.Username}",
            _ => $"Handled by {component.User.Username}"
        };

        await UpdateComponentMessageAsync(
            component,
            BuildHandledEmbed(component.Message.Embeds.FirstOrDefault(), handledText, action == "add" ? "approve" : "dismiss"));

        ScheduleChannelMessageDelete(
            db,
            requiredEvent.PlayerId,
            component.Channel.Id,
            component.Message.Id,
            "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED",
            new
            {
                Reason = "wom-only-action-handled",
                Action = action,
                MessageDescription = $"WOM-only review card for {normalizedUsername}"
            });

        await db.SaveChangesAsync();
        if (tx is not null) await tx.CommitAsync();
    }

    private sealed record PendingTempleRename(LifecycleEvent Required, TempleNameChangeDetection Detection,
        ReviewCase Previous, int? CurrentId, string Version);

    private static TempleNameChangeDetection? ReadTempleDetection(LifecycleEvent required)
    {
        var metadata = ReadLifecycleMetadata(required.MetadataJson);
        var previousName = NormalizeUsername(PickLifecycleValue(metadata, "PreviousUsername") ?? "");
        var newName = NormalizeUsername(PickLifecycleValue(metadata, "NewUsername") ?? "");
        if (string.IsNullOrWhiteSpace(previousName) || string.IsNullOrWhiteSpace(newName) ||
            string.Equals(previousName, newName, StringComparison.OrdinalIgnoreCase) ||
            !MetadataIntEquals(required.MetadataJson, "PreviousPlayerId", required.PlayerId))
            return null;
        var womOnlyId = ExtractInt(required.MetadataJson, "WomOnlyEventId");
        long? recordId = long.TryParse(PickLifecycleValue(metadata, "WomNameChangeId"), out var id) ? id : null;
        if (womOnlyId is null && recordId is null) return null;
        return new(required.PlayerId, previousName, newName, PickLifecycleValue(metadata, "Rank") ?? "",
            PickLifecycleValue(metadata, "WomRole") ?? "", ExtractInt(required.MetadataJson, "WomMissingEventId"),
            ExtractInt(required.MetadataJson, "TempleMissingEventId"), womOnlyId) { WomNameChangeId = recordId };
    }

    private static async Task<PendingTempleRename?> ReadPendingTempleRenameAsync(
        TrackerDbContext db, LifecycleEvent required, CancellationToken ct)
    {
        if (required.Status != "OPEN" || IsTempleNameChangeConfirmed(ReadLifecycleMetadata(required.MetadataJson)) ||
            ReadTempleDetection(required) is not { } pair) return null;

        var recordedByWom = pair.WomNameChangeId.HasValue;
        if (pair.WomOnlyEventId is { } womOnlyId) await MemberRenameEvidence.LockWomOnlyAsync(db, womOnlyId, ct);

        var cases = await ReviewCases.ReadAsync(db, ct);
        var previous = cases.Get(pair.PreviousPlayerId);
        var current = cases.Find(pair.NewUsername);
        // The card asks for the Temple update before the press, and the roster sync
        // often sees it first. That closes the WOM-only row and may suggest the same
        // merge. It is what was asked for, so the card stays open.
        var templeUpdated = required.Id != 0 && previous is not null && current is not null && cases.Get(current.Id) is { } added &&
            added.Player.Status is PlayerStatus.NEW_PENDING_REVIEW or PlayerStatus.MERGE_SUGGESTED &&
            (added.MergeRequiredId is null || added.SuggestedPrevious?.Id == previous.Player.Id);
        var allowMerge = recordedByWom || templeUpdated;
        if (previous is null || previous.Player.Status is not (PlayerStatus.MISSING_PENDING_REVIEW or PlayerStatus.REMOVED_CONFIRMED) ||
            cases.Find(pair.PreviousUsername)?.Id != previous.Player.Id || cases.IsAmbiguous(pair.NewUsername) ||
            (current is not null && (cases.Get(current.Id) is not { } next || cases.IsControlled(current) ||
                (next.MergeRequiredId.HasValue && !allowMerge))) ||
            cases.IsControlledByMerge(previous.Player, allowMerge ? current?.Id : null))
            return null;

        if (recordedByWom)
        {
            // WOM's record names both sides, so neither rank nor a particular roster
            // row is evidence. A sync that notices the Temple update in the meantime
            // must not make the button stale: the pair being confirmed is the same.
            if (previous.Player.Status == PlayerStatus.MISSING_PENDING_REVIEW && !previous.HasMissingEvidence) return null;
            return new(required, pair, previous, current?.Id,
                ReviewCases.Fingerprint(new { required.Id, previous.Player, Pair = pair }));
        }

        // A pending identity needs its current episode. Only a removed identity
        // may legitimately refer to DONE historical old-side evidence.
        var removed = previous.Player.Status == PlayerStatus.REMOVED_CONFIRMED;
        var oldEvidence = await db.LifecycleEvents.AsNoTracking()
            .Where(x => x.PlayerId == pair.PreviousPlayerId && (removed || x.Status == "OPEN") &&
                (x.Id == pair.TempleMissingEventId || x.Id == pair.WomMissingEventId ||
                 (x.EventType == "MISSING_IN_ROSTER" && x.CreatedAt <= required.CreatedAt)))
            .ToListAsync(ct);
        if (oldEvidence.Count == 0 ||
            (pair.TempleMissingEventId.HasValue && !oldEvidence.Any(x =>
                x.Id == pair.TempleMissingEventId && x.EventType == "TEMPLE_MISSING_ACTION_REQUIRED")) ||
            (pair.WomMissingEventId.HasValue && !oldEvidence.Any(x =>
                x.Id == pair.WomMissingEventId && x.EventType == "WOM_MISSING_ACTION_REQUIRED")))
            return null;

        var rank = await db.Players.AsNoTracking().Where(x => x.Id == pair.PreviousPlayerId)
            .Select(x => x.CurrentRank).SingleOrDefaultAsync(ct);
        if (rank is null || !RankRules.IsExactKnownClanRankMatch(rank, pair.Rank)) return null;
        if (templeUpdated)
        {
            // The press compares the rosters and the stats before anything is saved.
        }
        else if (RankRules.IsWomMember(pair.WomRole))
        {
            // New proposals must still be unique and recent under the lock.
            // Persisted ones must still match the exact verified episode.
            if (await MemberRenameEvidence.VerifiedAsync(db, ct, required.Id == 0 ? null : pair) != pair)
                return null;
        }
        else
        {
            var womOnly = await db.LifecycleEvents.AsNoTracking().SingleOrDefaultAsync(x =>
                x.Id == pair.WomOnlyEventId && x.EventType == "WOM_ONLY_ACTION_REQUIRED" && x.Status == "OPEN", ct);
            if (womOnly is null || !RankRules.IsExactKnownClanRankMatch(pair.Rank, pair.WomRole)) return null;
            var evidence = ReadLifecycleMetadata(womOnly.MetadataJson);
            var subject = NormalizeUsername(PickLifecycleValue(evidence, "Username", "Player") ?? "");
            if (!string.Equals(subject, pair.NewUsername, StringComparison.OrdinalIgnoreCase) ||
                !RankRules.IsExactKnownClanRankMatch(pair.WomRole, PickLifecycleValue(evidence, "ActualWomRole") ?? ""))
                return null;
        }

        // Everything above is still true, so only the pair itself has to be the one shown.
        var version = ReviewCases.Fingerprint(new { required.Id, previous.Player, Pair = pair });
        return new(required, pair, previous, current?.Id, version);
    }

    private async Task HandleMergeButtonAsync(SocketMessageComponent component, string[] parts)
    {
        var action = parts[1];
        if (parts.Length != 4 || !int.TryParse(parts[2], out var playerId))
        {
            await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
            return;
        }

        if (action == "choose")
        {
            var options = await GetMergeCandidateOptionsAsync(playerId, parts[3]);
            if (options is null)
            {
                await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
                return;
            }
            if (options.Count == 0)
            {
                await RespondToComponentAsync(component, "No alternate candidates available.", ephemeral: true);
                return;
            }

            var menu = new SelectMenuBuilder()
                .WithCustomId($"mergepick:{playerId}:{parts[3]}")
                .WithPlaceholder("Select previous player")
                .WithMinValues(1)
                .WithMaxValues(1);
            foreach (var option in options.Take(25))
            {
                menu.AddOption(option.Player.Username, $"{option.Player.Id}:{option.Version}");
            }
            var builder = new ComponentBuilder().WithSelectMenu(menu);
            await component.FollowupAsync("Pick the previous player to merge into.", components: builder.Build(), ephemeral: true);
            return;
        }

        if (action == "manual")
        {
            var modal = new ModalBuilder()
                .WithTitle("Manual Previous Name")
                .WithCustomId($"mergemanual:{playerId}:{parts[3]}")
                .AddTextInput("Previous username", "previous", TextInputStyle.Short, placeholder: "e.g. Zymzalabim", maxLength: 64, required: true);
            await component.RespondWithModalAsync(modal.Build());
            return;
        }

        if (action is "confirm" or "abort")
        {
            await ApplyMergeActionAsync(component, playerId, action, null, parts[3]);
            return;
        }

        await RespondToComponentAsync(component, "Unknown merge action.", ephemeral: true);
    }

    private async Task ApplyMergeActionAsync(SocketMessageComponent component, int playerId, string action, string? previousUsername,
        string version, string? previousVersion = null)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var mergeService = scope.ServiceProvider.GetRequiredService<IMergeReviewService>();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();

        MergeActionResult result = action switch
        {
            "confirm" => await mergeService.ConfirmSuggestedAsync(playerId, component.User.Username, "discord", CancellationToken.None, version),
            "abort" => await mergeService.AbortAsync(playerId, component.User.Username, "discord", CancellationToken.None, version),
            _ => await mergeService.ReassignAsync(playerId, previousUsername ?? "", component.User.Username, "discord", CancellationToken.None, version, previousVersion)
        };
        if (!result.Success)
        {
            await RespondToComponentAsync(component, result.Message, ephemeral: true);
            return;
        }

        try
        {
            var response = await RespondToComponentAsync(component, result.Message, ephemeral: false);
            var ownerId = await ResolveLifecycleOwnerPlayerIdAsync(db, playerId, CancellationToken.None);
            if (!ownerId.HasValue)
            {
                logger.LogWarning(
                    "Merge action succeeded for playerId {PlayerId}, but no valid lifecycle owner row exists. Skipping delete scheduling for Discord messages {OriginalMessageId} and {ResponseMessageId}.",
                    playerId,
                    component.Message.Id,
                    response?.Id);
            }
            else
            {
                var inlineAbort = action == "abort" &&
                    (await db.LifecycleEvents.AsNoTracking().Where(x => x.PlayerId == playerId && x.EventType == "MERGE_DISCORD_POSTED")
                        .ToListAsync()).Any(x => IsInlineMergePost(x) &&
                            MetadataUlongEquals(x.MetadataJson, "DiscordMessageId", component.Message.Id));
                if (!inlineAbort)
                    ScheduleChannelMessageDelete(db, ownerId.Value, component.Channel.Id, component.Message.Id, "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED", new { Reason = "merge-action-handled", Action = action });
                if (response is not null)
                {
                    ScheduleChannelMessageDelete(db, ownerId.Value, component.Channel.Id, response.Id, "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED", new { Reason = "merge-action-result", Action = action });
                }
                await db.SaveChangesAsync();
            }

            var handled = $"Handled by {component.User.Username} ({action})";
            try
            {
                await UpdateComponentMessageAsync(component, BuildHandledEmbed(component.Message.Embeds.FirstOrDefault(), handled, action == "abort" ? "dismiss" : "approve"));
            }
            catch (Exception uiEx)
            {
                logger.LogWarning(uiEx, "Merge action succeeded and delete schedule persisted, but Discord card update failed for playerId {PlayerId}.", playerId);
            }
        }
        catch (Exception ex)
        {
            // Merge action already succeeded. Do not bubble a false failure.
            logger.LogWarning(ex, "Merge action succeeded for playerId {PlayerId} but Discord UI update failed.", playerId);
        }
    }

    private async Task ApplyMergeActionAsync(SocketModal modal, int playerId, string action, string? previousUsername, string version)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var mergeService = scope.ServiceProvider.GetRequiredService<IMergeReviewService>();
        MergeActionResult result = action switch
        {
            "abort" => await mergeService.AbortAsync(playerId, modal.User.Username, "discord", CancellationToken.None, version),
            _ => await mergeService.ReassignAsync(playerId, previousUsername ?? "", modal.User.Username, "discord", CancellationToken.None, version)
        };
        await RespondModalAsync(modal, result.Message, true);
    }

    private async Task RespondModalAsync(SocketModal modal, string message, bool ephemeral)
    {
        if (modal.HasResponded)
        {
            await modal.FollowupAsync(message, ephemeral: ephemeral);
        }
        else
        {
            await modal.RespondAsync(message, ephemeral: ephemeral);
        }
    }

    private async Task HandleWomRankMismatchButtonAsync(SocketMessageComponent component, string[] parts)
    {
        var action = parts[1];
        if (action is not ("dismiss" or "ignore" or "sync_wom_to_db" or "sync_db_to_wom"))
        {
            await RespondToComponentAsync(component, "Unknown action.", ephemeral: true);
            return;
        }
        // Unversioned cards cannot prove which role the operator saw. The next
        // posting pass patches them in place. Other actions retain their format.
        var importing = action == "sync_wom_to_db";
        var exporting = action == "sync_db_to_wom";
        var syncing = importing || exporting;
        if (syncing ? parts.Length != 5 : parts.Length is not (3 or 4))
        {
            await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
            return;
        }
        if (!int.TryParse(parts[2], out var playerId)) return;
        int? requiredEventId = null;
        if (parts.Length >= 4)
        {
            if (!int.TryParse(parts[3], out var parsedRequiredEventId))
            {
                await RespondToComponentAsync(component, "Unknown action.", ephemeral: true);
                return;
            }
            requiredEventId = parsedRequiredEventId;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var wiseOldMan = scope.ServiceProvider.GetRequiredService<IWiseOldManClient>();

        // A roster scan may replace the role on the same open row. Read both
        // sides under the same locks used for other review decisions.
        await using var tx = db.Database.IsNpgsql()
            ? await db.Database.BeginTransactionAsync() : null;
        async Task RejectAsync(string message)
        {
            if (tx is not null) await tx.RollbackAsync();
            await RespondToComponentAsync(component, message, ephemeral: true);
        }

        if (tx is not null)
        {
            // Roster sync can already hold the event when it updates LastSeen.
            // Never wait on its event while we hold the player lock.
            try
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    SELECT 1 FROM "Players" WHERE "Id" = {playerId} FOR UPDATE;
                    SELECT 1 FROM "LifecycleEvents" WHERE "PlayerId" = {playerId} AND
                        ("Id" = {requiredEventId} OR "EventType" = 'WOM_RANK_MISMATCH_DISCORD_POSTED'
                            OR ("EventType" = 'WOM_RANK_MISMATCH_IGNORED' AND "Status" = 'OPEN'))
                        FOR UPDATE NOWAIT;
                    """);
            }
            catch (Npgsql.PostgresException ex) when (ex.SqlState == Npgsql.PostgresErrorCodes.LockNotAvailable)
            {
                await RejectAsync("This rank mismatch is being updated. Try again after the next scan.");
                return;
            }
        }

        var player = await db.Players.FirstOrDefaultAsync(x => x.Id == playerId);
        var openMismatches = await db.LifecycleEvents
            .Where(x => x.PlayerId == playerId && x.EventType == "WOM_RANK_MISMATCH_REQUIRED" && x.Status == "OPEN")
            .OrderBy(x => x.CreatedAt)
            .ToListAsync();
        // Keep the clicked receipt detached so a later tracked edit cannot
        // change the evidence compared after the fresh WOM read.
        var postedEvents = await db.LifecycleEvents.AsNoTracking()
            .Where(x => x.PlayerId == playerId && x.EventType == "WOM_RANK_MISMATCH_DISCORD_POSTED")
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .ToListAsync();
        var clickedPostedEvent = FindLifecycleEventByDiscordMessageId(postedEvents, component.Message.Id);
        var latestPostedEvent = postedEvents.FirstOrDefault();
        if (requiredEventId is null || clickedPostedEvent is null || clickedPostedEvent != latestPostedEvent ||
            WasRequeued(clickedPostedEvent) || IsPendingActivation(clickedPostedEvent) ||
            ExtractInt(clickedPostedEvent.MetadataJson, "RequiredEventId") != requiredEventId ||
            ExtractUlong(clickedPostedEvent.MetadataJson, "ChannelId") != component.Channel.Id)
        {
            await RejectAsync(ReviewCases.Stale);
            return;
        }
        var matchingOpenMismatches = openMismatches.Where(x => x.Id == requiredEventId.Value).ToList();

        if (!DiscordPromotionInteractionRules.ShouldApplyWomRankMismatchAction(matchingOpenMismatches.Count > 0))
        {
            await RejectAsync("This rank mismatch is no longer active; no changes were made.");
            return;
        }

        var metadata = ReadLifecycleMetadata(matchingOpenMismatches[^1].MetadataJson);
        var playerName = player?.Username ?? PickLifecycleValue(metadata, "Player", "Username") ?? "Unknown player";
        var expectedRank = PickLifecycleValue(metadata, "ExpectedRank") ?? player?.CurrentRank ?? "Unknown";
        var actualWomRole = PickLifecycleValue(metadata, "ActualWomRole") ?? "Unknown";
        var requestedRole = expectedRank;
        var updatedRole = (string?)null;
        int? womPlayerId = null;
        string? womDisplayName = null;
        int? womHttpStatus = null;
        string? womDetails = null;
        var dbRankBefore = player?.CurrentRank ?? expectedRank;
        var dbRankAfter = dbRankBefore;
        var womRankBefore = actualWomRole;
        var womRankAfter = actualWomRole;
        var closedRequiredEventIds = matchingOpenMismatches.Select(x => x.Id).ToArray();
        if (syncing)
        {
            if (requiredEventId is not int id || player is null)
            {
                await RejectAsync(ReviewCases.Stale);
                return;
            }

            var current = GetWomRankActions(player, id, metadata);
            var posted = GetWomRankActions(player, id, ReadLifecycleMetadata(clickedPostedEvent.MetadataJson));
            if (importing)
            {
                if (current.Import is not { } import || import.Version != parts[4] || posted.Import != import)
                {
                    await RejectAsync(ReviewCases.Stale);
                    return;
                }
                player.CurrentRank = import.Rank;
                dbRankAfter = player.CurrentRank;
            }
            else
            {
                if (current.Export is not { } export || export.Version != parts[4] || posted.Export != export ||
                    openMismatches.Count != 1)
                {
                    await RejectAsync(ReviewCases.Stale);
                    return;
                }

                requestedRole = export.Target;
                var owner = new ReviewIdentity(player.Id, player.Username, player.Status);
                var womUpdate = await UpdateCheckedWomRoleAsync(db, wiseOldMan, playerName, requestedRole, owner,
                    export.WomRole, ct => IsCurrentWomExportAsync(db, player, id, clickedPostedEvent, export, ct));
                if (!womUpdate.Success)
                {
                    // A rejected check must not consume the card, mark a sync
                    // successful or schedule the review for deletion.
                    await RejectAsync(womUpdate.Details);
                    return;
                }

                womHttpStatus = womUpdate.HttpStatus;
                womDetails = womUpdate.Details;
                updatedRole = womUpdate.UpdatedRole;
                womPlayerId = womUpdate.WomPlayerId;
                womDisplayName = womUpdate.DisplayName;
                womRankAfter = updatedRole ?? requestedRole;
            }
            await PromotionWomRecovery.RetireObservationsAsync(
                db, player.Id, player.Username, importing ? player.CurrentRank : null, CancellationToken.None);
            await CloseOpenLifecycleEventsAsync(db, player.Id, "WOM_RANK_MISMATCH_IGNORED");
        }
        foreach (var ev in matchingOpenMismatches) ev.Status = "DONE";
        var closedActiveMismatch = closedRequiredEventIds.Length > 0;

        if (action == "ignore")
        {
            var hasOpenIgnore = await db.LifecycleEvents.AnyAsync(x =>
                x.PlayerId == playerId &&
                x.EventType == "WOM_RANK_MISMATCH_IGNORED" &&
                x.Status == "OPEN");
            if (closedActiveMismatch && player is not null && !hasOpenIgnore)
            {
                db.LifecycleEvents.Add(new LifecycleEvent
                {
                    PlayerId = playerId,
                    EventType = "WOM_RANK_MISMATCH_IGNORED",
                    MetadataJson = JsonUtil.Serialize(new
                    {
                        Player = player.Username,
                        ExpectedRank = expectedRank,
                        ActualWomRole = actualWomRole,
                        IgnoredBy = component.User.Username,
                        HandledBy = component.User.Username,
                        HandledByDiscordUserId = component.User.Id,
                        IgnoredAt = DateTimeOffset.UtcNow
                    }),
                    Status = "OPEN",
                    CreatedAt = DateTimeOffset.UtcNow
                });
            }
        }

        var ownerId = player?.Id ?? await ResolveLifecycleOwnerPlayerIdAsync(db, playerId, CancellationToken.None);
        if (ownerId.HasValue)
        {
            db.LifecycleEvents.Add(new LifecycleEvent
            {
                PlayerId = ownerId.Value,
                EventType = "WOM_RANK_MISMATCH_ACTION_APPLIED",
                MetadataJson = JsonUtil.Serialize(new
                {
                    Player = playerName,
                    ExpectedRank = expectedRank,
                    ActualWomRole = actualWomRole,
                    Action = action,
                    Direction = GetWomRankMismatchDirection(expectedRank, actualWomRole),
                    DbRankBefore = dbRankBefore,
                    DbRankAfter = dbRankAfter,
                    WomRankBefore = womRankBefore,
                    WomRankAfter = womRankAfter,
                    RequestedRole = requestedRole,
                    UpdatedRole = updatedRole,
                    WiseOldManPlayerId = womPlayerId,
                    WiseOldManDisplayName = womDisplayName,
                    HttpStatus = womHttpStatus,
                    Details = womDetails,
                    HandledBy = component.User.Username,
                    HandledByDiscordUserId = component.User.Id,
                    Source = "discord",
                    RequiredEventId = requiredEventId,
                    ClosedRequiredEventIds = closedRequiredEventIds,
                    ChannelId = component.Channel.Id,
                    DiscordMessageId = component.Message.Id,
                    Stale = !closedActiveMismatch
                }),
                Status = "DONE",
                CreatedAt = DateTimeOffset.UtcNow
            });
        }

        if (!syncing) await wiseOldMan.InvalidateCacheAsync(CancellationToken.None);
        await db.SaveChangesAsync();
        if (tx is not null) await tx.CommitAsync();
        if (importing) await wiseOldMan.InvalidateCacheAsync(CancellationToken.None);

        var handled = (action, closedActiveMismatch) switch
        {
            ("ignore", true) => $"Allowed/ignored by {component.User.Username}",
            ("ignore", false) => $"Stale WOM rank mismatch alert cleaned up by {component.User.Username}",
            ("sync_wom_to_db", true) => $"Synced both sides to WOM rank by {component.User.Username}",
            ("sync_wom_to_db", false) => $"Database sync requested by {component.User.Username}, but alert was stale",
            ("sync_db_to_wom", true) => $"Synced both sides to database rank by {component.User.Username}",
            ("sync_db_to_wom", false) => $"WiseOldMan sync attempt by {component.User.Username} did not resolve the active mismatch",
            ("dismiss", true) => $"Dismissed by {component.User.Username}; update the rank in game/WOM if it still mismatches",
            _ => $"Already handled; cleaned up by {component.User.Username}"
        };
        var handledActionStyle = action is "ignore" or "sync_wom_to_db" or "sync_db_to_wom" ? "approve" : "dismiss";
        await UpdateComponentMessageAsync(component, BuildHandledEmbed(component.Message.Embeds.FirstOrDefault(), handled, handledActionStyle));

        if (ownerId.HasValue)
        {
            ScheduleWomRankMismatchMessageDelete(
                db,
                ownerId.Value,
                component.Channel.Id,
                component.Message.Id,
                "wom-rank-mismatch-action-handled",
                $"WOM rank mismatch alert for {playerName}",
                action);
            await db.SaveChangesAsync();
        }
        else
        {
            try
            {
                await component.Message.DeleteAsync();
            }
            catch
            {
                // best effort if no valid player row exists for lifecycle scheduling
            }
        }
    }

    private void ScheduleDelete(int candidateId, int playerId)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        ulong? channelId = null;
        ulong? messageId = null;
        var posted = db.LifecycleEvents
            .Where(x => x.EventType == "PROMOTION_DISCORD_POSTED")
            .OrderByDescending(x => x.CreatedAt)
            .AsEnumerable();
        foreach (var ev in posted)
        {
            try
            {
                using var doc = JsonDocument.Parse(ev.MetadataJson);
                if (!doc.RootElement.TryGetProperty("CandidateId", out var c) || c.GetInt32() != candidateId) continue;
                if (doc.RootElement.TryGetProperty("ChannelId", out var ch)) channelId = ch.GetUInt64();
                if (doc.RootElement.TryGetProperty("DiscordMessageId", out var m)) messageId = m.GetUInt64();
                break;
            }
            catch { }
        }

        if (!messageId.HasValue)
        {
            var candidateDeleteEvents = db.LifecycleEvents
                .Where(x => x.EventType == "PROMOTION_DISCORD_DELETE_SCHEDULED")
                .ToList();
            var hasAnyDeleteForCandidate = candidateDeleteEvents.Any(x =>
                MetadataIntEquals(x.MetadataJson, "CandidateId", candidateId));
            if (hasAnyDeleteForCandidate) return;
        }

        var now = _cleanupClock.GetUtcNow();
        var deleteAfter = now.AddMinutes(_discordDeleteDelayMinutes);
        var hardDeleteAfter = now.AddMinutes(_discordDeleteHardCapMinutes);
        ScheduleChannelMessageDelete(
            db,
            playerId,
            channelId,
            messageId,
            "PROMOTION_DISCORD_DELETE_SCHEDULED",
            new
            {
                CandidateId = candidateId,
                Reason = "promotion-action-handled"
            },
            deleteAfter,
            hardDeleteAfter,
            extendExistingSchedule: true);
        db.SaveChanges();
    }

    private LifecycleEvent ScheduleChannelMessageDelete(
        TrackerDbContext db,
        int playerId,
        ulong? channelId,
        ulong? messageId,
        string eventType,
        object extraMetadata,
        DateTimeOffset? deleteAfterUtc = null,
        DateTimeOffset? hardDeleteAfterUtc = null,
        bool dedupeCompletedSchedules = true,
        bool extendExistingSchedule = false)
    {
        var now = _cleanupClock.GetUtcNow();
        var deleteAfter = deleteAfterUtc ?? now.AddMinutes(Math.Min(_discordDeleteDelayMinutes, _discordDeleteHardCapMinutes));
        var hardDeleteAfter = hardDeleteAfterUtc ?? now.AddMinutes(_discordDeleteHardCapMinutes);
        if (hardDeleteAfter < deleteAfter) deleteAfter = hardDeleteAfter;

        if (messageId.HasValue)
        {
            var scheduledDeleteEvents = db.LifecycleEvents
                .Where(x =>
                    (x.EventType == "PROMOTION_DISCORD_DELETE_SCHEDULED" ||
                     x.EventType == "TEMPLE_MISSING_DISCORD_DELETE_SCHEDULED" ||
                     x.EventType == "WOM_MISSING_DISCORD_DELETE_SCHEDULED" ||
                     x.EventType == "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED") &&
                    (dedupeCompletedSchedules || x.Status == "OPEN"))
                .ToList();
            var existingSchedule = scheduledDeleteEvents.FirstOrDefault(x =>
                !DiscordDeleteScheduleMatcher.IsCancelled(x) &&
                MetadataUlongEquals(x.MetadataJson, "DiscordMessageId", messageId.Value));
            if (existingSchedule is not null)
            {
                if (extendExistingSchedule && existingSchedule.Status == "OPEN")
                {
                    ExtendMessageDeleteSchedule(existingSchedule, deleteAfter, hardDeleteAfter, extraMetadata);
                }

                return existingSchedule;
            }
        }

        var schedule = new LifecycleEvent
        {
            PlayerId = playerId,
            EventType = eventType,
            MetadataJson = JsonUtil.Serialize(new
            {
                ChannelId = channelId,
                DiscordMessageId = messageId,
                DeleteAfterUtc = deleteAfter,
                HardDeleteAfterUtc = hardDeleteAfter,
                Extra = extraMetadata
            }),
            Status = "OPEN",
            CreatedAt = now
        };
        db.LifecycleEvents.Add(schedule);
        return schedule;
    }

    private static void ExtendMessageDeleteSchedule(
        LifecycleEvent scheduledDelete,
        DateTimeOffset requestedDeleteAfterUtc,
        DateTimeOffset requestedHardDeleteAfterUtc,
        object extraMetadata)
    {
        var existingMetadata = ReadLifecycleMetadata(scheduledDelete.MetadataJson);
        var existingDeleteAfterUtc = PickLifecycleDateTimeOffset(existingMetadata, "DeleteAfterUtc");
        var existingHardDeleteAfterUtc = PickLifecycleDateTimeOffset(existingMetadata, "HardDeleteAfterUtc");
        var deleteAfterUtc = existingDeleteAfterUtc.HasValue && existingDeleteAfterUtc.Value > requestedDeleteAfterUtc
            ? existingDeleteAfterUtc.Value
            : requestedDeleteAfterUtc;
        var hardDeleteAfterUtc = existingHardDeleteAfterUtc.HasValue && existingHardDeleteAfterUtc.Value > requestedHardDeleteAfterUtc
            ? existingHardDeleteAfterUtc.Value
            : requestedHardDeleteAfterUtc;
        if (hardDeleteAfterUtc < deleteAfterUtc) deleteAfterUtc = hardDeleteAfterUtc;

        var metadata = ParseLifecycleMetadataObject(scheduledDelete.MetadataJson);
        metadata["DeleteAfterUtc"] = deleteAfterUtc;
        metadata["HardDeleteAfterUtc"] = hardDeleteAfterUtc;
        metadata["Extra"] = JsonSerializer.SerializeToNode(extraMetadata);
        scheduledDelete.MetadataJson = metadata.ToJsonString();
    }

    private LifecycleEvent ScheduleWomRankMismatchMessageDelete(
        TrackerDbContext db,
        int playerId,
        ulong? channelId,
        ulong? messageId,
        string reason,
        string messageDescription,
        string? action = null,
        DateTimeOffset? deleteAfterUtc = null,
        DateTimeOffset? hardDeleteAfterUtc = null)
    {
        return ScheduleChannelMessageDelete(
            db,
            playerId,
            channelId,
            messageId,
            "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED",
            new
            {
                Reason = reason,
                Action = action,
                MessageDescription = messageDescription
            },
            deleteAfterUtc,
            hardDeleteAfterUtc);
    }

    // Active review posters run before requeue processing. Neither step can
    // treat a permission failure or an inaccessible old channel as a lost card.
    private async Task<(PostedMessageLookupState State, IUserMessage? Message, ulong? ChannelId, ulong? MessageId)> TryGetPostedUserMessageAsync(
        LifecycleEvent postedEvent,
        string context,
        bool requireConfirmedMissing = false)
    {
        ulong? channelId = null;
        ulong? messageId = null;
        try
        {
            using var postedDoc = JsonDocument.Parse(postedEvent.MetadataJson);
            if (!TryReadUlong(postedDoc.RootElement, "ChannelId", out var parsedChannelId) ||
                !TryReadUlong(postedDoc.RootElement, "DiscordMessageId", out var parsedMessageId) ||
                (requireConfirmedMissing && (parsedChannelId == 0 || parsedMessageId == 0)))
            {
                return (PostedMessageLookupState.Malformed, null, channelId, messageId);
            }

            channelId = parsedChannelId;
            messageId = parsedMessageId;
            var postedChannel = await ResolveMessageChannelAsync(parsedChannelId);
            if (postedChannel is null)
            {
                return (PostedMessageLookupState.Unknown, null, channelId, messageId);
            }

            if (requireConfirmedMissing && (postedChannel.Id != parsedChannelId ||
                (postedChannel is IGuildChannel guild && _options.GuildId != 0 && guild.GuildId != _options.GuildId)))
                return (PostedMessageLookupState.Malformed, null, channelId, messageId);
            var existingMessage = await postedChannel.GetMessageAsync(parsedMessageId);
            if (requireConfirmedMissing && (postedChannel.Id != parsedChannelId ||
                (existingMessage is not null && (existingMessage.Id != parsedMessageId || existingMessage is not IUserMessage))))
            {
                return (PostedMessageLookupState.Malformed, null, channelId, messageId);
            }
            if (existingMessage is IUserMessage userMessage)
            {
                return (PostedMessageLookupState.Found, userMessage, channelId, messageId);
            }
            // The SDK collapses multiple 404 responses to null. A review
            // requires positive deletion evidence or explicit admin recovery.
            if (requireConfirmedMissing && postedEvent.EventType != "PROMOTION_DISCORD_POSTED")
                return (await HasSuccessfulReviewDeleteAsync(postedEvent, parsedChannelId, parsedMessageId)
                    ? PostedMessageLookupState.Missing : PostedMessageLookupState.Unknown, null, channelId, messageId);
            return (PostedMessageLookupState.Missing, null, channelId, messageId);
        }
        catch (Discord.Net.HttpException ex) when (requireConfirmedMissing
            ? IsConfirmedMissingMessage(ex) : IsDiscordMessageMissingOrInaccessible(ex))
        {
            return (PostedMessageLookupState.Missing, null, channelId, messageId);
        }
        catch
        {
            logger.LogWarning("Unable to resolve posted Discord message for context {Context}. LifecycleEventId={LifecycleEventId}.", context, postedEvent.Id);
            return (PostedMessageLookupState.Unknown, null, channelId, messageId);
        }
    }

    private async Task<bool> HasSuccessfulReviewDeleteAsync(LifecycleEvent posted, ulong channelId, ulong messageId)
    {
        // A declined rename can leave ordinary reviews waiting on their own
        // suppression cleanup. Only a successful delete of this very message
        // counts; NOT_FOUND can mean a channel error, not a missing card.
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var id = messageId.ToString(CultureInfo.InvariantCulture);
        var receipts = await db.LifecycleEvents.AsNoTracking().Where(x => x.Id > posted.Id &&
            x.Status == "DONE" && (x.EventType == "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED" ||
                x.EventType == "TEMPLE_MISSING_DISCORD_DELETE_SCHEDULED" ||
                x.EventType == "WOM_MISSING_DISCORD_DELETE_SCHEDULED") && x.MetadataJson.Contains(id)).ToListAsync();
        return receipts.Any(x => MetadataStringEquals(x.MetadataJson, "DeletionOutcome", "DELETED") &&
            MetadataUlongEquals(x.MetadataJson, "ChannelId", channelId) &&
            MetadataUlongEquals(x.MetadataJson, "DiscordMessageId", messageId));
    }

    private bool IsLookupBackoffActive(string key)
    {
        if (!_lookupBackoffUntilByKey.TryGetValue(key, out var until)) return false;
        if (until > DateTimeOffset.UtcNow) return true;
        _lookupBackoffUntilByKey.TryRemove(key, out _);
        return false;
    }

    private void SetLookupBackoff(string key)
    {
        _lookupBackoffUntilByKey[key] = DateTimeOffset.UtcNow.AddSeconds(45);
    }

    private async Task RecordMissingTrackedMessageEventAsync(
        TrackerDbContext db,
        int playerId,
        string cardType,
        int? postedEventId,
        int? requiredEventId,
        ulong? channelId,
        ulong? messageId,
        string sourceContext,
        CancellationToken ct)
    {
        var hasRecent = await db.LifecycleEvents.AnyAsync(x =>
            x.PlayerId == playerId &&
            x.EventType == "DISCORD_POSTED_MESSAGE_MISSING" &&
            x.CreatedAt >= DateTimeOffset.UtcNow.AddMinutes(-5), ct);
        if (hasRecent)
        {
            var recentRows = await db.LifecycleEvents
                .Where(x =>
                    x.PlayerId == playerId &&
                    x.EventType == "DISCORD_POSTED_MESSAGE_MISSING" &&
                    x.CreatedAt >= DateTimeOffset.UtcNow.AddMinutes(-5))
                .ToListAsync(ct);
            hasRecent = recentRows.Any(x => MetadataStringEquals(x.MetadataJson, "CardType", cardType));
        }
        if (hasRecent) return;

        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = playerId,
            EventType = "DISCORD_POSTED_MESSAGE_MISSING",
            MetadataJson = JsonUtil.Serialize(new
            {
                CardType = cardType,
                PostedEventId = postedEventId,
                RequiredEventId = requiredEventId,
                ChannelId = channelId,
                DiscordMessageId = messageId,
                Source = sourceContext
            }),
            Status = "DONE",
            CreatedAt = DateTimeOffset.UtcNow
        });
    }

    private async Task<LifecycleEvent?> TryAcquirePostLeaseAsync(
        TrackerDbContext db,
        int ownerPlayerId,
        string leaseKey,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var openLeases = await db.LifecycleEvents
            .Where(x => x.EventType == "DISCORD_POST_LEASE" && x.Status == "OPEN")
            .ToListAsync(ct);
        foreach (var openLease in openLeases)
        {
            try
            {
                using var doc = JsonDocument.Parse(openLease.MetadataJson);
                var key = doc.RootElement.TryGetProperty("Key", out var keyProp) ? keyProp.GetString() ?? "" : "";
                var hasLeaseUntil = TryReadDateTimeOffset(doc.RootElement, "LeaseUntilUtc", out var leaseUntilUtc);
                if (string.Equals(key, leaseKey, StringComparison.OrdinalIgnoreCase) && hasLeaseUntil && leaseUntilUtc <= now)
                {
                    openLease.Status = "DONE";
                }
            }
            catch
            {
                openLease.Status = "DONE";
            }
        }
        await db.SaveChangesAsync(ct);

        var openLeaseRows = await db.LifecycleEvents
            .Where(x =>
                x.EventType == "DISCORD_POST_LEASE" &&
                x.Status == "OPEN")
            .ToListAsync(ct);
        var hasOpenLease = openLeaseRows.Any(x =>
            x.EventType == "DISCORD_POST_LEASE" &&
            x.Status == "OPEN" &&
            MetadataStringEquals(x.MetadataJson, "Key", leaseKey));
        if (hasOpenLease) return null;

        var leaseEvent = new LifecycleEvent
        {
            PlayerId = ownerPlayerId,
            EventType = "DISCORD_POST_LEASE",
            MetadataJson = JsonUtil.Serialize(new
            {
                Key = leaseKey,
                LeaseUntilUtc = now.AddSeconds(45)
            }),
            Status = "OPEN",
            CreatedAt = now
        };
        db.LifecycleEvents.Add(leaseEvent);
        await db.SaveChangesAsync(ct);

        var contenders = (await db.LifecycleEvents
            .Where(x =>
                x.EventType == "DISCORD_POST_LEASE" &&
                x.Status == "OPEN")
            .ToListAsync(ct))
            .Where(x => MetadataStringEquals(x.MetadataJson, "Key", leaseKey))
            .OrderBy(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .ToList();
        if (contenders.Count == 0 || contenders[0].Id != leaseEvent.Id)
        {
            leaseEvent.Status = "DONE";
            await db.SaveChangesAsync(ct);
            return null;
        }

        return leaseEvent;
    }

    private static async Task<bool> HasWomRankMismatchActionForPostedEventAsync(
        TrackerDbContext db,
        int playerId,
        LifecycleEvent postedEvent,
        CancellationToken ct)
    {
        var postedMessageId = ExtractUlong(postedEvent.MetadataJson, "DiscordMessageId");
        var postedRequiredEventId = ExtractInt(postedEvent.MetadataJson, "RequiredEventId");
        var actions = await db.LifecycleEvents
            .Where(x =>
                x.PlayerId == playerId &&
                x.EventType == "WOM_RANK_MISMATCH_ACTION_APPLIED" &&
                x.CreatedAt >= postedEvent.CreatedAt)
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(ct);

        foreach (var action in actions)
        {
            var actionMetadata = ReadLifecycleMetadata(action.MetadataJson);
            var actionMessageIdText = PickLifecycleValue(actionMetadata, "DiscordMessageId", "ClickedDiscordMessageId");
            if (postedMessageId.HasValue && ulong.TryParse(actionMessageIdText, out var actionMessageId))
            {
                if (actionMessageId == postedMessageId.Value) return true;
                continue;
            }

            var actionRequiredEventIdText = PickLifecycleValue(actionMetadata, "RequiredEventId");
            if (postedRequiredEventId.HasValue && int.TryParse(actionRequiredEventIdText, out var actionRequiredEventId))
            {
                if (actionRequiredEventId == postedRequiredEventId.Value) return true;
                continue;
            }

            return true;
        }

        return false;
    }

    private static async Task<bool> HasWomOnlyActionForPostedEventAsync(
        TrackerDbContext db,
        LifecycleEvent postedEvent,
        CancellationToken ct)
    {
        var postedMessageId = ExtractUlong(postedEvent.MetadataJson, "DiscordMessageId");
        var postedRequiredEventId = ExtractInt(postedEvent.MetadataJson, "RequiredEventId");

        var actions = await db.LifecycleEvents
            .Where(x =>
                x.PlayerId == postedEvent.PlayerId &&
                x.EventType == "WOM_ONLY_ACTION_APPLIED" &&
                x.CreatedAt >= postedEvent.CreatedAt)
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(ct);

        foreach (var action in actions)
        {
            var actionMetadata = ReadLifecycleMetadata(action.MetadataJson);
            var actionMessageIdText = PickLifecycleValue(actionMetadata, "DiscordMessageId", "ClickedDiscordMessageId");
            if (postedMessageId.HasValue && ulong.TryParse(actionMessageIdText, out var actionMessageId))
            {
                if (actionMessageId == postedMessageId.Value) return true;
                continue;
            }

            var actionRequiredEventIdText = PickLifecycleValue(actionMetadata, "RequiredEventId");
            if (postedRequiredEventId.HasValue && int.TryParse(actionRequiredEventIdText, out var actionRequiredEventId))
            {
                if (actionRequiredEventId == postedRequiredEventId.Value) return true;
                continue;
            }
        }

        return false;
    }

    private static async Task<bool> HasOpenWomOnlyRequirementForPostedEventAsync(
        TrackerDbContext db,
        LifecycleEvent postedEvent,
        int? requiredEventId,
        CancellationToken ct)
    {
        if (requiredEventId.HasValue)
        {
            return await db.LifecycleEvents.AnyAsync(x =>
                x.Id == requiredEventId.Value &&
                x.EventType == "WOM_ONLY_ACTION_REQUIRED" &&
                x.Status == "OPEN", ct);
        }

        var postedMetadata = ReadLifecycleMetadata(postedEvent.MetadataJson);
        var postedUsername = PickLifecycleValue(postedMetadata, "Username", "Player");
        if (string.IsNullOrWhiteSpace(postedUsername))
        {
            return false;
        }

        var normalizedPostedUsername = NormalizeUsername(postedUsername);
        var openRequired = await db.LifecycleEvents
            .Where(x => x.EventType == "WOM_ONLY_ACTION_REQUIRED" && x.Status == "OPEN")
            .ToListAsync(ct);
        foreach (var required in openRequired)
        {
            var metadata = ReadLifecycleMetadata(required.MetadataJson);
            var requiredUsername = PickLifecycleValue(metadata, "Username", "Player");
            if (string.IsNullOrWhiteSpace(requiredUsername))
            {
                continue;
            }

            if (string.Equals(
                NormalizeUsername(requiredUsername),
                normalizedPostedUsername,
                StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private async Task EnsureMessageDeleteScheduledOrDeletedAsync(
        TrackerDbContext db,
        int preferredPlayerId,
        ulong channelId,
        ulong messageId,
        string eventType,
        object extraMetadata,
        DateTimeOffset messageCreatedAt,
        CancellationToken ct,
        bool extendExistingSchedule = false)
    {
        var messageIdText = messageId.ToString(CultureInfo.InvariantCulture);
        var deleteRows = await db.LifecycleEvents
            .Where(x =>
            (x.EventType == "PROMOTION_DISCORD_DELETE_SCHEDULED" ||
             x.EventType == "TEMPLE_MISSING_DISCORD_DELETE_SCHEDULED" ||
             x.EventType == "WOM_MISSING_DISCORD_DELETE_SCHEDULED" ||
             x.EventType == "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED") &&
            (x.Status == "OPEN" || x.Status == "DONE" || x.Status == "FAILED") &&
            x.MetadataJson.Contains(messageIdText))
            .ToListAsync(ct);
        // Reconciliation must not bypass a terminal failure or restart a retry
        // loop on every maintenance pass. A failure is not proof of deletion.
        if (deleteRows.Any(x => x.Status == "FAILED" &&
            MetadataUlongEquals(x.MetadataJson, "DiscordMessageId", messageId) &&
            (MetadataStringEquals(x.MetadataJson, "DeletionOutcome", "REJECTED") ||
             MetadataStringEquals(x.MetadataJson, "DeletionOutcome", "EXPIRED") ||
             MetadataStringEquals(x.MetadataJson, "DeletionOutcome", "WOM_ACTION_MISSING"))))
            return;

        var matchingDeleteRows = deleteRows.Where(x =>
            DiscordDeleteScheduleMatcher.MatchesOpenOrCompletedSchedule(x, messageId));
        var hasScheduledDelete = matchingDeleteRows.Any();
        var hasCompletedDelete = matchingDeleteRows.Any(x => x.Status == "DONE");

        if (!hasScheduledDelete)
        {
            var trackedDeleteRows = db.ChangeTracker
                .Entries<LifecycleEvent>()
                .Where(x =>
                    x.State != EntityState.Deleted &&
                    DiscordDeleteScheduleMatcher.MatchesOpenOrCompletedSchedule(x.Entity, messageId))
                .Select(x => x.Entity)
                .ToList();
            hasScheduledDelete = trackedDeleteRows.Count > 0;
            hasCompletedDelete = trackedDeleteRows.Any(x => x.Status == "DONE");
        }

        if (hasCompletedDelete || (hasScheduledDelete && !extendExistingSchedule))
        {
            logger.LogDebug(
                "Skipping Discord delete reconciliation for message {MessageId}; an open or completed delete schedule already exists.",
                messageId);
            return;
        }

        var now = _cleanupClock.GetUtcNow();
        var preferredDeleteAt = messageCreatedAt.AddMinutes(_discordDeleteDelayMinutes);
        var hardDeleteAt = messageCreatedAt.AddMinutes(_discordDeleteHardCapMinutes);
        var dueAt = preferredDeleteAt <= hardDeleteAt ? preferredDeleteAt : hardDeleteAt;

        if (dueAt <= now)
        {
            // An existing job owns the channel retry window and may have
            // been extended by a more recent operator action.
            if (hasScheduledDelete) return;

            var channel = await ResolveMessageChannelAsync(channelId);
            if (channel is not null)
            {
                try
                {
                    await channel.DeleteMessageAsync(messageId);
                    await RecordMessageDeleteResultAsync(
                        db, preferredPlayerId, channelId, messageId, eventType, extraMetadata, "DELETED", ct);
                    return;
                }
                catch (Discord.Net.HttpException ex) when (IsDiscordMessageMissingOrInaccessible(ex))
                {
                    await RecordMessageDeleteResultAsync(
                        db, preferredPlayerId, channelId, messageId, eventType, extraMetadata, ChannelDeleteFailure(ex), ct);
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Failed to immediately delete Discord message {MessageId} in channel {ChannelId}; scheduling retry.",
                        messageId,
                        channelId);
                    // fall through to schedule immediate retry
                }
            }
            else
            {
                logger.LogWarning(
                    "Unable to resolve Discord channel {ChannelId} for due message delete {MessageId}; scheduling retry.",
                    channelId,
                    messageId);
            }
        }

        var ownerId = await ResolveLifecycleOwnerPlayerIdAsync(db, preferredPlayerId, ct);
        if (!ownerId.HasValue) return;

        var scheduleDue = dueAt <= now ? now : dueAt;
        var scheduleHard = hardDeleteAt <= now ? now : hardDeleteAt;
        if (scheduleHard < scheduleDue) scheduleHard = scheduleDue;

        ScheduleChannelMessageDelete(
            db,
            ownerId.Value,
            channelId,
            messageId,
            eventType,
            extraMetadata,
            scheduleDue,
            scheduleHard,
            extendExistingSchedule: extendExistingSchedule);
    }

    private async Task RecordMessageDeleteResultAsync(
        TrackerDbContext db,
        int preferredPlayerId,
        ulong channelId,
        ulong messageId,
        string eventType,
        object extraMetadata,
        string outcome,
        CancellationToken ct)
    {
        var ownerId = await ResolveLifecycleOwnerPlayerIdAsync(db, preferredPlayerId, ct);
        if (!ownerId.HasValue)
        {
            logger.LogWarning(
                "Unable to record Discord delete result for message {MessageId}; no valid player row exists for lifecycle ownership.",
                messageId);
            return;
        }

        var now = _cleanupClock.GetUtcNow();
        var row = new LifecycleEvent
        {
            PlayerId = ownerId.Value,
            EventType = eventType,
            MetadataJson = JsonUtil.Serialize(new
            {
                ChannelId = channelId,
                DiscordMessageId = messageId,
                DeleteAfterUtc = now,
                HardDeleteAfterUtc = now,
                Extra = extraMetadata
            }),
            CreatedAt = now
        };
        FinishDelete(row, outcome);
        db.LifecycleEvents.Add(row);
        await db.SaveChangesAsync(ct);
    }

    private async Task<int?> ResolveLifecycleOwnerPlayerIdAsync(TrackerDbContext db, int preferredPlayerId, CancellationToken ct)
    {
        var preferredExists = await db.Players.AnyAsync(x => x.Id == preferredPlayerId, ct);
        if (preferredExists) return preferredPlayerId;
        var fallback = await db.Players.OrderBy(x => x.Id).Select(x => (int?)x.Id).FirstOrDefaultAsync(ct);
        return fallback;
    }

    private async Task<int?> ResolveSlashCommandOwnerPlayerIdAsync(TrackerDbContext db, SocketSlashCommand command, CancellationToken ct)
    {
        foreach (var target in ExtractSlashCommandPlayerTargets(command.Data.Options))
        {
            var normalized = NormalizeUsername(target);
            if (string.IsNullOrWhiteSpace(normalized)) continue;
            var lowered = normalized.ToLowerInvariant();
            var playerId = await db.Players
                .Where(x => x.Username.ToLower() == lowered)
                .Select(x => (int?)x.Id)
                .FirstOrDefaultAsync(ct);
            if (playerId.HasValue) return playerId;
        }

        return await ResolveLifecycleOwnerPlayerIdAsync(db, 0, ct);
    }

    private static IReadOnlyList<string> ExtractSlashCommandPlayerTargets(IReadOnlyCollection<SocketSlashCommandDataOption> options)
    {
        var targets = new List<string>();
        foreach (var option in options)
        {
            AddSlashCommandPlayerTargets(targets, option);
        }

        return targets
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void AddSlashCommandPlayerTargets(List<string> targets, SocketSlashCommandDataOption option)
    {
        if (IsPlayerTargetOption(option.Name))
        {
            var raw = option.Value?.ToString();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                targets.AddRange(raw.Split(',')
                    .Select(x => x.Trim())
                    .Where(x => !string.IsNullOrWhiteSpace(x)));
            }
        }

        if (option.Options is null) return;
        foreach (var nested in option.Options)
        {
            AddSlashCommandPlayerTargets(targets, nested);
        }
    }

    private static bool IsPlayerTargetOption(string optionName)
    {
        return string.Equals(optionName, "player", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(optionName, "players", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(optionName, "username", StringComparison.OrdinalIgnoreCase);
    }

    private async Task ScheduleInteractionResponseDeleteAsync(SocketSlashCommand command)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var ownerId = await ResolveLifecycleOwnerPlayerIdAsync(db, 0, CancellationToken.None);
        if (!ownerId.HasValue)
        {
            logger.LogWarning("Unable to schedule interaction-response delete for command {CommandName}; no valid player row exists for lifecycle ownership.", command.CommandName);
            return;
        }
        var now = _cleanupClock.GetUtcNow();
        var deleteAfter = now.AddMinutes(Math.Min(_discordDeleteDelayMinutes, _discordDeleteHardCapMinutes));
        var hardDeleteAfter = now.AddMinutes(_discordDeleteHardCapMinutes);
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = ownerId.Value,
            EventType = DiscordScheduledDelete.Original,
            MetadataJson = JsonUtil.Serialize(new
            {
                InteractionId = command.Id,
                ApplicationId = command.ApplicationId,
                InteractionToken = command.Token,
                DeleteAfterUtc = deleteAfter,
                HardDeleteAfterUtc = hardDeleteAfter
            }),
            Status = "OPEN",
            CreatedAt = now
        });
        await db.SaveChangesAsync();
    }

    private async Task ScheduleInteractionFollowupDeleteAsync(SocketMessageComponent component, ulong messageId)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var ownerId = await ResolveLifecycleOwnerPlayerIdAsync(db, 0, CancellationToken.None);
        if (!ownerId.HasValue) return;

        var now = _cleanupClock.GetUtcNow();
        var deleteAfter = now.AddMinutes(Math.Min(_discordDeleteDelayMinutes, _discordDeleteHardCapMinutes));
        var hardDeleteAfter = now.AddMinutes(_discordDeleteHardCapMinutes);

        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = ownerId.Value,
            EventType = DiscordScheduledDelete.Followup,
            MetadataJson = JsonUtil.Serialize(new
            {
                InteractionId = component.Id,
                ApplicationId = component.ApplicationId,
                InteractionToken = component.Token,
                FollowupMessageId = messageId,
                DeleteAfterUtc = deleteAfter,
                HardDeleteAfterUtc = hardDeleteAfter
            }),
            Status = "OPEN",
            CreatedAt = now
        });
        await db.SaveChangesAsync();
    }

    private async Task ScheduleChannelResponseDeleteAsync(ulong channelId, ulong messageId, string reason)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var hasScheduledDelete = await db.LifecycleEvents.AnyAsync(x =>
            (x.EventType == "PROMOTION_DISCORD_DELETE_SCHEDULED" ||
             x.EventType == "TEMPLE_MISSING_DISCORD_DELETE_SCHEDULED" ||
             x.EventType == "WOM_MISSING_DISCORD_DELETE_SCHEDULED" ||
             x.EventType == "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED") &&
            x.Status == "OPEN");
        if (hasScheduledDelete)
        {
            var scheduledRows = await db.LifecycleEvents
                .Where(x =>
                    (x.EventType == "PROMOTION_DISCORD_DELETE_SCHEDULED" ||
                     x.EventType == "TEMPLE_MISSING_DISCORD_DELETE_SCHEDULED" ||
                     x.EventType == "WOM_MISSING_DISCORD_DELETE_SCHEDULED" ||
                     x.EventType == "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED") &&
                    x.Status == "OPEN")
                .ToListAsync();
            hasScheduledDelete = scheduledRows.Any(x => MetadataUlongEquals(x.MetadataJson, "DiscordMessageId", messageId));
        }
        if (hasScheduledDelete) return;

        var ownerId = await ResolveLifecycleOwnerPlayerIdAsync(db, 0, CancellationToken.None);
        if (!ownerId.HasValue)
        {
            logger.LogWarning("Unable to schedule channel-response delete for message {MessageId}; no valid player row exists for lifecycle ownership.", messageId);
            return;
        }

        ScheduleChannelMessageDelete(
            db,
            ownerId.Value,
            channelId,
            messageId,
            "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED",
            new { Reason = reason });
        await db.SaveChangesAsync();
    }

    private async Task ProcessScheduledDeletes(CancellationToken ct)
    {
        if (_client is null) return;
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var scheduled = await db.LifecycleEvents
            .Where(x =>
                (x.EventType == "PROMOTION_DISCORD_DELETE_SCHEDULED" ||
                 x.EventType == "TEMPLE_MISSING_DISCORD_DELETE_SCHEDULED" ||
                 x.EventType == "WOM_MISSING_DISCORD_DELETE_SCHEDULED" ||
                 x.EventType == "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED" ||
                 x.EventType == DiscordScheduledDelete.Original ||
                 x.EventType == DiscordScheduledDelete.Followup) &&
                x.Status == "OPEN")
            .ToListAsync(ct);
        foreach (var row in scheduled)
        {
            ct.ThrowIfCancellationRequested();
            var job = DiscordScheduledDelete.Read(row);
            var now = _cleanupClock.GetUtcNow();
            if (job is null)
            {
                FinishDelete(row, "INVALID");
            }
            else if (job is DiscordScheduledDelete.Interaction timed && now >= timed.ExpiresAt)
            {
                FinishDelete(row, "EXPIRED");
            }
            else if (job.DueAt > now)
            {
                continue;
            }
            else if (job is DiscordScheduledDelete.Interaction interaction)
            {
                await DeleteInteractionAsync(row, interaction, ct);
            }
            else if (job is DiscordScheduledDelete.Channel channel)
            {
                await DeleteChannelMessageAsync(db, row, channel, ct);
            }

            // Don't lose a successful result if the next job is interrupted.
            if (db.Entry(row).State == EntityState.Modified) await db.SaveChangesAsync(ct);
        }
    }

    private async Task DeleteInteractionAsync(
        LifecycleEvent row, DiscordScheduledDelete.Interaction job, CancellationToken ct)
    {
        try
        {
            using var client = httpClientFactory.CreateClient(DiscordInteractionCleanupClient.Name);
            using var request = job.CreateRequest();
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var code = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                FinishDelete(row, "DELETED");
            }
            else if (code == 404)
            {
                FinishDelete(row, "NOT_FOUND");
            }
            else if (code is 408 or 429 or >= 500)
            {
                var retry = response.Headers.RetryAfter;
                var now = _cleanupClock.GetUtcNow();
                var retryAt = retry?.Delta is { } delay && delay < job.ExpiresAt - now
                    ? now + delay
                    : retry?.Date ?? job.ExpiresAt;
                if (retry is not null && retryAt > now)
                {
                    var data = ParseLifecycleMetadataObject(row.MetadataJson);
                    data["RetryAfterUtc"] = retryAt;
                    row.MetadataJson = data.ToJsonString();
                }
                RetryOrExpire(row, job, code);
            }
            else
            {
                FinishDelete(row, "REJECTED", code);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // HTTP exceptions can embed the entire credential-bearing URI.
            RetryOrExpire(row, job);
        }
    }

    private async Task DeleteChannelMessageAsync(
        TrackerDbContext db, LifecycleEvent row, DiscordScheduledDelete.Channel job, CancellationToken ct)
    {
        // Earlier network jobs can leave this queued snapshot stale. A
        // restored card or extended delay must win over the old due time.
        var metadata = row.MetadataJson;
        var entry = db.Entry(row);
        await entry.ReloadAsync(ct);
        if (entry.State == EntityState.Detached || row.Status != "OPEN" || row.MetadataJson != metadata) return;

        if (DiscordDeleteScheduleMatcher.IsCancelled(row))
        {
            row.Status = "DONE";
            return;
        }

        if (DiscordMergeCardRules.IsMissingCardDeleteSchedule(row.EventType) &&
            await ShouldCancelMissingCardDeleteAsync(db, row, ct))
        {
            // An abort or reassignment can release the original missing identity.
            // Keep the message so the posting pass can restore its buttons.
            DiscordDeleteScheduleMatcher.MarkCancelled(row, "missing-card-restored", _cleanupClock.GetUtcNow());
            row.Status = "DONE";
            InvalidateMessagePatchFingerprint(job.MessageId);
            return;
        }

        if (job.RequiresWomAction && !await HasWomOnlyActionForScheduledDeleteAsync(db, row, ct))
        {
            FinishDelete(row, "WOM_ACTION_MISSING");
            return;
        }

        try
        {
            var channel = await ResolveMessageChannelAsync(job.ChannelId);
            if (channel is null)
            {
                RetryChannelDelete(row);
                return;
            }

            await channel.DeleteMessageAsync(job.MessageId, new RequestOptions { CancelToken = ct });
            FinishDelete(row, "DELETED");
        }
        catch (Discord.Net.HttpException ex) when (IsDiscordMessageMissingOrInaccessible(ex))
        {
            FinishDelete(row, ChannelDeleteFailure(ex), (int)ex.HttpCode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            RetryChannelDelete(row);
        }
    }

    private void RetryChannelDelete(LifecycleEvent row)
    {
        // A channel message has no expiring interaction credential. Respect
        // the initial scheduling cap, but let outages recover after that cap
        // without retrying on every post/reconciliation pass.
        var metadata = ParseLifecycleMetadataObject(row.MetadataJson);
        var retryAt = _cleanupClock.GetUtcNow().AddMinutes(1);
        metadata["RetryAfterUtc"] = retryAt;
        row.MetadataJson = metadata.ToJsonString();
        logger.LogWarning("Discord channel cleanup {LifecycleEventId} failed; retry at {RetryAt}.", row.Id, retryAt);
    }

    private static string ChannelDeleteFailure(Discord.Net.HttpException ex) =>
        ex.HttpCode == System.Net.HttpStatusCode.NotFound ||
        ex.DiscordCode is DiscordErrorCode.UnknownMessage or DiscordErrorCode.UnknownChannel
            ? "NOT_FOUND" : "REJECTED";

    private void RetryOrExpire(LifecycleEvent row, DiscordScheduledDelete.Interaction job, int? httpStatus = null)
    {
        if (_cleanupClock.GetUtcNow() >= job.ExpiresAt)
        {
            FinishDelete(row, "EXPIRED", httpStatus);
            return;
        }
        logger.LogWarning(
            "Discord cleanup {LifecycleEventId} failed (HTTP {HttpStatus}); retrying until {Deadline}.",
            row.Id, httpStatus, job.ExpiresAt);
    }

    private void FinishDelete(LifecycleEvent row, string outcome, int? httpStatus = null)
    {
        row.Status = outcome is "DELETED" or "NOT_FOUND" ? "DONE" : "FAILED";
        // Never retain webhook credentials, response text or unparseable input
        // as terminal evidence. Channel coordinates still drive reconciliation.
        var metadata = row.EventType is DiscordScheduledDelete.Original or DiscordScheduledDelete.Followup ||
                       outcome == "INVALID"
            ? new JsonObject()
            : ParseLifecycleMetadataObject(row.MetadataJson);
        if (row.EventType == "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED" && metadata["Extra"] is JsonObject extra &&
            extra["Reason"] is JsonValue reason && reason.TryGetValue<string>(out var label) &&
            label.StartsWith("slash-", StringComparison.Ordinal))
        {
            // Older slash jobs also stored a copy of the outgoing reply.
            extra.Remove("MessageDescription");
        }
        metadata.Remove("RetryAfterUtc");
        metadata["DeletionOutcome"] = outcome;
        if (httpStatus.HasValue) metadata["HttpStatus"] = httpStatus.Value;
        row.MetadataJson = metadata.ToJsonString();
        if (row.Status == "FAILED")
        {
            logger.LogWarning(
                "Discord cleanup {LifecycleEventId} ended with {Outcome} (HTTP {HttpStatus}).",
                row.Id, outcome, httpStatus);
        }
    }

    private async Task<bool> ShouldCancelMissingCardDeleteAsync(
        TrackerDbContext db,
        LifecycleEvent scheduledDelete,
        CancellationToken ct)
    {
        var messageId = ExtractUlong(scheduledDelete.MetadataJson, "DiscordMessageId");
        if (!messageId.HasValue) return false;

        var postedType = scheduledDelete.EventType == "TEMPLE_MISSING_DISCORD_DELETE_SCHEDULED"
            ? "TEMPLE_MISSING_DISCORD_POSTED"
            : "WOM_MISSING_DISCORD_POSTED";
        var postedEvents = await db.LifecycleEvents
            .Where(x => x.EventType == postedType)
            .ToListAsync(ct);
        var posted = postedEvents
            .Where(x => MetadataUlongEquals(x.MetadataJson, "DiscordMessageId", messageId.Value))
            .OrderByDescending(x => x.CreatedAt)
            .FirstOrDefault();
        if (posted is null) return false;

        var player = await db.Players.FirstOrDefaultAsync(x => x.Id == posted.PlayerId, ct);
        if (player is null) return false;

        var requiredType = scheduledDelete.EventType == "TEMPLE_MISSING_DISCORD_DELETE_SCHEDULED"
            ? "TEMPLE_MISSING_ACTION_REQUIRED"
            : "WOM_MISSING_ACTION_REQUIRED";
        var requirementOpen = await db.LifecycleEvents.AnyAsync(x =>
            x.PlayerId == player.Id &&
            x.EventType == requiredType &&
            x.Status == "OPEN", ct);
        if (!requirementOpen) return false;

        var mergeSuppressed = await HasOpenMergePendingForPreviousUsernameAsync(db, player.Username, ct);
        return DiscordMergeCardRules.ShouldRestoreMissingCard(player.Status, requirementOpen, mergeSuppressed);
    }

    private async Task<bool> CancelOpenMissingCardDeleteScheduleAsync(
        TrackerDbContext db,
        LifecycleEvent postedEvent,
        CancellationToken ct)
    {
        var messageId = ExtractUlong(postedEvent.MetadataJson, "DiscordMessageId");
        if (!messageId.HasValue) return false;

        var deleteType = postedEvent.EventType switch
        {
            "TEMPLE_MISSING_DISCORD_POSTED" => "TEMPLE_MISSING_DISCORD_DELETE_SCHEDULED",
            "WOM_MISSING_DISCORD_POSTED" => "WOM_MISSING_DISCORD_DELETE_SCHEDULED",
            _ => null // WOM-only cards have no dedicated missing-card delete schedule.
        };
        var schedules = await db.LifecycleEvents
            .Where(x => (x.EventType == deleteType || x.EventType == "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED") &&
                        x.Status == "OPEN")
            .ToListAsync(ct);
        var cancelled = false;
        foreach (var schedule in schedules.Where(x => MetadataUlongEquals(x.MetadataJson, "DiscordMessageId", messageId.Value)))
        {
            if (schedule.EventType != deleteType &&
                (!LifecycleMetadataMatcher.TryGetStringProperty(schedule.MetadataJson, "Extra", out var extra) ||
                 !MetadataStringEquals(extra, "Reason", "temple-name-change-suppressed-card"))) continue;
            DiscordDeleteScheduleMatcher.MarkCancelled(
                schedule,
                "missing-card-restored",
                DateTimeOffset.UtcNow);
            schedule.Status = "DONE";
            cancelled = true;
        }

        if (cancelled) InvalidateMessagePatchFingerprint(messageId.Value);
        return cancelled;
    }

    private async Task ReconcileCompletedMessageDeletes(CancellationToken ct)
    {
        if (_client is null) return;
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();

        await ReconcileSupersededMergeCardsAsync(db, ct);

        var promotionPosted = await db.LifecycleEvents
            .Where(x => x.EventType == "PROMOTION_DISCORD_POSTED")
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(ct);
        var promotionActions = await db.LifecycleEvents
            .Where(x => x.EventType == "PROMOTION_DISCORD_ACTION_APPLIED")
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(ct);
        foreach (var ev in promotionPosted)
        {
            try
            {
                using var doc = JsonDocument.Parse(ev.MetadataJson);
                if (!doc.RootElement.TryGetProperty("CandidateId", out var candProp)) continue;
                var candidateId = candProp.GetInt32();
                if (!TryReadUlong(doc.RootElement, "ChannelId", out var chId) ||
                    !TryReadUlong(doc.RootElement, "DiscordMessageId", out var msgId)) continue;

                var candidate = await db.PromotionCandidates.FirstOrDefaultAsync(x => x.Id == candidateId, ct);
                if (candidate is null || candidate.Status != PromotionStatus.PENDING)
                {
                    var handledEvent = promotionActions.FirstOrDefault(x =>
                        x.PlayerId == ev.PlayerId &&
                        MetadataIntEquals(x.MetadataJson, "CandidateId", candidateId));
                    var messageCreatedAt = handledEvent?.CreatedAt ?? ev.CreatedAt;

                    await EnsureMessageDeleteScheduledOrDeletedAsync(
                        db,
                        ev.PlayerId,
                        chId,
                        msgId,
                        "PROMOTION_DISCORD_DELETE_SCHEDULED",
                        new { CandidateId = candidateId, Reason = "reconcile-completed-promotion" },
                        messageCreatedAt,
                        ct,
                        extendExistingSchedule: true);
                }
            }
            catch
            {
                // ignore malformed old metadata
            }
        }

        var templePosted = await db.LifecycleEvents
            .Where(x => x.EventType == "TEMPLE_MISSING_DISCORD_POSTED")
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(ct);
        foreach (var ev in templePosted)
        {
            try
            {
                using var doc = JsonDocument.Parse(ev.MetadataJson);
                if (!TryReadUlong(doc.RootElement, "ChannelId", out var chId) ||
                    !TryReadUlong(doc.RootElement, "DiscordMessageId", out var msgId)) continue;

                var player = await db.Players.FirstOrDefaultAsync(x => x.Id == ev.PlayerId, ct);
                var stillNeedsAction = player is not null && player.Status == PlayerStatus.MISSING_PENDING_REVIEW;
                if (stillNeedsAction) continue;

                await EnsureMessageDeleteScheduledOrDeletedAsync(
                    db,
                    ev.PlayerId,
                    chId,
                    msgId,
                    "TEMPLE_MISSING_DISCORD_DELETE_SCHEDULED",
                    new { Reason = "reconcile-completed-temple-missing" },
                    ev.CreatedAt,
                    ct);
            }
            catch
            {
                // ignore malformed old metadata
            }
        }

        var womMissingPosted = await db.LifecycleEvents
            .Where(x => x.EventType == "WOM_MISSING_DISCORD_POSTED")
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(ct);
        foreach (var ev in womMissingPosted)
        {
            try
            {
                using var doc = JsonDocument.Parse(ev.MetadataJson);
                if (!TryReadUlong(doc.RootElement, "ChannelId", out var chId) ||
                    !TryReadUlong(doc.RootElement, "DiscordMessageId", out var msgId)) continue;

                var hasOpenRequired = await db.LifecycleEvents.AnyAsync(x =>
                    x.PlayerId == ev.PlayerId &&
                    x.EventType == "WOM_MISSING_ACTION_REQUIRED" &&
                    x.Status == "OPEN", ct);
                if (hasOpenRequired) continue;

                await EnsureMessageDeleteScheduledOrDeletedAsync(
                    db,
                    ev.PlayerId,
                    chId,
                    msgId,
                    "WOM_MISSING_DISCORD_DELETE_SCHEDULED",
                    new { Reason = "reconcile-completed-wom-missing" },
                    ev.CreatedAt,
                    ct);
            }
            catch
            {
                // ignore malformed old metadata
            }
        }

        var womOnlyPosted = await db.LifecycleEvents
            .Where(x => x.EventType == "WOM_ONLY_DISCORD_POSTED")
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(ct);
        var latestWomOnlyPostIds = womOnlyPosted
            .Select(x => new { EventId = x.Id, RequiredEventId = ExtractInt(x.MetadataJson, "RequiredEventId") })
            .Where(x => x.RequiredEventId.HasValue)
            .GroupBy(x => x.RequiredEventId!.Value)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(x => x.EventId).First().EventId);
        foreach (var ev in womOnlyPosted)
        {
            try
            {
                using var doc = JsonDocument.Parse(ev.MetadataJson);
                if (!TryReadUlong(doc.RootElement, "ChannelId", out var chId) ||
                    !TryReadUlong(doc.RootElement, "DiscordMessageId", out var msgId))
                {
                    continue;
                }

                var requiredEventId = ExtractInt(ev.MetadataJson, "RequiredEventId");
                var isLatestForRequirement = requiredEventId.HasValue &&
                    latestWomOnlyPostIds.TryGetValue(requiredEventId.Value, out var latestPostedId) &&
                    latestPostedId == ev.Id;
                var hasActionApplied = await HasWomOnlyActionForPostedEventAsync(db, ev, ct);
                var hasOpenRequired = await HasOpenWomOnlyRequirementForPostedEventAsync(db, ev, requiredEventId, ct);
                if (!hasActionApplied && hasOpenRequired && isLatestForRequirement)
                {
                    continue;
                }

                var postedMetadata = ReadLifecycleMetadata(ev.MetadataJson);
                var username = PickLifecycleValue(postedMetadata, "Username", "Player") ?? "player";
                var reason = !hasOpenRequired
                    ? "wom-only-requirement-resolved"
                    : isLatestForRequirement
                        ? "wom-only-action-handled"
                        : "wom-only-action-handled-duplicate";

                await EnsureMessageDeleteScheduledOrDeletedAsync(
                    db,
                    ev.PlayerId,
                    chId,
                    msgId,
                    "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED",
                    new { Reason = reason, MessageDescription = $"WOM-only review card for {username}" },
                    ev.CreatedAt,
                    ct);
            }
            catch
            {
                // ignore malformed old metadata
            }
        }

        var womRankMismatchPosted = await db.LifecycleEvents
            .Where(x => x.EventType == "WOM_RANK_MISMATCH_DISCORD_POSTED")
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(ct);
        var latestWomRankMismatchPostIds = womRankMismatchPosted
            .GroupBy(x => x.PlayerId)
            .Select(x => x.OrderByDescending(ev => ev.CreatedAt).ThenByDescending(ev => ev.Id).First().Id)
            .ToHashSet();
        foreach (var ev in womRankMismatchPosted)
        {
            try
            {
                using var doc = JsonDocument.Parse(ev.MetadataJson);
                if (!TryReadUlong(doc.RootElement, "ChannelId", out var chId) ||
                    !TryReadUlong(doc.RootElement, "DiscordMessageId", out var msgId)) continue;

                var player = await db.Players.FirstOrDefaultAsync(x => x.Id == ev.PlayerId, ct);
                if (!latestWomRankMismatchPostIds.Contains(ev.Id))
                {
                    await EnsureMessageDeleteScheduledOrDeletedAsync(
                        db,
                        ev.PlayerId,
                        chId,
                        msgId,
                        "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED",
                        new
                        {
                            Reason = "wom-rank-mismatch-duplicate",
                            MessageDescription = $"WOM rank mismatch alert for {player?.Username ?? "player"}"
                        },
                        ev.CreatedAt,
                        ct);
                    continue;
                }

                var hasOpenMismatch = await db.LifecycleEvents.AnyAsync(x =>
                    x.PlayerId == ev.PlayerId &&
                    x.EventType == "WOM_RANK_MISMATCH_REQUIRED" &&
                    x.Status == "OPEN", ct);
                var isIgnored = await db.LifecycleEvents.AnyAsync(x =>
                    x.PlayerId == ev.PlayerId &&
                    x.EventType == "WOM_RANK_MISMATCH_IGNORED" &&
                    x.Status == "OPEN", ct);
                if (hasOpenMismatch && !isIgnored && player is not null) continue;

                await EnsureMessageDeleteScheduledOrDeletedAsync(
                    db,
                    ev.PlayerId,
                    chId,
                    msgId,
                    "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED",
                    new { Reason = "wom-rank-mismatch-resolved", MessageDescription = "WOM rank mismatch alert" },
                    ev.CreatedAt,
                    ct);
            }
            catch
            {
                // ignore malformed old metadata
            }
        }

        await db.SaveChangesAsync(ct);
    }

    private async Task DeletePostedMessageIfFoundAsync(ulong channelId, ulong messageId)
    {
        var channel = await ResolveMessageChannelAsync(channelId);
        if (channel is null) return;

        try
        {
            var message = await channel.GetMessageAsync(messageId);
            if (message is IUserMessage userMessage)
            {
                await userMessage.DeleteAsync();
            }
        }
        catch (Discord.Net.HttpException ex) when (IsDiscordMessageMissingOrInaccessible(ex))
        {
            // Missing or inaccessible historical messages do not need cleanup rows.
        }
    }

    private async Task UpdatePetHiscoresMessages(CancellationToken ct)
    {
        if (_client is null) return;
        if (_options.PetHiscoresChannelId == 0)
        {
            return;
        }

        var channel = await ResolveMessageChannelAsync(_options.PetHiscoresChannelId);
        if (channel is null) return;

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var ownerId = await db.Players
            .OrderBy(x => x.Id)
            .Select(x => (int?)x.Id)
            .FirstOrDefaultAsync(ct);
        if (!ownerId.HasValue)
        {
            logger.LogInformation("Skipping pet hiscore update because there are no players in database.");
            return;
        }

        var postedEvents = await db.LifecycleEvents
            .Where(x => x.EventType == "PET_HISCORES_DISCORD_POSTED")
            .OrderBy(x => x.CreatedAt)
            .ToListAsync(ct);
        var postedForChannel = postedEvents
            .Where(x => ExtractUlong(x.MetadataJson, "ChannelId") == _options.PetHiscoresChannelId)
            .ToList();

        var bannerState = await GetPetHiscoresBannerStateAsync(db, channel, ct);
        if (bannerState == TrackedMessageState.Missing && postedForChannel.Count > 0)
        {
            foreach (var ev in postedForChannel)
            {
                var msgId = ExtractUlong(ev.MetadataJson, "DiscordMessageId");
                if (msgId.HasValue)
                {
                    try
                    {
                        var existing = await channel.GetMessageAsync(msgId.Value);
                        if (existing is IUserMessage userMessage)
                        {
                            await userMessage.DeleteAsync();
                        }
                    }
                    catch
                    {
                        // ignore and continue cleanup
                    }
                }
            }

            db.LifecycleEvents.RemoveRange(postedForChannel);
            await db.SaveChangesAsync(ct);
            postedForChannel = [];
        }
        else if (bannerState == TrackedMessageState.Unknown)
        {
            logger.LogWarning("Pet hiscore banner state could not be resolved for channel {ChannelId}; skipping cleanup/recreate to avoid duplicates.", _options.PetHiscoresChannelId);
        }

        await EnsurePetHiscoresBannerMessageAsync(db, channel, ownerId.Value, ct);

        var rowsRaw = await db.Players
            .Select(x => new
            {
                x.Username,
                x.StoredPetCount,
                x.ManualPetOverride
            })
            .ToListAsync(ct);

        var rows = rowsRaw
            .Select(x => new
            {
                x.Username,
                Pets = RankRules.EffectivePetCount(x.StoredPetCount, x.ManualPetOverride)
            })
            .Where(x => x.Pets >= 10)
            .OrderByDescending(x => x.Pets)
            .ThenBy(x => x.Username)
            .ToList();

        var pages = BuildPetHiscorePages(rows.Select((x, i) => (Rank: i + 1, x.Username, x.Pets)).ToList());
        var pageFingerprints = pages
            .Select(page => ComputeRenderFingerprint(new { Content = page, Flags = MessageFlags.SuppressEmbeds.ToString() }))
            .ToList();

        if (postedForChannel.Count == 0)
        {
            var ownerPlayerId = await db.Players
                .OrderBy(x => x.Id)
                .Select(x => (int?)x.Id)
                .FirstOrDefaultAsync(ct);
            if (!ownerPlayerId.HasValue)
            {
                logger.LogInformation("Skipping pet hiscore message bootstrap because no players exist yet.");
                return;
            }

            for (var i = 0; i < pages.Count; i++)
            {
                var msg = await channel.SendMessageAsync(pages[i], flags: MessageFlags.SuppressEmbeds);
                db.LifecycleEvents.Add(new LifecycleEvent
                {
                    PlayerId = ownerPlayerId.Value,
                    EventType = "PET_HISCORES_DISCORD_POSTED",
                    MetadataJson = JsonUtil.Serialize(new
                    {
                        ChannelId = _options.PetHiscoresChannelId,
                        DiscordMessageId = msg.Id,
                        Page = i,
                        RenderFingerprint = pageFingerprints[i]
                    }),
                    Status = "DONE",
                    CreatedAt = DateTimeOffset.UtcNow
                });
            }
            await db.SaveChangesAsync(ct);
            return;
        }

        var mapped = postedForChannel
            .Select(x => new
            {
                Event = x,
                Page = ExtractInt(x.MetadataJson, "Page") ?? 0,
                MessageId = ExtractUlong(x.MetadataJson, "DiscordMessageId"),
                RenderFingerprint = ExtractString(x.MetadataJson, "RenderFingerprint")
            })
            .Where(x => x.MessageId.HasValue)
            .GroupBy(x => x.Page)
            .Select(g => g.OrderByDescending(x => x.Event.CreatedAt).First())
            .OrderBy(x => x.Page)
            .ToList();

        if (mapped.Count == 0)
        {
            for (var i = 0; i < pages.Count; i++)
            {
                var msg = await channel.SendMessageAsync(pages[i], flags: MessageFlags.SuppressEmbeds);
                db.LifecycleEvents.Add(new LifecycleEvent
                {
                    PlayerId = ownerId.Value,
                    EventType = "PET_HISCORES_DISCORD_POSTED",
                    MetadataJson = JsonUtil.Serialize(new
                    {
                        ChannelId = _options.PetHiscoresChannelId,
                        DiscordMessageId = msg.Id,
                        Page = i,
                        RenderFingerprint = pageFingerprints[i]
                    }),
                    Status = "DONE",
                    CreatedAt = DateTimeOffset.UtcNow
                });
            }
            await db.SaveChangesAsync(ct);
            return;
        }

        for (var i = 0; i < pages.Count; i++)
        {
            var existing = mapped.FirstOrDefault(x => x.Page == i);
            var pageFingerprint = pageFingerprints[i];
            if (existing is not null && existing.MessageId.HasValue)
            {
                if (string.Equals(existing.RenderFingerprint, pageFingerprint, StringComparison.Ordinal))
                {
                    continue;
                }

                var (messageState, userMessage) = await TryGetTrackedUserMessageAsync(channel, existing.MessageId.Value);
                if (messageState == TrackedMessageState.Found && userMessage is not null)
                {
                    await userMessage.ModifyAsync(p =>
                    {
                        p.Content = pages[i];
                        p.Flags = MessageFlags.SuppressEmbeds;
                    });
                    existing.Event.MetadataJson = JsonUtil.Serialize(new
                    {
                        ChannelId = _options.PetHiscoresChannelId,
                        DiscordMessageId = userMessage.Id,
                        Page = i,
                        RenderFingerprint = pageFingerprint
                    });
                    continue;
                }
                if (messageState == TrackedMessageState.Unknown)
                {
                    logger.LogWarning("Pet hiscore page message lookup was inconclusive for page {Page} in channel {ChannelId}; skipping recreate this cycle to avoid duplicates.", i, _options.PetHiscoresChannelId);
                    continue;
                }
            }

            var newMsg = await channel.SendMessageAsync(pages[i], flags: MessageFlags.SuppressEmbeds);
            db.LifecycleEvents.Add(new LifecycleEvent
            {
                PlayerId = ownerId.Value,
                EventType = "PET_HISCORES_DISCORD_POSTED",
                MetadataJson = JsonUtil.Serialize(new
                {
                    ChannelId = _options.PetHiscoresChannelId,
                    DiscordMessageId = newMsg.Id,
                    Page = i,
                    RenderFingerprint = pageFingerprint
                }),
                Status = "DONE",
                CreatedAt = DateTimeOffset.UtcNow
            });
        }

        if (mapped.Count > pages.Count)
        {
            const string emptyPageContent = "Pet Hiscores\n\nNo entries for this page.";
            var emptyPageFingerprint = ComputeRenderFingerprint(new { Content = emptyPageContent, Flags = MessageFlags.SuppressEmbeds.ToString() });
            for (var i = pages.Count; i < mapped.Count; i++)
            {
                if (string.Equals(mapped[i].RenderFingerprint, emptyPageFingerprint, StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    var msg = await channel.GetMessageAsync(mapped[i].MessageId!.Value);
                    if (msg is IUserMessage userMessage)
                    {
                        await userMessage.ModifyAsync(p =>
                        {
                            p.Content = emptyPageContent;
                            p.Flags = MessageFlags.SuppressEmbeds;
                        });
                        mapped[i].Event.MetadataJson = JsonUtil.Serialize(new
                        {
                            ChannelId = _options.PetHiscoresChannelId,
                            DiscordMessageId = userMessage.Id,
                            Page = mapped[i].Page,
                            RenderFingerprint = emptyPageFingerprint
                        });
                    }
                }
                catch { }
            }
        }

        await db.SaveChangesAsync(ct);
    }

    private async Task<TrackedMessageState> GetPetHiscoresBannerStateAsync(TrackerDbContext db, IMessageChannel channel, CancellationToken ct)
    {
        var bannerEvent = await db.LifecycleEvents
            .Where(x => x.EventType == "PET_HISCORES_BANNER_POSTED")
            .OrderByDescending(x => x.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (bannerEvent is null) return TrackedMessageState.Missing;

        var trackedChannel = ExtractUlong(bannerEvent.MetadataJson, "ChannelId");
        var trackedMessage = ExtractUlong(bannerEvent.MetadataJson, "DiscordMessageId");
        if (trackedChannel != _options.PetHiscoresChannelId || !trackedMessage.HasValue) return TrackedMessageState.Missing;
        var (state, _) = await TryGetTrackedUserMessageAsync(channel, trackedMessage.Value);
        return state;
    }

    private async Task EnsurePetHiscoresBannerMessageAsync(
        TrackerDbContext db,
        IMessageChannel channel,
        int ownerPlayerId,
        CancellationToken ct)
    {
        var bannerEvent = await db.LifecycleEvents
            .Where(x => x.EventType == "PET_HISCORES_BANNER_POSTED")
            .OrderByDescending(x => x.CreatedAt)
            .FirstOrDefaultAsync(ct);

        if (bannerEvent is not null)
        {
            var trackedChannel = ExtractUlong(bannerEvent.MetadataJson, "ChannelId");
            var trackedMessage = ExtractUlong(bannerEvent.MetadataJson, "DiscordMessageId");
            if (trackedChannel == _options.PetHiscoresChannelId && trackedMessage.HasValue)
            {
                var (state, _) = await TryGetTrackedUserMessageAsync(channel, trackedMessage.Value);
                if (state == TrackedMessageState.Found)
                {
                    return;
                }
                if (state == TrackedMessageState.Unknown)
                {
                    logger.LogWarning("Pet hiscore banner lookup was inconclusive for channel {ChannelId}; skipping banner recreate this cycle to avoid duplicates.", _options.PetHiscoresChannelId);
                    return;
                }
            }
        }

        var bannerPath = Path.Combine(AppContext.BaseDirectory, "Assets", "catch_em_all_banner.png");
        if (!File.Exists(bannerPath))
        {
            logger.LogWarning("Pet hiscore banner file not found at {Path}", bannerPath);
            return;
        }

        var posted = await channel.SendFileAsync(bannerPath, text: "");
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = ownerPlayerId,
            EventType = "PET_HISCORES_BANNER_POSTED",
            MetadataJson = JsonUtil.Serialize(new
            {
                ChannelId = _options.PetHiscoresChannelId,
                DiscordMessageId = posted.Id
            }),
            Status = "DONE",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(ct);
    }

    private async Task<(TrackedMessageState State, IUserMessage? Message)> TryGetTrackedUserMessageAsync(IMessageChannel channel, ulong messageId)
    {
        try
        {
            var msg = await channel.GetMessageAsync(messageId);
            if (msg is IUserMessage userMessage) return (TrackedMessageState.Found, userMessage);
            return (TrackedMessageState.Missing, null);
        }
        catch (Discord.Net.HttpException ex) when (IsDiscordMessageMissingOrInaccessible(ex))
        {
            return (TrackedMessageState.Missing, null);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to resolve tracked Discord message {MessageId} in channel {ChannelId}", messageId, _options.PetHiscoresChannelId);
            return (TrackedMessageState.Unknown, null);
        }
    }

    private List<string> BuildPetHiscorePages(List<(int Rank, string Username, int Pets)> entries)
    {
        var pages = new List<string>();
        var intro =
            "Samtliga medlemmar i Swedes med 10+ pets har möjligheten att bli addade till ⁠pet-hiscores. " +
            "Ladda ner pluginen **\"TempleOSRS\"**, kryssa i **\"Collection Log Update Button\"** och **\"Automatically Sync Collection Log\"** - gå sedan in på er collection log och klicka på **\"Temple\"** i det övre högra hörnet. " +
            "Om ni behöver hjälp med detta så pma <@214909384617099264> eller <@193851480422219777>. " +
            "Om du har 30+ pets så har du chansen att få dina pets tillagda på din Templeprofil via Petcord <https://discord.gg/petcord>, Alice (sugarbunny.) är den som lägger till på din profil.\n\n**Pet Leaderboards**\n";
        const string continuedHeader = "";
        if (entries.Count == 0)
        {
            pages.Add($"{intro}> Inga spelare med 10+ pets just nu.");
            return pages;
        }

        const int maxChars = 1800;
        var current = new StringBuilder(intro);
        foreach (var e in entries)
        {
            var prefix = e.Rank switch
            {
                1 => "🥇 ",
                2 => "🥈 ",
                3 => "🥉 ",
                _ => $"{e.Rank}. "
            };
            var line = $"> {prefix}{e.Username} - {e.Pets}\n";
            if (current.Length + line.Length > maxChars)
            {
                pages.Add(current.ToString().TrimEnd());
                current.Clear();
                current.Append(continuedHeader);
            }
            current.Append(line);
        }

        if (current.Length > 0)
        {
            pages.Add(current.ToString().TrimEnd());
        }

        return pages;
    }

    private static int? ExtractInt(string json, string property)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty(property, out var prop)) return null;
            return prop.GetInt32();
        }
        catch
        {
            return null;
        }
    }

    private static List<int> ExtractIntArray(string json, string property)
    {
        var values = new List<int>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty(property, out var prop) || prop.ValueKind != JsonValueKind.Array)
            {
                return values;
            }

            foreach (var item in prop.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var n))
                {
                    values.Add(n);
                    continue;
                }

                if (item.ValueKind == JsonValueKind.String && int.TryParse(item.GetString(), out var parsed))
                {
                    values.Add(parsed);
                }
            }
        }
        catch
        {
            // best effort
        }

        return values.Distinct().OrderBy(x => x).ToList();
    }

    private static string? ExtractString(string json, string property)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty(property, out var prop)) return null;
            return prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    private static ulong? ExtractUlong(string json, string property)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty(property, out var prop)) return null;
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetUInt64(out var n)) return n;
            if (prop.ValueKind == JsonValueKind.String && ulong.TryParse(prop.GetString(), out var s)) return s;
            return null;
        }
        catch
        {
            return null;
        }
    }

    private async Task ReconcileOrphanTrackerCards(CancellationToken ct)
    {
        if (_client is null) return;
        var channel = await ResolveMessageChannelAsync(_options.ChannelId);
        if (channel is null) return;

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();

        var recentLifecycleEvents = await db.LifecycleEvents
            .Where(x =>
                x.EventType.EndsWith("_DISCORD_POSTED") ||
                x.EventType.EndsWith("_DISCORD_DELETE_SCHEDULED") ||
                x.EventType == "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED")
            .OrderByDescending(x => x.CreatedAt)
            .Take(5000)
            .ToListAsync(ct);

        var trackedMessageIds = new HashSet<ulong>();
        foreach (var row in recentLifecycleEvents)
        {
            var msgId = ExtractUlong(row.MetadataJson, "DiscordMessageId");
            if (msgId.HasValue) trackedMessageIds.Add(msgId.Value);
            var followupId = ExtractUlong(row.MetadataJson, "FollowupMessageId");
            if (followupId.HasValue) trackedMessageIds.Add(followupId.Value);
        }

        var graceMinutes = Math.Max(2, configuration.GetValue<int?>("Tracker:DiscordOrphanGraceMinutes") ?? 5);
        var olderThan = DateTimeOffset.UtcNow.AddMinutes(-graceMinutes);

        const int scanLimit = 200;
        var recentMessages = await channel.GetMessagesAsync(limit: scanLimit).FlattenAsync();
        foreach (var message in recentMessages)
        {
            if (ct.IsCancellationRequested) break;
            if (message is not IUserMessage userMessage) continue;
            if (_client.CurrentUser is null || userMessage.Author.Id != _client.CurrentUser.Id) continue;
            if (userMessage.Timestamp >= olderThan) continue;
            if (!IsTrackerCardMessage(userMessage)) continue;
            if (trackedMessageIds.Contains(userMessage.Id)) continue;

            try
            {
                await channel.DeleteMessageAsync(userMessage.Id);
                logger.LogInformation(
                    "Deleted orphan tracker card message {MessageId} in channel {ChannelId}.",
                    userMessage.Id,
                    channel.Id);
            }
            catch (Discord.Net.HttpException ex) when (IsDiscordMessageMissingOrInaccessible(ex))
            {
                // already gone or inaccessible
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Failed deleting orphan tracker card message {MessageId} in channel {ChannelId}.",
                    userMessage.Id,
                    channel.Id);
            }
        }
    }

    private static bool IsTrackerCardMessage(IUserMessage userMessage)
    {
        var components = userMessage.Components;
        if (components is null || components.Count == 0) return false;

        foreach (var component in components)
        {
            var customId = component switch
            {
                ButtonComponent b => b.CustomId,
                SelectMenuComponent s => s.CustomId,
                _ => null
            };
            if (string.IsNullOrWhiteSpace(customId)) continue;

            if (customId.StartsWith("promo:", StringComparison.OrdinalIgnoreCase) ||
                customId.StartsWith("missing:", StringComparison.OrdinalIgnoreCase) ||
                customId.StartsWith("wommissing:", StringComparison.OrdinalIgnoreCase) ||
                customId.StartsWith("womonly:", StringComparison.OrdinalIgnoreCase) ||
                customId.StartsWith("womrank:", StringComparison.OrdinalIgnoreCase) ||
                customId.StartsWith("merge:", StringComparison.OrdinalIgnoreCase) ||
                customId.StartsWith("mergepick:", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasPromotionActionButtons(IUserMessage userMessage)
    {
        var components = userMessage.Components;
        if (components is null || components.Count == 0) return false;

        foreach (var component in components)
        {
            var customId = component switch
            {
                ButtonComponent b => b.CustomId,
                SelectMenuComponent s => s.CustomId,
                _ => null
            };
            if (string.IsNullOrWhiteSpace(customId)) continue;
            if (customId.StartsWith("promo:", StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private async Task<PromotionStatus?> GetCurrentPromotionCandidateStatusAsync(TrackerDbContext db, int candidateId, CancellationToken ct)
    {
        return await db.PromotionCandidates
            .Where(x => x.Id == candidateId)
            .Select(x => (PromotionStatus?)x.Status)
            .FirstOrDefaultAsync(ct);
    }

    private async Task DismissPromotionCandidateAlreadyCurrentRankAsync(
        TrackerDbContext db,
        int playerId,
        int candidateId,
        string playerName,
        string currentRank,
        string candidateNewRank,
        string source,
        CancellationToken ct)
    {
        var candidate = await db.PromotionCandidates.FirstOrDefaultAsync(x => x.Id == candidateId, ct);
        if (candidate is null || candidate.Status != PromotionStatus.PENDING) return;

        candidate.Status = PromotionStatus.DISMISSED;
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = playerId,
            EventType = "PROMOTION_CANDIDATE_ALREADY_CURRENT_RANK",
            MetadataJson = JsonUtil.Serialize(new
            {
                CandidateId = candidateId,
                Username = playerName,
                CurrentRank = currentRank,
                CandidateNewRank = candidateNewRank,
                Source = source
            }),
            Status = "DONE",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(ct);
    }

    private async Task SchedulePromotionCandidateCleanupAsync(
        TrackerDbContext db,
        int playerId,
        int candidateId,
        LifecycleEvent postedEvent,
        ulong? channelId,
        ulong? messageId,
        string reason,
        CancellationToken ct)
    {
        channelId ??= ExtractUlong(postedEvent.MetadataJson, "ChannelId");
        messageId ??= ExtractUlong(postedEvent.MetadataJson, "DiscordMessageId");
        if (!channelId.HasValue || !messageId.HasValue) return;

        var now = DateTimeOffset.UtcNow;
        var hasPendingDiscordRankAction =
            string.Equals(
                PickLifecycleValue(ReadLifecycleMetadata(postedEvent.MetadataJson), "DiscordRankActionAvailable"),
                "true",
                StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(
                PickLifecycleValue(ReadLifecycleMetadata(postedEvent.MetadataJson), "DiscordRankActionCompleted"),
                "true",
                StringComparison.OrdinalIgnoreCase);
        ScheduleChannelMessageDelete(
            db,
            playerId,
            channelId.Value,
            messageId.Value,
            "PROMOTION_DISCORD_DELETE_SCHEDULED",
            new
            {
                CandidateId = candidateId,
                Reason = hasPendingDiscordRankAction
                    ? "promotion-discord-rank-action-pending"
                    : reason
            },
            now.AddMinutes(_discordDeleteDelayMinutes),
            now.AddMinutes(_discordDeleteHardCapMinutes),
            extendExistingSchedule: true);
        await db.SaveChangesAsync(ct);
    }

    private static bool MetadataIntEquals(string json, string property, int expected)
        => LifecycleMetadataMatcher.HasIntProperty(json, property, expected);

    private static bool MetadataUlongEquals(string json, string property, ulong expected)
        => LifecycleMetadataMatcher.HasUlongProperty(json, property, expected);

    private static bool MetadataStringEquals(string json, string property, string expected, StringComparison comparison = StringComparison.OrdinalIgnoreCase)
        => LifecycleMetadataMatcher.HasStringProperty(json, property, expected, comparison);

    private static LifecycleEvent? FindLifecycleEventByDiscordMessageId(IEnumerable<LifecycleEvent> events, ulong messageId)
    {
        return events.FirstOrDefault(x => ExtractUlong(x.MetadataJson, "DiscordMessageId") == messageId);
    }

    private static bool IsPromotionPostedSupersededByMerge(LifecycleEvent postedEvent)
    {
        var metadata = ReadLifecycleMetadata(postedEvent.MetadataJson);
        var value = PickLifecycleValue(metadata, "SupersededByMerge");
        return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPromotionReenableRequested(LifecycleEvent postedEvent)
    {
        var metadata = ReadLifecycleMetadata(postedEvent.MetadataJson);
        return string.Equals(
            PickLifecycleValue(metadata, "ReenableAfterMergeAbort"),
            "true",
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTempleNameChangeConfirmed(Dictionary<string, string> metadata)
    {
        return !string.IsNullOrWhiteSpace(PickLifecycleValue(metadata, "ConfirmedAt"));
    }

    private static bool IsOpenTempleNameChangeForPreviousUsername(IEnumerable<LifecycleEvent> requirements, string username)
    {
        var normalized = NormalizeUsername(username);
        return requirements.Any(x =>
        {
            var metadata = ReadLifecycleMetadata(x.MetadataJson);
            return string.Equals(
                NormalizeUsername(PickLifecycleValue(metadata, "PreviousUsername") ?? ""),
                normalized,
                StringComparison.OrdinalIgnoreCase);
        });
    }

    private static bool IsOpenTempleNameChangeForNewUsername(IEnumerable<LifecycleEvent> requirements, string username)
    {
        var normalized = NormalizeUsername(username);
        return requirements.Any(x =>
        {
            var metadata = ReadLifecycleMetadata(x.MetadataJson);
            return string.Equals(
                NormalizeUsername(PickLifecycleValue(metadata, "NewUsername") ?? ""),
                normalized,
                StringComparison.OrdinalIgnoreCase);
        });
    }

    private static Dictionary<string, string> ReadLifecycleMetadata(string metadataJson)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(metadataJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return values;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                values[prop.Name] = JsonValueToString(prop.Value);
                if (string.Equals(prop.Name, "Options", StringComparison.OrdinalIgnoreCase))
                {
                    AddSlashCommandOptionMetadata(values, prop.Value);
                }
            }
        }
        catch
        {
            // best-effort metadata for Discord display/action handling
        }
        return values;
    }

    private static void AddSlashCommandOptionMetadata(Dictionary<string, string> values, JsonElement options)
    {
        if (options.ValueKind != JsonValueKind.Array) return;

        var index = 0;
        foreach (var option in options.EnumerateArray())
        {
            if (option.ValueKind != JsonValueKind.Object) continue;
            var name = option.TryGetProperty("Name", out var nameProp) ? JsonValueToString(nameProp) : "";
            var value = option.TryGetProperty("Value", out var valueProp) ? JsonValueToString(valueProp) : "";
            if (!string.IsNullOrWhiteSpace(name))
            {
                values[$"Option.{name}"] = value;
            }

            values[$"Option{index}.Name"] = name;
            values[$"Option{index}.Value"] = value;
            index++;

            if (option.TryGetProperty("Options", out var nestedOptions))
            {
                AddSlashCommandOptionMetadata(values, nestedOptions);
            }
        }
    }

    private static string? PickLifecycleValue(Dictionary<string, string> metadata, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (metadata.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }
        return null;
    }

    private static DateTimeOffset? PickLifecycleDateTimeOffset(Dictionary<string, string> metadata, params string[] keys)
    {
        var value = PickLifecycleValue(metadata, keys);
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;
    }

    private static string JsonValueToString(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null => "",
            _ => value.GetRawText()
        };
    }

    private static bool TryReadDateTimeOffset(JsonElement root, string property, out DateTimeOffset value)
    {
        value = default;
        if (!root.TryGetProperty(property, out var prop)) return false;
        if (prop.ValueKind != JsonValueKind.String) return false;
        return DateTimeOffset.TryParse(prop.GetString(), out value);
    }

    private static bool TryReadUlong(JsonElement root, string property, out ulong value)
    {
        value = 0;
        if (!root.TryGetProperty(property, out var prop)) return false;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetUInt64(out var n))
        {
            value = n;
            return true;
        }
        if (prop.ValueKind == JsonValueKind.String && ulong.TryParse(prop.GetString(), out var s))
        {
            value = s;
            return true;
        }
        return false;
    }

    private async Task<HashSet<string>> ReadOpenWomOnlyIgnoredUsernamesAsync(TrackerDbContext db, CancellationToken ct)
    {
        var openIgnores = await db.LifecycleEvents
            .Where(x => x.EventType == "WOM_ONLY_IGNORED" && x.Status == "OPEN")
            .OrderBy(x => x.CreatedAt)
            .ToListAsync(ct);

        var usernames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ignoreEvent in openIgnores)
        {
            var metadata = ReadLifecycleMetadata(ignoreEvent.MetadataJson);
            var username = PickLifecycleValue(metadata, "Username", "Player");
            if (string.IsNullOrWhiteSpace(username))
            {
                ignoreEvent.Status = "DONE";
                continue;
            }

            var normalized = NormalizeUsername(username);
            if (!usernames.Add(normalized))
            {
                ignoreEvent.Status = "DONE";
            }
        }

        return usernames;
    }

    private async Task<bool> IsStillLiveWomOnlyRequirementAsync(
        TrackerDbContext db,
        IWiseOldManClient wiseOldManClient,
        LifecycleEvent requiredEvent,
        string normalizedUsername,
        string actualWomRole,
        CancellationToken ct)
    {
        var lowerUsername = normalizedUsername.ToLowerInvariant();
        var existsInDatabase = await db.Players.AnyAsync(
            x => x.Username.ToLower() == lowerUsername &&
                 x.Status != PlayerStatus.REMOVED_CONFIRMED,
            ct);
        if (existsInDatabase)
        {
            await CloseStaleWomOnlyRequirementAsync(
                db,
                requiredEvent,
                normalizedUsername,
                actualWomRole,
                "database",
                "Present",
                "Player already exists in tracker database.",
                ct);
            return false;
        }

        var isInWom = await wiseOldManClient.IsMemberForReconciliationAsync(normalizedUsername, ct);
        if (!isInWom)
        {
            await CloseStaleWomOnlyRequirementAsync(
                db,
                requiredEvent,
                normalizedUsername,
                actualWomRole,
                "wom",
                "Missing",
                "Player is no longer present in Wise Old Man.",
                ct);
            return false;
        }

        var templeGroupId = TempleRoster.GetGroupId(configuration);
        var isInTemple = await IsPlayerInTempleGroupAsync(normalizedUsername, templeGroupId, ct);
        if (isInTemple is true)
        {
            await CloseStaleWomOnlyRequirementAsync(
                db,
                requiredEvent,
                normalizedUsername,
                actualWomRole,
                "temple",
                "Present",
                "Player is already present in Temple.",
                ct);
            return false;
        }

        return true;
    }

    private static async Task CloseStaleWomOnlyRequirementAsync(
        TrackerDbContext db,
        LifecycleEvent requiredEvent,
        string normalizedUsername,
        string actualWomRole,
        string liveSource,
        string liveState,
        string reason,
        CancellationToken ct)
    {
        requiredEvent.Status = "DONE";
        await CloseOpenWomOnlyRequiredEventsAsync(db, normalizedUsername);
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = requiredEvent.PlayerId,
            EventType = "WOM_ONLY_SUPPRESSED_BY_LIVE_CHECK",
            MetadataJson = JsonUtil.Serialize(new
            {
                Username = normalizedUsername,
                ActualWomRole = actualWomRole,
                Source = "discord-post-guard",
                LiveSource = liveSource,
                LiveState = liveState,
                Reason = reason
            }),
            Status = "DONE",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(ct);
    }

    private static async Task CloseOpenWomOnlyRequiredEventsAsync(
        TrackerDbContext db, string normalizedUsername, int[]? reviewedIds = null)
    {
        var openRequired = await db.LifecycleEvents
            .Where(x => x.EventType == "WOM_ONLY_ACTION_REQUIRED" && x.Status == "OPEN")
            .ToListAsync();
        foreach (var requiredEvent in openRequired)
        {
            if (reviewedIds is not null && !reviewedIds.Contains(requiredEvent.Id)) continue;
            var metadata = ReadLifecycleMetadata(requiredEvent.MetadataJson);
            var username = PickLifecycleValue(metadata, "Username", "Player");
            if (string.IsNullOrWhiteSpace(username)) continue;
            if (!string.Equals(NormalizeUsername(username), normalizedUsername, StringComparison.OrdinalIgnoreCase)) continue;
            requiredEvent.Status = "DONE";
        }
    }

    private static async Task EnsureOpenWomOnlyIgnoredEventAsync(
        TrackerDbContext db,
        int playerId,
        string normalizedUsername,
        string actualWomRole)
    {
        var openIgnores = await db.LifecycleEvents
            .Where(x => x.EventType == "WOM_ONLY_IGNORED" && x.Status == "OPEN")
            .ToListAsync();

        foreach (var existingIgnore in openIgnores)
        {
            var existingMetadata = ReadLifecycleMetadata(existingIgnore.MetadataJson);
            var existingUsername = PickLifecycleValue(existingMetadata, "Username", "Player");
            if (string.IsNullOrWhiteSpace(existingUsername)) continue;
            if (!string.Equals(NormalizeUsername(existingUsername), normalizedUsername, StringComparison.OrdinalIgnoreCase)) continue;

            existingIgnore.PlayerId = playerId;
            existingIgnore.MetadataJson = JsonUtil.Serialize(new
            {
                Username = normalizedUsername,
                ActualWomRole = actualWomRole,
                Source = "discord"
            });
            return;
        }

        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = playerId,
            EventType = "WOM_ONLY_IGNORED",
            MetadataJson = JsonUtil.Serialize(new
            {
                Username = normalizedUsername,
                ActualWomRole = actualWomRole,
                Source = "discord"
            }),
            Status = "OPEN",
            CreatedAt = DateTimeOffset.UtcNow
        });
    }

    private async Task ProcessMessageActionUpdates(CancellationToken ct)
    {
        if (_client is null) return;
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();

        var updates = await db.LifecycleEvents
            .Where(x => x.EventType == "PROMOTION_DISCORD_ACTION_APPLIED" && x.Status == "OPEN")
            .OrderBy(x => x.CreatedAt)
            .ToListAsync(ct);
        if (updates.Count == 0) return;

        var posted = await db.LifecycleEvents
            .Where(x => x.EventType == "PROMOTION_DISCORD_POSTED" || x.EventType == "MERGE_ACTION_APPLIED")
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .ToListAsync(ct);

        foreach (var u in updates)
        {
            try
            {
                using var ud = JsonDocument.Parse(u.MetadataJson);
                if (!ud.RootElement.TryGetProperty("CandidateId", out var candProp)) { u.Status = "DONE"; continue; }
                var candidateId = candProp.GetInt32();
                var action = ud.RootElement.TryGetProperty("Action", out var a) ? a.GetString() ?? "unknown" : "unknown";
                var handledBy = ud.RootElement.TryGetProperty("HandledBy", out var h) ? h.GetString() ?? "web-admin" : "web-admin";
                var source = ud.RootElement.TryGetProperty("Source", out var s) ? s.GetString() ?? "web" : "web";

                var candidate = await db.PromotionCandidates.AsNoTracking().Include(x => x.Player)
                    .SingleOrDefaultAsync(x => x.Id == candidateId, ct);
                var candidatePostedEvents = CurrentPromotionPosts(posted, u.PlayerId, candidate?.Player.Username)
                    .Where(x => MetadataIntEquals(x.MetadataJson, "CandidateId", candidateId))
                    .ToList();

                var postEvent = candidatePostedEvents.FirstOrDefault(x => !IsPromotionPostedSupersededByMerge(x));
                postEvent ??= candidatePostedEvents.FirstOrDefault();
                if (postEvent is null) { u.Status = "DONE"; continue; }

                MessageComponent? controls = null;
                string? hint = null;
                if (string.Equals(action, "approve", StringComparison.OrdinalIgnoreCase) && candidate is not null)
                {
                    // Resolve against fresh evidence. Serialize initialization with
                    // selection/confirmation; never write a pre-lookup snapshot over them.
                    await using var tx = await ReviewCases.LockAsync(db, ct, u.PlayerId);
                    await db.Entry(postEvent).ReloadAsync(ct);
                    if (postEvent.PlayerId != u.PlayerId || db.Entry(postEvent).State == EntityState.Detached)
                    {
                        u.Status = "DONE";
                        continue;
                    }
                    if (MetadataStringEquals(postEvent.MetadataJson, "DiscordRankActionCompleted", "true"))
                        hint = ExtractString(postEvent.MetadataJson, "DiscordRankActionDetails") ?? "Discord role action already handled.";
                    else
                    {
                        (hint, controls) = await PromotionRankOfferAsync(db, candidate, postEvent, u.Id);
                        await db.SaveChangesAsync(ct);
                    }
                    if (tx is not null) await tx.CommitAsync(ct);
                }

                using var postDoc = JsonDocument.Parse(postEvent.MetadataJson);
                if (!postDoc.RootElement.TryGetProperty("ChannelId", out var channelIdProp) ||
                    !postDoc.RootElement.TryGetProperty("DiscordMessageId", out var messageIdProp))
                {
                    u.Status = "DONE";
                    continue;
                }

                var channelId = channelIdProp.GetUInt64();
                var messageId = messageIdProp.GetUInt64();
                var receipt = postEvent.MetadataJson;
                var approval = u.MetadataJson;
                var version = candidate is null ? null : PromotionRankVersion(candidate, candidate.Player.Username, postEvent);

                // Do not hold player locks across message reads or edits. A private
                // choice (or confirmation) can win either race. Leave this update
                // OPEN to render the winner instead of completing a stale patch.
                async Task<bool> StillCurrentAsync()
                {
                    if (!string.Equals(action, "approve", StringComparison.OrdinalIgnoreCase)) return true;
                    if (!await db.LifecycleEvents.AsNoTracking().AnyAsync(x => x.Id == u.Id && x.Status == "OPEN" &&
                            x.PlayerId == u.PlayerId && x.MetadataJson == approval, ct)) return false;
                    if (controls is null)
                        return await db.LifecycleEvents.AsNoTracking().AnyAsync(x => x.Id == postEvent.Id &&
                            x.PlayerId == u.PlayerId && x.MetadataJson == receipt, ct);
                    var current = await ReadPromotionRankActionAsync(db, candidateId, version, channelId, messageId);
                    return current?.Post.Id == postEvent.Id && current.Post.MetadataJson == receipt;
                }

                var channel = await ResolveMessageChannelAsync(channelId);
                if (channel is null) { u.Status = "DONE"; continue; }
                var msg = await channel.GetMessageAsync(messageId);
                var deleteNow = DateTimeOffset.UtcNow;
                ScheduleChannelMessageDelete(
                    db,
                    u.PlayerId,
                    channelId,
                    messageId,
                    "PROMOTION_DISCORD_DELETE_SCHEDULED",
                    new
                    {
                        CandidateId = candidateId,
                        Reason = controls is not null
                            ? "promotion-action-handled-discord-rank-pending"
                            : "promotion-action-handled-web"
                    },
                    deleteNow.AddMinutes(_discordDeleteDelayMinutes),
                    deleteNow.AddMinutes(_discordDeleteHardCapMinutes),
                    extendExistingSchedule: true);
                if (msg is IUserMessage userMessage)
                {
                    var handled = $"Handled by {handledBy} ({action}) via {source}";
                    if (hint is not null) handled += ". " + hint;
                    else if (action == "approve") handled += ". " + StaleDiscordRank;
                    var components = controls ?? new ComponentBuilder().Build();
                    if (!await StillCurrentAsync()) continue;
                    try
                    {
                        await userMessage.ModifyAsync(props =>
                        {
                            props.Components = components;
                            props.Embed = HandledPromotionEmbed(userMessage.Embeds.FirstOrDefault(), handled, action);
                        });
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Promotion action message update timed out for lifecycle event {LifecycleEventId}; delete is still scheduled.", u.Id);
                    }
                }

                if (await StillCurrentAsync()) u.Status = "DONE";
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Retrying promotion Discord action update later for lifecycle event {LifecycleEventId}.", u.Id);
            }
        }

        await db.SaveChangesAsync(ct);
    }

    private async Task PostTempleMissingActionMessages(CancellationToken ct)
    {
        if (_client is null) return;
        var channel = await ResolveMessageChannelAsync(_options.ChannelId);
        if (channel is null) return;

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var wiseOldManClient = scope.ServiceProvider.GetRequiredService<IWiseOldManClient>();
        var openTempleNameChanges = await db.LifecycleEvents
            .Where(x => x.EventType == TempleNameChangeReviewEventTypes.Required && x.Status == "OPEN")
            .ToListAsync(ct);

        // Self-heal: ensure every missing player has an actionable lifecycle event.
        var missingPlayers = await db.Players
            .Where(x => x.Status == PlayerStatus.MISSING_PENDING_REVIEW)
            .Select(x => new { x.Id, x.Username, x.LastSeen })
            .ToListAsync(ct);
        var templeGroupIdForSelfHeal = TempleRoster.GetGroupId(configuration);
        var observed = missingPlayers.Count == 0 ? null : await ReviewCases.ReadAsync(db, ct);
        TempleRosterLookupResult? freshTemple = null;
        foreach (var mp in missingPlayers)
        {
            if (ReviewCases.AwaitingTempleHandoff(openTempleNameChanges, mp.Id, mp.Username)) continue;
            if (await HasOpenMergePendingForPreviousUsernameAsync(db, mp.Username, ct))
            {
                // The old identity remains missing evidence, but the pending
                // merge controls the decision. Do not close and recreate the
                // requirements on the next tracker sync.
                continue;
            }
            if (observed?.Get(mp.Id) is not { TempleRequiredId: null } review || review.Player.Username != mp.Username ||
                !MissingReviewLifecycle.HasSingleOwner(observed, review)) continue;
            if (await IsPlayerInTempleGroupAsync(mp.Username, templeGroupIdForSelfHeal, ct) is not false) continue;

            freshTemple ??= await FetchTempleGroupUsernamesAsync(templeGroupIdForSelfHeal, ct);
            if (freshTemple.Succeeded && !freshTemple.Usernames.Contains(NormalizeUsername(mp.Username)))
                await RepairMissingRequirementAsync(db, review, "TEMPLE_MISSING_ACTION_REQUIRED", ct, mp.LastSeen);
        }

        var pending = await db.LifecycleEvents
            .Where(x => x.EventType == "TEMPLE_MISSING_ACTION_REQUIRED" && x.Status == "OPEN")
            .OrderBy(x => x.CreatedAt)
            .ToListAsync(ct);
        logger.LogInformation("Temple missing action scan found {PendingCount} pending lifecycle events.", pending.Count);
        if (pending.Count == 0) return;

        var cases = await ReviewCases.ReadAsync(db, ct);
        foreach (var ev in pending)
        {
            await db.Entry(ev).ReloadAsync(ct);
            if (ev.Status != "OPEN") continue;

            var player = await db.Players.FirstOrDefaultAsync(x => x.Id == ev.PlayerId, ct);
            if (player is null)
            {
                ev.Status = "DONE";
                continue;
            }
            var review = cases.Get(player.Id);
            if (review?.TempleRequiredId != ev.Id || review.Player.Username != player.Username) continue;
            if (IsOpenTempleNameChangeForPreviousUsername(openTempleNameChanges, player.Username))
            {
                continue;
            }
            if (await HasOpenMergePendingForPreviousUsernameAsync(db, player.Username, ct))
            {
                // Leave the requirement OPEN as suppressed evidence. The
                // merge transition will resolve it; closing it here would
                // make the tracker recreate it on the next roster sync.
                continue;
            }
            if (player.Status != PlayerStatus.MISSING_PENDING_REVIEW)
            {
                // Missing evidence can remain for audit purposes, but cards
                // must not be restored for an active or removed identity.
                continue;
            }

            var womGroupId = configuration.GetValue<int?>("WiseOldMan:GroupId") ?? 0;
            var womAdded = await IsPlayerInWiseOldManGroupAsync(
                wiseOldManClient,
                player.Username,
                womGroupId,
                ct);
            var discordGuess = await GuessDiscordMemberForPlayerAsync(db, player.Id, player.Username, ct);

            var pets = RankRules.EffectivePetCount(player.StoredPetCount, player.ManualPetOverride);
            var embedBuilder = new EmbedBuilder()
                .WithTitle("Temple Membership Missing")
                .WithColor(new Color(245, 158, 11))
                .AddField("Player", player.Username, true)
                .AddField("Current Rank", player.CurrentRank, true)
                .AddField("Status", player.Status.ToString(), true)
                .AddField("Temple", "Missing", true)
                .AddField("WiseOldMan", FormatWomMembership(womAdded), true)
                .AddField("Pets", pets > 0 ? pets.ToString() : "N/A", true);
            var changedName = await ReadChangedNameAsync(db, player, ct);
            AddChangedNameField(embedBuilder, changedName);
            AddDiscordGuessField(embedBuilder, "Player", discordGuess);
            var embed = embedBuilder
                .AddField("Last Synced (Swedish Time)", FormatSwedishTime(player.LastSynced), false)
                .Build();
            var renderFingerprint = ComputeRenderFingerprint(new
            {
                Type = "temple-missing-card",
                EventId = ev.Id,
                ReviewVersion = review.Version,
                PlayerId = player.Id,
                player.Username,
                player.CurrentRank,
                PlayerStatus = player.Status.ToString(),
                Temple = "Missing",
                Wom = FormatWomMembership(womAdded),
                ChangedName = changedName,
                DiscordGuess = FormatDiscordGuessForFingerprint(discordGuess),
                Pets = pets,
                LastSynced = FormatSwedishTime(player.LastSynced)
            });

            var buttons = new ComponentBuilder();
            if (changedName is null) buttons.WithButton("Add back to Temple", $"missing:add:{player.Id}:{review.Version}", ButtonStyle.Success);
            buttons
                .WithButton("Review rename", $"missingrename:choose:{player.Id}:{review.Version}", ButtonStyle.Primary)
                .WithButton("Remove from WOM (keep history)", $"missing:remove:{player.Id}:{review.Version}", ButtonStyle.Danger);

            var postedEvent = await db.LifecycleEvents
                .Where(x => x.EventType == "TEMPLE_MISSING_DISCORD_POSTED" && x.PlayerId == ev.PlayerId)
                .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
                .FirstOrDefaultAsync(ct);
            if (postedEvent is not null && !WasRequeued(postedEvent))
            {
                await CancelOpenMissingCardDeleteScheduleAsync(db, postedEvent, ct);
                var lookupKey = $"temple-missing:{ev.Id}";
                if (IsLookupBackoffActive(lookupKey)) continue;
                var (lookupState, liveDiscordMessage, channelId, messageId) = await TryGetPostedUserMessageAsync(postedEvent, lookupKey, requireConfirmedMissing: true);
                if (lookupState == PostedMessageLookupState.Unknown)
                {
                    SetLookupBackoff(lookupKey);
                    continue;
                }
                if (lookupState == PostedMessageLookupState.Malformed)
                {
                    postedEvent.Status = "DONE";
                    continue;
                }
                if (lookupState == PostedMessageLookupState.Missing)
                {
                    await RecordMissingTrackedMessageEventAsync(
                        db,
                        ev.PlayerId,
                        "temple-missing",
                        postedEvent.Id,
                        ev.Id,
                        channelId,
                        messageId,
                        "post-temple-missing",
                        ct);
                }
                if (lookupState == PostedMessageLookupState.Found && liveDiscordMessage is not null)
                {
                    var (valid, activation) = await LockActivationAsync(db, ev, postedEvent, ct);
                    await using var patch = activation;
                    if (!valid || !await CanActivateAsync(db, ev, postedEvent, liveDiscordMessage, player.Username, ct, review)) continue;
                    if (!MetadataStringEquals(postedEvent.MetadataJson, "RefreshRequested", "true") &&
                        ShouldSkipMessagePatch(liveDiscordMessage.Id, renderFingerprint))
                    {
                        continue;
                    }
                    await liveDiscordMessage.ModifyAsync(props =>
                    {
                        props.Embed = embed;
                        props.Components = buttons.Build();
                    });
                    RecordMessagePatched(liveDiscordMessage.Id, renderFingerprint);
                    postedEvent.MetadataJson = JsonUtil.Serialize(new
                    {
                        Player = player.Username,
                        RequiredEventId = ev.Id,
                        ReviewVersion = review.Version,
                        ChannelId = liveDiscordMessage.Channel.Id,
                        DiscordMessageId = liveDiscordMessage.Id,
                        RenderFingerprint = renderFingerprint
                    });
                    if (patch is not null)
                    {
                        await db.SaveChangesAsync(ct);
                        await patch.CommitAsync(ct);
                    }
                    continue;
                }
            }

            if (postedEvent is not null && !IsRecoveryChannel(channel, _options.ChannelId)) continue;
            var lease = await TryAcquirePostLeaseAsync(db, ev.PlayerId, $"temple-missing:{ev.Id}", ct);
            if (lease is null) continue;
            var finalizing = false;
            try
            {
                var (current, transaction) = await LockReviewSlotAsync(db, ev, "TEMPLE_MISSING_DISCORD_POSTED", postedEvent, ct);
                await using var tx = transaction;
                if (!current || !await review.IsCurrentAsync(db, ct)) continue;

                // Preserve the usual initial card. During replacement, do
                // not expose a second copy of this version before commit.
                var msg = await channel.SendMessageAsync(embed: embed,
                    components: postedEvent is null ? buttons.Build() : null);
                finalizing = true;
                db.LifecycleEvents.Add(new LifecycleEvent
                {
                    PlayerId = player.Id,
                    EventType = "TEMPLE_MISSING_DISCORD_POSTED",
                    MetadataJson = JsonUtil.Serialize(new
                    {
                        Player = player.Username, RequiredEventId = ev.Id, ReviewVersion = review.Version,
                        ChannelId = _options.ChannelId, DiscordMessageId = msg.Id, RenderFingerprint = renderFingerprint
                    }),
                    Status = "DONE", CreatedAt = DateTimeOffset.UtcNow
                });
                lease.Status = "DONE";
                await db.SaveChangesAsync(ct);
                if (tx is not null) await tx.CommitAsync(ct);
                if (postedEvent is not null)
                    await msg.ModifyAsync(props => props.Components = buttons.Build());
                RecordMessagePatched(msg.Id, renderFingerprint);
            }
            finally
            {
                // Do not replay a failed receipt save outside its transaction.
                if (!finalizing)
                {
                    lease.Status = "DONE";
                    await db.SaveChangesAsync(ct);
                }
            }
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task PostWomMissingActionMessages(CancellationToken ct)
    {
        if (_client is null) return;
        var channel = await ResolveMessageChannelAsync(_options.ChannelId);
        if (channel is null) return;

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var wiseOldManClient = scope.ServiceProvider.GetRequiredService<IWiseOldManClient>();
        var openTempleNameChanges = await db.LifecycleEvents
            .Where(x => x.EventType == TempleNameChangeReviewEventTypes.Required && x.Status == "OPEN")
            .ToListAsync(ct);

        // Self-heal: ensure WOM-missing players have actionable events.
        var staleListNames = await ReadStaleWomListNamesAsync(db, ct);
        var templeGroupIdForSelfHeal = TempleRoster.GetGroupId(configuration);
        var missingPlayers = await db.Players
            .Where(x => x.Status == PlayerStatus.MISSING_PENDING_REVIEW)
            .Select(x => new { x.Id, x.Username })
            .ToListAsync(ct);
        var observed = missingPlayers.Count == 0 ? null : await ReviewCases.ReadAsync(db, ct);
        // Cached reads can nominate a repair/recovery, never authorize one.
        // All subjects and versions above predate this scan's first provider
        // read. Refresh each provider at most once for the whole decision batch.
        TempleRosterLookupResult? freshTemple = null;
        IReadOnlyDictionary<string, string>? freshWom = null;
        async Task<(bool? Temple, bool? Wom)> ConfirmAsync(string username)
        {
            if (freshTemple is null)
            {
                freshTemple = await FetchTempleGroupUsernamesAsync(templeGroupIdForSelfHeal, ct);
                if (freshTemple.Succeeded)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    try { freshWom = await wiseOldManClient.GetMemberRolesFreshAsync(timeout.Token); }
                    catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or
                        OperationCanceledException or WiseOldManRateLimitException or InvalidOperationException or NotSupportedException)
                    {
                        logger.LogDebug("Fresh WOM roster unavailable. Missing-member decisions deferred.");
                    }
                }
            }
            if (!freshTemple.Succeeded || freshWom is null) return (null, null);
            return (freshTemple.Usernames.Contains(NormalizeUsername(username)),
                MissingReviewLifecycle.WomMembership(freshWom, username));
        }

        foreach (var mp in missingPlayers)
        {
            if (ReviewCases.AwaitingTempleHandoff(openTempleNameChanges, mp.Id, mp.Username)) continue;
            if (await HasOpenMergePendingForPreviousUsernameAsync(db, mp.Username, ct))
            {
                continue;
            }

            var inTemple = await IsPlayerInTempleGroupAsync(mp.Username, templeGroupIdForSelfHeal, ct);
            if (inTemple is not true) continue;
            var inWom = await wiseOldManClient.IsMemberForReconciliationAsync(mp.Username, ct);
            if (inWom) continue;

            if (observed?.Get(mp.Id) is { WomRequiredId: null } review && review.Player.Username == mp.Username &&
                MissingReviewLifecycle.HasSingleOwner(observed, review) && await ConfirmAsync(mp.Username) is (true, false))
                await RepairMissingRequirementAsync(db, review, "WOM_MISSING_ACTION_REQUIRED", ct);
        }

        var pending = await db.LifecycleEvents
            .Where(x => x.EventType == "WOM_MISSING_ACTION_REQUIRED" && x.Status == "OPEN")
            .OrderBy(x => x.CreatedAt)
            .ToListAsync(ct);
        if (pending.Count == 0) return;

        var cases = await ReviewCases.ReadAsync(db, ct);
        foreach (var ev in pending)
        {
            await db.Entry(ev).ReloadAsync(ct);
            if (ev.Status != "OPEN") continue;

            var player = await db.Players.FirstOrDefaultAsync(x => x.Id == ev.PlayerId, ct);
            if (player is null)
            {
                ev.Status = "DONE";
                continue;
            }
            var review = cases.Get(player.Id);
            if (review?.WomRequiredId != ev.Id || review.Player.Username != player.Username) continue;
            // An old Always Included list removed them. The list message explains the fix.
            if (staleListNames.Any(x => WomNameChanges.SameName(x.New, player.Username))) continue;
            if (await HasOpenMergePendingForPreviousUsernameAsync(db, player.Username, ct))
            {
                continue;
            }
            if (IsOpenTempleNameChangeForPreviousUsername(openTempleNameChanges, player.Username))
            {
                continue;
            }
            if (player.Status != PlayerStatus.MISSING_PENDING_REVIEW)
            {
                continue;
            }

            var templeGroupId = TempleRoster.GetGroupId(configuration);
            var templeAdded = await IsPlayerInTempleGroupAsync(player.Username, templeGroupId, ct);
            if (templeAdded is null)
            {
                // An unavailable Temple roster cannot prove that the WOM
                // requirement is resolved or that the player is active again.
                continue;
            }
            var womAdded = await wiseOldManClient.IsMemberForReconciliationAsync(player.Username, ct);
            if (womAdded)
            {
                // The reload can see a later episode that did not exist during
                // self-heal. Never apply this batch's observations to that row.
                var original = observed?.Get(player.Id);
                if (original is null || !original.Matches(review.Version) ||
                    !MissingReviewLifecycle.HasSingleOwner(observed!, original)) continue;
                if (await ConfirmAsync(player.Username) is (bool presentInTemple, true))
                    await ResolveWomLiveCheckAsync(original, presentInTemple, ct);
                continue;
            }
            var discordGuess = await GuessDiscordMemberForPlayerAsync(db, player.Id, player.Username, ct);

            var pets = RankRules.EffectivePetCount(player.StoredPetCount, player.ManualPetOverride);
            var embedBuilder = new EmbedBuilder()
                .WithTitle("WiseOldMan Membership Missing")
                .WithColor(new Color(249, 115, 22))
                .AddField("Player", player.Username, true)
                .AddField("Current Rank", player.CurrentRank, true)
                .AddField("Status", player.Status.ToString(), true)
                .AddField("Temple", templeAdded is true ? "Added" : "Missing", true)
                .AddField("WiseOldMan", "Missing", true)
                .AddField("Pets", pets > 0 ? pets.ToString() : "N/A", true);
            var changedName = await ReadChangedNameAsync(db, player, ct);
            AddChangedNameField(embedBuilder, changedName);
            AddDiscordGuessField(embedBuilder, "Player", discordGuess);
            var embed = embedBuilder
                .AddField("Last Synced (Swedish Time)", FormatSwedishTime(player.LastSynced), false)
                .Build();
            var renderFingerprint = ComputeRenderFingerprint(new
            {
                Type = "wom-missing-card",
                EventId = ev.Id,
                ReviewVersion = review.Version,
                PlayerId = player.Id,
                player.Username,
                player.CurrentRank,
                PlayerStatus = player.Status.ToString(),
                Temple = templeAdded is true ? "Added" : "Missing",
                Wom = "Missing",
                ChangedName = changedName,
                DiscordGuess = FormatDiscordGuessForFingerprint(discordGuess),
                Pets = pets,
                LastSynced = FormatSwedishTime(player.LastSynced)
            });

            var buttons = new ComponentBuilder();
            if (changedName is null) buttons.WithButton("Reinstate in WiseOldMan", $"wommissing:reinstate:{player.Id}:{review.Version}", ButtonStyle.Success);
            buttons
                .WithButton("Review rename", $"missingrename:choose:{player.Id}:{review.Version}", ButtonStyle.Primary)
                .WithButton("Remove from Temple (keep history)", $"wommissing:remove:{player.Id}:{review.Version}", ButtonStyle.Danger);

            var postedEvent = await db.LifecycleEvents
                .Where(x => x.EventType == "WOM_MISSING_DISCORD_POSTED" && x.PlayerId == ev.PlayerId)
                .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
                .FirstOrDefaultAsync(ct);
            if (postedEvent is not null && !WasRequeued(postedEvent))
            {
                await CancelOpenMissingCardDeleteScheduleAsync(db, postedEvent, ct);
                var lookupKey = $"wom-missing:{ev.Id}";
                if (IsLookupBackoffActive(lookupKey)) continue;
                var (lookupState, liveDiscordMessage, channelId, messageId) = await TryGetPostedUserMessageAsync(postedEvent, lookupKey, requireConfirmedMissing: true);
                if (lookupState == PostedMessageLookupState.Unknown)
                {
                    SetLookupBackoff(lookupKey);
                    continue;
                }
                if (lookupState == PostedMessageLookupState.Malformed)
                {
                    postedEvent.Status = "DONE";
                    continue;
                }
                if (lookupState == PostedMessageLookupState.Missing)
                {
                    await RecordMissingTrackedMessageEventAsync(
                        db,
                        ev.PlayerId,
                        "wom-missing",
                        postedEvent.Id,
                        ev.Id,
                        channelId,
                        messageId,
                        "post-wom-missing",
                        ct);
                }
                if (lookupState == PostedMessageLookupState.Found && liveDiscordMessage is not null)
                {
                    var (valid, activation) = await LockActivationAsync(db, ev, postedEvent, ct);
                    await using var patch = activation;
                    if (!valid || !await CanActivateAsync(db, ev, postedEvent, liveDiscordMessage, player.Username, ct, review)) continue;
                    if (!MetadataStringEquals(postedEvent.MetadataJson, "RefreshRequested", "true") &&
                        ShouldSkipMessagePatch(liveDiscordMessage.Id, renderFingerprint))
                    {
                        continue;
                    }
                    await liveDiscordMessage.ModifyAsync(props =>
                    {
                        props.Embed = embed;
                        props.Components = buttons.Build();
                    });
                    RecordMessagePatched(liveDiscordMessage.Id, renderFingerprint);
                    postedEvent.MetadataJson = JsonUtil.Serialize(new
                    {
                        Player = player.Username,
                        RequiredEventId = ev.Id,
                        ReviewVersion = review.Version,
                        ChannelId = liveDiscordMessage.Channel.Id,
                        DiscordMessageId = liveDiscordMessage.Id,
                        RenderFingerprint = renderFingerprint
                    });
                    if (patch is not null)
                    {
                        await db.SaveChangesAsync(ct);
                        await patch.CommitAsync(ct);
                    }
                    continue;
                }
            }

            if (postedEvent is not null && !IsRecoveryChannel(channel, _options.ChannelId)) continue;
            var lease = await TryAcquirePostLeaseAsync(db, ev.PlayerId, $"wom-missing:{ev.Id}", ct);
            if (lease is null) continue;
            var finalizing = false;
            try
            {
                var (current, transaction) = await LockReviewSlotAsync(db, ev, "WOM_MISSING_DISCORD_POSTED", postedEvent, ct);
                await using var tx = transaction;
                if (!current || !await review.IsCurrentAsync(db, ct)) continue;

                // Preserve the usual initial card. During replacement, do
                // not expose a second copy of this version before commit.
                var msg = await channel.SendMessageAsync(embed: embed,
                    components: postedEvent is null ? buttons.Build() : null);
                finalizing = true;
                db.LifecycleEvents.Add(new LifecycleEvent
                {
                    PlayerId = player.Id,
                    EventType = "WOM_MISSING_DISCORD_POSTED",
                    MetadataJson = JsonUtil.Serialize(new
                    {
                        Player = player.Username, RequiredEventId = ev.Id, ReviewVersion = review.Version,
                        ChannelId = _options.ChannelId, DiscordMessageId = msg.Id, RenderFingerprint = renderFingerprint
                    }),
                    Status = "DONE", CreatedAt = DateTimeOffset.UtcNow
                });
                lease.Status = "DONE";
                await db.SaveChangesAsync(ct);
                if (tx is not null) await tx.CommitAsync(ct);
                if (postedEvent is not null)
                    await msg.ModifyAsync(props => props.Components = buttons.Build());
                RecordMessagePatched(msg.Id, renderFingerprint);
            }
            finally
            {
                // Do not replay a failed receipt save outside its transaction.
                if (!finalizing)
                {
                    lease.Status = "DONE";
                    await db.SaveChangesAsync(ct);
                }
            }
        }

        await db.SaveChangesAsync(ct);
    }

    // Never recreate an episode an admin resolved during the provider lookup.
    private static async Task RepairMissingRequirementAsync(
        TrackerDbContext db, ReviewCase observed, string eventType, CancellationToken ct, DateTimeOffset? templeSighting = null)
    {
        var gate = await ReviewCases.LockMissingAsync(db, observed.Player.Id, ct);
        if (!gate.Acquired) return;
        await using var tx = gate.Transaction;
        if (!await MissingReviewLifecycle.IsObservationCurrentAsync(db, observed, ct, templeSighting)) return;
        var now = DateTimeOffset.UtcNow;
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = observed.Player.Id,
            EventType = eventType,
            MetadataJson = JsonUtil.Serialize(new { observed.Player.Username, MissingAt = now, Source = "discord-self-heal" }),
            Status = "OPEN",
            CreatedAt = now
        });
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
    }

    private async Task ResolveWomLiveCheckAsync(ReviewCase review, bool templeAdded, CancellationToken ct)
    {
        // Both normal and deferred recoveries must commit before the next player's
        // I/O, without flushing unrelated work or reusing the posting scope's player.
        if (!review.IsMissing || review.WomRequiredId is not int requiredId) return;
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var gate = await ReviewCases.LockMissingAsync(db, review.Player.Id, ct);
        if (!gate.Acquired) return;
        await using var tx = gate.Transaction;
        var player = await db.Players.SingleOrDefaultAsync(p => p.Id == review.Player.Id, ct);
        if (player?.Status != PlayerStatus.MISSING_PENDING_REVIEW || player.Username != review.Player.Username) return;
        var events = await db.LifecycleEvents.Where(e => e.PlayerId == player.Id && e.Status == "OPEN" &&
            review.EventIds.Contains(e.Id)).ToListAsync(ct);
        var required = events.SingleOrDefault(e => e.Id == requiredId && e.EventType == "WOM_MISSING_ACTION_REQUIRED");
        if (required is null || !await MissingReviewLifecycle.IsObservationCurrentAsync(db, review, ct)) return;

        required.Status = "DONE";
        if (templeAdded)
        {
            player.Status = PlayerStatus.ACTIVE;
            foreach (var row in events.Where(e => e.EventType is "MISSING_IN_ROSTER" or "TEMPLE_MISSING_ACTION_REQUIRED"))
                row.Status = "DONE";
            if (review.EventIds.Length == 1)
                DeferredDiscovery.Restore(db, player, required, DateTimeOffset.UtcNow);
        }
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = player.Id,
            EventType = "WOM_MISSING_SUPPRESSED_BY_LIVE_CHECK",
            MetadataJson = JsonUtil.Serialize(new
            {
                player.Username,
                Source = "discord-post-guard",
                Temple = templeAdded is true ? "Added" : "Missing",
                Wom = "Added"
            }),
            Status = "DONE",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
    }

    private static async Task<bool> HasWomOnlyActionForScheduledDeleteAsync(
        TrackerDbContext db,
        LifecycleEvent scheduledDeleteEvent,
        CancellationToken ct)
    {
        var scheduledMessageId = ExtractUlong(scheduledDeleteEvent.MetadataJson, "DiscordMessageId");
        if (!scheduledMessageId.HasValue)
        {
            return false;
        }

        var actionEvents = await db.LifecycleEvents
            .Where(x =>
                x.PlayerId == scheduledDeleteEvent.PlayerId &&
                x.EventType == "WOM_ONLY_ACTION_APPLIED")
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(ct);

        foreach (var actionEvent in actionEvents)
        {
            var metadata = ReadLifecycleMetadata(actionEvent.MetadataJson);
            var actionMessageIdText = PickLifecycleValue(metadata, "DiscordMessageId", "ClickedDiscordMessageId");
            if (ulong.TryParse(actionMessageIdText, out var actionMessageId) &&
                actionMessageId == scheduledMessageId.Value)
            {
                return true;
            }
        }

        return false;
    }

    private async Task PostWomOnlyActionMessages(CancellationToken ct)
    {
        if (_client is null) return;
        var channel = await ResolveMessageChannelAsync(_options.ChannelId);
        if (channel is null) return;

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var wiseOldManClient = scope.ServiceProvider.GetRequiredService<IWiseOldManClient>();
        var openTempleNameChanges = await db.LifecycleEvents
            .Where(x => x.EventType == TempleNameChangeReviewEventTypes.Required && x.Status == "OPEN")
            .ToListAsync(ct);

        var pending = await db.LifecycleEvents
            .Where(x => x.EventType == "WOM_ONLY_ACTION_REQUIRED" && x.Status == "OPEN")
            .OrderBy(x => x.CreatedAt)
            .ToListAsync(ct);
        if (pending.Count == 0) return;

        var staleListNames = await ReadStaleWomListNamesAsync(db, ct);
        var ignoredUsernames = await ReadOpenWomOnlyIgnoredUsernamesAsync(db, ct);
        var posted = await db.LifecycleEvents
            .Where(x => x.EventType == "WOM_ONLY_DISCORD_POSTED")
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .ToListAsync(ct);
        var seenUsernames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var ev in pending)
        {
            await db.Entry(ev).ReloadAsync(ct);
            if (ev.Status != "OPEN") continue;

            var metadata = ReadLifecycleMetadata(ev.MetadataJson);
            var username = PickLifecycleValue(metadata, "Username", "Player");
            var womRole = PickLifecycleValue(metadata, "ActualWomRole") ?? "Unknown";
            if (string.IsNullOrWhiteSpace(username))
            {
                ev.Status = "DONE";
                continue;
            }

            var normalizedUsername = NormalizeUsername(username);
            if (!seenUsernames.Add(normalizedUsername))
            {
                ev.Status = "DONE";
                continue;
            }

            if (ignoredUsernames.Contains(normalizedUsername))
            {
                ev.Status = "DONE";
                continue;
            }
            if (IsOpenTempleNameChangeForNewUsername(openTempleNameChanges, normalizedUsername) ||
                staleListNames.Any(x => WomNameChanges.SameName(x.Previous, normalizedUsername)))
            {
                continue;
            }

            if (DateTimeOffset.UtcNow - ev.CreatedAt < WomOnlyPostGracePeriod)
            {
                continue;
            }

            if (!await IsStillLiveWomOnlyRequirementAsync(
                db,
                wiseOldManClient,
                ev,
                normalizedUsername,
                womRole,
                ct))
            {
                continue;
            }

            var postedEventsForRequirement = posted
                .Where(x => ExtractInt(x.MetadataJson, "RequiredEventId") == ev.Id)
                .ToList();
            var renderFingerprint = ComputeRenderFingerprint(new
            {
                Type = "wom-only-card",
                EventId = ev.Id,
                Username = normalizedUsername,
                ActualWomRole = womRole
            });
            var latestPostedEvent = postedEventsForRequirement.FirstOrDefault();
            if (latestPostedEvent is not null && !WasRequeued(latestPostedEvent))
            {
                if (IsPendingActivation(latestPostedEvent) && !SameWomOnlyCard(ev, latestPostedEvent)) continue;
                // A failed suppression lookup leaves the original fingerprint cached
                // but still schedules deletion. Disarm it before lookup/patch shortcuts.
                if (await CancelOpenMissingCardDeleteScheduleAsync(db, latestPostedEvent, ct))
                    await db.SaveChangesAsync(ct);
                var lookupKey = $"wom-only:{ev.Id}";
                if (IsLookupBackoffActive(lookupKey)) continue;
                var (lookupState, liveDiscordMessage, channelId, messageId) = await TryGetPostedUserMessageAsync(latestPostedEvent, lookupKey, requireConfirmedMissing: true);
                if (lookupState == PostedMessageLookupState.Unknown)
                {
                    SetLookupBackoff(lookupKey);
                    continue;
                }
                if (lookupState == PostedMessageLookupState.Malformed)
                {
                    latestPostedEvent.Status = "DONE";
                    continue;
                }
                if (lookupState == PostedMessageLookupState.Missing)
                {
                    await RecordMissingTrackedMessageEventAsync(
                        db,
                        ev.PlayerId,
                        "wom-only",
                        latestPostedEvent.Id,
                        ev.Id,
                        channelId,
                        messageId,
                        "post-wom-only",
                        ct);
                }
                if (lookupState == PostedMessageLookupState.Found && liveDiscordMessage is not null)
                {
                    var (valid, activation) = await LockActivationAsync(db, ev, latestPostedEvent, ct);
                    await using var patch = activation;
                    if (!valid || !await CanActivateAsync(db, ev, latestPostedEvent, liveDiscordMessage, normalizedUsername, ct)) continue;
                    if (!MetadataStringEquals(latestPostedEvent.MetadataJson, "RefreshRequested", "true") &&
                        ShouldSkipMessagePatch(liveDiscordMessage.Id, renderFingerprint))
                    {
                        continue;
                    }
                    await liveDiscordMessage.ModifyAsync(props =>
                    {
                        props.Embed = BuildWomOnlyRequiredEmbed(normalizedUsername, womRole);
                        props.Components = BuildWomOnlyRequiredComponents(ev.Id);
                    });
                    RecordMessagePatched(liveDiscordMessage.Id, renderFingerprint);
                    latestPostedEvent.MetadataJson = JsonUtil.Serialize(new
                    {
                        Username = normalizedUsername,
                        ActualWomRole = womRole,
                        RequiredEventId = ev.Id,
                        ChannelId = liveDiscordMessage.Channel.Id,
                        DiscordMessageId = liveDiscordMessage.Id,
                        RenderFingerprint = renderFingerprint
                    });
                    if (patch is not null)
                    {
                        await db.SaveChangesAsync(ct);
                        await patch.CommitAsync(ct);
                    }
                    continue;
                }
            }

            if (latestPostedEvent is not null && !IsRecoveryChannel(channel, _options.ChannelId)) continue;
            var lease = await TryAcquirePostLeaseAsync(db, ev.PlayerId, $"wom-only:{ev.Id}", ct);
            if (lease is null) continue;
            var finalizing = false;
            try
            {
                var (current, transaction) = await LockReviewSlotAsync(db, ev, "WOM_ONLY_DISCORD_POSTED", latestPostedEvent, ct);
                await using var tx = transaction;
                if (!current) continue;

                var msg = await channel.SendMessageAsync(
                    embed: BuildWomOnlyRequiredEmbed(normalizedUsername, womRole),
                    components: BuildWomOnlyRequiredComponents(ev.Id));

                finalizing = true;
                db.LifecycleEvents.Add(new LifecycleEvent
                {
                    PlayerId = ev.PlayerId,
                    EventType = "WOM_ONLY_DISCORD_POSTED",
                    MetadataJson = JsonUtil.Serialize(new
                    {
                        Username = normalizedUsername,
                        ActualWomRole = womRole,
                        RequiredEventId = ev.Id,
                        ChannelId = _options.ChannelId,
                        DiscordMessageId = msg.Id,
                        RenderFingerprint = renderFingerprint
                    }),
                    Status = "DONE",
                    CreatedAt = DateTimeOffset.UtcNow
                });
                lease.Status = "DONE";
                await db.SaveChangesAsync(ct);
                if (tx is not null) await tx.CommitAsync(ct);
                RecordMessagePatched(msg.Id, renderFingerprint);
            }
            finally
            {
                // Do not replay a failed receipt save outside its transaction.
                if (!finalizing)
                {
                    lease.Status = "DONE";
                    await db.SaveChangesAsync(ct);
                }
            }
        }

        await db.SaveChangesAsync(ct);
    }

    private static bool WasRequeued(LifecycleEvent post) =>
        PickLifecycleValue(ReadLifecycleMetadata(post.MetadataJson), "RequeuedAt") is not null;

    private async Task PostWomRankMismatchMessages(CancellationToken ct)
    {
        if (_client is null) return;
        var channel = await ResolveMessageChannelAsync(_options.ChannelId);
        if (channel is null) return;

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();

        var pending = await db.LifecycleEvents
            .Where(x => x.EventType == "WOM_RANK_MISMATCH_REQUIRED" && x.Status == "OPEN")
            .OrderBy(x => x.CreatedAt)
            .ToListAsync(ct);
        if (pending.Count == 0) return;

        var duplicatePendingIds = pending
            .GroupBy(x => x.PlayerId)
            .SelectMany(x => x.OrderBy(ev => ev.CreatedAt).Skip(1))
            .Select(x => x.Id)
            .ToHashSet();
        foreach (var duplicate in pending.Where(x => duplicatePendingIds.Contains(x.Id)))
        {
            duplicate.Status = "DONE";
        }

        foreach (var ev in pending.Where(x => !duplicatePendingIds.Contains(x.Id)))
        {
            var ignored = await db.LifecycleEvents.AnyAsync(x =>
                x.PlayerId == ev.PlayerId &&
                x.EventType == "WOM_RANK_MISMATCH_IGNORED" &&
                x.Status == "OPEN", ct);
            if (ignored)
            {
                ev.Status = "DONE";
                continue;
            }

            var player = await db.Players.FirstOrDefaultAsync(x => x.Id == ev.PlayerId, ct);
            if (player is null)
            {
                ev.Status = "DONE";
                continue;
            }

            var metadata = ReadLifecycleMetadata(ev.MetadataJson);
            var expectedRank = PickLifecycleValue(metadata, "ExpectedRank") ?? player.CurrentRank;
            var actualWomRole = PickLifecycleValue(metadata, "ActualWomRole") ?? "Unknown";
            var direction = GetWomRankMismatchDirection(expectedRank, actualWomRole);
            var discordGuess = await GuessDiscordMemberForPlayerAsync(db, player.Id, player.Username, ct);
            var (import, export) = GetWomRankActions(player, ev.Id, metadata);
            var embed = BuildWomRankMismatchEmbed(player.Username, expectedRank, actualWomRole, direction, discordGuess, import, export);
            var components = BuildWomRankMismatchComponents(player.Id, ev.Id, import, export);
            var renderFingerprint = ComputeRenderFingerprint(new
            {
                Type = "wom-rank-mismatch-card-v3",
                ImportVersion = import?.Version,
                ExportVersion = export?.Version,
                EventId = ev.Id,
                PlayerId = player.Id,
                player.Username,
                ExpectedRank = expectedRank,
                ActualWomRole = actualWomRole,
                Direction = direction,
                DiscordGuess = FormatDiscordGuessForFingerprint(discordGuess)
            });

            var postedEvents = await db.LifecycleEvents
                .Where(x => x.EventType == "WOM_RANK_MISMATCH_DISCORD_POSTED" && x.PlayerId == ev.PlayerId)
                .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
                .ToListAsync(ct);
            var postedEvent = postedEvents.FirstOrDefault();
            if (postedEvent is not null && !WasRequeued(postedEvent))
            {
                var lookupKey = $"wom-rank-mismatch:{ev.Id}";
                if (IsLookupBackoffActive(lookupKey)) continue;
                var (lookupState, liveDiscordMessage, postedChannelId, postedMessageId) = await TryGetPostedUserMessageAsync(postedEvent, lookupKey, requireConfirmedMissing: true);
                if (lookupState == PostedMessageLookupState.Unknown)
                {
                    SetLookupBackoff(lookupKey);
                    continue;
                }
                if (lookupState == PostedMessageLookupState.Malformed)
                {
                    postedEvent.Status = "DONE";
                    continue;
                }
                if (lookupState == PostedMessageLookupState.Missing)
                {
                    await RecordMissingTrackedMessageEventAsync(
                        db,
                        ev.PlayerId,
                        "wom-rank-mismatch",
                        postedEvent.Id,
                        ev.Id,
                        postedChannelId,
                        postedMessageId,
                        "post-wom-rank-mismatch",
                        ct);
                }
                var postedWasHandled = await HasWomRankMismatchActionForPostedEventAsync(db, ev.PlayerId, postedEvent, ct);
                if (lookupState == PostedMessageLookupState.Found && postedWasHandled)
                {
                    var cleanup = ScheduleWomRankMismatchMessageDelete(
                        db,
                        ev.PlayerId,
                        postedChannelId,
                        postedMessageId,
                        "wom-rank-mismatch-action-handled",
                        $"WOM rank mismatch alert for {player.Username}");

                    // A permanently refused delete cannot block the next case
                    // forever. Never patch the handled card, nor supersede it
                    // for the same case or while its own cleanup is pending.
                    if (cleanup.Status != "FAILED" || cleanup.PlayerId != ev.PlayerId ||
                        cleanup.EventType != "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED" ||
                        !(MetadataStringEquals(cleanup.MetadataJson, "DeletionOutcome", "REJECTED") ||
                          MetadataStringEquals(cleanup.MetadataJson, "DeletionOutcome", "EXPIRED")) ||
                        postedChannelId is not ulong channelId || !MetadataUlongEquals(cleanup.MetadataJson, "ChannelId", channelId) ||
                        postedMessageId is not ulong messageId || !MetadataUlongEquals(cleanup.MetadataJson, "DiscordMessageId", messageId) ||
                        ExtractInt(postedEvent.MetadataJson, "RequiredEventId") is not int previous || previous == ev.Id ||
                        !await db.LifecycleEvents.AnyAsync(x => x.Id == previous && x.PlayerId == ev.PlayerId &&
                            x.EventType == "WOM_RANK_MISMATCH_REQUIRED" && x.Status == "DONE", ct))
                        continue;
                }
                else if (lookupState == PostedMessageLookupState.Found && liveDiscordMessage is not null)
                {
                    var (valid, activation) = await LockActivationAsync(db, ev, postedEvent, ct);
                    await using var patch = activation;
                    if (!valid || !await CanActivateAsync(db, ev, postedEvent, liveDiscordMessage, player.Username, ct, rank: player.CurrentRank)) continue;
                    // Discord may have accepted the patch before our database save failed.
                    // Retry until the stored evidence catches up with the clickable card.
                    if (!MetadataStringEquals(postedEvent.MetadataJson, "RefreshRequested", "true") &&
                        ShouldSkipMessagePatch(liveDiscordMessage.Id, renderFingerprint) &&
                        MetadataStringEquals(postedEvent.MetadataJson, "RenderFingerprint", renderFingerprint))
                    {
                        continue;
                    }

                    await liveDiscordMessage.ModifyAsync(props =>
                    {
                        props.Embed = embed;
                        props.Components = components;
                    });
                    RecordMessagePatched(liveDiscordMessage.Id, renderFingerprint);
                    postedEvent.MetadataJson = JsonUtil.Serialize(new
                    {
                        Player = player.Username,
                        ExpectedRank = expectedRank,
                        ActualWomRole = actualWomRole,
                        Direction = direction,
                        RequiredEventId = ev.Id,
                        ChannelId = liveDiscordMessage.Channel.Id,
                        DiscordMessageId = liveDiscordMessage.Id,
                        RenderFingerprint = renderFingerprint
                    });
                    if (patch is not null)
                    {
                        await db.SaveChangesAsync(ct);
                        await patch.CommitAsync(ct);
                    }
                    continue;
                }

                if (postedWasHandled && postedChannelId.HasValue && postedMessageId.HasValue)
                {
                    var openDeleteRows = await db.LifecycleEvents
                        .Where(x =>
                            x.Status == "OPEN" &&
                            x.EventType == "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED")
                        .ToListAsync(ct);
                    var hasOpenDeleteForPostedMessage = openDeleteRows.Any(x =>
                        MetadataUlongEquals(x.MetadataJson, "DiscordMessageId", postedMessageId.Value));
                    if (hasOpenDeleteForPostedMessage)
                    {
                        continue;
                    }
                }

                foreach (var duplicatePostedEvent in postedEvents.Skip(1))
                {
                    try
                    {
                        using var duplicateDoc = JsonDocument.Parse(duplicatePostedEvent.MetadataJson);
                        if (!TryReadUlong(duplicateDoc.RootElement, "ChannelId", out var duplicateChannelId) ||
                            !TryReadUlong(duplicateDoc.RootElement, "DiscordMessageId", out var duplicateMessageId))
                        {
                            continue;
                        }

                        await EnsureMessageDeleteScheduledOrDeletedAsync(
                            db,
                            duplicatePostedEvent.PlayerId,
                            duplicateChannelId,
                            duplicateMessageId,
                            "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED",
                            new { Reason = "wom-rank-mismatch-duplicate", MessageDescription = $"WOM rank mismatch alert for {player.Username}" },
                            duplicatePostedEvent.CreatedAt,
                            ct);
                    }
                    catch
                    {
                        // ignore malformed old metadata
                    }
                }
            }

            if (postedEvent is not null && !IsRecoveryChannel(channel, _options.ChannelId)) continue;
            var lease = await TryAcquirePostLeaseAsync(db, ev.PlayerId, $"wom-rank-mismatch:{ev.Id}", ct);
            if (lease is null) continue;
            var finalizing = false;
            try
            {
                var (current, transaction) = await LockReviewSlotAsync(db, ev, "WOM_RANK_MISMATCH_DISCORD_POSTED", postedEvent, ct);
                await using var tx = transaction;
                if (!current) continue;

                var msg = await channel.SendMessageAsync(embed: embed, components: components);
                finalizing = true;
                db.LifecycleEvents.Add(new LifecycleEvent
                {
                    PlayerId = player.Id,
                    EventType = "WOM_RANK_MISMATCH_DISCORD_POSTED",
                    MetadataJson = JsonUtil.Serialize(new
                    {
                        Player = player.Username,
                        ExpectedRank = expectedRank,
                        ActualWomRole = actualWomRole,
                        Direction = direction,
                        RequiredEventId = ev.Id,
                        ChannelId = _options.ChannelId,
                        DiscordMessageId = msg.Id,
                        RenderFingerprint = renderFingerprint
                    }),
                    Status = "DONE",
                    CreatedAt = DateTimeOffset.UtcNow
                });
                lease.Status = "DONE";
                await db.SaveChangesAsync(ct);
                if (tx is not null) await tx.CommitAsync(ct);
                RecordMessagePatched(msg.Id, renderFingerprint);
            }
            finally
            {
                // Do not replay a failed receipt save outside its transaction.
                if (!finalizing)
                {
                    lease.Status = "DONE";
                    await db.SaveChangesAsync(ct);
                }
            }
        }

        await db.SaveChangesAsync(ct);
    }

    private static LifecycleEvent? FindAppliedReviewPost(IEnumerable<LifecycleEvent> posts, LifecycleEvent applied)
    {
        if (!LifecycleMetadataMatcher.TryGetIntProperty(applied.MetadataJson, "RequiredEventId", out var requiredId) ||
            !LifecycleMetadataMatcher.TryGetStringProperty(applied.MetadataJson, "ReviewVersion", out var version))
            return null; // Legacy updates cannot safely identify a card.
        return posts.Where(x => x.PlayerId == applied.PlayerId)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .FirstOrDefault(x => MetadataIntEquals(x.MetadataJson, "RequiredEventId", requiredId) &&
                LifecycleMetadataMatcher.HasStringProperty(x.MetadataJson, "ReviewVersion", version, StringComparison.Ordinal));
    }

    private async Task ProcessTempleMissingActionUpdates(CancellationToken ct)
    {
        if (_client is null) return;
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var updates = await db.LifecycleEvents
            .Where(x => x.EventType == "TEMPLE_MISSING_ACTION_APPLIED" && x.Status == "OPEN")
            .OrderBy(x => x.CreatedAt)
            .ToListAsync(ct);
        if (updates.Count == 0) return;

        var posted = await db.LifecycleEvents
            .Where(x => x.EventType == "TEMPLE_MISSING_DISCORD_POSTED")
            .ToListAsync(ct);

        foreach (var update in updates)
        {
            using var ud = JsonDocument.Parse(update.MetadataJson);
            var action = ud.RootElement.TryGetProperty("Action", out var a) ? a.GetString() ?? "unknown" : "unknown";
            var handledBy = ud.RootElement.TryGetProperty("HandledBy", out var h) ? h.GetString() ?? "web-admin" : "web-admin";
            var source = ud.RootElement.TryGetProperty("Source", out var s) ? s.GetString() ?? "web" : "web";

            var post = FindAppliedReviewPost(posted, update);
            if (post is null)
            {
                update.Status = "DONE";
                continue;
            }

            using var pd = JsonDocument.Parse(post.MetadataJson);
            if (!pd.RootElement.TryGetProperty("ChannelId", out var chProp) ||
                !pd.RootElement.TryGetProperty("DiscordMessageId", out var msgProp))
            {
                update.Status = "DONE";
                continue;
            }
            var channel = await ResolveMessageChannelAsync(chProp.GetUInt64());
            if (channel is null)
            {
                update.Status = "DONE";
                continue;
            }
            var msg = await channel.GetMessageAsync(msgProp.GetUInt64());
            if (msg is IUserMessage userMessage)
            {
                var result = MissingReviewOutcomeEmbed.FromWeb(update, ud.RootElement, action, handledBy, source);
                await userMessage.ModifyAsync(props =>
                {
                    props.Components = new ComponentBuilder().Build();
                    props.Embed = result;
                });
                ScheduleChannelMessageDelete(
                    db,
                    update.PlayerId,
                    chProp.GetUInt64(),
                    msgProp.GetUInt64(),
                    "TEMPLE_MISSING_DISCORD_DELETE_SCHEDULED",
                    new { Reason = "temple-missing-action-handled-web", Action = action });
            }
            // The web transaction already closed its own case. A later episode
            // may now be open for the same player; this job is presentation only.
            update.Status = "DONE";
        }

        await db.SaveChangesAsync(ct);
    }

    private static bool IsConfirmedMissingMessage(Discord.Net.HttpException ex) =>
        ex.DiscordCode == DiscordErrorCode.UnknownMessage;

    private async Task<bool> TryDeleteRequeuedMessageAsync(IUserMessage message, CancellationToken ct)
    {
        try
        {
            await message.DeleteAsync();
            return true;
        }
        catch (Discord.Net.HttpException ex) when (IsConfirmedMissingMessage(ex))
        {
            return true; // Gone between the lookup and delete.
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // The delete may already have succeeded. Look up this exact message
            // again on the next maintenance cycle before considering another write.
            logger.LogWarning(ex, "Unconfirmed Discord review deletion for {MessageId}.", message.Id);
            return false;
        }
    }

    private static async Task<ReviewCase.PostedCards?> CurrentRequeuePostsAsync(
        TrackerDbContext db, int playerId, CancellationToken ct)
    {
        var cases = await ReviewCases.ReadAsync(db, ct);
        var review = cases.Get(playerId);
        return review is null || cases.IsControlled(review.Player)
            ? null : await review.CapturePostsAsync(db, ct);
    }

    private async Task ProcessReviewCardRequeueRequests(CancellationToken ct)
    {
        if (_client is null) return;
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();

        var requests = await db.LifecycleEvents
            .Where(x => x.EventType == "DISCORD_REVIEW_REQUEUE_REQUESTED" && x.Status == "OPEN")
            .OrderBy(x => x.CreatedAt)
            .ToListAsync(ct);
        if (requests.Count == 0) return;

        foreach (var request in requests)
        {
            await using var tx = await ReviewCases.LockAsync(db, ct, request.PlayerId);
            await db.Entry(request).ReloadAsync(ct);
            if (db.Entry(request).State == EntityState.Detached || request.Status != "OPEN") continue;
            var snapshot = await CurrentRequeuePostsAsync(db, request.PlayerId, ct);
            var metadata = ParseLifecycleMetadataObject(request.MetadataJson);
            var retry = new JsonObject();
            var resumed = metadata.TryGetPropertyValue("PendingPostVersions", out var pending);
            var bound = snapshot is not null && (resumed
                ? pending is JsonObject
                : MetadataStringEquals(request.MetadataJson, "PostsVersion", snapshot.Version));

            foreach (var post in bound ? snapshot!.Posts : [])
            {
                var key = post.Id.ToString(CultureInfo.InvariantCulture);
                var version = snapshot!.PostVersions[post.Id];
                if (WasRequeued(post) || (resumed && pending![key]?.ToString() != version)) continue;

                var lookup = await TryGetPostedUserMessageAsync(post, $"manual-requeue:{post.Id}", requireConfirmedMissing: true);
                ct.ThrowIfCancellationRequested();
                if (lookup.State == PostedMessageLookupState.Malformed) continue;
                // Posted rows can be patched or replaced during a Discord read.
                var current = await CurrentRequeuePostsAsync(db, request.PlayerId, ct);
                if (current?.PostVersions.GetValueOrDefault(post.Id) != version) continue;
                if (lookup.State == PostedMessageLookupState.Unknown ||
                    (lookup.Message is not null && !await TryDeleteRequeuedMessageAsync(lookup.Message, ct)))
                {
                    retry[key] = version;
                    continue;
                }

                var postedEvent = await db.LifecycleEvents.SingleOrDefaultAsync(x => x.Id == post.Id, ct);
                if (postedEvent is null || post.MetadataJson != postedEvent.MetadataJson) continue;

                // Retain delivery history without treating a deleted card as
                // current while its replacement is still pending.
                var data = JsonNode.Parse(post.MetadataJson)!.AsObject();
                data["RequeuedAt"] = DateTimeOffset.UtcNow;
                postedEvent.MetadataJson = data.ToJsonString();
                await RecordMissingTrackedMessageEventAsync(db, request.PlayerId, "manual-requeue",
                    postedEvent.Id, ExtractInt(postedEvent.MetadataJson, "RequiredEventId"),
                    ExtractUlong(post.MetadataJson, "ChannelId"), ExtractUlong(post.MetadataJson, "DiscordMessageId"),
                    "manual-requeue-request", ct);
            }

            // Old slash requests and the web endpoint stay conservative. A
            // permanently inaccessible receipt must not retry forever.
            if (retry.Count == 0) request.Status = "DONE";
            else
            {
                var attempts = (ExtractInt(request.MetadataJson, "Attempts") ?? 0) + 1;
                metadata["Attempts"] = attempts;
                metadata["PendingPostVersions"] = retry;
                if (attempts >= 3)
                {
                    request.Status = "FAILED";
                    metadata["Outcome"] = "Could not verify or remove the original. Check /requeue-review-card in Discord.";
                }
                request.MetadataJson = metadata.ToJsonString();
            }
            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
        }
    }

    private Task ReconcileConfirmedTempleNameChangesAsync(TrackerDbContext db, CancellationToken ct) =>
        FinishConfirmedRenamesAsync(db, null, ct);

    private async Task FinishConfirmedRenamesAsync(TrackerDbContext db, TempleRosterLookupResult? checkedRoster, CancellationToken ct)
    {
        var openRequirements = await db.LifecycleEvents.AsNoTracking()
            .Where(x => x.EventType == TempleNameChangeReviewEventTypes.Required && x.Status == "OPEN")
            .OrderBy(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .ToListAsync(ct);
        if (openRequirements.Count == 0) return;

        var confirmedRequirements = openRequirements
            .Where(x => IsTempleNameChangeConfirmed(ReadLifecycleMetadata(x.MetadataJson)))
            .ToList();
        if (confirmedRequirements.Count == 0) return;

        var before = await ReviewCases.ReadAsync(db, ct);
        var templeGroupId = TempleRoster.GetGroupId(configuration);
        var templeRoster = checkedRoster ?? await TryGetTempleGroupUsernamesAsync(templeGroupId, ct, forceRefresh: true);
        if (!templeRoster.Succeeded) return;

        foreach (var requiredEvent in confirmedRequirements)
        {
            var metadata = ReadLifecycleMetadata(requiredEvent.MetadataJson);
            if (!IsTempleNameChangeConfirmed(metadata)) continue;

            var previousUsername = NormalizeUsername(PickLifecycleValue(metadata, "PreviousUsername") ?? "");
            var newUsername = NormalizeUsername(PickLifecycleValue(metadata, "NewUsername") ?? "");
            if (string.IsNullOrWhiteSpace(previousUsername) || string.IsNullOrWhiteSpace(newUsername)) continue;

            // Do not resolve based on a failed/partial HTTP response. The new name must
            // be present and the old name must be absent in the same successful roster read.
            if (WomNameChanges.FindName(templeRoster.Usernames, newUsername) is not { } templeName ||
                WomNameChanges.FindName(templeRoster.Usernames, previousUsername) is not null) continue;

            var newPlayerId = await ReconcileVerifiedTempleNameChangeAsync(
                db,
                requiredEvent,
                before,
                previousUsername,
                templeName,
                ct);
            if (newPlayerId.HasValue && PickLifecycleValue(metadata, "TempleCheckedAt") is not null)
                await MergeCheckedRenameAsync(newPlayerId.Value, requiredEvent.PlayerId,
                    PickLifecycleValue(metadata, "ConfirmedBy") ?? TrackerName, ct);
        }
    }

    // Returns the duplicate row that still has to be merged, if there is one.
    private async Task<int?> ReconcileVerifiedTempleNameChangeAsync(
        TrackerDbContext db,
        LifecycleEvent displayed,
        ReviewCases before,
        string previousUsername,
        string newUsername,
        CancellationToken ct)
    {
        // The roster call can span a sync or another operator's decision.
        // Lock and re-read both identities and the exact confirmation, not a
        // new review that happens to refer to the same external name.
        var oldId = displayed.PlayerId;
        if (!MetadataIntEquals(displayed.MetadataJson, "PreviousPlayerId", oldId)) return null;
        var observed = (await ReviewCases.ReadAsync(db, ct)).Find(newUsername);
        await using var tx = await ReviewCases.LockAsync(db, ct, oldId, observed?.Id ?? oldId);
        var requiredEvent = await db.LifecycleEvents.SingleOrDefaultAsync(x => x.Id == displayed.Id, ct);
        if (requiredEvent is null) return null;
        await db.Entry(requiredEvent).ReloadAsync(ct);
        if (requiredEvent.Status != "OPEN" || requiredEvent.EventType != TempleNameChangeReviewEventTypes.Required ||
            requiredEvent.PlayerId != oldId || requiredEvent.MetadataJson != displayed.MetadataJson ||
            await db.LifecycleEvents.AsNoTracking().AnyAsync(x => x.PlayerId == oldId && x.Id != displayed.Id &&
                x.Status == "OPEN" && x.EventType == TempleNameChangeReviewEventTypes.Required, ct)) return null;
        var metadata = ReadLifecycleMetadata(requiredEvent.MetadataJson);
        var current = await ReviewCases.ReadAsync(db, ct);
        var previous = current.Get(oldId);
        var target = current.Find(newUsername);
        var expectedTargetId = ExtractInt(displayed.MetadataJson, "NewPlayerId") ?? before.Find(newUsername)?.Id;
        if (previous is null || !previous.Matches(before.Get(oldId)?.Version) ||
            previous.Player.Status is not (PlayerStatus.MISSING_PENDING_REVIEW or PlayerStatus.REMOVED_CONFIRMED) ||
            current.Find(previousUsername)?.Id != oldId || previous.HasMissingEvidence ||
            current.IsAmbiguous(newUsername) || target?.Id != observed?.Id || target?.Id == oldId ||
            (expectedTargetId.HasValue && target?.Id != expectedTargetId) ||
            current.IsControlledByMerge(previous.Player, target?.Id)) return null;

        var previousPlayer = await db.Players.SingleAsync(x => x.Id == oldId, ct);
        await db.Entry(previousPlayer).ReloadAsync(ct);
        if (previousPlayer.Username != previous.Player.Username || previousPlayer.Status != previous.Player.Status ||
            (PickLifecycleValue(metadata, "Rank") is { } rank && !RankRules.IsExactKnownClanRankMatch(rank, previousPlayer.CurrentRank)) ||
            (PickLifecycleValue(metadata, "ConfirmedPreviousStatus") is { } status && status != previousPlayer.Status.ToString()))
            return null;

        var newPlayer = target is null ? null : await db.Players.SingleAsync(x => x.Id == target.Id, ct);
        if (newPlayer is not null)
        {
            await db.Entry(newPlayer).ReloadAsync(ct);
            var review = current.Get(newPlayer.Id);
            if (review is null || current.IsControlled(review.Player) || newPlayer.Username != review.Player.Username ||
                newPlayer.Status != review.Player.Status || review.HasMissingEvidence)
                return null;
            if (review.MergeRequiredId.HasValue)
            {
                // A concurrent sync may already have set up this exact handoff.
                // Never rewrite another pair's (or this pair's) companion rows.
                if (review.SuggestedPrevious?.Id != oldId && PickLifecycleValue(metadata, "TempleCheckedAt") is null) return null;
            }
            else
            {
                if (newPlayer.Status is not (PlayerStatus.NEW_PENDING_REVIEW or PlayerStatus.ACTIVE) ||
                    (before.Find(newUsername) is not null && !review.Matches(before.Get(newPlayer.Id)?.Version)))
                    return null;
                newPlayer.Status = PlayerStatus.MERGE_SUGGESTED;
                await CloseReviewedEventsAsync(db, review, ct);
                CreateVerifiedRenameMergeReview(db, previousPlayer, newPlayer, requiredEvent, previousUsername, newUsername);
            }
            await SupersedePendingPromotionCardsForMergeReviewAsync(
                db,
                previousPlayer,
                newPlayer,
                "merge-review-created",
                ct);
            await CloseOpenTempleNameChangeForMergeAsync(db, previousUsername, NormalizeUsername(PickLifecycleValue(metadata, "NewUsername") ?? ""), newPlayer.Id, ct, requiredEvent.Id);
            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
            return newPlayer.Id;
        }

        if (previousPlayer.Status == PlayerStatus.REMOVED_CONFIRMED)
        {
            logger.LogWarning(
                "Temple rename verification found {NewUsername}, but historical player {PreviousUsername} is already removed and no duplicate row exists. Leaving requirement {RequiredEventId} open.",
                newUsername,
                previousUsername,
                requiredEvent.Id);
            return null;
        }

        // If sync never created a second row, retain the historical snapshots by
        // updating that one row in place after the same explicit confirmation + live check.
        previousPlayer.Username = newUsername;
        previousPlayer.Status = PlayerStatus.ACTIVE;
        previousPlayer.LastSeen = DateTimeOffset.UtcNow;

        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = previousPlayer.Id,
            EventType = TempleNameChangeResolvedByLiveCheckEventType,
            MetadataJson = JsonUtil.Serialize(new
            {
                PreviousUsername = previousUsername,
                NewUsername = newUsername,
                RequiredEventId = requiredEvent.Id,
                Source = "temple-live-check"
            }),
            Status = "DONE",
            CreatedAt = DateTimeOffset.UtcNow
        });
        MarkTempleNameChangeResolvedByLiveCheck(requiredEvent, metadata);
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return null;
    }

    private async Task SupersedePendingPromotionCardsForMergeReviewAsync(
        TrackerDbContext db,
        Player previousPlayer,
        Player newPlayer,
        string source,
        CancellationToken ct)
    {
        var playerIds = new[] { previousPlayer.Id, newPlayer.Id }.Distinct().ToArray();
        var pendingCandidates = await db.PromotionCandidates
            .Where(x => x.Status == PromotionStatus.PENDING && playerIds.Contains(x.PlayerId))
            .OrderBy(x => x.CreatedAt)
            .ToListAsync(ct);
        if (pendingCandidates.Count == 0) return;

        var postedEvents = await db.LifecycleEvents
            .Where(x => x.EventType == "PROMOTION_DISCORD_POSTED")
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(ct);

        foreach (var candidate in pendingCandidates)
        {
            foreach (var postedEvent in postedEvents.Where(x => MetadataIntEquals(x.MetadataJson, "CandidateId", candidate.Id)))
            {
                if (IsPromotionPostedSupersededByMerge(postedEvent)) continue;

                await SupersedePromotionCardForMergeAsync(
                    db,
                    postedEvent,
                    candidate.Id,
                    candidate.PlayerId,
                    source,
                    null,
                    ct);
            }
        }
    }

    private static void CreateVerifiedRenameMergeReview(
        TrackerDbContext db,
        Player previousPlayer,
        Player newPlayer,
        LifecycleEvent requiredEvent,
        string previousUsername,
        string newUsername)
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = JsonUtil.Serialize(new
        {
            NewPlayer = newUsername,
            SuggestedPrevious = previousUsername,
            PreviousPlayerId = previousPlayer.Id,
            NewPlayerId = newPlayer.Id,
            TempleNameChangeRequiredEventId = requiredEvent.Id,
            Source = "temple-name-change-live-verification",
            ConfirmedAt = PickLifecycleValue(ReadLifecycleMetadata(requiredEvent.MetadataJson), "ConfirmedAt"),
            DetectedAt = now
        });

        foreach (var eventType in new[] { "MERGE_SUGGESTED", "MERGE_ACTION_REQUIRED" })
        {
            db.LifecycleEvents.Add(new LifecycleEvent
            {
                PlayerId = newPlayer.Id,
                EventType = eventType,
                MetadataJson = metadata,
                Status = "OPEN",
                CreatedAt = now
            });
        }
    }

    private static void MarkTempleNameChangeResolvedByLiveCheck(
        LifecycleEvent requiredEvent,
        Dictionary<string, string> metadata)
    {
        var verifiedAt = DateTimeOffset.UtcNow;
        metadata["TempleVerifiedAt"] = verifiedAt.ToString("O", CultureInfo.InvariantCulture);
        metadata["ResolutionSource"] = "temple-live-check";
        requiredEvent.MetadataJson = JsonUtil.Serialize(metadata);
        requiredEvent.Status = "DONE";
    }

    private async Task PostTempleNameChangeNeededMessages(CancellationToken ct)
    {
        if (_client is null) return;
        var channel = await ResolveMessageChannelAsync(_options.ChannelId);
        if (channel is null) return;

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();

        // A confirmed rename is only considered complete after Temple confirms the new
        // name is present and the old name is absent. This also gives us a safe point
        // to reconcile the two tracker rows created by a historical rename.
        await ReconcileConfirmedTempleNameChangesAsync(db, ct);
        await db.SaveChangesAsync(ct);

        var womRoles = await ReadWomRolesForRenamesAsync(scope.ServiceProvider, ct);
        // Temple's roster only matters while someone is missing or a rename is open.
        var needsTemple = await db.Players.AnyAsync(x => x.Status == PlayerStatus.MISSING_PENDING_REVIEW, ct) ||
            await db.LifecycleEvents.AnyAsync(x => x.EventType == TempleNameChangeReviewEventTypes.Required && x.Status == "OPEN", ct);
        var temple = needsTemple && scope.ServiceProvider.GetService<IWomNameChangeClient>() is not null
            ? await TryGetTempleGroupUsernamesAsync(TempleRoster.GetGroupId(configuration), ct)
            : new TempleRosterLookupResult(false, new HashSet<string>());
        await DiscoverRenamesAsync(db, scope.ServiceProvider, channel, womRoles, temple, ct);

        // The six-hour window applies to discovery only. A persisted review,
        // including a legacy card, must remain usable until explicitly resolved.
        var open = await db.LifecycleEvents.AsNoTracking()
            .Where(x => x.EventType == TempleNameChangeReviewEventTypes.Required && x.Status == "OPEN")
            .ToListAsync(ct);
        foreach (var displayed in open)
        {
            if (IsTempleNameChangeConfirmed(ReadLifecycleMetadata(displayed.MetadataJson))) continue;
            var pending = await RefreshTempleNameChangeAsync(db, displayed, ct);
            if (pending is null || await TryFinishRenameAsync(db, scope.ServiceProvider, pending, temple, ct)) continue;
            await SuppressTempleNameChangeNoisyCardsAsync(db, pending.Required, ct);
            await db.SaveChangesAsync(ct);
            await RenderTempleNameChangeAsync(db, channel, pending, ct);
        }
        await RemoveClosedRenameCardsAsync(db, ct);
        await SubmitConfirmedRenamesAsync(db, scope.ServiceProvider, ct);
    }

    private static async Task<PendingTempleRename?> RefreshTempleNameChangeAsync(
        TrackerDbContext db, LifecycleEvent displayed, CancellationToken ct)
    {
        await using var tx = await ReviewCases.LockAsync(db, ct, displayed.PlayerId);
        var required = await db.LifecycleEvents.SingleOrDefaultAsync(x => x.Id == displayed.Id, ct);
        if (required is null) return null;
        await db.Entry(required).ReloadAsync(ct);
        if (required.Status != "OPEN" || required.EventType != TempleNameChangeReviewEventTypes.Required ||
            required.PlayerId != displayed.PlayerId || required.MetadataJson != displayed.MetadataJson ||
            IsTempleNameChangeConfirmed(ReadLifecycleMetadata(required.MetadataJson))) return null;

        var pending = await ReadPendingTempleRenameAsync(db, required, ct);
        if (pending is null)
        {
            // Release only this obsolete reservation. Never dispose the missing
            // episode, a replacement WOM row, or a confirmed handoff here.
            required.Status = "DONE";
            await db.SaveChangesAsync(ct);
        }
        if (tx is not null) await tx.CommitAsync(ct);
        return pending;
    }

    private async Task RenderTempleNameChangeAsync(
        TrackerDbContext db, IMessageChannel channel, PendingTempleRename pending, CancellationToken ct)
    {
        var requiredEvent = pending.Required;
        var detection = pending.Detection;
        var version = pending.Version;
        var postedEvents = await db.LifecycleEvents
            .Where(x => x.EventType == TempleNameChangeReviewEventTypes.DiscordPosted)
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(ct);
        var postedEvent = postedEvents.FirstOrDefault(x => MetadataIntEquals(x.MetadataJson, "RequiredEventId", requiredEvent.Id));
        var previousDiscordGuess = await GuessDiscordMemberForNamesAsync([detection.PreviousUsername], ct);
        var newDiscordGuess = await GuessDiscordMemberForNamesAsync([detection.NewUsername], ct);
        var lookup = await WomRenameLookup.LatestAsync(db, detection.PreviousPlayerId, detection.PreviousUsername, ct);
        var lastCheck = PickLifecycleValue(ReadLifecycleMetadata(requiredEvent.MetadataJson), "LastCheck");
        var renderFingerprint = ComputeRenderFingerprint(new
        {
            Type = "temple-name-change-needed-card",
            ReviewVersion = version,
            detection.WomNameChangeId,
            LastCheck = lastCheck,
            WomAnswer = new { Checked = lookup?.CheckedAt is not null, lookup?.RenamedFrom, lookup?.PendingNewUsername },
            RequiredEventId = requiredEvent.Id,
            detection.PreviousPlayerId,
            detection.PreviousUsername,
            detection.NewUsername,
            detection.Rank,
            detection.WomRole,
            detection.WomMissingEventId,
            detection.TempleMissingEventId,
            detection.WomOnlyEventId,
            PreviousDiscordGuess = FormatDiscordGuessForFingerprint(previousDiscordGuess),
            NewDiscordGuess = FormatDiscordGuessForFingerprint(newDiscordGuess)
        });
        var embed = BuildTempleNameChangeNeededEmbed(detection, lookup, lastCheck, previousDiscordGuess, newDiscordGuess);
        var components = BuildTempleNameChangeNeededComponents(requiredEvent.Id, version, detection.WomNameChangeId.HasValue);

        if (postedEvent is not null)
        {
            var lookupKey = $"temple-name-change:{requiredEvent.Id}";
            if (IsLookupBackoffActive(lookupKey)) return;
            var (lookupState, liveDiscordMessage, channelId, messageId) = await TryGetPostedUserMessageAsync(postedEvent, lookupKey);
            if (lookupState == PostedMessageLookupState.Unknown)
            {
                SetLookupBackoff(lookupKey);
                return;
            }
            if (lookupState == PostedMessageLookupState.Malformed)
            {
                postedEvent.Status = "DONE";
            }
            else if (lookupState == PostedMessageLookupState.Found && liveDiscordMessage is not null)
            {
                if (!ShouldSkipMessagePatch(liveDiscordMessage.Id, renderFingerprint))
                {
                    await liveDiscordMessage.ModifyAsync(props =>
                    {
                        props.Embed = embed;
                        props.Components = components;
                    });
                    RecordMessagePatched(liveDiscordMessage.Id, renderFingerprint);
                }
                postedEvent.MetadataJson = JsonUtil.Serialize(new
                {
                    RequiredEventId = requiredEvent.Id,
                    PreviousUsername = detection.PreviousUsername,
                    NewUsername = detection.NewUsername,
                    PreviousDiscordGuess = FormatDiscordGuessForFingerprint(previousDiscordGuess),
                    NewDiscordGuess = FormatDiscordGuessForFingerprint(newDiscordGuess),
                    ChannelId = liveDiscordMessage.Channel.Id,
                    DiscordMessageId = liveDiscordMessage.Id,
                    RenderFingerprint = renderFingerprint
                });
                await db.SaveChangesAsync(ct);
                return;
            }
            else if (lookupState == PostedMessageLookupState.Missing)
            {
                await RecordMissingTrackedMessageEventAsync(
                    db,
                    requiredEvent.PlayerId,
                    "temple-name-change",
                    postedEvent.Id,
                    requiredEvent.Id,
                    channelId,
                    messageId,
                    "post-temple-name-change",
                    ct);
            }
        }

        var lease = await TryAcquirePostLeaseAsync(db, requiredEvent.PlayerId, $"temple-name-change:{requiredEvent.Id}", ct);
        if (lease is null) return;
        try
        {
            await db.Entry(requiredEvent).ReloadAsync(ct);
            if (requiredEvent.Status != "OPEN") return;
            if ((await ReadPendingTempleRenameAsync(db, requiredEvent, ct))?.Version != version) return;

            var msg = await channel.SendMessageAsync(embed: embed, components: components);
            db.LifecycleEvents.Add(new LifecycleEvent
            {
                PlayerId = requiredEvent.PlayerId,
                EventType = TempleNameChangeReviewEventTypes.DiscordPosted,
                MetadataJson = JsonUtil.Serialize(new
                {
                    RequiredEventId = requiredEvent.Id,
                    PreviousUsername = detection.PreviousUsername,
                    NewUsername = detection.NewUsername,
                    PreviousDiscordGuess = FormatDiscordGuessForFingerprint(previousDiscordGuess),
                    NewDiscordGuess = FormatDiscordGuessForFingerprint(newDiscordGuess),
                    ChannelId = _options.ChannelId,
                    DiscordMessageId = msg.Id,
                    RenderFingerprint = renderFingerprint
                }),
                Status = "DONE",
                CreatedAt = DateTimeOffset.UtcNow
            });
            RecordMessagePatched(msg.Id, renderFingerprint);
        }
        finally
        {
            lease.Status = "DONE";
            await db.SaveChangesAsync(ct);
        }
    }

    private static TempleNameChangeDetection? DetectUniqueTempleNameChangeCandidate(TempleNameChangeDetectionInput input)
    {
        var detections = DetectTempleNameChangeCandidates(input);
        return detections.Count == 1 ? detections[0] : null;
    }

    private static IReadOnlyList<TempleNameChangeDetection> DetectTempleNameChangeCandidates(TempleNameChangeDetectionInput input)
    {
        var detections = input.WomOnlyCandidates
            .Select(candidate => TempleNameChangeDetector.Detect(input with { WomOnlyCandidates = [candidate] }))
            .Where(x => x is not null)
            .Select(x => x!)
            .GroupBy(x => $"{x.PreviousPlayerId}:{NormalizeUsername(x.NewUsername).ToLowerInvariant()}")
            .Select(x => x.First())
            .ToList();

        var ambiguousPreviousPlayerIds = detections
            .GroupBy(x => x.PreviousPlayerId)
            .Where(x => x.Select(candidate => NormalizeUsername(candidate.NewUsername)).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            .Select(x => x.Key)
            .ToHashSet();

        return detections
            .Where(x => !ambiguousPreviousPlayerIds.Contains(x.PreviousPlayerId))
            .ToList();
    }

    private async Task<TempleNameChangeDetection?> TryPrepareRenameReviewBeforeSensitiveActionAsync(
        TrackerDbContext db,
        int? expectedPreviousPlayerId,
        string? expectedNewUsername,
        string? expectedEitherUsername,
        CancellationToken ct)
    {
        var normalizedNewUsername = NormalizeUsername(expectedNewUsername ?? "");
        var normalizedEitherUsername = NormalizeUsername(expectedEitherUsername ?? "");
        bool Matches(TempleNameChangeDetection x) =>
            (expectedPreviousPlayerId.HasValue && x.PreviousPlayerId == expectedPreviousPlayerId.Value) ||
            (!string.IsNullOrWhiteSpace(normalizedNewUsername) &&
             string.Equals(NormalizeUsername(x.NewUsername), normalizedNewUsername, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(normalizedEitherUsername) &&
             (string.Equals(NormalizeUsername(x.PreviousUsername), normalizedEitherUsername, StringComparison.OrdinalIgnoreCase) ||
              string.Equals(NormalizeUsername(x.NewUsername), normalizedEitherUsername, StringComparison.OrdinalIgnoreCase)));

        var existing = await db.LifecycleEvents.AsNoTracking()
            .Where(x => x.EventType == TempleNameChangeReviewEventTypes.Required && x.Status == "OPEN")
            .ToListAsync(ct);
        foreach (var required in existing)
        {
            if (ReadTempleDetection(required) is { } reserved && Matches(reserved))
                return reserved;
        }

        var input = await BuildTempleNameChangeDetectionInputAsync(db, ct);
        var detection = DetectTempleNameChangeCandidates(input).FirstOrDefault(Matches);
        if (detection is null && await MemberRenameEvidence.VerifiedAsync(db, ct) is { } member && Matches(member))
            detection = member;
        await using var services = scopeFactory.CreateAsyncScope();
        if (detection is not null && !await MayGuessRenameAsync(db, services.ServiceProvider, detection, ct)) return null;
        return detection is not null && await ReserveTempleNameChangeAsync(db, detection, ct) ? detection : null;
    }

    private async Task BlockSensitiveActionForRenameAsync(
        TrackerDbContext db,
        SocketMessageComponent component,
        TempleNameChangeDetection detection,
        int playerId,
        CancellationToken ct)
    {
        var message = BuildRenameGuardMessage(detection);
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = detection.PreviousPlayerId,
            EventType = "RENAME_ACTION_GUARD_BLOCKED",
            MetadataJson = JsonUtil.Serialize(new
            {
                PreviousUsername = detection.PreviousUsername,
                NewUsername = detection.NewUsername,
                PreviousPlayerId = detection.PreviousPlayerId,
                BlockedActionPlayerId = playerId,
                Source = "discord-action-guard",
                ChannelId = component.Channel.Id,
                DiscordMessageId = component.Message.Id
            }),
            Status = "DONE",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(ct);

        await UpdateComponentMessageAsync(
            component,
            BuildHandledEmbed(component.Message.Embeds.FirstOrDefault(), message, "rename"));
        ScheduleChannelMessageDelete(
            db,
            playerId,
            component.Channel.Id,
            component.Message.Id,
            "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED",
            new { Reason = "rename-candidate-guarded-action" });
        await db.SaveChangesAsync(ct);
    }

    private async Task<TempleNameChangeDetection?> TryPrepareRenameReviewForCommandAsync(
        IReadOnlyList<string> usernames,
        CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        foreach (var username in usernames)
        {
            var detection = await TryPrepareRenameReviewBeforeSensitiveActionAsync(
                db,
                expectedPreviousPlayerId: null,
                expectedNewUsername: null,
                expectedEitherUsername: username,
                ct);
            if (detection is not null) return detection;
        }

        return null;
    }

    private static string BuildRenameGuardMessage(TempleNameChangeDetection detection) =>
        $"Possible rename detected: `{detection.PreviousUsername}` -> `{detection.NewUsername}`. No action was applied; check the existing rename review.";

    private async Task<TempleNameChangeDetectionInput> BuildTempleNameChangeDetectionInputAsync(TrackerDbContext db, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var recentCutoff = now - TempleNameChangeDetectionWindow;
        var recentEvents = await db.LifecycleEvents
            .Where(x =>
                x.CreatedAt >= recentCutoff &&
                (x.EventType == "WOM_MISSING_ACTION_REQUIRED" ||
                 x.EventType == "TEMPLE_MISSING_ACTION_REQUIRED" ||
                 x.EventType == "MISSING_IN_ROSTER" ||
                 // Removal recovery needs historical missing events, but a resolved WOM-only name is no longer a candidate.
                 (x.EventType == "WOM_ONLY_ACTION_REQUIRED" && x.Status == "OPEN") ||
                 x.EventType == "WOM_ONLY_IGNORED" ||
                 x.EventType == "MERGE_ACTION_REQUIRED" ||
                 x.EventType == "WOM_MISSING_ACTION_APPLIED" ||
                 x.EventType == "TEMPLE_MISSING_ACTION_APPLIED"))
            .ToListAsync(ct);

        var oldCandidateEvents = recentEvents
            .Where(x => x.EventType is "WOM_MISSING_ACTION_REQUIRED" or "TEMPLE_MISSING_ACTION_REQUIRED" or "MISSING_IN_ROSTER")
            .ToList();
        var removedPlayerIds = recentEvents
            .Where(x => x.EventType is "WOM_MISSING_ACTION_APPLIED" or "TEMPLE_MISSING_ACTION_APPLIED")
            .Where(x => string.Equals(PickLifecycleValue(ReadLifecycleMetadata(x.MetadataJson), "Action"), "remove", StringComparison.OrdinalIgnoreCase))
            .Select(x => x.PlayerId)
            .ToHashSet();
        var playerIds = oldCandidateEvents
            .Where(x => x.EventType is "WOM_MISSING_ACTION_REQUIRED" or "TEMPLE_MISSING_ACTION_REQUIRED")
            .Select(x => x.PlayerId)
            .Concat(recentEvents
                .Where(x => x.EventType == "MISSING_IN_ROSTER")
                .Select(x => x.PlayerId))
            .Distinct()
            .ToList();
        var players = await db.Players
            .Where(x => playerIds.Contains(x.Id))
            .Select(x => new { x.Id, x.Username, x.CurrentRank, x.Status })
            .ToListAsync(ct);

        var oldCandidates = players
            .Where(x =>
                x.Status == PlayerStatus.MISSING_PENDING_REVIEW ||
                (x.Status == PlayerStatus.REMOVED_CONFIRMED && removedPlayerIds.Contains(x.Id)))
            .Select(x =>
            {
                var eligible = oldCandidateEvents.Where(ev => x.Status == PlayerStatus.REMOVED_CONFIRMED || ev.Status == "OPEN");
                var womMissing = eligible
                    .Where(ev => ev.PlayerId == x.Id && ev.EventType == "WOM_MISSING_ACTION_REQUIRED")
                    .OrderByDescending(ev => ev.CreatedAt)
                    .FirstOrDefault();
                var templeMissing = eligible
                    .Where(ev => ev.PlayerId == x.Id && ev.EventType == "TEMPLE_MISSING_ACTION_REQUIRED")
                    .OrderByDescending(ev => ev.CreatedAt)
                    .FirstOrDefault();
                var rosterMissing = eligible
                    .Where(ev => ev.PlayerId == x.Id && ev.EventType == "MISSING_IN_ROSTER")
                    .OrderByDescending(ev => ev.CreatedAt)
                    .FirstOrDefault();
                return new TempleNameChangeOldCandidate(
                    x.Id,
                    x.Username,
                    x.CurrentRank,
                    womMissing?.Id,
                    womMissing?.CreatedAt ?? rosterMissing?.CreatedAt,
                    templeMissing?.Id,
                    templeMissing?.CreatedAt ?? rosterMissing?.CreatedAt);
            })
            .Where(x =>
                (x.WomMissingCreatedAt.HasValue && x.WomMissingCreatedAt >= recentCutoff) ||
                (x.TempleMissingCreatedAt.HasValue && x.TempleMissingCreatedAt >= recentCutoff))
            .ToList();

        var ignoredUsernames = recentEvents
            .Where(x => x.EventType == "WOM_ONLY_IGNORED" && x.Status == "OPEN")
            .Select(x => NormalizeUsername(PickLifecycleValue(ReadLifecycleMetadata(x.MetadataJson), "Username", "Player") ?? ""))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var womOnlyCandidates = recentEvents
            .Where(x => x.EventType == "WOM_ONLY_ACTION_REQUIRED" && x.Status == "OPEN")
            .Select(x =>
            {
                var metadata = ReadLifecycleMetadata(x.MetadataJson);
                var username = PickLifecycleValue(metadata, "Username", "Player") ?? "";
                var role = PickLifecycleValue(metadata, "ActualWomRole") ?? "";
                return new TempleNameChangeWomOnlyCandidate(x.Id, username, role, x.CreatedAt);
            })
            .Where(x => !string.IsNullOrWhiteSpace(x.Username))
            .Where(x => !ignoredUsernames.Contains(NormalizeUsername(x.Username)))
            .ToList();

        var openMerges = recentEvents
            .Where(x => x.EventType == "MERGE_ACTION_REQUIRED" && x.Status == "OPEN")
            .Select(x =>
            {
                var metadata = ReadLifecycleMetadata(x.MetadataJson);
                return new TempleNameChangeOpenMerge(
                    PickLifecycleValue(metadata, "SuggestedPrevious", "PreviousPlayer"),
                    PickLifecycleValue(metadata, "NewPlayer", "Username", "Player"));
            })
            .ToList();

        var handledEvents = await db.LifecycleEvents
            .Where(x => x.EventType == TempleNameChangeReviewEventTypes.ActionApplied && x.CreatedAt >= recentCutoff)
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(ct);
        var handledPairs = handledEvents
            .Select(x =>
            {
                var metadata = ReadLifecycleMetadata(x.MetadataJson);
                return new TempleNameChangeHandledPair(
                    PickLifecycleValue(metadata, "PreviousUsername") ?? "",
                    PickLifecycleValue(metadata, "NewUsername") ?? "",
                    PickLifecycleValue(metadata, "Action") ?? "",
                    x.CreatedAt);
            })
            .Where(x => !string.IsNullOrWhiteSpace(x.PreviousUsername) && !string.IsNullOrWhiteSpace(x.NewUsername))
            .ToList();

        return new TempleNameChangeDetectionInput(
            now,
            TempleNameChangeDetectionWindow,
            oldCandidates,
            womOnlyCandidates,
            openMerges,
            handledPairs);
    }

    private static async Task<bool> ReserveTempleNameChangeAsync(
        TrackerDbContext db,
        TempleNameChangeDetection detection,
        CancellationToken ct)
    {
        await using var tx = db.Database.CurrentTransaction is null
            ? await ReviewCases.LockAsync(db, ct, detection.PreviousPlayerId) : null;
        var metadataJson = JsonUtil.Serialize(new
        {
            detection.PreviousUsername,
            detection.NewUsername,
            detection.PreviousPlayerId,
            detection.Rank,
            detection.WomRole,
            detection.WomMissingEventId,
            detection.TempleMissingEventId,
            WomOnlyEventId = detection.WomOnlyEventId,
            detection.WomNameChangeId,
            RelatedRequirementEventIds = new[] { detection.WomMissingEventId, detection.TempleMissingEventId, detection.WomOnlyEventId }
                .Where(x => x.HasValue)
                .Select(x => x!.Value)
                .Distinct()
                .OrderBy(x => x)
                .ToArray(),
            Source = detection.WomNameChangeId.HasValue ? TempleNameChangeReviewEventTypes.RecordedByWom : "discord-worker-conservative-detection",
            DetectedAt = DateTimeOffset.UtcNow
        });

        LifecycleEvent? required = new()
        {
            PlayerId = detection.PreviousPlayerId,
            EventType = TempleNameChangeReviewEventTypes.Required,
            MetadataJson = metadataJson,
            Status = "OPEN",
            CreatedAt = DateTimeOffset.UtcNow
        };
        // Lock the linked WOM evidence before checking reservations. Its
        // arbitrary owner can be a completely unrelated tracker player.
        if (await ReadPendingTempleRenameAsync(db, required, ct) is null) return false;
        var open = await db.LifecycleEvents
            .Where(x => x.EventType == TempleNameChangeReviewEventTypes.Required && x.Status == "OPEN")
            .ToListAsync(ct);
        open.RemoveAll(x => x.PlayerId != detection.PreviousPlayerId &&
            !(detection.WomOnlyEventId is { } womOnlyId && MetadataIntEquals(x.MetadataJson, "WomOnlyEventId", womOnlyId)) &&
            !MetadataStringEquals(x.MetadataJson, "NewUsername", detection.NewUsername));
        foreach (var existing in open) await db.Entry(existing).ReloadAsync(ct);
        // Never refresh DetectedAt or overwrite a confirmation. WOM's own record
        // does replace an open guess, including one that picked the wrong player.
        // A later record replaces an earlier one when they changed name again.
        if (open.Any(x => x.Status == "OPEN" && (!detection.WomNameChangeId.HasValue ||
                IsTempleNameChangeConfirmed(ReadLifecycleMetadata(x.MetadataJson)) ||
                (ReadTempleDetection(x) is { WomNameChangeId: not null } && (x.PlayerId != detection.PreviousPlayerId ||
                    MetadataStringEquals(x.MetadataJson, "NewUsername", detection.NewUsername))))))
            return true;
        if (open.FirstOrDefault(x => x.PlayerId == detection.PreviousPlayerId &&
                MetadataStringEquals(x.MetadataJson, "NewUsername", detection.NewUsername)) is { } sameGuess)
        {
            sameGuess.MetadataJson = metadataJson; // Same rename, so keep its card.
            open.Remove(sameGuess);
            required = null;
        }
        foreach (var guess in open) guess.Status = "DONE";

        if (required is not null) db.LifecycleEvents.Add(required);
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return true;
    }

    private async Task SuppressTempleNameChangeNoisyCardsAsync(TrackerDbContext db, LifecycleEvent requiredEvent, CancellationToken ct)
    {
        var metadata = ReadLifecycleMetadata(requiredEvent.MetadataJson);
        var previousUsername = NormalizeUsername(PickLifecycleValue(metadata, "PreviousUsername") ?? "");
        var newUsername = NormalizeUsername(PickLifecycleValue(metadata, "NewUsername") ?? "");
        var previousPlayerId = ExtractInt(requiredEvent.MetadataJson, "PreviousPlayerId") ?? requiredEvent.PlayerId;
        var womOnlyEventId = ExtractInt(requiredEvent.MetadataJson, "WomOnlyEventId");
        if (string.IsNullOrWhiteSpace(previousUsername) || string.IsNullOrWhiteSpace(newUsername)) return;

        var postedEvents = await db.LifecycleEvents
            .Where(x =>
                (x.PlayerId == previousPlayerId &&
                    (x.EventType == "WOM_MISSING_DISCORD_POSTED" ||
                     x.EventType == "TEMPLE_MISSING_DISCORD_POSTED")) ||
                x.EventType == "WOM_ONLY_DISCORD_POSTED")
            .OrderByDescending(x => x.CreatedAt)
            .Take(100)
            .ToListAsync(ct);

        foreach (var posted in postedEvents)
        {
            var expectedId = posted.EventType switch
            {
                "WOM_ONLY_DISCORD_POSTED" => womOnlyEventId,
                "WOM_MISSING_DISCORD_POSTED" => ExtractInt(requiredEvent.MetadataJson, "WomMissingEventId"),
                _ => ExtractInt(requiredEvent.MetadataJson, "TempleMissingEventId")
            };
            if (!expectedId.HasValue || !MetadataIntEquals(posted.MetadataJson, "RequiredEventId", expectedId.Value))
                continue;

            await SuppressTempleNameChangeNoisyCardAsync(db, requiredEvent, posted, previousUsername, newUsername, ct);
        }
    }

    private async Task SuppressTempleNameChangeNoisyCardAsync(
        TrackerDbContext db,
        LifecycleEvent requiredEvent,
        LifecycleEvent postedEvent,
        string previousUsername,
        string newUsername,
        CancellationToken ct,
        string? suppressionDescription = null,
        bool finished = false)
    {
        var alreadySuppressed = await db.LifecycleEvents
            .Where(x => x.EventType == TempleNameChangeReviewEventTypes.SuppressedCard)
            .ToListAsync(ct);
        // A restored message can be reserved by a different rename later.
        if (alreadySuppressed.Any(x =>
            MetadataIntEquals(x.MetadataJson, "RequiredEventId", requiredEvent.Id) &&
            MetadataIntEquals(x.MetadataJson, "PostedEventId", postedEvent.Id))) return;

        var channelId = ExtractUlong(postedEvent.MetadataJson, "ChannelId");
        var messageId = ExtractUlong(postedEvent.MetadataJson, "DiscordMessageId");
        var lookupKey = $"temple-name-change-suppress:{postedEvent.Id}";
        var (lookupState, liveDiscordMessage, resolvedChannelId, resolvedMessageId) = await TryGetPostedUserMessageAsync(postedEvent, lookupKey);
        if (lookupState == PostedMessageLookupState.Unknown)
        {
            SetLookupBackoff(lookupKey);
        }
        else if (lookupState == PostedMessageLookupState.Malformed)
        {
            postedEvent.Status = "DONE";
            return;
        }

        if (lookupState == PostedMessageLookupState.Found && liveDiscordMessage is not null)
        {
            await liveDiscordMessage.ModifyAsync(props =>
            {
                props.Components = new ComponentBuilder().Build();
                props.Embed = BuildHandledEmbed(
                    liveDiscordMessage.Embeds.FirstOrDefault(),
                    suppressionDescription ?? $"Suppressed by Temple name change review: {previousUsername} -> {newUsername}",
                    "rename");
            });
            InvalidateMessagePatchFingerprint(liveDiscordMessage.Id);
            resolvedChannelId = liveDiscordMessage.Channel.Id;
            resolvedMessageId = liveDiscordMessage.Id;
        }

        var finalChannelId = resolvedChannelId ?? channelId;
        var finalMessageId = resolvedMessageId ?? messageId;
        if (finalChannelId.HasValue && finalMessageId.HasValue)
        {
            var now = DateTimeOffset.UtcNow;
            ScheduleChannelMessageDelete(
                db,
                requiredEvent.PlayerId,
                finalChannelId.Value,
                finalMessageId.Value,
                "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED",
                new
                {
                    Reason = "temple-name-change-suppressed-card",
                    PostedEventId = postedEvent.Id,
                    postedEvent.EventType,
                    PreviousUsername = previousUsername,
                    NewUsername = newUsername
                },
                // Leave a result up long enough to be read, like any handled card.
                finished ? null : now.AddSeconds(10),
                finished ? null : now.AddMinutes(1),
                dedupeCompletedSchedules: false);
        }

        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = requiredEvent.PlayerId,
            EventType = TempleNameChangeReviewEventTypes.SuppressedCard,
            MetadataJson = JsonUtil.Serialize(new
            {
                RequiredEventId = requiredEvent.Id,
                PostedEventId = postedEvent.Id,
                postedEvent.EventType,
                PreviousUsername = previousUsername,
                NewUsername = newUsername,
                ChannelId = finalChannelId,
                DiscordMessageId = finalMessageId
            }),
            Status = "DONE",
            CreatedAt = DateTimeOffset.UtcNow
        });
    }

    private async Task PostMergeActionMessages(CancellationToken ct)
    {
        if (_client is null) return;
        var channel = await ResolveMessageChannelAsync(_options.ChannelId);
        if (channel is null) return;

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var requiredEvents = await db.LifecycleEvents
            .Where(x => x.EventType == "MERGE_ACTION_REQUIRED" && x.Status == "OPEN")
            .OrderBy(x => x.CreatedAt)
            .ToListAsync(ct);
        if (requiredEvents.Count == 0) return;

        var openRenames = (await db.LifecycleEvents.AsNoTracking()
                .Where(x => x.EventType == TempleNameChangeReviewEventTypes.Required && x.Status == "OPEN").ToListAsync(ct))
            .Select(ReadTempleDetection).Where(x => x is not null).ToList();
        var cases = await ReviewCases.ReadAsync(db, ct);
        foreach (var ev in requiredEvents)
        {
            var review = cases.Get(ev.PlayerId);
            if (review?.MergeRequiredId != ev.Id || cases.IsControlled(review.Player)) continue;
            // The rename card for this name finishes the merge, so don't ask twice.
            if (openRenames.Any(x => WomNameChanges.SameName(x!.NewUsername, review.Player.Username) &&
                (x.WomNameChangeId.HasValue || x.PreviousPlayerId == review.SuggestedPrevious?.Id))) continue;
            var mergePostedEvents = await db.LifecycleEvents
                .Where(x => x.PlayerId == ev.PlayerId && x.EventType == "MERGE_DISCORD_POSTED")
                .OrderByDescending(x => x.CreatedAt)
                .ThenByDescending(x => x.Id)
                .ToListAsync(ct);
            var posted = mergePostedEvents.FirstOrDefault(x => MetadataIntEquals(x.MetadataJson, "RequiredEventId", ev.Id));
            var observedPost = posted;
            if (posted is not null && WasRequeued(posted))
                posted = null; // Only the exact post deleted by the completed request is invalidated.
            IUserMessage? existing = null;
            if (posted is not null)
            {
                if (!MetadataStringEquals(posted.MetadataJson, "RefreshRequested", "true") &&
                    LifecycleMetadataMatcher.HasStringProperty(posted.MetadataJson, "ReviewVersion", review.Version, StringComparison.Ordinal))
                    continue;
                // Old buttons carried only PlayerId. Refresh live cards in place;
                // a historical post alone must not strand a changed/legacy case.
                var lookup = await TryGetPostedUserMessageAsync(posted, $"merge:{ev.Id}", requireConfirmedMissing: true);
                if (lookup.State is PostedMessageLookupState.Unknown or PostedMessageLookupState.Malformed) continue;
                existing = lookup.Message;
            }

            var newPlayer = review.Player.Username;
            var suggested = review.SuggestedPrevious?.Username ?? "Unknown";
            if (review.SuggestedPrevious is not null)
            {
                await CloseOpenTempleNameChangeForMergeAsync(db, suggested, newPlayer, ev.PlayerId, ct);
                await SuppressTempleMissingForMergeAsync(db, suggested, ev.PlayerId, ct);
            }
            var newPlayerDiscordGuess = await GuessDiscordMemberForNamesAsync([newPlayer], ct);
            var previousPlayerDiscordGuess = await GuessDiscordMemberForNamesAsync([suggested], ct);
            var embedBuilder = new EmbedBuilder()
                .WithTitle("Possible Rename Review")
                .WithColor(new Color(234, 179, 8))
                .WithDescription($"New: `{newPlayer}`\nSuggested previous: `{suggested}`\nChoose how to resolve this rename review.\nConfirming or reassigning removes the old name from WOM only if a fresh check shows the Member role.");
            AddDiscordGuessField(embedBuilder, "New Player", newPlayerDiscordGuess);
            AddDiscordGuessField(embedBuilder, "Suggested Previous", previousPlayerDiscordGuess);
            var embed = embedBuilder.Build();
            var components = BuildInlineMergeReviewComponents(ev.PlayerId, review.Version);
            var (current, transaction) = await LockReviewSlotAsync(db, ev, "MERGE_DISCORD_POSTED", observedPost, ct);
            await using var tx = transaction;
            if (!current || !await review.IsCurrentAsync(db, ct)) continue;
            var replacement = existing is null && observedPost is not null;
            if (replacement && !IsRecoveryChannel(channel, _options.ChannelId)) continue;
            if (existing is not null)
            {
                if (!await CanActivateAsync(db, ev, posted!, existing, newPlayer, ct, review)) continue;
                await existing.ModifyAsync(props =>
                {
                    props.Embed = embed;
                    props.Components = components;
                });
            }
            else
            {
                // A lost send response must not create another actionable
                // copy of the same version. Arm only the registered replacement.
                existing = await channel.SendMessageAsync(embed: embed, components: replacement ? null : components);
                posted = new LifecycleEvent
                {
                    PlayerId = ev.PlayerId,
                    EventType = "MERGE_DISCORD_POSTED",
                    Status = "DONE",
                    CreatedAt = DateTimeOffset.UtcNow
                };
                db.LifecycleEvents.Add(posted);
            }
            posted!.MetadataJson = JsonUtil.Serialize(new
            {
                InlinePromotionCard = IsInlineMergePost(posted),
                RefreshRequested = replacement,
                RequiredEventId = ev.Id,
                ReviewVersion = review.Version,
                NewPlayer = newPlayer,
                SuggestedPrevious = suggested,
                PreviousPlayerId = review.SuggestedPrevious?.Id,
                NewPlayerDiscordGuess = FormatDiscordGuessForFingerprint(newPlayerDiscordGuess),
                SuggestedPreviousDiscordGuess = FormatDiscordGuessForFingerprint(previousPlayerDiscordGuess),
                ChannelId = existing.Channel.Id,
                DiscordMessageId = existing.Id
            });
            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
            if (replacement) await existing.ModifyAsync(props => props.Components = components);
        }
    }

    private async Task<bool> HasOpenMergePendingForPreviousUsernameAsync(TrackerDbContext db, string username, CancellationToken ct)
    {
        var normalizedUsername = NormalizeUsername(username);
        if (string.IsNullOrWhiteSpace(normalizedUsername)) return false;
        var openMergeReviews = await MergeReviewPolicy.GetOpenReferencesAsync(db, ct);
        var player = await db.Players
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Username.ToLower() == normalizedUsername.ToLower(), ct);
        return player is not null
            ? MergeReviewPolicy.ControlsPreviousIdentity(openMergeReviews, player.Id, player.Username)
            : openMergeReviews.Any(x => string.Equals(
                x.SuggestedPreviousUsername,
                normalizedUsername,
                StringComparison.OrdinalIgnoreCase));
    }

    private async Task CloseOpenTempleNameChangeForMergeAsync(
        TrackerDbContext db,
        string previousUsername,
        string newUsername,
        int mergePlayerId,
        CancellationToken ct,
        int? requiredEventId = null)
    {
        var normalizedPrevious = NormalizeUsername(previousUsername);
        var normalizedNew = NormalizeUsername(newUsername);
        var openRequirements = await db.LifecycleEvents
            .Where(x => x.EventType == TempleNameChangeReviewEventTypes.Required && x.Status == "OPEN" &&
                        (!requiredEventId.HasValue || x.Id == requiredEventId.Value))
            .ToListAsync(ct);
        var postedTempleNameChangeEvents = await db.LifecycleEvents
            .Where(x => x.EventType == TempleNameChangeReviewEventTypes.DiscordPosted)
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(ct);
        foreach (var requirement in openRequirements)
        {
            var metadata = ReadLifecycleMetadata(requirement.MetadataJson);
            // A card posting by name is not a verified handoff. Only the exact
            // confirmation validated by live reconciliation may be completed.
            if (!requiredEventId.HasValue && IsTempleNameChangeConfirmed(metadata)) continue;
            var previous = NormalizeUsername(PickLifecycleValue(metadata, "PreviousUsername") ?? "");
            var current = NormalizeUsername(PickLifecycleValue(metadata, "NewUsername") ?? "");
            if (!string.Equals(previous, normalizedPrevious, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(current, normalizedNew, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var postedEvent in postedTempleNameChangeEvents.Where(x =>
                         MetadataIntEquals(x.MetadataJson, "RequiredEventId", requirement.Id)))
            {
                await SuppressTempleNameChangeNoisyCardAsync(
                    db,
                    requirement,
                    postedEvent,
                    previousUsername,
                    newUsername,
                    ct,
                    requiredEventId.HasValue && PickLifecycleValue(metadata, "TempleCheckedAt") is not null
                        ? RenameFinishedText(previousUsername, newUsername)
                        : $"Superseded by rename merge review: {previousUsername} -> {newUsername}",
                    finished: requiredEventId.HasValue);
            }

            requirement.Status = "DONE";
            db.LifecycleEvents.Add(new LifecycleEvent
            {
                PlayerId = mergePlayerId,
                EventType = "TEMPLE_NAME_CHANGE_RESOLVED_BY_MERGE",
                MetadataJson = JsonUtil.Serialize(new
                {
                    PreviousUsername = previousUsername,
                    NewUsername = newUsername,
                    RequiredEventId = requirement.Id,
                    MergePlayerId = mergePlayerId,
                    Source = "merge-review-created"
                }),
                Status = "DONE",
                CreatedAt = DateTimeOffset.UtcNow
            });
        }
    }

    private async Task SuppressTempleMissingForMergeAsync(TrackerDbContext db, string previousUsername, int mergePlayerId, CancellationToken ct)
    {
        var normalizedPrevious = NormalizeUsername(previousUsername);
        if (string.IsNullOrWhiteSpace(normalizedPrevious)) return;

        var oldPlayer = await db.Players.FirstOrDefaultAsync(x => x.Username.ToLower() == normalizedPrevious.ToLower(), ct);
        if (oldPlayer is null) return;
        var newUsername = await db.Players
            .Where(x => x.Id == mergePlayerId)
            .Select(x => x.Username)
            .FirstOrDefaultAsync(ct) ?? "";

        var recentSupersedeRows = await db.LifecycleEvents
            .Where(x =>
                x.PlayerId == mergePlayerId &&
                x.EventType == "MERGE_SUPERSEDED_TEMPLE_MISSING" &&
                x.CreatedAt >= DateTimeOffset.UtcNow.AddMinutes(-10))
            .ToListAsync(ct);
        var hasRecentSupersede = recentSupersedeRows.Any(x =>
            MetadataStringEquals(x.MetadataJson, "PreviousPlayer", oldPlayer.Username));
        if (!hasRecentSupersede)
        {
            db.LifecycleEvents.Add(new LifecycleEvent
            {
                PlayerId = mergePlayerId,
                EventType = "MERGE_SUPERSEDED_TEMPLE_MISSING",
                MetadataJson = JsonUtil.Serialize(new
                {
                    PreviousPlayer = oldPlayer.Username,
                    Source = "merge-review-pending"
                }),
                Status = "DONE",
                CreatedAt = DateTimeOffset.UtcNow
            });
        }

        var oldPosted = await db.LifecycleEvents
            .Where(x => x.PlayerId == oldPlayer.Id && x.EventType == "TEMPLE_MISSING_DISCORD_POSTED")
            .OrderByDescending(x => x.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (oldPosted is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(oldPosted.MetadataJson);
                if (TryReadUlong(doc.RootElement, "ChannelId", out var channelId) &&
                    TryReadUlong(doc.RootElement, "DiscordMessageId", out var messageId))
                {
                    await MarkSupersededMissingCardHandledAsync(
                        db,
                        oldPosted,
                        previousUsername,
                        newUsername,
                        ct);
                    ScheduleChannelMessageDelete(
                        db,
                        mergePlayerId,
                        channelId,
                        messageId,
                        "TEMPLE_MISSING_DISCORD_DELETE_SCHEDULED",
                        new { Reason = "temple-missing-superseded-by-merge", PreviousPlayer = oldPlayer.Username });
                }
            }
            catch
            {
                // best effort
            }
        }

        var oldWomPosted = await db.LifecycleEvents
            .Where(x => x.PlayerId == oldPlayer.Id && x.EventType == "WOM_MISSING_DISCORD_POSTED")
            .OrderByDescending(x => x.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (oldWomPosted is null) return;

        try
        {
            using var doc = JsonDocument.Parse(oldWomPosted.MetadataJson);
            if (TryReadUlong(doc.RootElement, "ChannelId", out var channelId) &&
                TryReadUlong(doc.RootElement, "DiscordMessageId", out var messageId))
            {
                await MarkSupersededMissingCardHandledAsync(
                    db,
                    oldWomPosted,
                    previousUsername,
                    newUsername,
                    ct);
                ScheduleChannelMessageDelete(
                    db,
                    mergePlayerId,
                    channelId,
                    messageId,
                    "WOM_MISSING_DISCORD_DELETE_SCHEDULED",
                    new { Reason = "wom-missing-superseded-by-merge", PreviousPlayer = oldPlayer.Username });
            }
        }
        catch
        {
            // best effort
        }
    }

    private async Task MarkSupersededMissingCardHandledAsync(
        TrackerDbContext db,
        LifecycleEvent postedEvent,
        string previousUsername,
        string newUsername,
        CancellationToken ct)
    {
        var handledRows = await db.LifecycleEvents
            .Where(x =>
                x.EventType == DiscordMergeCardRules.SupersededCardHandledEventType &&
                x.Status == "DONE")
            .ToListAsync(ct);
        if (handledRows.Any(x => MetadataIntEquals(x.MetadataJson, "PostedEventId", postedEvent.Id)) ||
            db.ChangeTracker.Entries<LifecycleEvent>().Any(x =>
                x.State != EntityState.Deleted &&
                x.Entity.EventType == DiscordMergeCardRules.SupersededCardHandledEventType &&
                MetadataIntEquals(x.Entity.MetadataJson, "PostedEventId", postedEvent.Id)))
        {
            return;
        }

        var lookupKey = $"merge-superseded-card:{postedEvent.Id}";
        var (lookupState, liveDiscordMessage, resolvedChannelId, resolvedMessageId) =
            await TryGetPostedUserMessageAsync(postedEvent, lookupKey);
        if (lookupState == PostedMessageLookupState.Unknown)
        {
            SetLookupBackoff(lookupKey);
            return;
        }

        var canRecordHandled = lookupState == PostedMessageLookupState.Missing;
        if (lookupState == PostedMessageLookupState.Found && liveDiscordMessage is not null)
        {
            // The card is about to move to a handled state. If the review is
            // later aborted or reassigned, the next open missing requirement
            // must be allowed to render the buttons again.
            InvalidateMessagePatchFingerprint(liveDiscordMessage.Id);
            if (liveDiscordMessage.Components is null || liveDiscordMessage.Components.Count == 0)
            {
                canRecordHandled = true;
            }
            else
            {
                try
                {
                    await liveDiscordMessage.ModifyAsync(props =>
                    {
                        props.Components = new ComponentBuilder().Build();
                        props.Embed = BuildHandledEmbed(
                            liveDiscordMessage.Embeds.FirstOrDefault(),
                            $"Superseded by rename review: {previousUsername} -> {newUsername}",
                            "rename");
                    });
                    canRecordHandled = true;
                }
                catch (Discord.Net.HttpException ex) when (IsDiscordMessageMissingOrInaccessible(ex))
                {
                    canRecordHandled = true;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Failed to mark superseded Discord card {MessageId} as handled; it will be retried.",
                        liveDiscordMessage.Id);
                }
            }
        }

        if (!canRecordHandled) return;

        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = postedEvent.PlayerId,
            EventType = DiscordMergeCardRules.SupersededCardHandledEventType,
            MetadataJson = JsonUtil.Serialize(new
            {
                PostedEventId = postedEvent.Id,
                PostedEventType = postedEvent.EventType,
                ChannelId = resolvedChannelId ?? ExtractUlong(postedEvent.MetadataJson, "ChannelId"),
                DiscordMessageId = resolvedMessageId ?? ExtractUlong(postedEvent.MetadataJson, "DiscordMessageId"),
                PreviousUsername = previousUsername,
                NewUsername = newUsername,
                Source = "merge-review"
            }),
            Status = "DONE",
            CreatedAt = DateTimeOffset.UtcNow
        });
    }

    private async Task ReconcileSupersededMergeCardsAsync(TrackerDbContext db, CancellationToken ct)
    {
        var openDeleteSchedules = await db.LifecycleEvents
            .Where(x =>
                x.Status == "OPEN" &&
                (x.EventType == "TEMPLE_MISSING_DISCORD_DELETE_SCHEDULED" ||
                 x.EventType == "WOM_MISSING_DISCORD_DELETE_SCHEDULED"))
            .ToListAsync(ct);
        var openDeleteMessageIds = openDeleteSchedules
            .Select(x => ExtractUlong(x.MetadataJson, "DiscordMessageId"))
            .Where(x => x.HasValue)
            .Select(x => x!.Value)
            .ToHashSet();

        if (openDeleteMessageIds.Count == 0) return;

        var completedMerges = await db.LifecycleEvents
            .Where(x => x.EventType == "MERGE_ACTION_APPLIED" && x.Status == "DONE")
            .OrderByDescending(x => x.CreatedAt)
            .Take(100)
            .ToListAsync(ct);

        foreach (var mergeEvent in completedMerges)
        {
            var metadata = ReadLifecycleMetadata(mergeEvent.MetadataJson);
            var action = PickLifecycleValue(metadata, "Action");
            if (!string.Equals(action, "confirm", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(action, "reassign", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var previousUsername = PickLifecycleValue(metadata, "PreviousPlayer");
            var newUsername = PickLifecycleValue(metadata, "CanonicalPlayer", "NewPlayer");
            if (string.IsNullOrWhiteSpace(previousUsername) || string.IsNullOrWhiteSpace(newUsername)) continue;

            var postedEvents = await db.LifecycleEvents
                .Where(x =>
                    x.PlayerId == mergeEvent.PlayerId &&
                    (x.EventType == "TEMPLE_MISSING_DISCORD_POSTED" ||
                     x.EventType == "WOM_MISSING_DISCORD_POSTED"))
                .OrderByDescending(x => x.CreatedAt)
                .Take(100)
                .ToListAsync(ct);

            foreach (var postedEvent in postedEvents)
            {
                var postedMessageId = ExtractUlong(postedEvent.MetadataJson, "DiscordMessageId");
                if (!postedMessageId.HasValue || !openDeleteMessageIds.Contains(postedMessageId.Value)) continue;

                var postedMetadata = ReadLifecycleMetadata(postedEvent.MetadataJson);
                var postedUsername = PickLifecycleValue(postedMetadata, "Player", "Username");
                if (!string.Equals(
                        NormalizeUsername(postedUsername ?? ""),
                        NormalizeUsername(previousUsername),
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                await MarkSupersededMissingCardHandledAsync(
                    db,
                    postedEvent,
                    previousUsername,
                    newUsername,
                    ct);
            }
        }
    }

    private async Task SupersedePromotionCardForMergeAsync(
        TrackerDbContext db,
        LifecycleEvent postedEvent,
        int candidateId,
        int ownerPlayerId,
        string source,
        int? mergeActionEventId,
        CancellationToken ct)
    {
        var metadata = ReadLifecycleMetadata(postedEvent.MetadataJson);
        var postedCandidateId = ExtractInt(postedEvent.MetadataJson, "CandidateId");
        if (postedCandidateId.HasValue) candidateId = postedCandidateId.Value;

        var channelId = ExtractUlong(postedEvent.MetadataJson, "ChannelId");
        var messageId = ExtractUlong(postedEvent.MetadataJson, "DiscordMessageId");
        var alreadySuperseded = string.Equals(
            PickLifecycleValue(metadata, "SupersededByMerge"),
            "true",
            StringComparison.OrdinalIgnoreCase);

        var lookupKey = $"promotion-supersede:{postedEvent.Id}";
        var (lookupState, liveDiscordMessage, resolvedChannelId, resolvedMessageId) =
            await TryGetPostedUserMessageAsync(postedEvent, lookupKey, requireConfirmedMissing: mergeActionEventId.HasValue);
        if (lookupState == PostedMessageLookupState.Unknown && !mergeActionEventId.HasValue)
        {
            SetLookupBackoff(lookupKey);
            return;
        }
        if (lookupState == PostedMessageLookupState.Malformed)
        {
            postedEvent.Status = "DONE";
            return;
        }

        if (lookupState == PostedMessageLookupState.Missing)
        {
            await RecordMissingTrackedMessageEventAsync(
                db,
                ownerPlayerId,
                "promotion",
                postedEvent.Id,
                null,
                resolvedChannelId ?? channelId,
                resolvedMessageId ?? messageId,
                "promotion-merge-superseded",
                ct);
        }
        else if (lookupState == PostedMessageLookupState.Found && liveDiscordMessage is not null)
        {
            await liveDiscordMessage.ModifyAsync(props =>
            {
                props.Components = new ComponentBuilder().Build();
                props.Embed = BuildHandledEmbed(
                    liveDiscordMessage.Embeds.FirstOrDefault(),
                    "Superseded by rename review; promotion will be re-evaluated.",
                    "rename");
            });
            resolvedChannelId = liveDiscordMessage.Channel.Id;
            resolvedMessageId = liveDiscordMessage.Id;
        }

        var finalChannelId = resolvedChannelId ?? channelId;
        var finalMessageId = resolvedMessageId ?? messageId;
        if (finalChannelId.HasValue && finalMessageId.HasValue)
        {
            ScheduleChannelMessageDelete(
                db,
                ownerPlayerId,
                finalChannelId.Value,
                finalMessageId.Value,
                "PROMOTION_DISCORD_DELETE_SCHEDULED",
                new
                {
                    CandidateId = candidateId,
                    Reason = "promotion-superseded-by-merge",
                    Source = source,
                    MergeActionEventId = mergeActionEventId
                });
        }

        postedEvent.MetadataJson = JsonUtil.Serialize(new
        {
            CandidateId = candidateId,
            DiscordMessageId = finalMessageId,
            ChannelId = finalChannelId,
            SupersededByMerge = true,
            SupersededAt = DateTimeOffset.UtcNow,
            SupersededByMergeActionEventId = mergeActionEventId,
            SupersedeReason = source
        });

        if (!alreadySuperseded)
        {
            db.LifecycleEvents.Add(new LifecycleEvent
            {
                PlayerId = ownerPlayerId,
                EventType = "PROMOTION_SUPERSEDED_BY_MERGE",
                MetadataJson = JsonUtil.Serialize(new
                {
                    CandidateId = candidateId,
                    Source = source,
                    MergeActionEventId = mergeActionEventId,
                    PromotionPostedEventId = postedEvent.Id,
                    ChannelId = finalChannelId,
                    DiscordMessageId = finalMessageId
                }),
                Status = "DONE",
                CreatedAt = DateTimeOffset.UtcNow
            });
        }
    }

    private static bool IsInlineMergePost(LifecycleEvent post) =>
        MetadataStringEquals(post.MetadataJson, "InlinePromotionCard", "true");

    private async Task RestorePromotionCardsAfterMergeAbortAsync(
        TrackerDbContext db,
        LifecycleEvent mergeActionEvent,
        CancellationToken ct)
    {
        var relatedPlayerIds = new HashSet<int> { mergeActionEvent.PlayerId };
        if (LifecycleMetadataMatcher.TryGetIntProperty(mergeActionEvent.MetadataJson, "PreviousPlayerId", out var previousId))
            relatedPlayerIds.Add(previousId);

        var pendingCandidates = await db.PromotionCandidates.Include(x => x.Player)
            .Where(x => x.Status == PromotionStatus.PENDING && relatedPlayerIds.Contains(x.PlayerId) &&
                        x.CreatedAt <= mergeActionEvent.CreatedAt && x.Player.Status != PlayerStatus.MERGE_SUGGESTED)
            .OrderBy(x => x.CreatedAt)
            .ToListAsync(ct);
        if (pendingCandidates.Count == 0) return;

        var candidateIds = pendingCandidates.Select(x => x.Id).ToArray();
        var postedEvents = new List<LifecycleEvent>();
        foreach (var owner in pendingCandidates.Select(x => x.Player).DistinctBy(x => x.Id))
            postedEvents.AddRange(await ReadPromotionPostsAsync(db.LifecycleEvents, owner.Id, owner.Username, ct));
        // One inline promotion and its rename review can share a Discord
        // message. Retiring that delivery must survive even a later abort.
        var retired = await db.LifecycleEvents.AsNoTracking().Where(x =>
            relatedPlayerIds.Contains(x.PlayerId) && x.EventType == ReviewCases.ReplacedCard &&
            x.Status == "DONE").ToListAsync(ct);
        var scheduledDeletes = await db.LifecycleEvents
            .Where(x => (x.EventType == "PROMOTION_DISCORD_DELETE_SCHEDULED" ||
                         x.EventType == "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED") && x.Status == "OPEN")
            .ToListAsync(ct);

        foreach (var postedEvent in postedEvents.Where(x =>
                     x.CreatedAt <= mergeActionEvent.CreatedAt &&
                     LifecycleMetadataMatcher.TryGetIntProperty(x.MetadataJson, "CandidateId", out var candidateId) &&
                     candidateIds.Contains(candidateId) &&
                     IsPromotionPostedSupersededByMerge(x)))
        {
            var channelId = ExtractUlong(postedEvent.MetadataJson, "ChannelId");
            var messageId = ExtractUlong(postedEvent.MetadataJson, "DiscordMessageId");
            if (channelId.HasValue && messageId.HasValue && retired.Any(x =>
                    MetadataUlongEquals(x.MetadataJson, "OldChannel", channelId.Value) &&
                    MetadataUlongEquals(x.MetadataJson, "OldMessage", messageId.Value)))
                continue; // Leave it superseded. The pending candidate gets a fresh post.
            foreach (var scheduledDelete in scheduledDeletes.Where(x =>
                         messageId.HasValue && MetadataUlongEquals(x.MetadataJson, "DiscordMessageId", messageId.Value) &&
                         (x.EventType == "PROMOTION_DISCORD_DELETE_SCHEDULED" ||
                          (channelId.HasValue && MetadataUlongEquals(x.MetadataJson, "ChannelId", channelId.Value) &&
                           LifecycleMetadataMatcher.TryGetStringProperty(x.MetadataJson, "Extra", out var extra) &&
                           MetadataStringEquals(extra, "Reason", "merge-action-handled")))))
            {
                DiscordDeleteScheduleMatcher.MarkCancelled(scheduledDelete, "promotion-card-restored", DateTimeOffset.UtcNow);
                scheduledDelete.Status = "DONE";
            }

            postedEvent.MetadataJson = JsonUtil.Serialize(new
            {
                CandidateId = LifecycleMetadataMatcher.TryGetIntProperty(postedEvent.MetadataJson, "CandidateId", out var id) ? id : (int?)null,
                DiscordMessageId = messageId,
                ChannelId = channelId,
                RenderFingerprint = (string?)null,
                SupersededByMerge = false,
                ReenableAfterMergeAbort = true,
                ReenabledAt = DateTimeOffset.UtcNow,
                MergeActionEventId = mergeActionEvent.Id
            });
        }
    }

    private async Task ProcessMergeActionUpdates(CancellationToken ct)
    {
        if (_client is null) return;
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var updates = await db.LifecycleEvents
            .Where(x => x.EventType == "MERGE_ACTION_APPLIED" && x.Status == "OPEN")
            .OrderBy(x => x.CreatedAt)
            .ToListAsync(ct);
        if (updates.Count == 0) return;

        var shouldRefreshPromotions = false;
        foreach (var update in updates)
        {
            var updateMetadata = ReadLifecycleMetadata(update.MetadataJson);
            var mergeAction = (PickLifecycleValue(updateMetadata, "Action") ?? "").Trim().ToLowerInvariant();
            if (IsIdentityMerge(mergeAction))
            {
                // Both the incoming and the canonical player's pre-rename cards
                // are stale. A replacement can already exist when cleanup runs.
                var candidateIds = ExtractIntArray(update.MetadataJson, "TransferredPendingCandidateIds").ToHashSet();
                candidateIds.UnionWith(await db.PromotionCandidates
                    .Where(x => x.PlayerId == update.PlayerId && x.Status == PromotionStatus.PENDING)
                    .Select(x => x.Id).ToListAsync(ct));
                var priorPosts = await db.LifecycleEvents
                    .Where(x => x.PlayerId == update.PlayerId && x.EventType == "PROMOTION_DISCORD_POSTED" && x.Id < update.Id)
                    .ToListAsync(ct);
                foreach (var post in priorPosts)
                {
                    if (!LifecycleMetadataMatcher.TryGetIntProperty(post.MetadataJson, "CandidateId", out var id) ||
                        !candidateIds.Contains(id) || ExtractInt(post.MetadataJson, "SupersededByMergeActionEventId").HasValue)
                        continue;
                    await SupersedePromotionCardForMergeAsync(
                        db, post, id, update.PlayerId, "merge-action-applied", update.Id, ct);
                }

                shouldRefreshPromotions = true;
            }
            else if (mergeAction == "abort")
            {
                await RestorePromotionCardsAfterMergeAbortAsync(db, update, ct);
                shouldRefreshPromotions = true;
            }

            var posts = await db.LifecycleEvents
                .Where(x => x.PlayerId == update.PlayerId && x.EventType == "MERGE_DISCORD_POSTED")
                .ToListAsync(ct);
            var posted = FindAppliedReviewPost(posts, update);
            if (posted is not null && !(mergeAction == "abort" && IsInlineMergePost(posted)))
            {
                try
                {
                    using var doc = JsonDocument.Parse(posted.MetadataJson);
                    if (TryReadUlong(doc.RootElement, "ChannelId", out var channelId) && TryReadUlong(doc.RootElement, "DiscordMessageId", out var messageId))
                    {
                        var channel = await ResolveMessageChannelAsync(channelId);
                        var msg = channel is null ? null : await channel.GetMessageAsync(messageId);
                        if (msg is IUserMessage userMessage)
                        {
                            await userMessage.ModifyAsync(props =>
                            {
                                props.Components = new ComponentBuilder().Build();
                                props.Embed = BuildHandledEmbed(userMessage.Embeds.FirstOrDefault(), "Handled via web/discord merge action", "approve");
                            });
                            ScheduleChannelMessageDelete(db, update.PlayerId, channelId, messageId, "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED", new { Reason = "merge-action-handled" });
                        }
                    }
                }
                catch { }
            }
            update.Status = "DONE";
        }
        await db.SaveChangesAsync(ct);

        if (shouldRefreshPromotions)
        {
            await PostPendingPromotionCandidates(ct);
        }
    }

    private static async Task<List<RenameCandidateOption>> GetRenameCandidateOptionsAsync(
        TrackerDbContext db,
        int newPlayerId,
        string? searchTerm,
        int maxOptions,
        CancellationToken ct)
    {
        var candidates = await db.Players
            .AsNoTracking()
            .Where(x =>
                x.Id != newPlayerId &&
                (x.Status == PlayerStatus.MISSING_PENDING_REVIEW || x.Status == PlayerStatus.REMOVED_CONFIRMED))
            .Select(x => new RenameCandidateOption(x.Id, x.Username, x.CurrentRank, x.Status, x.LastSeen))
            .ToListAsync(ct);

        var normalizedSearch = searchTerm?.Trim() ?? "";
        return candidates
            .Where(x => string.IsNullOrWhiteSpace(normalizedSearch) ||
                        x.Username.Contains(normalizedSearch, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.Status == PlayerStatus.MISSING_PENDING_REVIEW)
            .ThenByDescending(x => x.LastSeen)
            .ThenBy(x => x.Username)
            .Take(Math.Clamp(maxOptions, 1, 24))
            .ToList();
    }

    private static async Task<LifecycleEvent> UpsertOpenMergeEventAsync(
        TrackerDbContext db,
        int playerId,
        string eventType,
        string metadataJson,
        DateTimeOffset now)
    {
        var openEvents = await db.LifecycleEvents
            .Where(x => x.PlayerId == playerId && x.EventType == eventType && x.Status == "OPEN")
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .ToListAsync();
        if (openEvents.Count > 0)
        {
            openEvents[0].MetadataJson = metadataJson;
            foreach (var duplicate in openEvents.Skip(1))
            {
                duplicate.Status = "DONE";
            }
            return openEvents[0];
        }

        var lifecycle = new LifecycleEvent
        {
            PlayerId = playerId,
            EventType = eventType,
            MetadataJson = metadataJson,
            Status = "OPEN",
            CreatedAt = now
        };
        db.LifecycleEvents.Add(lifecycle);
        return lifecycle;
    }

    private async Task<List<ReviewCase>?> GetMergeCandidateOptionsAsync(int playerId, string version)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var cases = await ReviewCases.ReadAsync(db, CancellationToken.None);
        var review = cases.Get(playerId);
        if (review?.MergeRequiredId is null || !review.Matches(version) || cases.IsControlled(review.Player)) return null;
        var ids = await db.Players.AsNoTracking()
            .Where(x => x.Status == PlayerStatus.MISSING_PENDING_REVIEW)
            .OrderBy(x => x.Username)
            .Select(x => x.Id)
            .Take(10)
            .ToListAsync();
        if (review.SuggestedPrevious is not null) ids.Insert(0, review.SuggestedPrevious.Id);
        return ids.Distinct().Select(cases.Get).OfType<ReviewCase>()
            .Where(x => x.IsSelectablePrevious && cases.Find(x.Player.Username) == x.Player &&
                !cases.IsControlled(x.Player, playerId)).ToList();
    }

    private async Task<IMessageChannel?> ResolveMessageChannelAsync(ulong channelId)
    {
        if (testHooks?.ResolveMessageChannelAsync is not null)
        {
            var resolved = await testHooks.ResolveMessageChannelAsync(channelId);
            return resolved as IMessageChannel;
        }

        if (_client is null) return null;
        var channel = _client.GetChannel(channelId) as IMessageChannel;
        if (channel is not null) return channel;
        try
        {
            var restChannel = await _client.Rest.GetChannelAsync(channelId);
            return restChannel as IMessageChannel;
        }
        catch
        {
            return null;
        }
    }

    private async Task<string> QueuePriorityUpdateAsync(string usernameRaw, string requestedBy)
    {
        await using var updateScope = scopeFactory.CreateAsyncScope();
        var updateDb = updateScope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        // Preserve the usual case-insensitive spelling match. Fallback only
        // when needed: distinct legacy IDs can share a normalized username.
        var normalized = NormalizeUsername(usernameRaw);
        if (normalized.Length == 0) return "Please provide a player username.";
        var strict = await updateDb.Players
            .Where(x => x.Username.ToLower() == usernameRaw.ToLower())
            .Take(2).ToListAsync();
        if (strict.Count > 1) return "Multiple players match that spelling. No update was queued.";
        var foundPlayer = strict.SingleOrDefault();
        if (foundPlayer is null)
        {
            var names = await updateDb.Players.Select(x => new { x.Id, x.Username }).ToListAsync();
            var matches = names.Where(x =>
                    string.Equals(NormalizeUsername(x.Username), normalized, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray();
            if (matches.Length > 1)
                return "Multiple players match that name. Use the stored spelling, including spaces and underscores.";
            if (matches.SingleOrDefault() is { } match)
                foundPlayer = await updateDb.Players.SingleOrDefaultAsync(x => x.Id == match.Id && x.Username == match.Username);
        }
        if (foundPlayer is null)
        {
            return $"No player found for `{usernameRaw}`.";
        }

        var wasActive = foundPlayer.Status == PlayerStatus.ACTIVE;
        var templeGroupId = TempleRoster.GetGroupId(configuration);
        var inTemple = await IsPlayerInTempleGroupAsync(foundPlayer.Username, templeGroupId, CancellationToken.None);
        if (inTemple is null)
        {
            return "Temple membership could not be verified; no missing decision was created.";
        }
        var suppressedByPendingMerge = await HasOpenMergePendingForPreviousUsernameAsync(updateDb, foundPlayer.Username, CancellationToken.None);
        if (inTemple is false && foundPlayer.Status != PlayerStatus.REMOVED_CONFIRMED)
        {
            if (suppressedByPendingMerge)
            {
                // Keep the observed missing evidence open. The rename
                // review suppresses the independent action; it does
                // not erase or resolve the evidence.
            }
            else
            {
                foundPlayer.Status = PlayerStatus.MISSING_PENDING_REVIEW;
                await MissingReviewLifecycle.EnsureOpenPairAsync(
                    updateDb,
                    foundPlayer,
                    "discord-slash-update",
                    CancellationToken.None);
            }
        }

        if (wasActive && inTemple is true)
        {
            // One marker per accepted command. A request accepted while an
            // earlier lookup is running must retain its own rename recheck.
            updateDb.LifecycleEvents.Add(new LifecycleEvent
            {
                PlayerId = foundPlayer.Id,
                EventType = RenameReviewEventTypes.RecheckRequested,
                MetadataJson = JsonUtil.Serialize(new
                {
                    Player = foundPlayer.Username,
                    RequestedBy = requestedBy,
                    Source = "discord-slash-update"
                }),
                Status = "OPEN",
                CreatedAt = DateTimeOffset.UtcNow
            });
        }

        var request = new LifecycleEvent
        {
            PlayerId = foundPlayer.Id,
            EventType = "PRIORITY_UPDATE_REQUEST",
            MetadataJson = JsonUtil.Serialize(new
            {
                Player = foundPlayer.Username,
                RequestedBy = requestedBy,
                Source = "discord-slash-update"
            }),
            Status = "OPEN",
            CreatedAt = DateTimeOffset.UtcNow
        };
        updateDb.LifecycleEvents.Add(request);
        await updateDb.SaveChangesAsync();
        if (foundPlayer.Status is PlayerStatus.MISSING_PENDING_REVIEW or PlayerStatus.NEW_PENDING_REVIEW)
            queue.EnqueueMissingPriority(foundPlayer.Id, request.Id);
        else
            queue.EnqueueFront(foundPlayer.Id, request.Id);

        return foundPlayer.Status is PlayerStatus.MISSING_PENDING_REVIEW or PlayerStatus.NEW_PENDING_REVIEW
            ? $"`{foundPlayer.Username}` was queued as high-priority review."
            : $"Queued `{foundPlayer.Username}` for priority update.";
    }

    private async Task HandleSlashCommandAsync(SocketSlashCommand command)
    {
        var sw = Stopwatch.StartNew();
        var isDiscordRankAudit = string.Equals(command.Data.Name, DiscordRankAuditCommandName, StringComparison.OrdinalIgnoreCase);
        var privateOnly = isDiscordRankAudit || string.Equals(command.Data.Name, RequeueCommand, StringComparison.OrdinalIgnoreCase);
        var deferredPrivately = false;
        logger.LogInformation("Discord slash start: {Command} by {User}", command.Data.Name, command.User.Username);
        try
        {
            var adminLocked = IsAdminLockedSlashCommand(command.Data.Name);
            var allowed = !adminLocked || HasDiscordAdminRole(command.User);
            try
            {
                // Private recovery codes and rank audits cannot inherit a public deferral.
                var alreadyAcknowledged = command.HasResponded;
                if (privateOnly && alreadyAcknowledged)
                {
                    logger.LogWarning("Skipping an already acknowledged /{Command}.", command.Data.Name);
                    return;
                }

                if (!allowed)
                {
                    await DenySlashCommandAsync(command, alreadyAcknowledged);
                    return;
                }

                if (!alreadyAcknowledged)
                {
                    var deferEphemeral = IsEphemeralSlashCommand(command.Data.Name);
                    await command.DeferAsync(ephemeral: deferEphemeral);
                    deferredPrivately = deferEphemeral;
                    logger.LogInformation("Discord slash deferred: {Command} ephemeral={Ephemeral}", command.Data.Name, deferEphemeral);
                }
            }
            catch (Exception ex)
            {
                // Discord may have accepted the callback. Don't retry, follow up or run the command.
                logger.LogError(ex, "Could not confirm acknowledgment for /{Command}.", command.Data.Name);
                return;
            }
            finally
            {
                // Record the permission decision once, even on denial, skip or a lost callback.
                // No database work belongs on the path to the initial Discord response.
                await LogSlashCommandAsync(command, adminLocked, allowed);
            }

            if (string.Equals(command.Data.Name, "update", StringComparison.OrdinalIgnoreCase))
            {
                var usernameRaw = command.Data.Options.FirstOrDefault(x => x.Name == "player")?.Value?.ToString()?.Trim();
                if (string.IsNullOrWhiteSpace(usernameRaw))
                {
                    await RespondAndAutoDeleteAsync(command, "Please provide a player username.");
                    return;
                }

                var result = await QueuePriorityUpdateAsync(usernameRaw, command.User.Username);
                await RespondAndAutoDeleteAsync(command, result);
                return;
            }

            if (string.Equals(command.Data.Name, "set-pets", StringComparison.OrdinalIgnoreCase))
            {
                var petsUsername = command.Data.Options.FirstOrDefault(x => x.Name == "player")?.Value?.ToString()?.Trim();
                var countRaw = command.Data.Options.FirstOrDefault(x => x.Name == "count")?.Value;
                if (string.IsNullOrWhiteSpace(petsUsername) || countRaw is null || !int.TryParse(countRaw.ToString(), out var petCount) || petCount < 0)
                {
                    await RespondAndAutoDeleteAsync(command, "Please provide a valid player and pet count (0 or higher).", ephemeral: false);
                    return;
                }

                await using var petScope = scopeFactory.CreateAsyncScope();
                var petDb = petScope.ServiceProvider.GetRequiredService<TrackerDbContext>();
                var petWom = petScope.ServiceProvider.GetRequiredService<IWiseOldManClient>();
                var petsPlayer = await petDb.Players
                    .Include(x => x.Snapshots)
                    .FirstOrDefaultAsync(x => x.Username.ToLower() == petsUsername.ToLower());
                if (petsPlayer is null)
                {
                    await RespondAndAutoDeleteAsync(command, $"No player found for `{petsUsername}`.", ephemeral: false);
                    return;
                }

                petsPlayer.ManualPetOverride = petCount;
                var isRankUpgradeExcludedRole = await ReevaluatePlayerForManualPetsAsync(petDb, petWom, petsPlayer);
                await petDb.SaveChangesAsync();

                var confirmation = $"Manual pets set: `{petsPlayer.Username}` -> `{petCount}`.";
                var effectivePets = RankRules.EffectivePetCount(petsPlayer.StoredPetCount, petsPlayer.ManualPetOverride);
                if (effectivePets > petCount)
                    confirmation += $" The higher stored Temple count (`{effectivePets}`) still applies.";
                if (isRankUpgradeExcludedRole)
                    confirmation += " Player has a non-clan WiseOldMan role and is excluded from rank upgrades.";
                else if (petsPlayer.Snapshots.Count > 0)
                    confirmation += " Rank eligibility has been re-evaluated.";
                await RespondAndAutoDeleteAsync(command, confirmation, ephemeral: false);
                return;
            }

            if (string.Equals(command.Data.Name, "temple-add", StringComparison.OrdinalIgnoreCase))
            {
                var players = ParsePlayers(command);
                if (players.Count == 0)
                {
                    await RespondAndAutoDeleteAsync(command, "No valid player names found.", ephemeral: false);
                    return;
                }
                var renameDetection = await TryPrepareRenameReviewForCommandAsync(players, CancellationToken.None);
                if (renameDetection is not null)
                {
                    await RespondAndAutoDeleteAsync(command, BuildRenameGuardMessage(renameDetection), ephemeral: false);
                    return;
                }
                await RespondAndAutoDeleteAsync(command, await ExecuteTempleAddAsync(players), ephemeral: false);
                return;
            }

            if (string.Equals(command.Data.Name, "add", StringComparison.OrdinalIgnoreCase))
            {
                var players = ParsePlayers(command);
                if (players.Count == 0)
                {
                    await RespondAndAutoDeleteAsync(command, "Please provide one or more valid player names.", ephemeral: false);
                    return;
                }

                var renameDetection = await TryPrepareRenameReviewForCommandAsync(players, CancellationToken.None);
                if (renameDetection is not null)
                {
                    await RespondAndAutoDeleteAsync(command, BuildRenameGuardMessage(renameDetection), ephemeral: false);
                    return;
                }

                var templeEmbed = await ExecuteTempleAddAsync(players);
                await RespondAndAutoDeleteAsync(command, templeEmbed, ephemeral: false);

                var womEmbed = await ExecuteWomAddAsync(players);
                await RespondAndAutoDeleteAsync(command, womEmbed, ephemeral: false);
                return;
            }

            if (string.Equals(command.Data.Name, "remove", StringComparison.OrdinalIgnoreCase))
            {
                var players = ParsePlayers(command);
                if (players.Count == 0)
                {
                    await RespondAndAutoDeleteAsync(command, "Please provide one or more valid player names.", ephemeral: false);
                    return;
                }

                var renameDetection = await TryPrepareRenameReviewForCommandAsync(players, CancellationToken.None);
                if (renameDetection is not null)
                {
                    await RespondAndAutoDeleteAsync(command, BuildRenameGuardMessage(renameDetection), ephemeral: false);
                    return;
                }

                var templeEmbed = await ExecuteTempleRemoveAsync(players);
                await RespondAndAutoDeleteAsync(command, templeEmbed, ephemeral: false);

                var womEmbed = await ExecuteWomRemoveAsync(players);
                await RespondAndAutoDeleteAsync(command, womEmbed, ephemeral: false);
                return;
            }

            if (string.Equals(command.Data.Name, "temple-remove", StringComparison.OrdinalIgnoreCase))
            {
                var players = ParsePlayers(command);
                if (players.Count == 0)
                {
                    await RespondAndAutoDeleteAsync(command, "No valid player names found.", ephemeral: false);
                    return;
                }
                var renameDetection = await TryPrepareRenameReviewForCommandAsync(players, CancellationToken.None);
                if (renameDetection is not null)
                {
                    await RespondAndAutoDeleteAsync(command, BuildRenameGuardMessage(renameDetection), ephemeral: false);
                    return;
                }
                await RespondAndAutoDeleteAsync(command, await ExecuteTempleRemoveAsync(players), ephemeral: false);
                return;
            }

            if (string.Equals(command.Data.Name, "wom-add", StringComparison.OrdinalIgnoreCase))
            {
                var players = ParsePlayers(command);
                if (players.Count == 0)
                {
                    await RespondAndAutoDeleteAsync(command, BuildWomResultEmbed(
                        title: "WiseOldMan Add Failed",
                        success: false,
                        groupId: configuration.GetValue<int?>("WiseOldMan:GroupId") ?? 0,
                        players: [],
                        details: "Please provide one or more valid player names."), ephemeral: false);
                    return;
                }

                var renameDetection = await TryPrepareRenameReviewForCommandAsync(players, CancellationToken.None);
                if (renameDetection is not null)
                {
                    await RespondAndAutoDeleteAsync(command, BuildRenameGuardMessage(renameDetection), ephemeral: false);
                    return;
                }

                await RespondAndAutoDeleteAsync(command, await ExecuteWomAddAsync(players), ephemeral: false);
                return;
            }

            if (string.Equals(command.Data.Name, "wom-remove", StringComparison.OrdinalIgnoreCase))
            {
                var players = ParsePlayers(command);
                if (players.Count == 0)
                {
                    await RespondAndAutoDeleteAsync(command, BuildWomResultEmbed(
                        title: "WiseOldMan Remove Failed",
                        success: false,
                        groupId: configuration.GetValue<int?>("WiseOldMan:GroupId") ?? 0,
                        players: [],
                        details: "Please provide one or more valid player names."), ephemeral: false);
                    return;
                }

                var renameDetection = await TryPrepareRenameReviewForCommandAsync(players, CancellationToken.None);
                if (renameDetection is not null)
                {
                    await RespondAndAutoDeleteAsync(command, BuildRenameGuardMessage(renameDetection), ephemeral: false);
                    return;
                }

                await RespondAndAutoDeleteAsync(command, await ExecuteWomRemoveAsync(players), ephemeral: false);
                return;
            }

            if (string.Equals(command.Data.Name, "wom-role-update", StringComparison.OrdinalIgnoreCase))
            {
                var playerName = command.Data.Options.FirstOrDefault(x => x.Name == "player")?.Value?.ToString()?.Trim();
                var role = command.Data.Options.FirstOrDefault(x => x.Name == "rank")?.Value?.ToString()?.Trim();
                if (string.IsNullOrWhiteSpace(playerName) || string.IsNullOrWhiteSpace(role) || !IsAllowedWomRole(role))
                {
                    await RespondAndAutoDeleteAsync(command, BuildWomRoleUpdateEmbed(
                        title: "WiseOldMan Role Update Failed",
                        success: false,
                        groupId: configuration.GetValue<int?>("WiseOldMan:GroupId") ?? 0,
                        playerName: playerName ?? "N/A",
                        requestedRole: role ?? "N/A",
                        updatedRole: null,
                        womPlayerId: null,
                        displayName: null,
                        details: "Please provide a valid player and selectable rank."), ephemeral: false);
                    return;
                }

                await RespondAndAutoDeleteAsync(command, await ExecuteWomRoleUpdateAsync(command, playerName, role), ephemeral: false);
                return;
            }

            if (string.Equals(command.Data.Name, "wom-cache-refresh", StringComparison.OrdinalIgnoreCase))
            {
                await HandleWomCacheRefreshSlashCommandAsync(command);
                return;
            }

            if (string.Equals(command.Data.Name, "discord-guess", StringComparison.OrdinalIgnoreCase))
            {
                await HandleDiscordGuessSlashCommandAsync(command);
                return;
            }

            if (string.Equals(command.Data.Name, "discord-rank-check", StringComparison.OrdinalIgnoreCase))
            {
                await HandleDiscordRankCheckSlashCommandAsync(command);
                return;
            }

            if (isDiscordRankAudit)
            {
                if (deferredPrivately) await HandleDiscordRankAuditSlashCommandAsync(command);
                return;
            }

            if (string.Equals(command.Data.Name, "ungnomify", StringComparison.OrdinalIgnoreCase))
            {
                await HandleWomSpecialRankAuditSlashCommandAsync(command);
                return;
            }

            if (string.Equals(command.Data.Name, "discord-rank-set", StringComparison.OrdinalIgnoreCase))
            {
                await HandleDiscordRankSetSlashCommandAsync(command);
                return;
            }

            if (string.Equals(command.Data.Name, "discord-rank-review-post", StringComparison.OrdinalIgnoreCase))
            {
                await HandleDiscordRankReviewPostSlashCommandAsync(command);
                return;
            }

            if (string.Equals(command.Data.Name, "history", StringComparison.OrdinalIgnoreCase))
            {
                await HandleHistorySlashCommandAsync(command);
                return;
            }

            if (string.Equals(command.Data.Name, "clear", StringComparison.OrdinalIgnoreCase))
            {
                await HandleClearSlashCommandAsync(command);
                return;
            }

            if (string.Equals(command.Data.Name, "help", StringComparison.OrdinalIgnoreCase))
            {
                await HandleHelpSlashCommandAsync(command);
                return;
            }

            if (string.Equals(command.Data.Name, "rank-conditions", StringComparison.OrdinalIgnoreCase))
            {
                await HandleRankConditionsSlashCommandAsync(command);
                return;
            }

            if (string.Equals(command.Data.Name, OutsideCommand, StringComparison.OrdinalIgnoreCase))
            {
                await HandleOutsideSlashCommandAsync(command);
                return;
            }

            if (string.Equals(command.Data.Name, OutsideListCommand, StringComparison.OrdinalIgnoreCase))
            {
                await HandleOutsideListSlashCommandAsync(command);
                return;
            }

            if (string.Equals(command.Data.Name, PluginCheckCommand, StringComparison.OrdinalIgnoreCase))
            {
                await HandlePluginCheckSlashCommandAsync(command);
                return;
            }

            if (string.Equals(command.Data.Name, "unignore", StringComparison.OrdinalIgnoreCase))
            {
                await HandleWomUnignoreSlashCommandAsync(command);
                return;
            }

            if (string.Equals(command.Data.Name, "show-ignored", StringComparison.OrdinalIgnoreCase))
            {
                await HandleShowIgnoredSlashCommandAsync(command);
                return;
            }

            if (string.Equals(command.Data.Name, RequeueCommand, StringComparison.OrdinalIgnoreCase))
            {
                if (deferredPrivately) await HandleRequeueReviewCardSlashCommandAsync(command);
                return;
            }

            if (!string.Equals(command.Data.Name, "lookup", StringComparison.OrdinalIgnoreCase))
                return;

            var username = command.Data.Options.FirstOrDefault(x => x.Name == "player")?.Value?.ToString()?.Trim();
            if (string.IsNullOrWhiteSpace(username))
            {
                await RespondAndAutoDeleteAsync(command, "Please provide a player username.");
                return;
            }

            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
            var wiseOldManClient = scope.ServiceProvider.GetRequiredService<IWiseOldManClient>();

            var player = await db.Players
                .Where(x => x.Username.ToLower() == username.ToLower())
                .Select(x => new
                {
                    x.Username,
                    x.CurrentRank,
                    x.EligibleRank,
                    x.Status,
                    x.StoredPetCount,
                    x.ManualPetOverride,
                    x.LastSynced,
                    Latest = x.Snapshots
                        .OrderByDescending(s => s.Timestamp)
                        .Select(s => new
                        {
                            s.TotalLevel,
                            s.Ehb,
                            s.Ehp,
                            s.Collections
                        })
                        .FirstOrDefault()
                })
                .FirstOrDefaultAsync();

            if (player is null)
            {
                await RespondAndAutoDeleteAsync(command, $"No player found for `{username}`.");
                return;
            }

            var pets = RankRules.EffectivePetCount(player.StoredPetCount, player.ManualPetOverride);
            var lookupTempleGroupId = TempleRoster.GetGroupId(configuration);
            var lookupWomGroupId = configuration.GetValue<int?>("WiseOldMan:GroupId") ?? 0;
            var templeMembership = await IsPlayerInTempleGroupAsync(player.Username, lookupTempleGroupId, CancellationToken.None);
            var womAdded = await IsPlayerInWiseOldManGroupAsync(
                wiseOldManClient,
                player.Username,
                lookupWomGroupId,
                CancellationToken.None);

            var embed = new EmbedBuilder()
                .WithTitle($"Lookup: {player.Username}")
                .WithColor(new Color(59, 130, 246))
                .AddField("Current Rank", player.CurrentRank, true)
                .AddField("Status", player.Status.ToString(), true)
                .AddField("Total Level", player.Latest?.TotalLevel.ToString() ?? "N/A", true)
                .AddField("EHB", player.Latest is null ? "N/A" : player.Latest.Ehb.ToString("0.0", CultureInfo.InvariantCulture), true)
                .AddField("EHP", player.Latest is null ? "N/A" : player.Latest.Ehp.ToString("0.0", CultureInfo.InvariantCulture), true)
                .AddField("Collections", player.Latest?.Collections.ToString() ?? "N/A", true)
                .AddField("Pets", pets > 0 ? pets.ToString() : "N/A", true)
                .AddField("Temple", templeMembership is null ? "Unknown" : templeMembership.Value ? "Added" : "Missing", true)
                .AddField("WiseOldMan", FormatWomMembership(womAdded), true)
                .AddField("Last Synced (Swedish Time)", FormatSwedishTime(player.LastSynced), false)
                .WithTimestamp(DateTimeOffset.Now)
                .Build();

            await RespondAndAutoDeleteAsync(command, embed);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed handling /{Command}.", command.Data.Name);
            if (privateOnly && !deferredPrivately) return;
            await RespondAndAutoDeleteAsync(
                command,
                DiscordCommandErrorMessages.Format(ex),
                ephemeral: true);
        }
        finally
        {
            logger.LogInformation("Discord slash end: {Command} in {ElapsedMs}ms", command.Data.Name, sw.ElapsedMilliseconds);
        }
    }

    private async Task HandleClearSlashCommandAsync(SocketSlashCommand command)
    {
        var configuredChannelId = _options.ChannelId;
        if (!DiscordClearRules.CanRunInConfiguredChannel(command.ChannelId, configuredChannelId))
        {
            await RespondAndAutoDeleteAsync(
                command,
                "For safety, /clear must be run in the configured #rank-up channel. No messages were touched.");
            return;
        }

        if (!await _discordClearCommandLock.WaitAsync(0))
        {
            await RespondAndAutoDeleteAsync(
                command,
                "A /clear operation is already running. No messages were touched.");
            return;
        }

        try
        {
            var resolvedChannel = await ResolveMessageChannelAsync(configuredChannelId);
            if (resolvedChannel is null || resolvedChannel.Id != configuredChannelId)
            {
                logger.LogError(
                    "Refusing /clear because the configured Discord channel {ConfiguredChannelId} could not be resolved exactly.",
                    configuredChannelId);
                await RespondAndAutoDeleteAsync(
                    command,
                    "The configured #rank-up channel could not be resolved exactly. No messages were touched.");
                return;
            }

            if (resolvedChannel is not ITextChannel rankUpChannel)
            {
                logger.LogError(
                    "Refusing /clear because configured Discord channel {ConfiguredChannelId} is not a text channel.",
                    configuredChannelId);
                await RespondAndAutoDeleteAsync(
                    command,
                    "The configured #rank-up channel is not a text channel. No messages were touched.");
                return;
            }

            var messages = await GetAllDiscordMessagesForClearAsync(rankUpChannel, configuredChannelId);
            var clearCandidates = messages
                .Select(message => new DiscordClearMessage(
                    message.Id,
                    message.Timestamp,
                    message.Source == MessageSource.User && !message.Author.IsBot,
                    PluginCheck.IsList(message)))
                .ToArray();
            var messagesToDelete = DiscordClearRules
                .SelectMessagesToDelete(clearCandidates)
                .Select(candidate => candidate.Id)
                .ToHashSet();

            if (messagesToDelete.Count == 0)
            {
                await RespondAndAutoDeleteAsync(
                    command,
                    "No user messages or `/plugin-check` lists were found to clear. The quickguide and all other bot messages were left untouched.");
                return;
            }

            var deletedCount = await DeleteDiscordMessagesForClearAsync(
                rankUpChannel,
                configuredChannelId,
                messages.Where(message => messagesToDelete.Contains(message.Id)).ToArray());

            await RespondAndAutoDeleteAsync(
                command,
                $"Removed {deletedCount} message(s) from the configured #rank-up channel. " +
                "The oldest user message (the quickguide) and all bot messages other than `/plugin-check` lists were left untouched.");
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed handling /clear for the configured Discord channel {ConfiguredChannelId}.",
                configuredChannelId);
            await RespondAndAutoDeleteAsync(
                command,
                "Clear failed. Only the configured #rank-up channel was targeted; some eligible messages may have been removed before the failure.");
        }
        finally
        {
            _discordClearCommandLock.Release();
        }
    }

    private static async Task<IReadOnlyList<IMessage>> GetAllDiscordMessagesForClearAsync(
        IMessageChannel rankUpChannel,
        ulong expectedChannelId)
    {
        EnsureClearChannel(rankUpChannel, expectedChannelId);

        var messagesById = new Dictionary<ulong, IMessage>();
        ulong? beforeMessageId = null;

        while (true)
        {
            IEnumerable<IMessage> page = beforeMessageId is null
                ? await rankUpChannel
                    .GetMessagesAsync(DiscordClearPageSize, CacheMode.AllowDownload)
                    .FlattenAsync()
                : await rankUpChannel
                    .GetMessagesAsync(beforeMessageId.Value, Direction.Before, DiscordClearPageSize, CacheMode.AllowDownload)
                    .FlattenAsync();

            var pageMessages = page.ToArray();
            if (pageMessages.Length == 0)
            {
                break;
            }

            foreach (var message in pageMessages)
            {
                messagesById[message.Id] = message;
            }

            var oldestPageMessageId = pageMessages.Min(message => message.Id);
            if (pageMessages.Length < DiscordClearPageSize || beforeMessageId == oldestPageMessageId)
            {
                break;
            }

            beforeMessageId = oldestPageMessageId;
        }

        return messagesById.Values
            .OrderBy(message => message.Timestamp)
            .ThenBy(message => message.Id)
            .ToArray();
    }

    private static async Task<int> DeleteDiscordMessagesForClearAsync(
        ITextChannel rankUpChannel,
        ulong expectedChannelId,
        IReadOnlyCollection<IMessage> messages)
    {
        EnsureClearChannel(rankUpChannel, expectedChannelId);

        var bulkDeleteCutoff = DateTimeOffset.UtcNow - DiscordBulkDeleteMaxAge;
        var recentMessages = messages
            .Where(message => message.Timestamp > bulkDeleteCutoff)
            .OrderByDescending(message => message.Id)
            .ToArray();
        var oldMessages = messages
            .Where(message => message.Timestamp <= bulkDeleteCutoff)
            .OrderByDescending(message => message.Id)
            .ToArray();
        var deletedCount = 0;

        foreach (var batch in recentMessages.Chunk(DiscordClearPageSize))
        {
            if (batch.Length == 1)
            {
                await rankUpChannel.DeleteMessageAsync(batch[0].Id);
            }
            else
            {
                await rankUpChannel.DeleteMessagesAsync(batch.Select(message => message.Id));
            }

            deletedCount += batch.Length;
        }

        foreach (var message in oldMessages)
        {
            await rankUpChannel.DeleteMessageAsync(message.Id);
            deletedCount++;
        }

        return deletedCount;
    }

    private static void EnsureClearChannel(IMessageChannel channel, ulong expectedChannelId)
    {
        if (expectedChannelId == 0 || channel.Id != expectedChannelId)
        {
            throw new InvalidOperationException(
                $"Refusing Discord clear operation for channel {channel.Id}; expected configured channel {expectedChannelId}.");
        }
    }

    private async Task HandleDiscordGuessSlashCommandAsync(SocketSlashCommand command)
    {
        var playerRaw = command.Data.Options.FirstOrDefault(x => x.Name == "player")?.Value?.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(playerRaw))
        {
            await RespondAndAutoDeleteAsync(command, "Please provide a player username.", ephemeral: false);
            return;
        }

        using var timeout = new CancellationTokenSource(DiscordGuessCommandTimeout);
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
            var player = await db.Players
                .Where(x => x.Username.ToLower() == playerRaw.ToLower())
                .Select(x => new { x.Id, x.Username })
                .FirstOrDefaultAsync(timeout.Token);

            if (player is null)
            {
                await RespondAndAutoDeleteAsync(command, $"No player found for `{EscapeInlineCode(playerRaw)}`.", ephemeral: false);
                return;
            }

            var aliases = await GetDiscordGuessPlayerNamesAsync(db, player.Id, player.Username, timeout.Token);
            var guess = await GuessDiscordMemberForNamesAsync(aliases, timeout.Token);
            var embed = BuildDiscordGuessEmbed(player.Username, aliases, guess);
            await RespondAndAutoDeleteAsync(command, embed, ephemeral: false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            logger.LogWarning("Discord guess slash command timed out for {Player}.", playerRaw);
            await RespondAndAutoDeleteAsync(command, $"Discord guess timed out for `{EscapeInlineCode(playerRaw)}`. Try again in a moment.", ephemeral: false);
        }
    }

    private static Embed BuildDiscordGuessEmbed(
        string playerName,
        IReadOnlyList<string> aliases,
        DiscordMemberGuessResult guess)
    {
        var builder = new EmbedBuilder()
            .WithTitle($"Discord Guess: {playerName}")
            .WithColor(new Color(99, 102, 241))
            .WithTimestamp(DateTimeOffset.Now);

        var aliasText = aliases.Count == 0
            ? $"`{EscapeInlineCode(playerName)}`"
            : string.Join(", ", aliases.Take(8).Select(x => $"`{EscapeInlineCode(x)}`"));
        if (aliases.Count > 8)
        {
            aliasText += $" +{aliases.Count - 8} more";
        }

        builder.AddField("Names Used", aliasText, false);

        if (guess.Matches.Count == 0)
        {
            builder
                .WithDescription("No plausible Discord member match found.")
                .AddField("Result", "No mention will be shown on cards for this player unless another alias or linked account is added later.", false);
            return builder.Build();
        }

        var best = guess.Best!;
        var second = guess.Matches.Skip(1).FirstOrDefault();
        var showSingle =
            best.Strength == DiscordMemberMatchStrength.Exact ||
            (best.Strength == DiscordMemberMatchStrength.Strong && (second is null || second.Score < 85));

        if (showSingle)
        {
            var label = best.Strength == DiscordMemberMatchStrength.Exact ? "Exact match" : "Strong best guess";
            builder
                .WithDescription($"{label}: {best.Mention}")
                .AddField("Matched On", $"{best.Score}% via {best.MatchedField} `{EscapeInlineCode(best.MatchedValue)}`", true)
                .AddField("Player Alias", $"`{EscapeInlineCode(best.PlayerAlias)}`", true)
                .AddField("Source", best.FromDiscordSearch ? "Discord search + member cache" : "Member cache", true);
            return builder.Build();
        }

        builder.WithDescription("Possible Discord member matches:");
        var lines = guess.Matches.Select((match, index) =>
            $"{index + 1}. {match.Mention} - {match.Score}% via {match.MatchedField} `{EscapeInlineCode(match.MatchedValue)}` from `{EscapeInlineCode(match.PlayerAlias)}`");
        builder.AddField("Top Matches", string.Join("\n", lines), false);
        return builder.Build();
    }

    private async Task HandleDiscordRankCheckSlashCommandAsync(SocketSlashCommand command)
    {
        var playerRaw = command.Data.Options.FirstOrDefault(x => x.Name == "player")?.Value?.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(playerRaw))
        {
            await RespondAndAutoDeleteAsync(command, "Please provide a player username.", ephemeral: false);
            return;
        }

        using var timeout = new CancellationTokenSource(DiscordGuessCommandTimeout);
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
            var player = await db.Players
                .Where(x => x.Username.ToLower() == playerRaw.ToLower())
                .Select(x => new DiscordRankAuditPlayer(x.Id, x.Username, x.CurrentRank, x.Status))
                .FirstOrDefaultAsync(timeout.Token);

            if (player is null)
            {
                await RespondAndAutoDeleteAsync(command, $"No player found for `{EscapeInlineCode(playerRaw)}`.", ephemeral: false);
                return;
            }

            var hasWomRankMismatchIgnore = await HasOpenWomRankMismatchIgnoreAsync(db, player.Id, timeout.Token);
            player = player with { WomRankMismatchIgnored = hasWomRankMismatchIgnore };
            var result = await CheckDiscordRankForPlayerAsync(db, player, cachedMembers: null, timeout.Token);
            await RespondAndAutoDeleteAsync(command, BuildDiscordRankCheckEmbed(result), ephemeral: false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            logger.LogWarning("Discord rank check slash command timed out for {Player}.", playerRaw);
            await RespondAndAutoDeleteAsync(command, $"Discord rank check timed out for `{EscapeInlineCode(playerRaw)}`. Try again in a moment.", ephemeral: false);
        }
    }

    private async Task HandleDiscordRankAuditSlashCommandAsync(SocketSlashCommand command)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
            var results = await BuildDiscordRankAuditResultsAsync(db, timeout.Token);
            var embed = BuildDiscordRankAuditSummaryEmbed(results);
            var csv = BuildDiscordRankAuditCsv(results);
            await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
            await command.FollowupWithFileAsync(stream, $"discord-rank-audit-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.csv",
                embed: embed, ephemeral: true);
            await ScheduleInteractionResponseDeleteAsync(command);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            logger.LogWarning("Discord rank audit slash command timed out.");
            await RespondAndAutoDeleteAsync(command, "Discord rank audit timed out. Try again after the member cache has warmed up.", ephemeral: true);
        }
    }

    private async Task HandleWomSpecialRankAuditSlashCommandAsync(SocketSlashCommand command)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
            var wiseOldManClient = scope.ServiceProvider.GetRequiredService<IWiseOldManClient>();
            var rows = await BuildWomSpecialRankAuditRowsAsync(db, wiseOldManClient, timeout.Token);
            await RespondWithUngnomifyEmbedsAsync(command, rows);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            logger.LogWarning("WOM special rank audit slash command timed out.");
            await RespondAndAutoDeleteAsync(command, "WOM special rank audit timed out. Try again after the Wise Old Man cache has warmed up.", ephemeral: false);
        }
    }

    private static async Task<IReadOnlyList<UngnomifyRow>> BuildWomSpecialRankAuditRowsAsync(
        TrackerDbContext db,
        IWiseOldManClient wiseOldManClient,
        CancellationToken ct)
    {
        var trackedPlayers = await db.Players
            .Where(x => x.Status != PlayerStatus.REMOVED_CONFIRMED)
            .Select(x => new
            {
                x.Username,
                x.CurrentRank
            })
            .ToListAsync(ct);

        var trackedByUsername = trackedPlayers
            .GroupBy(x => UsernameRules.NormalizeUsername(x.Username), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase);
        var womRoles = await wiseOldManClient.GetMemberRolesAsync(ct);
        var rows = new List<UngnomifyRow>();

        foreach (var (usernameRaw, roleRaw) in womRoles)
        {
            var role = FormatWomSpecialRankAuditRole(roleRaw);
            if (role is null) continue;

            trackedByUsername.TryGetValue(UsernameRules.NormalizeUsername(usernameRaw), out var player);

            rows.Add(new UngnomifyRow(
                UsernameRules.NormalizeUsername(usernameRaw),
                player is null ? "Untracked" : FormatAuditRank(player.CurrentRank),
                role));
        }

        return rows
            .OrderBy(x => WomSpecialRankAuditRoleSortOrder(x.SpecialRank))
            .ThenBy(x => x.Username, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task RespondWithUngnomifyEmbedsAsync(SocketSlashCommand command, IReadOnlyList<UngnomifyRow> rows)
    {
        if (rows.Count == 0)
        {
            await RespondAndAutoDeleteAsync(command, "No current Goblin or Short green guy roles were found.", ephemeral: false);
            return;
        }

        foreach (var embed in BuildUngnomifyEmbeds(rows))
        {
            await RespondAndAutoDeleteAsync(command, embed, ephemeral: false);
        }
    }

    private static IReadOnlyList<Embed> BuildUngnomifyEmbeds(IReadOnlyList<UngnomifyRow> rows)
    {
        const int rowsPerEmbed = 40;
        var chunks = rows.Chunk(rowsPerEmbed).ToList();
        return chunks.Select((chunk, index) =>
        {
            var builder = new EmbedBuilder()
                .WithTitle(index == 0 ? "Ungnomify" : $"Ungnomify ({index + 1}/{chunks.Count})")
                .WithDescription("Current Goblin and Short green guy roles.")
                .WithColor(new Color(199, 163, 95))
                .AddField("Name", string.Join("\n", chunk.Select(x => x.Username)), true)
                .AddField("Current rank", string.Join("\n", chunk.Select(x => x.CurrentRank)), true)
                .AddField("Special rank", string.Join("\n", chunk.Select(x => x.SpecialRank)), true)
                .WithFooter($"Showing {chunk.Length} of {rows.Count} player(s).")
                .WithTimestamp(DateTimeOffset.Now);
            return builder.Build();
        }).ToList();
    }

    private static string? FormatWomSpecialRankAuditRole(string role)
    {
        var normalized = RankRules.NormalizeRankName(role);
        if (string.Equals(normalized, "goblin", StringComparison.OrdinalIgnoreCase)) return "Goblin";
        if (string.Equals(normalized, "short green guy", StringComparison.OrdinalIgnoreCase)) return "Short green guy";
        return null;
    }

    private static string FormatAuditRank(string rank) =>
        string.IsNullOrWhiteSpace(rank) ? "Unavailable" : RankRules.NormalizeRankName(rank);

    private static int WomSpecialRankAuditRoleSortOrder(string role) =>
        string.Equals(role, "Goblin", StringComparison.OrdinalIgnoreCase) ? 0 : 1;

    private async Task HandleDiscordRankReviewPostSlashCommandAsync(SocketSlashCommand command)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            if (!command.ChannelId.HasValue)
            {
                await RespondAndAutoDeleteAsync(command, "This command must be run in a Discord channel.", ephemeral: false);
                return;
            }

            var channel = await ResolveMessageChannelAsync(command.ChannelId.Value);
            if (channel is null)
            {
                await RespondAndAutoDeleteAsync(command, "Could not resolve the Discord channel for review cards.", ephemeral: false);
                return;
            }

            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
            var results = await BuildDiscordRankAuditResultsAsync(db, timeout.Token);
            var actionable = results
                .Where(IsActionableDiscordRankReviewResult)
                .OrderBy(x => DiscordRankAuditCsvSortOrder(x.Verdict))
                .ThenBy(x => RankRules.RankOrder(x.DatabaseRank))
                .ThenBy(x => x.Username, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var result in actionable)
            {
                timeout.Token.ThrowIfCancellationRequested();
                await channel.SendMessageAsync(
                    embed: BuildDiscordRankReviewEmbed(result),
                    components: BuildDiscordRankReviewComponents(result));
            }

            await RespondAndAutoDeleteAsync(
                command,
                $"Posted {actionable.Count} Discord rank review card(s). Wrong: {actionable.Count(x => x.Verdict == "WrongRankRole")}, multiple: {actionable.Count(x => x.Verdict == "MultipleRankRoles")}, missing: {actionable.Count(x => x.Verdict == "MissingExpectedRankRole")}.",
                ephemeral: false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            logger.LogWarning("Discord rank review post slash command timed out.");
            await RespondAndAutoDeleteAsync(command, "Discord rank review posting timed out. Try again in a moment.", ephemeral: false);
        }
    }

    private async Task HandleDiscordRankSetSlashCommandAsync(SocketSlashCommand command)
    {
        using var timeout = new CancellationTokenSource(DiscordGuessCommandTimeout);
        try
        {
            var guild = _client?.GetGuild(_options.GuildId);
            if (guild is null)
            {
                await RespondAndAutoDeleteAsync(command, "Discord guild is not available in the bot cache.", ephemeral: false);
                return;
            }

            var rank = command.Data.Options.FirstOrDefault(x => x.Name == "rank")?.Value?.ToString()?.Trim();
            if (string.IsNullOrWhiteSpace(rank) || !DiscordRankNames.Contains(rank, StringComparer.OrdinalIgnoreCase))
            {
                await RespondAndAutoDeleteAsync(command, "Please select a valid Discord rank role.", ephemeral: false);
                return;
            }

            var rankRoles = BuildDiscordRankRoleConfiguration(guild);
            if (rankRoles.MissingRanks.Contains(rank, StringComparer.OrdinalIgnoreCase))
            {
                await RespondAndAutoDeleteAsync(command, $"No configured Discord role ID for `{EscapeInlineCode(rank)}`.", ephemeral: false);
                return;
            }

            var selectedRole = rankRoles.RolesByRank[rank];
            var guildRole = guild.GetRole(selectedRole.RoleId);
            if (guildRole is null)
            {
                await RespondAndAutoDeleteAsync(command, $"Configured Discord role for `{EscapeInlineCode(rank)}` was not found in this guild.", ephemeral: false);
                return;
            }

            var guildUser = await ResolveSelectedGuildUserAsync(command, guild, timeout.Token);
            if (guildUser is null)
            {
                await RespondAndAutoDeleteAsync(command, "Please select a valid Discord guild member.", ephemeral: false);
                return;
            }

            var update = await ApplyDiscordRankRoleAsync(guildUser, selectedRole, rankRoles);
            var embed = BuildDiscordRankSetEmbed(guildUser, selectedRole, update.RemovedRoles, update.AddedRole, command.User.Username);
            await RespondAndAutoDeleteAsync(command, embed, ephemeral: false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            logger.LogWarning("Discord rank set slash command timed out.");
            await RespondAndAutoDeleteAsync(command, "Discord rank update timed out. Verify the member's roles before retrying.", ephemeral: false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Discord rank set slash command failed.");
            await RespondAndAutoDeleteAsync(command, "Discord rank update did not complete. Verify the member's roles before retrying.", ephemeral: false);
        }
    }

    private async Task<IReadOnlyList<DiscordRankAuditResult>> BuildDiscordRankAuditResultsAsync(TrackerDbContext db, CancellationToken ct)
    {
        var players = await db.Players
            .Where(x => x.Status != PlayerStatus.REMOVED_CONFIRMED)
            .OrderBy(x => x.Username)
            .Select(x => new DiscordRankAuditPlayer(x.Id, x.Username, x.CurrentRank, x.Status))
            .ToListAsync(ct);
        var ignoredMismatchPlayerIds = await db.LifecycleEvents
            .Where(x => x.EventType == "WOM_RANK_MISMATCH_IGNORED" && x.Status == "OPEN")
            .Select(x => x.PlayerId)
            .Distinct()
            .ToHashSetAsync(ct);
        players = players
            .Select(x => x with { WomRankMismatchIgnored = ignoredMismatchPlayerIds.Contains(x.Id) })
            .ToList();

        var cachedMembers = await GetCachedDiscordMembersAsync(ct);
        var results = new List<DiscordRankAuditResult>(players.Count);
        foreach (var player in players)
        {
            ct.ThrowIfCancellationRequested();
            results.Add(await CheckDiscordRankForPlayerAsync(db, player, cachedMembers, ct));
        }

        return results;
    }

    private async Task<DiscordRankAuditResult> CheckDiscordRankForPlayerAsync(
        TrackerDbContext db,
        DiscordRankAuditPlayer player,
        IReadOnlyList<DiscordMemberLookupCandidate>? cachedMembers,
        CancellationToken ct)
    {
        var normalizedRank = RankRules.NormalizeRankName(player.CurrentRank);
        if (string.Equals(normalizedRank, "Recruit", StringComparison.OrdinalIgnoreCase))
        {
            return DiscordRankAuditResult.Skipped(player, "SkippedRecruit", "Recruit is a retained legacy rank and is not mapped to a Discord role.");
        }

        if (!RankRules.IsKnownClanRank(normalizedRank))
        {
            return DiscordRankAuditResult.Skipped(player, "UnknownDatabaseRank", $"Database rank `{normalizedRank}` is not a known clan rank.");
        }

        var guild = testHooks?.RankGuild ?? _client?.GetGuild(_options.GuildId);
        if (guild is null)
        {
            return DiscordRankAuditResult.Skipped(player, "DiscordGuildUnavailable", "Discord guild is not available in the bot cache.");
        }

        var rankRoles = BuildDiscordRankRoleConfiguration(guild);
        if (rankRoles.MissingRanks.Contains(normalizedRank, StringComparer.OrdinalIgnoreCase))
        {
            return DiscordRankAuditResult.Skipped(player, "RankRoleMappingMissing", $"No configured Discord role ID for `{normalizedRank}`.");
        }

        var expectedRole = rankRoles.RolesByRank[normalizedRank];
        var aliases = await GetDiscordGuessPlayerNamesAsync(db, player.Id, player.Username, ct);
        var guess = cachedMembers is null
            ? await GuessDiscordMemberForNamesAsync(aliases, ct)
            : DiscordMemberGuessing.Guess(aliases, cachedMembers);
        var exactMatches = guess.Matches
            .Where(x => x.Strength == DiscordMemberMatchStrength.Exact)
            .GroupBy(x => x.UserId)
            .Select(x => x.OrderByDescending(m => m.Score).First())
            .ToList();

        if (exactMatches.Count == 0)
        {
            return DiscordRankAuditResult.Skipped(player, "NoExactDiscordMatch", "No exact Discord username/display/nickname match was found.");
        }

        if (exactMatches.Count > 1)
        {
            return DiscordRankAuditResult.Skipped(player, "AmbiguousExactDiscordMatch", $"{exactMatches.Count} exact Discord matches were found.");
        }

        var match = exactMatches[0];
        var guildUser = await ResolveGuildUserAsync(guild, match.UserId, ct);
        if (guildUser is null)
        {
            return DiscordRankAuditResult.WithMatch(
                player,
                "DiscordUserNotInGuild",
                "Exact match could not be resolved as a current guild member.",
                expectedRole,
                [],
                match);
        }

        return EvaluateDiscordRankMatch(player, expectedRole, GetDiscordRankRolesForUser(guildUser, rankRoles), match);
    }

    private static DiscordRankAuditResult EvaluateDiscordRankMatch(
        DiscordRankAuditPlayer player,
        DiscordRankRole expectedRole,
        IReadOnlyList<DiscordRankRole> foundRankRoles,
        DiscordMemberGuessMatch match)
    {
        var normalizedRank = RankRules.NormalizeRankName(player.CurrentRank);
        var verdict = foundRankRoles.Count switch
        {
            0 => "MissingExpectedRankRole",
            1 when foundRankRoles[0].RoleId == expectedRole.RoleId => "OK",
            1 when player.WomRankMismatchIgnored && RankRules.RankOrder(foundRankRoles[0].Rank) > RankRules.RankOrder(normalizedRank) => "AllowedHigherRankIgnored",
            1 => "WrongRankRole",
            _ => "MultipleRankRoles"
        };

        var details = verdict switch
        {
            "OK" => "Discord rank role matches the database rank.",
            "AllowedHigherRankIgnored" => "Discord rank role is higher than the database rank, but an open WOM rank mismatch ignore allows this exception.",
            "MissingExpectedRankRole" => "No configured rank role was found on the Discord member.",
            "WrongRankRole" => "A configured rank role was found, but it does not match the database rank.",
            _ => "Multiple configured rank roles were found on the Discord member."
        };

        return DiscordRankAuditResult.WithMatch(player, verdict, details, expectedRole, foundRankRoles, match);
    }

    private static Task<bool> HasOpenWomRankMismatchIgnoreAsync(TrackerDbContext db, int playerId, CancellationToken ct) =>
        db.LifecycleEvents.AnyAsync(x =>
            x.PlayerId == playerId &&
            x.EventType == "WOM_RANK_MISMATCH_IGNORED" &&
            x.Status == "OPEN",
            ct);

    private DiscordRankRoleConfiguration BuildDiscordRankRoleConfiguration(IGuild guild)
    {
        var rolesByRank = new Dictionary<string, DiscordRankRole>(StringComparer.OrdinalIgnoreCase);
        var missing = new List<string>();
        foreach (var rank in DiscordRankNames)
        {
            if (!TryGetConfiguredRankRoleId(rank, out var roleId))
            {
                missing.Add(rank);
                continue;
            }

            var role = guild.GetRole(roleId);
            rolesByRank[rank] = new DiscordRankRole(rank, roleId, role?.Name ?? $"Unknown role {roleId}");
        }

        var rankByRoleId = rolesByRank.Values.ToDictionary(x => x.RoleId, x => x.Rank);
        return new DiscordRankRoleConfiguration(rolesByRank, rankByRoleId, missing);
    }

    private bool TryGetConfiguredRankRoleId(string rank, out ulong roleId)
    {
        roleId = 0;
        var raw = _options.RankRoleIds
            .FirstOrDefault(x => string.Equals(RankRules.NormalizeRankName(x.Key), rank, StringComparison.OrdinalIgnoreCase))
            .Value;
        return !string.IsNullOrWhiteSpace(raw) && ulong.TryParse(raw, out roleId) && roleId > 0;
    }

    private static IReadOnlyList<DiscordRankRole> GetDiscordRankRolesForUser(
        IGuildUser guildUser,
        DiscordRankRoleConfiguration rankRoles)
    {
        var rankRoleIds = rankRoles.RankByRoleId.Keys.ToHashSet();
        var roleIds = guildUser is SocketGuildUser socketUser
            ? socketUser.Roles.Select(x => x.Id)
            : guildUser.RoleIds;

        return roleIds
            .Where(rankRoleIds.Contains)
            .Distinct()
            .Select(roleId =>
            {
                var rank = rankRoles.RankByRoleId[roleId];
                return rankRoles.RolesByRank[rank];
            })
            .OrderBy(x => RankRules.RankOrder(x.Rank))
            .ToList();
    }

    private static IReadOnlyList<string> GetDiscordRoleNamesForUser(
        IGuildUser guildUser,
        IGuild guild)
    {
        var roleIds = guildUser is SocketGuildUser socketUser
            ? socketUser.Roles.Select(x => x.Id)
            : guildUser.RoleIds;

        return roleIds
            .Distinct()
            .Select(guild.GetRole)
            .OfType<IRole>()
            .Select(x => x.Name)
            .ToList();
    }

    private static IReadOnlyList<DiscordRankRole> GetDiscordGuestRolesForUser(
        IGuildUser guildUser,
        IGuild guild,
        DiscordRankRoleConfiguration rankRoles)
    {
        var rankRoleIds = rankRoles.RankByRoleId.Keys.ToHashSet();
        var roleIds = guildUser is SocketGuildUser socketUser
            ? socketUser.Roles.Select(x => x.Id)
            : guildUser.RoleIds;

        return roleIds
            .Where(x => !rankRoleIds.Contains(x))
            .Distinct()
            .Select(guild.GetRole)
            .OfType<IRole>()
            .Where(x => string.Equals(x.Name, PromotionDiscordActionRules.GuestRoleName, StringComparison.OrdinalIgnoreCase))
            .Select(x => new DiscordRankRole(PromotionDiscordActionRules.GuestRoleName, x.Id, x.Name))
            .ToList();
    }

    private static async Task<DiscordRankRoleUpdateResult> ApplyDiscordRankRoleAsync(
        IGuildUser guildUser,
        DiscordRankRole selectedRole,
        DiscordRankRoleConfiguration rankRoles)
    {
        var existingRankRoles = GetDiscordRankRolesForUser(guildUser, rankRoles);
        var removeRoleIds = existingRankRoles
            .Where(x => x.RoleId != selectedRole.RoleId)
            .Select(x => x.RoleId)
            .Distinct()
            .ToList();
        var userRoleIds = guildUser is SocketGuildUser socketUser
            ? socketUser.Roles.Select(x => x.Id).ToHashSet()
            : guildUser.RoleIds.ToHashSet();
        var addRole = !userRoleIds.Contains(selectedRole.RoleId);

        // Discord role changes are separate requests. An add failure must never
        // leave a member without their previous role.
        if (addRole)
        {
            await guildUser.AddRoleAsync(selectedRole.RoleId);
        }

        foreach (var roleId in removeRoleIds)
        {
            await guildUser.RemoveRoleAsync(roleId);
        }

        var removedRoles = existingRankRoles
            .Where(x => removeRoleIds.Contains(x.RoleId))
            .ToList();
        return new DiscordRankRoleUpdateResult(removedRoles, addRole);
    }

    private static async Task<IGuildUser?> ResolveGuildUserAsync(IGuild guild, ulong userId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (guild is SocketGuild socket && socket.GetUser(userId) is { } socketUser) return socketUser;
        return await guild.GetUserAsync(userId, CacheMode.AllowDownload);
    }

    private static async Task<IGuildUser?> ResolveSelectedGuildUserAsync(SocketSlashCommand command, SocketGuild guild, CancellationToken ct)
    {
        var userValue = command.Data.Options.FirstOrDefault(x => x.Name == "user")?.Value;
        return userValue switch
        {
            IGuildUser guildUser => guildUser,
            IUser user => await ResolveGuildUserAsync(guild, user.Id, ct),
            ulong userId => await ResolveGuildUserAsync(guild, userId, ct),
            _ when ulong.TryParse(userValue?.ToString(), out var parsedUserId) => await ResolveGuildUserAsync(guild, parsedUserId, ct),
            _ => null
        };
    }

    private const string StaleDiscordRank =
        "This Discord rank review changed or can no longer be verified. No roles were changed. Run /discord-rank-review-post again or use /discord-rank-set manually.";

    // A cached suggestion is useful for discovery, not evidence for a role write.
    // Read the selected member's current identity and roles directly from Discord.
    private async Task<IGuildUser?> ReadRankMemberAsync(IGuild guild, ulong userId)
    {
        if (guild.Id != _options.GuildId || userId == 0) return null;
        try
        {
            IGuildUser? member = testHooks?.RankGuild is not null
                ? await guild.GetUserAsync(userId)
                : await _client!.Rest.GetGuildUserAsync(guild.Id, userId, new RequestOptions { Timeout = 12000 });
            return member?.Id == userId && member.GuildId == guild.Id ? member : null;
        }
        catch (Discord.Net.HttpException ex) when (ex.DiscordCode is DiscordErrorCode.UnknownMember or DiscordErrorCode.UnknownUser)
        {
            return null;
        }
    }

    private static bool SameRankUsername(string username, string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        string.Equals(NormalizeUsername(username), NormalizeUsername(value), StringComparison.OrdinalIgnoreCase);

    private static async Task<DiscordMemberGuessMatch?> CurrentRankMatchAsync(
        Player player, IGuild guild, IGuildUser member)
    {
        // Discovery includes historical suggestions, even aborted and unchosen
        // players. Only the current RSN, with tracker normalization, authorizes
        // a write. Check all member fields for duplicates before scoring display data.
        bool Matches(IGuildUser user) => !user.IsBot &&
            (SameRankUsername(player.Username, user.Nickname) || SameRankUsername(player.Username, user.DisplayName) ||
             SameRankUsername(player.Username, user.GlobalName) || SameRankUsername(player.Username, user.Username));

        if (!Matches(member) || guild is SocketGuild { HasAllMembers: false }) return null;
        var roster = await guild.GetUsersAsync(CacheMode.CacheOnly);
        if (roster.Any(x => x.Id != member.Id && Matches(x))) return null;

        var guess = DiscordMemberGuessing.Guess([NormalizeUsername(player.Username)], [ToLookupCandidate(member, false)]);
        var match = PromotionDiscordActionRules.FindUniqueExactMatch(guess);
        return match is not null && SameRankUsername(player.Username, match.MatchedValue) ? match : null;
    }

    private static async Task<Player?> ReadRankPlayerAsync(TrackerDbContext db, int playerId)
    {
        var player = await db.Players.AsNoTracking().SingleOrDefaultAsync(x => x.Id == playerId);
        if (player is null || player.Status != PlayerStatus.ACTIVE || !RankRules.IsKnownClanRank(player.CurrentRank))
            return null;
        var cases = await ReviewCases.ReadAsync(db, CancellationToken.None);
        var review = cases.Get(player.Id);
        // Use the same exact-requirement reservation as approval. A newer
        // historical post for another requirement must not reassign the pair.
        if (review is null || review.Player.Status != player.Status || review.Player.Username != player.Username ||
            cases.IsAmbiguous(player.Username) || cases.IsControlledByTemple(player.Id) || review.HasMissingEvidence ||
            await MergeReviewPolicy.BlocksPromotionAsync(db, player.Id, player.Username, CancellationToken.None))
            return null;
        return player;
    }

    private string DiscordRankReviewVersion(DiscordRankAuditResult card) =>
        ReviewCases.Fingerprint(new
        {
            card.PlayerId, card.Username, card.PlayerStatus, card.DatabaseRank, card.WomRankMismatchIgnored,
            card.DiscordUserId, card.PlayerAlias, card.MatchedField, card.MatchedValue, card.ExpectedRoleId,
            FoundRoleIds = card.FoundRoleIds.Order(),
            // The manual menu offers every configured rank, not just the expected one.
            RankMap = DiscordRankNames.Select(rank => new
            {
                Rank = rank,
                Id = TryGetConfiguredRankRoleId(rank, out var roleId) ? roleId : 0UL
            })
        });

    private async Task HandleDiscordRankReviewButtonAsync(SocketMessageComponent component, string[] parts)
    {
        if (parts[1] == "dismiss")
        {
            await RespondToComponentAsync(component, "Dismissed Discord rank review card.", ephemeral: true);
            await DeleteDiscordRankReviewCardAsync(component);
            return;
        }
        if (parts[1] != "accept")
        {
            await RespondToComponentAsync(component, "Unknown action.", ephemeral: true);
            return;
        }
        await ApplyDiscordRankReviewRoleAsync(component, parts, manualRank: null);
    }

    private async Task HandleDiscordRankReviewManualSelectAsync(SocketMessageComponent component, string customId)
    {
        var parts = customId.Split(':');
        var rank = component.Data.Values.FirstOrDefault();
        if (parts.Length < 2 || parts[0] != "drankreview" || parts[1] != "manual" ||
            !DiscordRankNames.Contains(rank, StringComparer.OrdinalIgnoreCase))
        {
            await RespondToComponentAsync(component, "Malformed rank selection.", ephemeral: true);
            return;
        }
        await ApplyDiscordRankReviewRoleAsync(component, parts, rank);
    }

    private async Task ApplyDiscordRankReviewRoleAsync(SocketMessageComponent component, string[] parts, string? manualRank)
    {
        if (parts.Length != 5 || !int.TryParse(parts[2], out var playerId) ||
            !ulong.TryParse(parts[3], out var userId) || parts[4].Length != 32)
        {
            await RespondToComponentAsync(component, StaleDiscordRank, ephemeral: true);
            return;
        }

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
            await using var tx = await ReviewCases.LockAsync(db, CancellationToken.None, playerId);
            var guild = testHooks?.RankGuild ?? _client?.GetGuild(_options.GuildId);
            if (guild is null || await ReadRankMemberAsync(guild, userId) is not { } member)
            {
                await RespondToComponentAsync(component, StaleDiscordRank, ephemeral: true);
                return;
            }
            var player = await ReadRankPlayerAsync(db, playerId);
            var roles = BuildDiscordRankRoleConfiguration(guild);
            if (player is null ||
                !roles.RolesByRank.TryGetValue(RankRules.NormalizeRankName(player.CurrentRank), out var expected) ||
                await CurrentRankMatchAsync(player, guild, member) is not { } match)
            {
                await RespondToComponentAsync(component, StaleDiscordRank, ephemeral: true);
                return;
            }

            var audit = new DiscordRankAuditPlayer(player.Id, player.Username, player.CurrentRank, player.Status,
                await HasOpenWomRankMismatchIgnoreAsync(db, player.Id, CancellationToken.None));
            var found = GetDiscordRankRolesForUser(member, roles);
            var current = EvaluateDiscordRankMatch(audit, expected, found, match);
            // The manual menu may intentionally choose another rank, but never
            // another player or a changed review. /discord-rank-set is independent.
            if (!IsActionableDiscordRankReviewResult(current) || DiscordRankReviewVersion(current) != parts[4] ||
                (manualRank is null && audit.WomRankMismatchIgnored &&
                    found.Any(x => RankRules.RankOrder(x.Rank) > RankRules.RankOrder(player.CurrentRank))) ||
                !roles.RolesByRank.TryGetValue(manualRank ?? expected.Rank, out var selectedRole) ||
                guild.GetRole(selectedRole.RoleId) is null)
            {
                await RespondToComponentAsync(component, StaleDiscordRank, ephemeral: true);
                return;
            }

            var update = await ApplyDiscordRankRoleAsync(member, selectedRole, roles);
            if (tx is not null) await tx.CommitAsync();
            var actionLabel = manualRank is null ? "Accepted" : "Manual rank";
            var removedText = update.RemovedRoles.Count == 0
                ? "none"
                : string.Join(", ", update.RemovedRoles.Select(x => x.RoleName));
            await RespondToComponentAsync(
                component,
                $"{actionLabel}: set {member.Mention} to {FormatDiscordRoleMention(selectedRole.RoleId, selectedRole.RoleName)}. Removed: {removedText}.",
                ephemeral: true);
            await DeleteDiscordRankReviewCardAsync(component);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed applying Discord rank review action.");
            await RespondToComponentAsync(component, "Discord rank update did not complete. Verify the member's roles before retrying.", ephemeral: true);
        }
    }

    private static async Task DeleteDiscordRankReviewCardAsync(SocketMessageComponent component)
    {
        try
        {
            await component.Message.DeleteAsync();
        }
        catch
        {
            // best-effort cleanup; the ephemeral acknowledgement above still tells the officer what happened.
        }
    }

    private static bool IsActionableDiscordRankReviewResult(DiscordRankAuditResult result) =>
        result.PlayerStatus == PlayerStatus.ACTIVE && result.DiscordUserId.HasValue &&
        SameRankUsername(result.Username, result.MatchedValue) &&
        result.Verdict is "WrongRankRole" or "MultipleRankRoles" or "MissingExpectedRankRole";

    private static Embed BuildDiscordRankReviewEmbed(DiscordRankAuditResult result)
    {
        var currentRoles = FormatDiscordRoleMentions(result.FoundRoleIds, result.FoundRoleNames);
        return new EmbedBuilder()
            .WithTitle("Discord Rank Review")
            .WithColor(new Color(245, 158, 11))
            .WithDescription("Review the exact Discord match before applying a role change.")
            .AddField("Player", result.Username, true)
            .AddField("Discord Member", result.DiscordMention ?? "N/A", true)
            .AddField("Verdict", result.Verdict, true)
            .AddField("Should Have", FormatDiscordRoleMention(result.ExpectedRoleId, result.ExpectedRoleName), true)
            .AddField("Currently Has", currentRoles, true)
            .AddField("Matched On", string.IsNullOrWhiteSpace(result.MatchedField) ? "N/A" : $"{result.MatchedField}: `{EscapeInlineCode(result.MatchedValue ?? "")}`", false)
            .WithTimestamp(DateTimeOffset.Now)
            .Build();
    }

    private MessageComponent BuildDiscordRankReviewComponents(DiscordRankAuditResult result)
    {
        var userId = result.DiscordUserId!.Value;
        var evidence = $"{result.PlayerId}:{userId}:{DiscordRankReviewVersion(result)}";
        var menu = new SelectMenuBuilder()
            .WithCustomId($"drankreview:manual:{evidence}")
            .WithPlaceholder("Manual rank")
            .WithMinValues(1)
            .WithMaxValues(1);

        foreach (var rankName in DiscordRankNames)
        {
            menu.AddOption(rankName, rankName);
        }

        return new ComponentBuilder()
            .WithButton("Accept", $"drankreview:accept:{evidence}", ButtonStyle.Success)
            .WithButton("Dismiss", $"drankreview:dismiss:{userId}", ButtonStyle.Secondary)
            .WithSelectMenu(menu)
            .Build();
    }

    private static Embed BuildDiscordRankSetEmbed(
        IGuildUser guildUser,
        DiscordRankRole assignedRole,
        IReadOnlyList<DiscordRankRole> removedRoles,
        bool addedRole,
        string handledBy)
    {
        var removedText = removedRoles.Count == 0
            ? "None"
            : FormatDiscordRoleMentions(removedRoles.Select(x => x.RoleId).ToList(), removedRoles.Select(x => x.RoleName).ToList());
        var actionText = addedRole
            ? $"Added {FormatDiscordRoleMention(assignedRole.RoleId, assignedRole.RoleName)}"
            : $"{FormatDiscordRoleMention(assignedRole.RoleId, assignedRole.RoleName)} was already present";

        return new EmbedBuilder()
            .WithTitle("Discord Rank Role Updated")
            .WithColor(new Color(34, 197, 94))
            .AddField("Member", guildUser.Mention, true)
            .AddField("Assigned Rank Role", actionText, true)
            .AddField("Removed Rank Roles", removedText, false)
            .WithFooter($"Handled by {handledBy}")
            .WithTimestamp(DateTimeOffset.Now)
            .Build();
    }

    private static Embed BuildDiscordRankCheckEmbed(DiscordRankAuditResult result)
    {
        var color = result.Verdict == "OK"
            ? new Color(34, 197, 94)
            : result.Verdict.StartsWith("Skipped", StringComparison.OrdinalIgnoreCase) || result.Verdict.Contains("Match", StringComparison.OrdinalIgnoreCase)
                ? new Color(245, 158, 11)
                : new Color(239, 68, 68);

        var builder = new EmbedBuilder()
            .WithTitle($"Discord Rank Check: {result.Username}")
            .WithColor(color)
            .AddField("Verdict", result.Verdict, true)
            .AddField("Database Rank", result.DatabaseRank, true)
            .AddField("Player Status", result.PlayerStatus.ToString(), true)
            .AddField("Discord Match", string.IsNullOrWhiteSpace(result.DiscordMention) ? "N/A" : result.DiscordMention, true)
            .AddField("Matched On", string.IsNullOrWhiteSpace(result.MatchSummary) ? "N/A" : result.MatchSummary, true)
            .AddField("Expected Role", FormatDiscordRoleMention(result.ExpectedRoleId, result.ExpectedRoleName), true)
            .AddField("WOM Mismatch Ignored", result.WomRankMismatchIgnored ? "Yes" : "No", true)
            .AddField("Found Rank Roles", FormatDiscordRoleMentions(result.FoundRoleIds, result.FoundRoleNames), false)
            .AddField("Details", result.Details, false)
            .WithTimestamp(DateTimeOffset.Now);

        return builder.Build();
    }

    private static string FormatDiscordRoleMention(ulong? roleId, string? fallbackName)
    {
        if (roleId.HasValue && roleId.Value > 0)
        {
            return $"<@&{roleId.Value}>";
        }

        return string.IsNullOrWhiteSpace(fallbackName) ? "N/A" : fallbackName;
    }

    private static string FormatDiscordRoleMentions(IReadOnlyList<ulong> roleIds, IReadOnlyList<string> fallbackNames)
    {
        if (roleIds.Count > 0)
        {
            return string.Join(", ", roleIds.Select(roleId => $"<@&{roleId}>"));
        }

        return fallbackNames.Count == 0 ? "None" : string.Join(", ", fallbackNames);
    }

    private static Embed BuildDiscordRankAuditSummaryEmbed(IReadOnlyList<DiscordRankAuditResult> results)
    {
        var grouped = results
            .GroupBy(x => x.Verdict)
            .OrderByDescending(x => x.Key == "OK")
            .ThenBy(x => x.Key)
            .ToList();
        var mismatchCount = results.Count(x => x.Verdict is "MissingExpectedRankRole" or "WrongRankRole" or "MultipleRankRoles");
        var allowedIgnoredCount = results.Count(x => x.Verdict == "AllowedHigherRankIgnored");
        var skippedCount = results.Count(x => x.Verdict.StartsWith("Skipped", StringComparison.OrdinalIgnoreCase) ||
                                             x.Verdict is "NoExactDiscordMatch" or "AmbiguousExactDiscordMatch" or "RankRoleMappingMissing" or "UnknownDatabaseRank");

        var builder = new EmbedBuilder()
            .WithTitle("Discord Rank Audit")
            .WithColor(mismatchCount == 0 ? new Color(34, 197, 94) : new Color(245, 158, 11))
            .WithDescription("Exact Discord matches only. Full details are attached as CSV.")
            .AddField("Players Scanned", results.Count.ToString(CultureInfo.InvariantCulture), true)
            .AddField("OK", results.Count(x => x.Verdict == "OK").ToString(CultureInfo.InvariantCulture), true)
            .AddField("Needs Review", mismatchCount.ToString(CultureInfo.InvariantCulture), true)
            .AddField("Allowed Higher", allowedIgnoredCount.ToString(CultureInfo.InvariantCulture), true)
            .AddField("Skipped", skippedCount.ToString(CultureInfo.InvariantCulture), true)
            .WithTimestamp(DateTimeOffset.Now);

        var lines = grouped.Select(x => $"{x.Key}: {x.Count()}");
        builder.AddField("Verdicts", string.Join("\n", lines), false);
        return builder.Build();
    }

    private static string BuildDiscordRankAuditCsv(IReadOnlyList<DiscordRankAuditResult> results)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Verdict,Username,Database Rank,Expected Role,Found Rank Roles,WOM Mismatch Ignored,Discord Display Name,Matched On,Matched Value,Player Alias,Player Status,Details");
        foreach (var result in results
            .OrderBy(x => DiscordRankAuditCsvSortOrder(x.Verdict))
            .ThenBy(x => RankRules.RankOrder(x.DatabaseRank))
            .ThenBy(x => x.Username, StringComparer.OrdinalIgnoreCase))
        {
            var fields = new[]
            {
                result.Verdict,
                result.Username,
                result.DatabaseRank,
                result.ExpectedRoleName ?? "",
                string.Join(";", result.FoundRoleNames),
                result.WomRankMismatchIgnored ? "Yes" : "No",
                result.DiscordDisplayName ?? "",
                result.MatchedField ?? "",
                result.MatchedValue ?? "",
                result.PlayerAlias ?? "",
                result.PlayerStatus.ToString(),
                result.Details
            };
            sb.AppendLine(string.Join(",", fields.Select(EscapeCsv)));
        }

        return sb.ToString();
    }

    private static int DiscordRankAuditCsvSortOrder(string verdict) =>
        verdict switch
        {
            "WrongRankRole" => 0,
            "MultipleRankRoles" => 1,
            "MissingExpectedRankRole" => 2,
            "DiscordUserNotInGuild" => 3,
            "RankRoleMappingMissing" => 4,
            "UnknownDatabaseRank" => 5,
            "AmbiguousExactDiscordMatch" => 6,
            "NoExactDiscordMatch" => 7,
            "OK" => 8,
            "AllowedHigherRankIgnored" => 9,
            "SkippedRecruit" => 10,
            _ => 11
        };

    private static string EscapeCsv(string value)
    {
        var normalized = value ?? "";
        return "\"" + normalized.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private async Task HandleWomUnignoreSlashCommandAsync(SocketSlashCommand command)
    {
        var playerRaw = command.Data.Options.FirstOrDefault(x => x.Name == "player")?.Value?.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(playerRaw))
        {
            await RespondAndAutoDeleteAsync(command, "Please provide a player username.", ephemeral: false);
            return;
        }

        var normalizedUsername = NormalizeUsername(playerRaw);
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();

        var openWomOnlyIgnores = await db.LifecycleEvents
            .Where(x => x.EventType == "WOM_ONLY_IGNORED" && x.Status == "OPEN")
            .OrderBy(x => x.CreatedAt)
            .ToListAsync();
        var clearedWomOnlyIgnores = 0;
        foreach (var ignoreEvent in openWomOnlyIgnores)
        {
            var metadata = ReadLifecycleMetadata(ignoreEvent.MetadataJson);
            var ignoredUsername = PickLifecycleValue(metadata, "Username", "Player");
            if (!string.Equals(NormalizeUsername(ignoredUsername ?? ""), normalizedUsername, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            ignoreEvent.Status = "DONE";
            clearedWomOnlyIgnores++;
        }

        var matchingPlayer = await db.Players
            .OrderBy(x => x.Id)
            .FirstOrDefaultAsync(x => x.Username.ToLower() == normalizedUsername.ToLower());

        var clearedWomRankMismatchIgnores = 0;
        if (matchingPlayer is not null)
        {
            var openMismatchIgnores = await db.LifecycleEvents
                .Where(x =>
                    x.PlayerId == matchingPlayer.Id &&
                    x.EventType == "WOM_RANK_MISMATCH_IGNORED" &&
                    x.Status == "OPEN")
                .ToListAsync();
            foreach (var mismatchIgnore in openMismatchIgnores)
            {
                mismatchIgnore.Status = "DONE";
                clearedWomRankMismatchIgnores++;
            }
        }

        if (clearedWomOnlyIgnores > 0 || clearedWomRankMismatchIgnores > 0)
        {
            var ownerId = matchingPlayer?.Id ?? await ResolveLifecycleOwnerPlayerIdAsync(db, 0, CancellationToken.None);
            if (ownerId.HasValue)
            {
                db.LifecycleEvents.Add(new LifecycleEvent
                {
                    PlayerId = ownerId.Value,
                    EventType = "WOM_ONLY_ACTION_APPLIED",
                    MetadataJson = JsonUtil.Serialize(new
                    {
                        Username = normalizedUsername,
                        Action = "unignore",
                        ClearedWomOnlyIgnores = clearedWomOnlyIgnores,
                        ClearedWomRankMismatchIgnores = clearedWomRankMismatchIgnores,
                        HandledBy = command.User.Username,
                        HandledByDiscordUserId = command.User.Id,
                        Source = "discord-slash"
                    }),
                    Status = "DONE",
                    CreatedAt = DateTimeOffset.UtcNow
                });
            }
        }

        await db.SaveChangesAsync();

        await RespondAndAutoDeleteAsync(
            command,
            $"Cleared ignore flags for `{normalizedUsername}`. WOM-only ignores: {clearedWomOnlyIgnores}. WOM rank mismatch ignores: {clearedWomRankMismatchIgnores}. Changes take effect on the next sync cycle.",
            ephemeral: false);
    }

    private async Task HandleHistorySlashCommandAsync(SocketSlashCommand command)
    {
        var limit = ParseHistoryRowLimit(command);
        var everything = ParseHistoryEverything(command);
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();

        var query = db.LifecycleEvents
            .Where(x => x.EventType != AppStatusConstants.EventType);
        if (!everything)
        {
            query = query.Where(x => AdminHistoryEventTypes.Contains(x.EventType));
        }

        var rawRows = await query
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Take(everything ? Math.Max(limit * 5, 100) : limit)
            .Select(x => new
            {
                x.Id,
                x.PlayerId,
                x.EventType,
                x.MetadataJson,
                x.Status,
                x.CreatedAt,
                Player = db.Players
                    .Where(p => p.Id == x.PlayerId)
                    .Select(p => p.Username)
                    .FirstOrDefault()
            })
            .ToListAsync();

        var candidateIds = rawRows
            .Select(x => PickLifecycleValue(ReadLifecycleMetadata(x.MetadataJson), "CandidateId"))
            .Select(x => int.TryParse(x, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? (int?)id : null)
            .Where(x => x.HasValue)
            .Select(x => x!.Value)
            .Distinct()
            .ToArray();
        var candidateRanks = candidateIds.Length == 0
            ? new Dictionary<int, (string OldRank, string NewRank)>()
            : await db.PromotionCandidates
                .Where(x => candidateIds.Contains(x.Id))
                .Select(x => new { x.Id, x.OldRank, x.NewRank })
                .ToDictionaryAsync(x => x.Id, x => (x.OldRank, x.NewRank));

        var rows = rawRows
            .Select(x =>
            {
                var metadata = ReadLifecycleMetadata(x.MetadataJson);
                var candidateIdText = PickLifecycleValue(metadata, "CandidateId");
                var candidate = int.TryParse(candidateIdText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var candidateId) &&
                    candidateRanks.TryGetValue(candidateId, out var ranks)
                    ? ranks
                    : ((string OldRank, string NewRank)?)null;
                return new HistoryEventRow(
                    x.Id,
                    x.PlayerId,
                    x.Player,
                    x.EventType,
                    metadata,
                    x.Status,
                    x.CreatedAt,
                    candidate?.OldRank,
                    candidate?.NewRank,
                    LifecycleActionHistory.Read(x.EventType, x.MetadataJson));
            })
            .Where(x => !IsHistoryCommandLog(x))
            .Take(limit)
            .ToList();

        await RespondPrivatelyAsync(command, BuildHistoryEmbed(rows, limit, everything));
    }

    private Embed BuildHistoryEmbed(IReadOnlyList<HistoryEventRow> rows, int requestedLimit, bool everything)
    {
        var builder = new EmbedBuilder()
            .WithTitle(everything ? "Recent Diagnostic History" : "Recent Admin History")
            .WithColor(everything ? new Color(96, 165, 250) : new Color(180, 137, 64))
            .WithDescription(rows.Count == 0
                ? "No recent history rows found for this view."
                : everything
                    ? $"Showing {rows.Count} recent tracker events, including system noise."
                    : $"Showing {rows.Count} recent admin-relevant events.")
            .WithFooter($"Rows: {requestedLimit} | Everything: {(everything ? "yes" : "no")}")
            .WithTimestamp(DateTimeOffset.Now);

        foreach (var row in rows)
        {
            builder.AddField(
                ShortenHistoryText($"{FormatDiscordRelativeTime(row.CreatedAt)} | {row.History?.Title ?? FormatHistoryEventLabel(row.EventType)}", 256),
                BuildHistoryFieldValue(row),
                false);
        }

        return builder.Build();
    }

    private string BuildHistoryFieldValue(HistoryEventRow row)
    {
        var summary = BuildHistorySummary(row);
        var actor = GetHistoryActor(row);
        var details = new List<string>();

        if (IsDiscordActionHistoryEvent(row.EventType))
        {
            details.Add($"Handled by {EscapeHistoryText(actor ?? "unavailable (historical event)")}");
        }
        else if (!string.IsNullOrWhiteSpace(actor))
        {
            details.Add($"By {EscapeHistoryText(actor)}");
        }

        return details.Count == 0
            ? ShortenHistoryText(summary, 1024)
            : ShortenHistoryText($"{summary}\n{string.Join(" | ", details)}", 1024);
    }

    private static string BuildHistorySummary(HistoryEventRow row)
    {
        var player = GetHistoryPlayerName(row);
        var playerText = string.IsNullOrWhiteSpace(player) ? "Player" : $"`{EscapeInlineCode(player)}`";
        if (row.History is { } history)
            return $"{playerText}: {EscapeHistoryText(history.Summary)}.";
        var commandName = PickLifecycleValue(row.Metadata, "Command", "CommandName");
        var commandTarget = GetHistoryCommandTarget(row);
        var actor = GetHistoryActor(row);
        var newPlayer = PickLifecycleValue(row.Metadata, "NewPlayer", "Username", "Player");
        var previousPlayer = PickLifecycleValue(row.Metadata, "SuggestedPrevious", "PreviousPlayer", "PreviousUsername");
        var newRank = PickLifecycleValue(row.Metadata, "NewRank") ?? row.CandidateNewRank;
        var oldRank = PickLifecycleValue(row.Metadata, "OldRank", "PreviousRank") ?? row.CandidateOldRank;
        var expectedRank = PickLifecycleValue(row.Metadata, "ExpectedRank");
        var actualWomRole = PickLifecycleValue(row.Metadata, "ActualWomRole");

        return row.EventType switch
        {
            "NEW_PLAYER" => $"{playerText} joined the tracker and needs review.",
            "MISSING_IN_ROSTER" => $"{playerText} disappeared from the roster.",
            "STATUS_UPDATED" => $"{playerText} moved to `{EscapeInlineCode(PickLifecycleValue(row.Metadata, "Status") ?? row.Status)}`.",
            "PRIORITY_UPDATE_REQUEST" => $"{playerText} was queued for immediate sync.",
            "MERGE_SUGGESTED" => $"Possible rename: `{EscapeInlineCode(newPlayer ?? "new player")}` may be `{EscapeInlineCode(previousPlayer ?? "previous player")}`.",
            "MERGE_ACTION_REQUIRED" => $"Rename review opened for `{EscapeInlineCode(newPlayer ?? player ?? "player")}`.",
            "TEMPLE_MISSING_ACTION_REQUIRED" => $"{playerText} needs a Temple decision.",
            "WOM_MISSING_ACTION_REQUIRED" => $"{playerText} needs a Wise Old Man decision.",
            "WOM_ONLY_ACTION_REQUIRED" => $"{playerText} is in Wise Old Man only.",
            "WOM_RANK_MISMATCH_REQUIRED" => $"{playerText} rank mismatch: tracker `{EscapeInlineCode(expectedRank ?? "unknown")}`, WOM `{EscapeInlineCode(actualWomRole ?? "unknown")}`.",
            "PROMOTION_CANDIDATE_CREATED" => oldRank is null || newRank is null
                ? $"{playerText} is ready for promotion."
                : $"{playerText} is ready for promotion: `{EscapeInlineCode(oldRank)}` -> `{EscapeInlineCode(newRank)}`.",
            "PROMOTION_DISCORD_POSTED" => $"{playerText} promotion card was posted.",
            "DISCORD_MARK_RENAME_SUSPECT" => $"{playerText} promotion flagged as possible rename.",
            "DISCORD_REVIEW_REQUEUE_REQUESTED" => $"{playerText} review card refresh was requested.",
            "DISCORD_POSTED_MESSAGE_MISSING" => $"{playerText} Discord review card is missing.",
            "DISCORD_SLASH_COMMAND_USED" => string.IsNullOrWhiteSpace(commandName)
                ? $"Slash command used{(string.IsNullOrWhiteSpace(actor) ? "" : $" by {EscapeHistoryText(actor)}")}."
                : $"Slash command `/{EscapeInlineCode(commandName)}` used{FormatHistoryTargetClause(commandTarget)}{(string.IsNullOrWhiteSpace(actor) ? "" : $" by {EscapeHistoryText(actor)}")}.",
            "PLAYER_SNAPSHOT_CONTAMINATION_REQUIRED" => $"{playerText} has suspicious stat data and needs review.",
            "PET_HISCORES_DISCORD_POSTED" => $"Pet hiscores page `{EscapeInlineCode(PickLifecycleValue(row.Metadata, "Page") ?? "unknown")}` was posted.",
            "PET_HISCORES_BANNER_POSTED" => "Pet hiscores banner was posted.",
            _ => $"{FormatHistoryEventName(row.EventType)} was recorded."
        };
    }

    private static int ParseHistoryRowLimit(SocketSlashCommand command)
    {
        var raw = command.Data.Options.FirstOrDefault(x => x.Name == "rows")?.Value;
        if (raw is null) return 5;

        try
        {
            return Math.Clamp(Convert.ToInt32(raw, CultureInfo.InvariantCulture), 1, 25);
        }
        catch
        {
            return 5;
        }
    }

    private static bool ParseHistoryEverything(SocketSlashCommand command)
    {
        var raw = command.Data.Options.FirstOrDefault(x => x.Name == "everything")?.Value;
        return raw is bool value && value;
    }

    private static bool IsHistoryCommandLog(HistoryEventRow row)
    {
        return string.Equals(row.EventType, "DISCORD_SLASH_COMMAND_USED", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(PickLifecycleValue(row.Metadata, "Command", "CommandName"), "history", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetHistoryPlayerName(HistoryEventRow row)
    {
        // A slash command or WOM-only event may use an unrelated player as its storage FK.
        if (row.EventType is LifecycleActionHistory.PromotionWriteAttempt or PromotionWomRecovery.ReconciledEvent or
            "WOM_ROLE_UPDATE_APPLIED" or "WOM_RANK_MISMATCH_ACTION_APPLIED" or "WOM_ONLY_ACTION_APPLIED")
            return row.History?.Target;

        if (string.Equals(row.EventType, "MISSING_IN_ROSTER", StringComparison.OrdinalIgnoreCase))
        {
            // A merge may later transfer this event to the canonical player
            // row. Keep the identity that was actually observed missing.
            return PickLifecycleValue(row.Metadata, "Username", "Player", "NewPlayer") ?? row.Player;
        }

        if (row.EventType.EndsWith("_ACTION_APPLIED", StringComparison.OrdinalIgnoreCase) ||
            row.EventType.EndsWith("_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase) ||
            row.EventType.EndsWith("_DISCORD_POSTED", StringComparison.OrdinalIgnoreCase) ||
            row.EventType.StartsWith("WOM_ONLY_", StringComparison.OrdinalIgnoreCase))
        {
            return PickLifecycleValue(row.Metadata, "Username", "Player", "NewPlayer") ?? row.Player;
        }

        return row.Player ?? PickLifecycleValue(row.Metadata, "Username", "Player", "NewPlayer");
    }

    private static string? GetHistoryCommandTarget(HistoryEventRow row)
    {
        return PickLifecycleValue(
            row.Metadata,
            "Option.players",
            "Option.player",
            "Option.username",
            "Player",
            "Username",
            "NewPlayer");
    }

    private static string FormatHistoryTargetClause(string? target)
    {
        return string.IsNullOrWhiteSpace(target)
            ? ""
            : $" for `{EscapeInlineCode(target)}`";
    }

    private static string? GetHistoryActor(HistoryEventRow row)
    {
        return row.History is { } action ? action.Actor : PickLifecycleValue(row.Metadata, "HandledBy", "RequestedBy", "User", "IgnoredBy");
    }

    private static bool IsDiscordActionHistoryEvent(string eventType)
    {
        return eventType.EndsWith("_ACTION_APPLIED", StringComparison.OrdinalIgnoreCase) ||
            eventType is LifecycleActionHistory.PromotionWriteAttempt or PromotionWomRecovery.ReconciledEvent or
                "WOM_ROLE_UPDATE_APPLIED" or "DISCORD_MARK_RENAME_SUSPECT";
    }

    private static string FormatHistoryEventName(string eventType)
    {
        var text = eventType.Replace("_", " ");
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(text.ToLowerInvariant());
    }

    private static string FormatHistoryEventLabel(string eventType)
    {
        return eventType switch
        {
            "PROMOTION_CANDIDATE_CREATED" => "Promotion ready",
            "NEW_PLAYER" => "New member",
            "MISSING_IN_ROSTER" => "Missing member",
            "STATUS_UPDATED" => "Status changed",
            "MERGE_SUGGESTED" => "Possible rename",
            "WOM_RANK_MISMATCH_REQUIRED" => "Rank mismatch",
            "PLAYER_SNAPSHOT_CONTAMINATION_REQUIRED" => "Snapshot warning",
            _ => FormatHistoryEventName(eventType)
        };
    }

    private static string FormatDiscordRelativeTime(DateTimeOffset value)
    {
        return $"<t:{value.ToUnixTimeSeconds()}:R>";
    }

    private static string EscapeHistoryText(string value)
    {
        return value.Replace("`", "'", StringComparison.Ordinal);
    }

    private static string ShortenHistoryText(string value, int maxLength)
    {
        if (value.Length <= maxLength) return value;
        return value[..Math.Max(0, maxLength - 3)] + "...";
    }

    private static async Task RespondPrivatelyAsync(SocketSlashCommand command, Embed embed)
    {
        await command.FollowupAsync(embed: embed, ephemeral: true);
    }

    private sealed record HistoryEventRow(
        int Id,
        int PlayerId,
        string? Player,
        string EventType,
        Dictionary<string, string> Metadata,
        string Status,
        DateTimeOffset CreatedAt,
        string? CandidateOldRank,
        string? CandidateNewRank,
        LifecycleActionHistory? History);

    private async Task HandleShowIgnoredSlashCommandAsync(SocketSlashCommand command)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();

        var womOnlyIgnoredEvents = await db.LifecycleEvents
            .Where(x => x.EventType == "WOM_ONLY_IGNORED" && x.Status == "OPEN")
            .OrderBy(x => x.CreatedAt)
            .ToListAsync();
        var womOnlyIgnored = womOnlyIgnoredEvents
            .Select(x =>
            {
                var metadata = ReadLifecycleMetadata(x.MetadataJson);
                return NormalizeUsername(PickLifecycleValue(metadata, "Username", "Player") ?? "");
            })
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var womRankMismatchIgnoredPlayerIds = await db.LifecycleEvents
            .Where(x => x.EventType == "WOM_RANK_MISMATCH_IGNORED" && x.Status == "OPEN")
            .Select(x => x.PlayerId)
            .Distinct()
            .ToListAsync();
        var womRankMismatchIgnored = womRankMismatchIgnoredPlayerIds.Count == 0
            ? new List<string>()
            : await db.Players
                .Where(x => womRankMismatchIgnoredPlayerIds.Contains(x.Id))
                .OrderBy(x => x.Username)
                .Select(x => x.Username)
                .ToListAsync();

        List<string> ToDisplayChunks(IReadOnlyList<string> names)
        {
            if (names.Count == 0) return ["None"];

            const int maxFieldValueLength = 1024;
            var chunks = new List<string>();
            var current = new StringBuilder();
            foreach (var name in names)
            {
                var line = $"• {name}";
                if (current.Length > 0 && current.Length + 1 + line.Length > maxFieldValueLength)
                {
                    chunks.Add(current.ToString());
                    current.Clear();
                }

                if (current.Length > 0)
                {
                    current.AppendLine();
                }
                current.Append(line);
            }
            if (current.Length > 0)
            {
                chunks.Add(current.ToString());
            }

            return chunks;
        }

        static void AddChunkedFields(EmbedBuilder builder, string title, int count, IReadOnlyList<string> chunks)
        {
            for (var i = 0; i < chunks.Count; i++)
            {
                var label = chunks.Count == 1 ? $"{title} ({count})" : $"{title} ({count}) {i + 1}/{chunks.Count}";
                builder.AddField(label, chunks[i], false);
            }
        }

        static string BuildAttachedList(IReadOnlyList<string> womOnly, IReadOnlyList<string> womRankMismatch)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Ignored Players");
            sb.AppendLine();
            sb.AppendLine($"WOM-only ignored ({womOnly.Count})");
            foreach (var name in womOnly)
            {
                sb.AppendLine($"- {name}");
            }
            if (womOnly.Count == 0)
            {
                sb.AppendLine("- None");
            }
            sb.AppendLine();
            sb.AppendLine($"WOM rank mismatch ignored ({womRankMismatch.Count})");
            foreach (var name in womRankMismatch)
            {
                sb.AppendLine($"- {name}");
            }
            if (womRankMismatch.Count == 0)
            {
                sb.AppendLine("- None");
            }
            return sb.ToString();
        }

        var womOnlyChunks = ToDisplayChunks(womOnlyIgnored);
        var womRankMismatchChunks = ToDisplayChunks(womRankMismatchIgnored);
        var totalFieldCount = womOnlyChunks.Count + womRankMismatchChunks.Count;
        var totalFieldValueLength = womOnlyChunks.Sum(x => x.Length) + womRankMismatchChunks.Sum(x => x.Length);

        var embedBuilder = new EmbedBuilder()
            .WithTitle("Ignored Players")
            .WithColor(new Color(59, 130, 246))
            .WithDescription("Currently open ignore flags by category.")
            .WithTimestamp(DateTimeOffset.Now);

        if (totalFieldCount <= 25 && totalFieldValueLength <= 5500)
        {
            AddChunkedFields(embedBuilder, "WOM-only ignored", womOnlyIgnored.Count, womOnlyChunks);
            AddChunkedFields(embedBuilder, "WOM rank mismatch ignored", womRankMismatchIgnored.Count, womRankMismatchChunks);
            await RespondAndAutoDeleteAsync(command, embedBuilder.Build(), ephemeral: true);
            return;
        }

        embedBuilder
            .WithDescription("Currently open ignore flags by category. Full list attached.")
            .AddField("WOM-only ignored", womOnlyIgnored.Count.ToString(CultureInfo.InvariantCulture), true)
            .AddField("WOM rank mismatch ignored", womRankMismatchIgnored.Count.ToString(CultureInfo.InvariantCulture), true);

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(BuildAttachedList(womOnlyIgnored, womRankMismatchIgnored)));
        await command.FollowupWithFileAsync(stream, "ignored-players.txt", embed: embedBuilder.Build(), ephemeral: true);
        await ScheduleInteractionResponseDeleteAsync(command);
    }

    private async Task HandleHelpSlashCommandAsync(SocketSlashCommand command)
    {
        var helpText = """
### Info / Sync
**/history [rows]**  
Shows recent admin history privately. Rows can be 1-25. Set `everything` to include bot/system events.

**/clear**
Clears user-posted messages from the configured #rank-up channel while keeping the oldest user message (the quickguide) and all bot messages except finished `/plugin-check` lists. It must be run in that configured channel.

**/discord-guess <player>**  
Shows the bot's best Discord member match for a tracked player, including a clickable mention.

**/discord-rank-check <player>**  
Checks an exact Discord match's rank role against the database.

**/discord-rank-audit**  
Only the invoking admin sees the read-only exact-match rank role audit and attached CSV.

**/ungnomify**
Lists current Goblin and Short green guy roles with the player's current tracker rank.

**/discord-rank-set <user> <rank>**  
Replaces a Discord member's configured rank roles with the selected rank role.

**/discord-rank-review-post**  
Posts review cards for actionable Discord rank role mismatches.

**/lookup <player>**  
Shows a player summary: rank, stats, pets, Temple/WOM status, and latest sync.

**/rank-conditions**  
Shows the current tracker rank requirements.

**/update <player>**  
Prioritizes a player in the update queue for a faster sync.

**/set-pets <player> <count>**  
Sets a manual pet count override for a player.

### Temple / WOM Membership
**/temple-add <players>**  
Adds one or more players to TempleOSRS.  
Format: comma-separated, for example A, B, C.

**/temple-remove <players>**  
Removes one or more players from TempleOSRS.

**/wom-add <players>**  
Adds one or more players to Wise Old Man.

**/wom-remove <players>**  
Removes one or more players from Wise Old Man.

**/add <players>**  
Combo command: adds players to both TempleOSRS and Wise Old Man.

**/outside <players>**
For players who aren't in the in-game clan. Use it right after `/add`. The bot posts a new Always Included list, and promotions leave them as Member on Wise Old Man. It clears by itself if they join the clan in game; `/unignore` clears it by hand.

**/outside-list**
Shows the current Always Included list in the channel, ready to copy into the Wise Old Man plugin.

**/remove <players>**  
Combo command: removes players from both TempleOSRS and Wise Old Man.

**/wom-role-update <player> <rank>**  
Sets a clan rank on Wise Old Man for a Member or a player with a clan rank. Only a current clan rank can be changed to Imp. Special roles are protected.

**/wom-cache-refresh**  
Refreshes the local Wise Old Man roster cache immediately.

**/plugin-check**
Lists members whose XP never reaches Wise Old Man, for example because XP Updater is off. Takes a few minutes. The list stays until someone deletes it or runs `/clear`.

### Review / Ignore Handling
**/requeue-review-card <player> [replace]**
Check or refresh a card. Use the private replacement code only to retire a moved or inaccessible card.

**/unignore <player>**  
Removes ignore flags for a player in:
- WOM-only ignore
- WOM rank mismatch ignore

**/show-ignored**  
Shows all currently ignored players in:
- WOM-only
- WOM rank mismatch
""";

        // Longer than a plain Discord message may be.
        await RespondAndAutoDeleteAsync(command, new EmbedBuilder().WithDescription(helpText).Build(), ephemeral: true);
    }

    private async Task HandleRankConditionsSlashCommandAsync(SocketSlashCommand command)
    {
        var sb = new StringBuilder();
        sb.AppendLine("**Brassican**: Default when no listed requirement is met.");
        foreach (var requirement in RankEvaluator.Requirements.Where(x =>
                     !string.Equals(x.Rank, "Brassican", StringComparison.OrdinalIgnoreCase)))
        {
            sb.AppendLine($"**{requirement.Rank}**: {FormatRankRequirement(requirement.Description)}");
        }

        var embed = new EmbedBuilder()
            .WithTitle("Current Rank Conditions")
            .WithDescription(sb.ToString())
            .WithColor(new Color(199, 163, 95))
            .WithFooter("Higher matching rank wins.")
            .WithTimestamp(DateTimeOffset.Now)
            .Build();

        await RespondAndAutoDeleteAsync(command, embed, ephemeral: true);
    }

    private static string FormatRankRequirement(string requirement) =>
        requirement.Replace(" OR ", " / ", StringComparison.Ordinal);

    private async Task LogSlashCommandAsync(SocketSlashCommand command, bool adminLocked, bool allowed)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
            var ownerId = await ResolveSlashCommandOwnerPlayerIdAsync(db, command, timeout.Token);
            if (!ownerId.HasValue)
            {
                logger.LogWarning("Unable to record slash command /{Command}; no valid player row exists for lifecycle ownership.", command.Data.Name);
                return;
            }

            db.LifecycleEvents.Add(new LifecycleEvent
            {
                PlayerId = ownerId.Value,
                EventType = "DISCORD_SLASH_COMMAND_USED",
                MetadataJson = JsonUtil.Serialize(new
                {
                    Command = command.Data.Name,
                    RequestedBy = command.User.Username,
                    RequestedByDiscordUserId = command.User.Id,
                    ChannelId = command.ChannelId,
                    GuildId = (command.User as SocketGuildUser)?.Guild.Id,
                    AdminLocked = adminLocked,
                    Allowed = allowed,
                    Options = DescribeSlashCommandOptions(command.Data.Name == RequeueCommand
                        ? command.Data.Options.Where(x => x.Name != "replace").ToArray() : command.Data.Options),
                    Source = "discord-slash"
                }),
                Status = "DONE",
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            logger.LogWarning("Timed out recording slash command /{Command}.", command.Data.Name);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to record slash command /{Command}.", command.Data.Name);
        }
    }

    private async Task<IUserMessage> RespondAndAutoDeleteAsync(SocketSlashCommand command, string text, bool ephemeral = true)
    {
        var effectiveEphemeral = ephemeral;
        var response = await command.FollowupAsync(text: text, ephemeral: effectiveEphemeral);
        if (effectiveEphemeral)
        {
            await ScheduleInteractionResponseDeleteAsync(command);
        }
        else
        {
            if (command.ChannelId.HasValue)
            {
                await ScheduleChannelResponseDeleteAsync(command.ChannelId.Value, response.Id, $"slash-{command.CommandName}-followup");
            }
            else
            {
                await ScheduleInteractionResponseDeleteAsync(command);
            }
        }

        return response;
    }

    private async Task<IUserMessage> RespondAndAutoDeleteAsync(SocketSlashCommand command, Embed embed, bool ephemeral = true)
    {
        var effectiveEphemeral = ephemeral;
        var response = await command.FollowupAsync(embed: embed, ephemeral: effectiveEphemeral);
        if (effectiveEphemeral)
        {
            await ScheduleInteractionResponseDeleteAsync(command);
        }
        else
        {
            if (command.ChannelId.HasValue)
            {
                await ScheduleChannelResponseDeleteAsync(command.ChannelId.Value, response.Id, $"slash-{command.CommandName}-followup");
            }
            else
            {
                await ScheduleInteractionResponseDeleteAsync(command);
            }
        }

        return response;
    }

    private static IReadOnlyList<object> DescribeSlashCommandOptions(IReadOnlyCollection<SocketSlashCommandDataOption> options)
    {
        return options.Select(DescribeSlashCommandOption).ToArray();
    }

    private static object DescribeSlashCommandOption(SocketSlashCommandDataOption option)
    {
        object[] nested = option.Options is { Count: > 0 }
            ? option.Options.Select(DescribeSlashCommandOption).ToArray()
            : Array.Empty<object>();

        return new
        {
            option.Name,
            Value = TruncateOptionValue(option.Value?.ToString()),
            Options = nested
        };
    }

    private static string? TruncateOptionValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return value;
        return value.Length <= 160 ? value : value[..157] + "...";
    }

    private static string TruncateDetails(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "No response body.";
        var normalized = string.Join(" ", value.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        return normalized.Length <= 480 ? normalized : normalized[..477] + "...";
    }

    private static string ComputeRenderFingerprint(object payload)
    {
        var json = JsonSerializer.Serialize(payload);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexString(bytes);
    }

    private bool ShouldSkipMessagePatch(ulong messageId, string fingerprint, bool bypassCooldown = false)
    {
        if (!_messagePatchStateByMessageId.TryGetValue(messageId, out var current))
        {
            return false;
        }

        if (string.Equals(current.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            return true;
        }

        if (!bypassCooldown && (DateTimeOffset.UtcNow - current.LastPatchedAtUtc) < MessagePatchMinInterval)
        {
            return true;
        }

        return false;
    }

    private void RecordMessagePatched(ulong messageId, string fingerprint)
    {
        _messagePatchStateByMessageId[messageId] = new MessagePatchState(fingerprint, DateTimeOffset.UtcNow);
    }

    private void InvalidateMessagePatchFingerprint(ulong messageId)
    {
        _messagePatchStateByMessageId.TryRemove(messageId, out _);
    }

    private async Task<Discord.Rest.RestFollowupMessage?> RespondToComponentAsync(SocketMessageComponent component, string text, bool ephemeral = true)
    {
        if (testHooks?.RespondToComponentAsync is not null)
        {
            await testHooks.RespondToComponentAsync(component, text, ephemeral);
            return null;
        }

        try
        {
            var response = await component.FollowupAsync(text: text, ephemeral: ephemeral);
            if (ephemeral && response is not null)
            {
                await ScheduleInteractionFollowupDeleteAsync(component, response.Id);
            }
            return response;
        }
        catch
        {
            // no-op best effort
            return null;
        }
    }

    private sealed record MessagePatchState(string Fingerprint, DateTimeOffset LastPatchedAtUtc);

    private bool IsEphemeralSlashCommand(string commandName)
    {
        return string.Equals(commandName, "lookup", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(commandName, "update", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(commandName, "history", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(commandName, "clear", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(commandName, "help", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(commandName, "rank-conditions", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(commandName, DiscordRankAuditCommandName, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(commandName, RequeueCommand, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(commandName, "wom-cache-refresh", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(commandName, "show-ignored", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAdminLockedButton(string? prefix)
    {
        return prefix is not null &&
            (string.Equals(prefix, "promo", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(prefix, "missing", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(prefix, "missingrename", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(prefix, "wommissing", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(prefix, "womonly", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(prefix, "womrank", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(prefix, "templename", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(prefix, "merge", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(prefix, "drankreview", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsAdminLockedSlashCommand(string commandName)
    {
        return string.Equals(commandName, "update", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(commandName, "discord-guess", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(commandName, "discord-rank-check", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(commandName, DiscordRankAuditCommandName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(commandName, "ungnomify", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(commandName, "discord-rank-set", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(commandName, "discord-rank-review-post", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(commandName, "history", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(commandName, "clear", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(commandName, "set-pets", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(commandName, "add", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(commandName, OutsideCommand, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(commandName, OutsideListCommand, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(commandName, PluginCheckCommand, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(commandName, "remove", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(commandName, "temple-add", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(commandName, "temple-remove", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(commandName, "wom-add", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(commandName, "wom-remove", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(commandName, "wom-role-update", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(commandName, "wom-cache-refresh", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(commandName, "unignore", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(commandName, "show-ignored", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(commandName, RequeueCommand, StringComparison.OrdinalIgnoreCase);
    }

    private bool HasDiscordAdminRole(SocketUser user)
    {
        if (_options.AdminRoleId <= 0)
        {
            logger.LogWarning("Discord admin role id is not configured; denying admin-locked interaction for {User}.", user.Username);
            return false;
        }

        return user is SocketGuildUser guildUser &&
            guildUser.Roles.Any(x => x.Id == _options.AdminRoleId);
    }

    private static async Task DenyComponentAsync(SocketMessageComponent component)
    {
        const string message = "You need the Swedes admin Discord role to use this action.";
        if (component.HasResponded)
        {
            await component.FollowupAsync(text: message, ephemeral: true);
            return;
        }

        await component.RespondAsync(text: message, ephemeral: true);
    }

    private static async Task DenySlashCommandAsync(SocketSlashCommand command, bool alreadyAcknowledged)
    {
        const string message = "You need the Swedes admin Discord role to use this command.";
        if (alreadyAcknowledged)
        {
            await command.FollowupAsync(text: message, ephemeral: true);
            return;
        }

        await command.RespondAsync(text: message, ephemeral: true);
    }

    private string FormatSwedishTime(DateTimeOffset? value)
    {
        if (value is null) return "N/A";
        var local = TimeZoneInfo.ConvertTime(value.Value, _swedishTimeZone);
        return $"{local:yyyy-MM-dd HH:mm}";
    }

    private async Task<DiscordMemberGuessResult> GuessDiscordMemberForPlayerAsync(
        TrackerDbContext db,
        int playerId,
        string playerName,
        CancellationToken ct)
    {
        if (_client is null || _options.GuildId == 0)
        {
            return new DiscordMemberGuessResult([]);
        }

        var playerNames = await GetDiscordGuessPlayerNamesAsync(db, playerId, playerName, ct);
        return await GuessDiscordMemberForNamesAsync(playerNames, ct);
    }

    private async Task<DiscordMemberGuessResult> GuessDiscordMemberForNamesAsync(
        IReadOnlyList<string> playerNames,
        CancellationToken ct)
    {
        if (_client is null || _options.GuildId == 0 || playerNames.Count == 0)
        {
            return new DiscordMemberGuessResult([]);
        }

        var members = new List<DiscordMemberLookupCandidate>();
        members.AddRange(await GetCachedDiscordMembersAsync(ct));
        members.AddRange(await SearchDiscordMembersAsync(playerNames, ct));
        return DiscordMemberGuessing.Guess(playerNames, members);
    }

    private async Task<List<string>> GetDiscordGuessPlayerNamesAsync(
        TrackerDbContext db,
        int playerId,
        string playerName,
        CancellationToken ct)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddDiscordGuessPlayerName(names, playerName);

        var metadataRows = await db.LifecycleEvents
            .Where(x => x.PlayerId == playerId &&
                (x.EventType.Contains("MERGE") || x.EventType.Contains("RENAME")))
            .OrderByDescending(x => x.CreatedAt)
            .Take(25)
            .Select(x => x.MetadataJson)
            .ToListAsync(ct);

        foreach (var metadata in metadataRows)
        {
            AddDiscordGuessPlayerNamesFromMetadata(names, metadata);
        }

        return names.ToList();
    }

    private Task<IReadOnlyList<DiscordMemberLookupCandidate>> GetCachedDiscordMembersAsync(CancellationToken ct)
    {
        return RefreshDiscordMemberCacheAsync(forceRefresh: false, DiscordMemberDownloadTimeout, ct);
    }

    private Task<IReadOnlyList<DiscordMemberLookupCandidate>> ForceRefreshDiscordMemberCacheAsync(CancellationToken ct)
    {
        return RefreshDiscordMemberCacheAsync(forceRefresh: true, DiscordMemberWarmupDownloadTimeout, ct);
    }

    private async Task<IReadOnlyList<DiscordMemberLookupCandidate>> RefreshDiscordMemberCacheAsync(
        bool forceRefresh,
        TimeSpan downloadTimeout,
        CancellationToken ct)
    {
        if (!forceRefresh && _discordMemberCache is not null && DateTimeOffset.UtcNow < _discordMemberCacheValidUntil)
        {
            return _discordMemberCache;
        }

        if (!await _discordMemberCacheLock.WaitAsync(DiscordMemberCacheLockTimeout, ct))
        {
            logger.LogWarning("Timed out waiting for Discord member cache lock; using existing cache if available.");
            return _discordMemberCache ?? [];
        }

        try
        {
            if (!forceRefresh && _discordMemberCache is not null && DateTimeOffset.UtcNow < _discordMemberCacheValidUntil)
            {
                return _discordMemberCache;
            }

            var guild = _client?.GetGuild(_options.GuildId);
            if (guild is null)
            {
                return [];
            }

            var downloadedMembers = true;
            try
            {
                downloadedMembers = await WaitForDiscordTaskAsync(guild.DownloadUsersAsync(), downloadTimeout, ct);
                if (!downloadedMembers)
                {
                    logger.LogWarning("Timed out downloading Discord guild members after {TimeoutSeconds}s; using currently cached guild users.", downloadTimeout.TotalSeconds);
                }
            }
            catch (Exception ex)
            {
                downloadedMembers = false;
                logger.LogWarning(ex, "Failed to download Discord guild members for guessing.");
            }

            _discordMemberCache = guild.Users
                .Where(x => !x.IsBot)
                .Select(x => ToLookupCandidate(x, fromDiscordSearch: false))
                .ToList();
            _discordMemberCacheValidUntil = DateTimeOffset.UtcNow.Add(downloadedMembers ? TimeSpan.FromMinutes(10) : TimeSpan.FromMinutes(1));
            if (_discordMemberCache.Count == 0)
            {
                logger.LogWarning(
                    "Discord member cache refresh produced no non-bot users. DownloadedMembers={DownloadedMembers}; valid for {ValidSeconds}s.",
                    downloadedMembers,
                    (_discordMemberCacheValidUntil - DateTimeOffset.UtcNow).TotalSeconds);
            }
            else
            {
                logger.LogInformation(
                    "Discord member cache refreshed with {MemberCount} non-bot users. DownloadedMembers={DownloadedMembers}; valid until {ValidUntil:u}.",
                    _discordMemberCache.Count,
                    downloadedMembers,
                    _discordMemberCacheValidUntil);
            }

            return _discordMemberCache;
        }
        finally
        {
            _discordMemberCacheLock.Release();
        }
    }

    private async Task WarmDiscordMemberCacheAsync(CancellationToken ct)
    {
        try
        {
            var members = await ForceRefreshDiscordMemberCacheAsync(ct);
            logger.LogInformation("Discord member cache warmup completed with {MemberCount} non-bot users.", members.Count);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Discord member cache warmup failed.");
        }
    }

    private async Task<IReadOnlyList<DiscordMemberLookupCandidate>> SearchDiscordMembersAsync(
        IReadOnlyList<string> playerNames,
        CancellationToken ct)
    {
        var guild = _client?.GetGuild(_options.GuildId);
        if (guild is null) return [];

        var members = new List<DiscordMemberLookupCandidate>();
        var searchTimer = Stopwatch.StartNew();
        foreach (var query in BuildDiscordMemberSearchQueries(playerNames))
        {
            ct.ThrowIfCancellationRequested();
            var remaining = DiscordMemberSearchTotalTimeout - searchTimer.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                logger.LogWarning(
                    "Stopped Discord member search after {TimeoutSeconds}s total timeout; collected {MemberCount} search candidates.",
                    DiscordMemberSearchTotalTimeout.TotalSeconds,
                    members.Count);
                break;
            }

            var queryTimeout = remaining < DiscordMemberSearchTimeout ? remaining : DiscordMemberSearchTimeout;
            try
            {
                var results = await WaitForDiscordTaskAsync(guild.SearchUsersAsync(query, 10), queryTimeout, ct);
                if (results is null)
                {
                    logger.LogWarning("Timed out searching Discord members for query {Query} after {TimeoutSeconds}s.", query, queryTimeout.TotalSeconds);
                    continue;
                }

                members.AddRange(results.Where(x => !x.IsBot).Select(x => ToLookupCandidate(x, fromDiscordSearch: true)));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to search Discord members for query {Query}.", query);
            }
        }

        return members;
    }

    private static DiscordMemberLookupCandidate ToLookupCandidate(IGuildUser user, bool fromDiscordSearch)
    {
        return new DiscordMemberLookupCandidate(
            user.Id,
            user.Username,
            user.GlobalName,
            user.Nickname,
            user.DisplayName,
            fromDiscordSearch);
    }

    private static IReadOnlyList<string> BuildDiscordMemberSearchQueries(IEnumerable<string> playerNames)
    {
        var queries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var playerName in playerNames)
        {
            if (string.IsNullOrWhiteSpace(playerName)) continue;
            var trimmed = playerName.Trim();
            if (trimmed.Length >= 2) queries.Add(trimmed);

            var compact = trimmed
                .Replace("_", "", StringComparison.Ordinal)
                .Replace("-", "", StringComparison.Ordinal)
                .Replace(" ", "", StringComparison.Ordinal);
            if (compact.Length >= 3) queries.Add(compact);
        }

        return queries.Take(12).ToList();
    }

    private static async Task<bool> WaitForDiscordTaskAsync(Task task, TimeSpan timeout, CancellationToken ct)
    {
        var delay = Task.Delay(timeout, ct);
        var completed = await Task.WhenAny(task, delay);
        if (completed == delay)
        {
            ct.ThrowIfCancellationRequested();
            return false;
        }

        await task;
        return true;
    }

    private static async Task<T?> WaitForDiscordTaskAsync<T>(Task<T> task, TimeSpan timeout, CancellationToken ct)
    {
        var delay = Task.Delay(timeout, ct);
        var completed = await Task.WhenAny(task, delay);
        if (completed == delay)
        {
            ct.ThrowIfCancellationRequested();
            return default;
        }

        return await task;
    }

    private static void AddDiscordGuessPlayerNamesFromMetadata(HashSet<string> names, string metadataJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(metadataJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;

            AddDiscordGuessPlayerName(names, ReadStringProperty(doc.RootElement, "Username"));
            AddDiscordGuessPlayerName(names, ReadStringProperty(doc.RootElement, "Player"));
            AddDiscordGuessPlayerName(names, ReadStringProperty(doc.RootElement, "NewPlayer"));
            AddDiscordGuessPlayerName(names, ReadStringProperty(doc.RootElement, "PreviousPlayer"));
            AddDiscordGuessPlayerName(names, ReadStringProperty(doc.RootElement, "SuggestedPrevious"));
            AddDiscordGuessPlayerName(names, ReadStringProperty(doc.RootElement, "CanonicalPlayer"));

            if (doc.RootElement.TryGetProperty("CandidatePreviousPlayers", out var candidates) &&
                candidates.ValueKind == JsonValueKind.Array)
            {
                foreach (var candidate in candidates.EnumerateArray())
                {
                    if (candidate.ValueKind != JsonValueKind.Object) continue;
                    AddDiscordGuessPlayerName(names, ReadStringProperty(candidate, "PreviousPlayer"));
                    AddDiscordGuessPlayerName(names, ReadStringProperty(candidate, "Username"));
                    AddDiscordGuessPlayerName(names, ReadStringProperty(candidate, "Player"));
                }
            }
        }
        catch
        {
            // best-effort aliases only
        }
    }

    private static string? ReadStringProperty(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static void AddDiscordGuessPlayerName(HashSet<string> names, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        names.Add(NormalizeUsername(value));
    }

    private static Embed BuildPromotionEmbed(
        string playerName,
        string oldRank,
        string newRank,
        string womRank,
        string updateTarget,
        DiscordMemberGuessResult discordGuess,
        string statsSummary,
        string reason,
        string lastSynced)
    {
        var b = new EmbedBuilder()
            .WithTitle("Rank Candidate Detected")
            .WithColor(new Color(59, 130, 246))
            .AddField("Player", playerName, true)
            .AddField("Old Rank", oldRank, true)
            .AddField("New Eligible Rank", newRank, true)
            .AddField("WOM Rank", womRank, true)
            .AddField("Update Target", updateTarget, true);

        var discordGuessValue = FormatDiscordGuessForEmbed(discordGuess, out var discordGuessFieldName);
        if (!string.IsNullOrWhiteSpace(discordGuessValue))
        {
            b.AddField(discordGuessFieldName, discordGuessValue, false);
        }

        b.AddField("Stats Summary", statsSummary, false)
            .AddField("Reason", reason, false)
            .AddField("Last Synced (Swedish Time)", lastSynced, false);
        return b.Build();
    }

    private static string FormatDiscordGuessForEmbed(DiscordMemberGuessResult guess, out string fieldName)
    {
        fieldName = "Discord Match";
        var best = guess.Best;
        if (best is null) return "";

        var second = guess.Matches.Skip(1).FirstOrDefault();
        var showSingle =
            best.Strength == DiscordMemberMatchStrength.Exact ||
            (best.Strength == DiscordMemberMatchStrength.Strong && (second is null || second.Score < 85));

        if (showSingle)
        {
            var label = best.Strength == DiscordMemberMatchStrength.Exact ? "exact" : "best guess";
            return $"{best.Mention} ({label}; matched {best.MatchedField} `{EscapeInlineCode(best.MatchedValue)}`)";
        }

        fieldName = "Possible Discord Matches";
        return string.Join("\n", guess.Matches.Select(match =>
            $"{match.Mention} - {match.Score}% via {match.MatchedField} `{EscapeInlineCode(match.MatchedValue)}`"));
    }

    private static void AddDiscordGuessField(EmbedBuilder builder, string subject, DiscordMemberGuessResult guess)
    {
        var value = FormatDiscordGuessForEmbed(guess, out var baseFieldName);
        if (string.IsNullOrWhiteSpace(value)) return;

        builder.AddField($"{baseFieldName}: {subject}", value, false);
    }

    private static string FormatDiscordGuessForFingerprint(DiscordMemberGuessResult guess)
    {
        if (guess.Matches.Count == 0) return "none";
        return string.Join("|", guess.Matches.Select(x =>
            $"{x.UserId}:{x.Score}:{x.Strength}:{x.MatchedField}:{x.MatchedValue}:{x.PlayerAlias}"));
    }

    private static string EscapeInlineCode(string value) => value.Replace("`", "'", StringComparison.Ordinal);

    private static string ToPromotionUpdateTargetLabel(PromotionCandidateType candidateType)
    {
        return candidateType switch
        {
            PromotionCandidateType.wom_already_at_new_rank => "Database only",
            PromotionCandidateType.needs_wom_rank_update => "WOM + database",
            _ => "Check WOM; may update WOM + database"
        };
    }

    private static string BuildStatsSummary(double? ehb, double? ehp, int? collections, int pets)
    {
        var parts = new List<string>
        {
            $"EHB: {(ehb.HasValue ? ehb.Value.ToString("0.0", CultureInfo.InvariantCulture) : "N/A")}",
            $"EHP: {(ehp.HasValue ? ehp.Value.ToString("0.0", CultureInfo.InvariantCulture) : "N/A")}"
        };
        if (collections.HasValue) parts.Add($"Collections: {collections.Value}");
        if (pets > 0) parts.Add($"Pets: {pets}");
        return string.Join(" | ", parts);
    }

    private static Embed BuildHandledEmbed(IEmbed? source, string handledText, string action)
    {
        var color = action switch
        {
            "approve" => new Color(34, 197, 94),
            "dismiss" => new Color(239, 68, 68),
            "rename" => new Color(245, 158, 11),
            _ => new Color(100, 116, 139)
        };

        var builder = source is not null ? source.ToEmbedBuilder() : new EmbedBuilder().WithTitle("Rank Candidate");
        builder.WithColor(color);
        builder.WithFooter(handledText);
        builder.WithTimestamp(DateTimeOffset.Now);
        return builder.Build();
    }

    private static Embed BuildWomOnlyRequiredEmbed(string username, string womRole)
    {
        var role = string.IsNullOrWhiteSpace(womRole) ? "Unknown" : womRole.Trim();
        var description =
            "This player exists in WiseOldMan but is missing from both Temple and the tracker database.\n\n" +
            "Use **Add player to Temple** to start normal tracking, or **Ignore tracking this player** to suppress future alerts until unignored.";

        return new EmbedBuilder()
            .WithTitle("WiseOldMan Only Player Detected")
            .WithColor(new Color(234, 88, 12))
            .WithDescription(description)
            .AddField("Player", username, true)
            .AddField("WiseOldMan Rank", role, true)
            .WithTimestamp(DateTimeOffset.Now)
            .Build();
    }

    private static MessageComponent BuildWomOnlyRequiredComponents(int requiredEventId)
    {
        return new ComponentBuilder()
            .WithButton("Add player to Temple", $"womonly:add:{requiredEventId}", ButtonStyle.Success)
            .WithButton("Ignore tracking this player", $"womonly:ignore:{requiredEventId}", ButtonStyle.Danger)
            .Build();
    }

    private sealed record WomRankImport(string Rank, string Version);

    private sealed record WomRankExport(string Target, string WomRole, string Version);

    private static (WomRankImport? Import, WomRankExport? Export) GetWomRankActions(
        Player player, int requiredId, Dictionary<string, string> metadata)
    {
        var subject = NormalizeUsername(PickLifecycleValue(metadata, "Username", "Player") ?? "");
        var expected = RankRules.NormalizeRankName(PickLifecycleValue(metadata, "ExpectedRank") ?? "");
        var actual = RankRules.NormalizeRankName(PickLifecycleValue(metadata, "ActualWomRole") ?? "");
        if (player.Status != PlayerStatus.ACTIVE ||
            subject.Length == 0 || !string.Equals(subject, NormalizeUsername(player.Username), StringComparison.OrdinalIgnoreCase) ||
            expected.Length == 0 || !string.Equals(expected, RankRules.NormalizeRankName(player.CurrentRank), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            return default;

        // Bind each direction to the displayed roles, not DetectedAt (refreshed every scan).
        // A legacy tracker rank can be repaired, but Member is never an importable rank.
        var rank = RankRules.AssignableClanRanks.FirstOrDefault(x => string.Equals(x, actual, StringComparison.OrdinalIgnoreCase));
        var import = rank is null ? null : new WomRankImport(rank, ReviewCases.Fingerprint(new
        {
            player.Id, requiredId, Subject = subject.ToUpperInvariant(), Expected = expected.ToUpperInvariant(), rank
        }));

        var target = RankRules.AssignableClanRanks.FirstOrDefault(x => string.Equals(x, expected, StringComparison.OrdinalIgnoreCase));
        var womRole = RankRules.IsWomMember(actual) ? "Member" : rank;
        var export = target is null || womRole is null ? null : new WomRankExport(target, womRole, ReviewCases.Fingerprint(new
        {
            Action = "sync_db_to_wom", player.Id, requiredId, Subject = subject.ToUpperInvariant(), target, womRole
        }));
        return (import, export);
    }

    private static Embed BuildWomRankMismatchEmbed(
        string playerName,
        string expectedRank,
        string actualWomRole,
        string direction,
        DiscordMemberGuessResult discordGuess,
        WomRankImport? import,
        WomRankExport? export)
    {
        var directionText = direction switch
        {
            "higher" => "WOM/in-game rank appears ahead of the database rank",
            "lower" => "WOM/in-game rank appears behind the database rank",
            _ => "WOM rank differs from the database rank"
        };
        var rankMismatchLabel = direction switch
        {
            "higher" => "higher",
            "lower" => "lower",
            _ => "different"
        };
        var syncOptions = import is null
            ? "The WOM role can't be imported into the tracker."
            : $"**Set tracker to {import.Rank}** changes only the database.";
        if (export is not null)
            syncOptions += $" **Set WOM to {export.Target}** changes only Wise Old Man, not the in-game rank.";
        var description =
            $"**Ingame (WOM)** is {rankMismatchLabel} than **database**.\n\n{syncOptions}\n\n" +
            "Use **Dismiss** to review later, or **Ignore** to permanently allow this mismatch for this player.";

        var builder = new EmbedBuilder()
            .WithTitle("WiseOldMan Rank Mismatch")
            .WithColor(direction == "higher" ? new Color(239, 68, 68) : new Color(245, 158, 11))
            .WithDescription(description)
            .AddField("Player", playerName, true)
            .AddField("Database Rank", expectedRank, true)
            .AddField("WiseOldMan Rank", actualWomRole, true)
            .AddField("Mismatch", directionText, false);
        AddDiscordGuessField(builder, "Player", discordGuess);
        return builder
            .WithTimestamp(DateTimeOffset.Now)
            .Build();
    }

    private static MessageComponent BuildWomRankMismatchComponents(int playerId, int requiredEventId, WomRankImport? import, WomRankExport? export)
    {
        var builder = new ComponentBuilder();
        if (import is not null)
            builder.WithButton($"Set tracker to {import.Rank}", $"womrank:sync_wom_to_db:{playerId}:{requiredEventId}:{import.Version}", ButtonStyle.Primary);
        if (export is not null)
            builder.WithButton($"Set WOM to {export.Target}", $"womrank:sync_db_to_wom:{playerId}:{requiredEventId}:{export.Version}", ButtonStyle.Primary);
        return builder
            .WithButton("Dismiss", $"womrank:dismiss:{playerId}:{requiredEventId}", ButtonStyle.Secondary)
            .WithButton("Ignore tracking for this player", $"womrank:ignore:{playerId}:{requiredEventId}", ButtonStyle.Danger)
            .Build();
    }

    private static async Task<bool> IsCurrentWomExportAsync(TrackerDbContext db, Player player, int id,
        LifecycleEvent post, WomRankExport export, CancellationToken ct)
    {
        // The player and requirement are locked on PostgreSQL. Recheck fresh
        // persisted evidence as a post or a merge can arrive during the GET.
        var current = await db.Players.AsNoTracking().SingleOrDefaultAsync(x => x.Id == player.Id, ct);
        if (current is null || !RankRules.IsExactKnownClanRankMatch(current.CurrentRank, player.CurrentRank)) return false;
        var rows = db.LifecycleEvents.AsNoTracking().Where(x => x.PlayerId == player.Id);
        var open = await rows.Where(x => x.Status == "OPEN" &&
            (x.EventType == "WOM_RANK_MISMATCH_REQUIRED" || x.EventType == "WOM_RANK_MISMATCH_IGNORED")).ToListAsync(ct);
        if (open.Count != 1 || open[0].Id != id || open[0].EventType != "WOM_RANK_MISMATCH_REQUIRED" ||
            GetWomRankActions(current, id, ReadLifecycleMetadata(open[0].MetadataJson)).Export != export)
            return false;
        var latest = await rows.Where(x => x.EventType == "WOM_RANK_MISMATCH_DISCORD_POSTED")
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).FirstOrDefaultAsync(ct);
        return latest?.Id == post.Id && latest.MetadataJson == post.MetadataJson && !WasRequeued(latest);
    }

    private static async Task<WomRoleUpdateResult> UpdateCheckedWomRoleAsync(
        TrackerDbContext db, IWiseOldManClient wom, string name, string target, ReviewIdentity? owner,
        string? displayedRole = null, Func<CancellationToken, Task<bool>>? recheck = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        async Task<bool> SameOwnerAsync()
        {
            var subject = (await ReviewCases.ReadAsync(db, ct)).WomRoleSubject(name);
            if (subject.Ambiguous || subject.Reserved || subject.Owner != owner) return false;
            return owner is null || !await MergeReviewPolicy.BlocksPromotionAsync(db, owner.Id, owner.Username, ct);
        }

        try
        {
            if (!await SameOwnerAsync()) return WomRoleUpdateResult.Blocked(ReviewCases.Stale);
            var check = await wom.CheckRoleForUpdateAsync(name, ct);
            if (!check.CanWriteTo(target))
                return WomRoleUpdateResult.Blocked("The current Wise Old Man role is missing or cannot be changed to that rank. No update was sent.");
            // The checked role is normalized. Compare the exact label, not rank order:
            // Member and Brassican have the same ordering but are different evidence.
            if ((displayedRole is not null && !string.Equals(displayedRole, check.Role, StringComparison.OrdinalIgnoreCase)) ||
                (recheck is not null && !await recheck(ct)) || !await SameOwnerAsync())
                return WomRoleUpdateResult.Blocked(ReviewCases.Stale);
            if (await PromotionApprovalService.HasUnresolvedWomAttemptAsync(db, owner?.Id, name, ct))
                return WomRoleUpdateResult.Blocked("A prior promotion may already have changed Wise Old Man. Have an admin verify it at /api/promotions/wom-attempts. No update was sent.");
            return await check.UpdateAsync(target, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or WiseOldManRateLimitException or
            InvalidOperationException or NotSupportedException or OperationCanceledException)
        {
            return new(false, 0, "Could not verify the Wise Old Man role. Check the roster and try again.", null, null, null);
        }
    }

    private static string GetWomRankMismatchDirection(string expectedRank, string actualWomRole)
    {
        var expected = RankRules.RankOrder(expectedRank);
        var actual = RankRules.RankOrder(actualWomRole);
        if (actual > expected) return "higher";
        if (actual < expected) return "lower";
        return "different";
    }

    private static TimeZoneInfo ResolveSwedishTimeZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Europe/Stockholm"); } catch { }
        try { return TimeZoneInfo.FindSystemTimeZoneById("W. Europe Standard Time"); } catch { }
        return TimeZoneInfo.Local;
    }

    private static bool TryParseTempleMembershipResponse(string json, out int processed, out int oldCount, out int newCount)
    {
        processed = 0;
        oldCount = 0;
        newCount = 0;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data)) return false;

            if (data.TryGetProperty("added_names", out var added))
            {
                processed = added.GetInt32();
            }
            else if (data.TryGetProperty("removed_names", out var removed))
            {
                processed = removed.GetInt32();
            }
            else
            {
                return false;
            }

            if (!data.TryGetProperty("old_member_count", out var oldProp)) return false;
            if (!data.TryGetProperty("new_member_count", out var newProp)) return false;
            oldCount = oldProp.GetInt32();
            newCount = newProp.GetInt32();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task<Embed> ExecuteTempleAddAsync(List<string> players)
    {
        var templeGroupId = TempleRoster.GetGroupId(configuration, requireExplicit: true);
        var templeApiKey = configuration["TempleOsrs:ApiKey"] ?? "";
        if (templeGroupId <= 0 || string.IsNullOrWhiteSpace(templeApiKey))
        {
            return BuildTempleResultEmbed(
                title: "TempleOSRS Add Failed",
                success: false,
                groupId: templeGroupId,
                players: players,
                details: "TempleOSRS settings are missing (`TempleOsrs:GroupId` or `TempleOsrs:ApiKey`).");
        }

        var client = httpClientFactory.CreateClient();
        var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["id"] = templeGroupId.ToString(CultureInfo.InvariantCulture),
            ["key"] = templeApiKey,
            ["players"] = string.Join(",", players)
        });
        var response = await client.PostAsync("https://templeosrs.com/api/add_group_member.php", body);
        var responseText = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            return BuildTempleResultEmbed(
                title: "TempleOSRS Add Failed",
                success: false,
                groupId: templeGroupId,
                players: players,
                details: $"HTTP {(int)response.StatusCode}: {responseText}");
        }

        var details = "Request accepted by TempleOSRS.";
        if (TryParseTempleMembershipResponse(responseText, out var processed, out var oldCount, out var newCount))
        {
            details = $"Processed by Temple: {processed}\nMembers: {oldCount} -> {newCount}";
        }

        return BuildTempleResultEmbed(
            title: "TempleOSRS Add Completed",
            success: true,
            groupId: templeGroupId,
            players: players,
            details: details);
    }

    private async Task<Embed> ExecuteWomAddAsync(List<string> players)
    {
        var womGroupId = configuration.GetValue<int?>("WiseOldMan:GroupId") ?? 0;
        var womVerificationCode = configuration["WiseOldMan:VerificationCode"] ?? "";
        if (womGroupId <= 0 || string.IsNullOrWhiteSpace(womVerificationCode))
        {
            return BuildWomResultEmbed(
                title: "WiseOldMan Add Failed",
                success: false,
                groupId: womGroupId,
                players: players,
                details: "WiseOldMan settings are missing (`WiseOldMan:GroupId` or `WiseOldMan:VerificationCode`).");
        }

        var client = httpClientFactory.CreateClient();
        var addBody = JsonSerializer.Serialize(new
        {
            verificationCode = womVerificationCode,
            members = players.Select(p => new { username = p, role = "member" }).ToArray()
        });
        var addReq = new HttpRequestMessage(HttpMethod.Post, $"https://api.wiseoldman.net/v2/groups/{womGroupId}/members")
        {
            Content = new StringContent(addBody, Encoding.UTF8, "application/json")
        };
        var response = await client.SendAsync(addReq);
        var responseText = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            return BuildWomResultEmbed(
                title: "WiseOldMan Add Failed",
                success: false,
                groupId: womGroupId,
                players: players,
                details: $"HTTP {(int)response.StatusCode}: {responseText}");
        }

        await InvalidateWiseOldManCacheAsync("wom-add-command");
        return BuildWomResultEmbed(
            title: "WiseOldMan Add Completed",
            success: true,
            groupId: womGroupId,
            players: players,
            details: "Request accepted by WiseOldMan.");
    }

    private async Task<Embed> ExecuteTempleRemoveAsync(List<string> players)
    {
        var templeGroupId = TempleRoster.GetGroupId(configuration, requireExplicit: true);
        var templeApiKey = configuration["TempleOsrs:ApiKey"] ?? "";
        if (templeGroupId <= 0 || string.IsNullOrWhiteSpace(templeApiKey))
        {
            return BuildTempleResultEmbed(
                title: "TempleOSRS Remove Failed",
                success: false,
                groupId: templeGroupId,
                players: players,
                details: "TempleOSRS settings are missing (`TempleOsrs:GroupId` or `TempleOsrs:ApiKey`).");
        }

        var client = httpClientFactory.CreateClient();
        var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["id"] = templeGroupId.ToString(CultureInfo.InvariantCulture),
            ["key"] = templeApiKey,
            ["players"] = string.Join(",", players)
        });
        var response = await client.PostAsync("https://templeosrs.com/api/remove_group_member.php", body);
        var responseText = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            return BuildTempleResultEmbed(
                title: "TempleOSRS Remove Failed",
                success: false,
                groupId: templeGroupId,
                players: players,
                details: $"HTTP {(int)response.StatusCode}: {responseText}");
        }

        var details = "Request accepted by TempleOSRS.";
        if (TryParseTempleMembershipResponse(responseText, out var processed, out var oldCount, out var newCount))
        {
            details = $"Processed by Temple: {processed}\nMembers: {oldCount} -> {newCount}";
        }

        return BuildTempleResultEmbed(
            title: "TempleOSRS Remove Completed",
            success: true,
            groupId: templeGroupId,
            players: players,
            details: details);
    }

    private async Task<Embed> ExecuteWomRemoveAsync(List<string> players)
    {
        var womGroupId = configuration.GetValue<int?>("WiseOldMan:GroupId") ?? 0;
        var womVerificationCode = configuration["WiseOldMan:VerificationCode"] ?? "";
        if (womGroupId <= 0 || string.IsNullOrWhiteSpace(womVerificationCode))
        {
            return BuildWomResultEmbed(
                title: "WiseOldMan Remove Failed",
                success: false,
                groupId: womGroupId,
                players: players,
                details: "WiseOldMan settings are missing (`WiseOldMan:GroupId` or `WiseOldMan:VerificationCode`).");
        }

        var client = httpClientFactory.CreateClient();
        var removeBody = JsonSerializer.Serialize(new
        {
            verificationCode = womVerificationCode,
            members = players.ToArray()
        });
        var removeReq = new HttpRequestMessage(HttpMethod.Delete, $"https://api.wiseoldman.net/v2/groups/{womGroupId}/members")
        {
            Content = new StringContent(removeBody, Encoding.UTF8, "application/json")
        };
        var response = await client.SendAsync(removeReq);
        var responseText = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            return BuildWomResultEmbed(
                title: "WiseOldMan Remove Failed",
                success: false,
                groupId: womGroupId,
                players: players,
                details: $"HTTP {(int)response.StatusCode}: {responseText}");
        }

        await InvalidateWiseOldManCacheAsync("wom-remove-command");
        return BuildWomResultEmbed(
            title: "WiseOldMan Remove Completed",
            success: true,
            groupId: womGroupId,
            players: players,
            details: "Request accepted by WiseOldMan.");
    }

    private async Task<Embed> ExecuteWomRoleUpdateAsync(SocketSlashCommand command, string playerName, string role)
    {
        var womGroupId = configuration.GetValue<int?>("WiseOldMan:GroupId") ?? 0;
        var name = NormalizeUsername(playerName);
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var wom = scope.ServiceProvider.GetRequiredService<IWiseOldManClient>();
        // An explicitly named untracked player is allowed. A tracker identity
        // must be unique and serialize with web and Discord approvals.
        var owner = (await ReviewCases.ReadAsync(db, default)).WomRoleSubject(name).Owner;
        WomRoleUpdateResult update;
        await using (var tx = owner is not null && db.Database.IsNpgsql()
            ? await db.Database.BeginTransactionAsync() : null)
        {
            if (tx is not null)
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""SELECT 1 FROM "Players" WHERE "Id" = {owner!.Id} FOR UPDATE""");
            update = await UpdateCheckedWomRoleAsync(db, wom, name, role, owner);
            if (update.Success && owner is not null &&
                await PromotionWomRecovery.RetireObservationsAsync(db, owner.Id, owner.Username, null, CancellationToken.None))
                await db.SaveChangesAsync();
            if (tx is not null) await tx.CommitAsync();
        }

        await LogWomRoleUpdateAppliedAsync(command, owner?.Id, owner?.Username ?? name, role, update.Success, update.HttpStatus,
            update.UpdatedRole, update.WomPlayerId, update.DisplayName, update.Details);
        return BuildWomRoleUpdateEmbed(
            update.Success ? "WiseOldMan Role Update Completed" : "WiseOldMan Role Update Failed",
            update.Success, womGroupId, name, role, update.UpdatedRole, update.WomPlayerId, update.DisplayName, update.Details);
    }

    private async Task LogWomRoleUpdateAppliedAsync(
        SocketSlashCommand command,
        int? playerId,
        string playerName,
        string requestedRole,
        bool success,
        int? httpStatus,
        string? updatedRole,
        int? womPlayerId,
        string? displayName,
        string? details)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
            var trackerSubjectId = playerId ?? 0; // A required storage owner is not proof of identity.
            playerId ??= await ResolveLifecycleOwnerPlayerIdAsync(db, 0, CancellationToken.None);
            if (!playerId.HasValue) return;

            db.LifecycleEvents.Add(new LifecycleEvent
            {
                PlayerId = playerId.Value,
                EventType = "WOM_ROLE_UPDATE_APPLIED",
                MetadataJson = JsonUtil.Serialize(new
                {
                    Player = playerName,
                    TrackerSubjectId = trackerSubjectId,
                    RequestedRole = requestedRole,
                    UpdatedRole = updatedRole,
                    Success = success,
                    HttpStatus = httpStatus,
                    HandledBy = command.User.Username,
                    HandledByDiscordUserId = command.User.Id,
                    RequestedBy = command.User.Username,
                    RequestedByDiscordUserId = command.User.Id,
                    ChannelId = command.ChannelId,
                    GuildId = (command.User as SocketGuildUser)?.Guild.Id,
                    WiseOldManPlayerId = womPlayerId,
                    WiseOldManDisplayName = displayName,
                    Details = details,
                    Source = "discord-slash-wom-role-update"
                }),
                Status = "DONE",
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to record WiseOldMan role update for {Player}.", playerName);
        }
    }

    private async Task HandleWomCacheRefreshSlashCommandAsync(SocketSlashCommand command)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var wiseOldManClient = scope.ServiceProvider.GetRequiredService<IWiseOldManClient>();
            await wiseOldManClient.InvalidateCacheAsync(CancellationToken.None);
            var roles = await wiseOldManClient.GetMemberRolesForReconciliationAsync(CancellationToken.None);

            logger.LogInformation(
                "Wise Old Man roster cache refreshed by Discord slash command /{Command} from {User} ({UserId}); loaded {MemberCount} members.",
                command.Data.Name,
                command.User.Username,
                command.User.Id,
                roles.Count);

            await RespondAndAutoDeleteAsync(
                command,
                $"Wise Old Man roster cache refreshed. Loaded {roles.Count.ToString(CultureInfo.InvariantCulture)} member role(s).",
                ephemeral: true);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed handling /{Command}.", command.Data.Name);
            await RespondAndAutoDeleteAsync(
                command,
                DiscordCommandErrorMessages.Format(
                    ex,
                    "Failed to refresh the Wise Old Man roster cache. Check worker logs for details."),
                ephemeral: true);
        }
    }

    private Task<TempleRosterLookupResult> TryGetTempleGroupUsernamesAsync(
        int groupId,
        CancellationToken ct,
        bool forceRefresh = false) =>
        templeRosterCache.GetAsync(
            groupId,
            token => FetchTempleGroupUsernamesAsync(groupId, token),
            ct,
            forceRefresh);

    private async Task<TempleRosterLookupResult> FetchTempleGroupUsernamesAsync(
        int groupId,
        CancellationToken ct)
    {
        try
        {
            var usernames = await TempleRoster.FetchNormalizedAsync(httpClientFactory.CreateClient(), groupId, ct);
            return new TempleRosterLookupResult(true, usernames);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Temple roster lookup failed for group {GroupId}; rename reconciliation will remain pending.", groupId);
            return new TempleRosterLookupResult(false, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }
    }

    private async Task<bool?> IsPlayerInTempleGroupAsync(
        string username,
        int groupId,
        CancellationToken ct = default,
        bool forceRefresh = false)
    {
        var roster = await TryGetTempleGroupUsernamesAsync(groupId, ct, forceRefresh);
        if (!roster.Succeeded) return null;

        return roster.Usernames.Contains(NormalizeUsername(username));
    }

    private static string FormatWomMembership(bool? member) =>
        member switch { true => "Added", false => "Missing", null => "Unknown" };

    private static async Task<bool?> IsPlayerInWiseOldManGroupAsync(
        IWiseOldManClient wiseOldManClient, string username, int groupId, CancellationToken ct)
    {
        if (groupId <= 0) return null;
        return !string.IsNullOrWhiteSpace(await wiseOldManClient.GetMemberRoleAsync(username, ct));
    }

    private static Embed BuildTempleResultEmbed(string title, bool success, int groupId, List<string> players, string details)
    {
        var groupName = groupId == TempleRoster.DefaultGroupId ? "Swedes" : $"Group {groupId}";
        var color = success ? new Color(34, 197, 94) : new Color(239, 68, 68);
        return new EmbedBuilder()
            .WithTitle(title)
            .WithColor(color)
            .AddField("Group", $"{groupName} ({groupId})", true)
            .AddField("Players", string.Join(", ", players.Select(p => $"`{p}`")), false)
            .AddField("Details", details, false)
            .WithTimestamp(DateTimeOffset.Now)
            .Build();
    }

    private static Embed BuildWomResultEmbed(string title, bool success, int groupId, List<string> players, string details)
    {
        var groupName = groupId == 7173 ? "Swedes" : $"Group {groupId}";
        var color = success ? new Color(34, 197, 94) : new Color(239, 68, 68);
        return new EmbedBuilder()
            .WithTitle(title)
            .WithColor(color)
            .AddField("Group", $"{groupName} ({groupId})", true)
            .AddField("Players", players.Count > 0 ? string.Join(", ", players.Select(p => $"`{p}`")) : "N/A", false)
            .AddField("Details", details, false)
            .WithTimestamp(DateTimeOffset.Now)
            .Build();
    }

    private static Embed BuildWomRoleUpdateEmbed(
        string title,
        bool success,
        int groupId,
        string playerName,
        string requestedRole,
        string? updatedRole,
        int? womPlayerId,
        string? displayName,
        string details)
    {
        var groupName = groupId == 7173 ? "Swedes" : $"Group {groupId}";
        var builder = new EmbedBuilder()
            .WithTitle(title)
            .WithColor(success ? new Color(34, 197, 94) : new Color(239, 68, 68))
            .AddField("Group", $"{groupName} ({groupId})", true)
            .AddField("Player", string.IsNullOrWhiteSpace(playerName) ? "N/A" : $"`{playerName}`", true)
            .AddField("Requested Role", FormatWomRoleLabel(requestedRole), true)
            .AddField("Updated Role", string.IsNullOrWhiteSpace(updatedRole) ? "N/A" : FormatWomRoleLabel(updatedRole), true)
            .AddField("WiseOldMan Player", BuildWomPlayerSummary(womPlayerId, displayName), true)
            .AddField("Details", details, false)
            .WithTimestamp(DateTimeOffset.Now);

        return builder.Build();
    }

    private static string BuildWomPlayerSummary(int? womPlayerId, string? displayName)
    {
        if (womPlayerId.HasValue && !string.IsNullOrWhiteSpace(displayName))
        {
            return $"{displayName} (#{womPlayerId.Value})";
        }
        if (womPlayerId.HasValue) return $"#{womPlayerId.Value}";
        return string.IsNullOrWhiteSpace(displayName) ? "N/A" : displayName;
    }

    private static bool IsAllowedWomRole(string role) =>
        WomRoleChoices.Any(x => string.Equals(x.Value, role, StringComparison.OrdinalIgnoreCase));

    private static string FormatWomRoleLabel(string role)
    {
        var choice = WomRoleChoices.FirstOrDefault(x => string.Equals(x.Value, role, StringComparison.OrdinalIgnoreCase));
        return choice?.Label ?? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(role.Replace('_', ' ').ToLowerInvariant());
    }

    private static List<string> ParsePlayers(SocketSlashCommand command)
    {
        var rawPlayers = command.Data.Options.FirstOrDefault(x => x.Name == "players")?.Value?.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(rawPlayers)) return [];
        return rawPlayers.Split(',')
            .Select(x => x.Trim())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string NormalizeUsername(string input) =>
        UsernameRules.NormalizeUsername(input);

    private async Task InvalidateWiseOldManCacheAsync(string reason)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var wiseOldManClient = scope.ServiceProvider.GetRequiredService<IWiseOldManClient>();
            await wiseOldManClient.InvalidateCacheAsync(CancellationToken.None);
            logger.LogInformation("Invalidated Wise Old Man roster cache after {Reason}.", reason);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to invalidate Wise Old Man roster cache after {Reason}.", reason);
        }
    }

    private async Task<MissingProviderOutcome> AddPlayerToTempleAsync(string username)
    {
        try
        {
            var groupId = TempleRoster.GetGroupId(configuration);
            var apiKey = configuration["TempleOsrs:ApiKey"] ?? "";
            if (groupId <= 0 || string.IsNullOrWhiteSpace(apiKey)) return new(MissingWrite.SkippedUnconfigured);
            var client = httpClientFactory.CreateClient();
            using var body = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["id"] = groupId.ToString(CultureInfo.InvariantCulture),
                ["key"] = apiKey,
                ["players"] = username
            });
            using var response = await client.PostAsync("https://templeosrs.com/api/add_group_member.php", body);
            return MissingProviderOutcome.From(response);
        }
        catch { return new(MissingWrite.Unknown); }
    }

    private async Task<MissingProviderOutcome> AddPlayerToWomAsync(string username)
    {
        try
        {
            var groupId = configuration.GetValue<int?>("WiseOldMan:GroupId") ?? 0;
            var verificationCode = configuration["WiseOldMan:VerificationCode"] ?? "";
            if (groupId <= 0 || string.IsNullOrWhiteSpace(verificationCode)) return new(MissingWrite.SkippedUnconfigured);
            var client = httpClientFactory.CreateClient();
            var addBody = JsonSerializer.Serialize(new
            {
                verificationCode,
                members = new[] { new { username, role = "member" } }
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, $"https://api.wiseoldman.net/v2/groups/{groupId}/members")
            {
                Content = new StringContent(addBody, Encoding.UTF8, "application/json")
            };
            using var response = await client.SendAsync(req);
            if (response.IsSuccessStatusCode)
            {
                await InvalidateWiseOldManCacheAsync("wom-add-helper");
            }
            return MissingProviderOutcome.From(response);
        }
        catch { return new(MissingWrite.Unknown); }
    }

    private async Task<MissingProviderOutcome> RemovePlayerFromWomAsync(string username)
    {
        try
        {
            var groupId = configuration.GetValue<int?>("WiseOldMan:GroupId") ?? 0;
            var verificationCode = configuration["WiseOldMan:VerificationCode"] ?? "";
            if (groupId <= 0 || string.IsNullOrWhiteSpace(verificationCode)) return new(MissingWrite.SkippedUnconfigured);
            var client = httpClientFactory.CreateClient();
            var removeBody = JsonSerializer.Serialize(new
            {
                verificationCode,
                members = new[] { username }
            });
            using var req = new HttpRequestMessage(HttpMethod.Delete, $"https://api.wiseoldman.net/v2/groups/{groupId}/members")
            {
                Content = new StringContent(removeBody, Encoding.UTF8, "application/json")
            };
            using var response = await client.SendAsync(req);
            if (response.IsSuccessStatusCode)
            {
                await InvalidateWiseOldManCacheAsync("wom-remove-helper");
            }
            return MissingProviderOutcome.From(response);
        }
        catch { return new(MissingWrite.Unknown); }
    }

    private async Task<MissingProviderOutcome> RemovePlayerFromTempleAsync(string username)
    {
        try
        {
            var groupId = TempleRoster.GetGroupId(configuration);
            var apiKey = configuration["TempleOsrs:ApiKey"] ?? "";
            if (groupId <= 0 || string.IsNullOrWhiteSpace(apiKey)) return new(MissingWrite.SkippedUnconfigured);
            var client = httpClientFactory.CreateClient();
            using var body = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["id"] = groupId.ToString(CultureInfo.InvariantCulture),
                ["key"] = apiKey,
                ["players"] = username
            });
            using var response = await client.PostAsync("https://templeosrs.com/api/remove_group_member.php", body);
            return MissingProviderOutcome.From(response);
        }
        catch { return new(MissingWrite.Unknown); }
    }

    private async Task<bool> ReevaluatePlayerForManualPetsAsync(TrackerDbContext db, IWiseOldManClient wiseOldManClient, Player player)
    {
        var latest = player.Snapshots
            .OrderByDescending(x => x.Timestamp)
            .FirstOrDefault();

        if (latest is null)
        {
            return false;
        }

        var snapshot = new PlayerSnapshot
        {
            PlayerId = player.Id,
            Timestamp = DateTimeOffset.UtcNow,
            TotalLevel = latest.TotalLevel,
            Ehb = latest.Ehb,
            Ehp = latest.Ehp,
            Collections = latest.Collections,
            PetCount = RankRules.EffectivePetCount(player.StoredPetCount, player.ManualPetOverride)
        };
        if (!snapshot.HasSameStats(latest))
        {
            db.PlayerSnapshots.Add(snapshot);
        }

        var rankResult = RankEvaluator.Evaluate(snapshot);
        player.EligibleRank = rankResult.Rank;
        if (player.Status == PlayerStatus.REMOVED_CONFIRMED) return false;

        var womRole = await wiseOldManClient.GetMemberRoleAsync(player.Username, CancellationToken.None);
        var isRankUpgradeExcludedRole = RankRules.IsExcludedFromWomPromotion(womRole);
        if (isRankUpgradeExcludedRole)
        {
            var pendingForExcludedRole = await db.PromotionCandidates
                .Where(x => x.PlayerId == player.Id && x.Status == PromotionStatus.PENDING)
                .ToListAsync();
            if (pendingForExcludedRole.Count > 0)
            {
                db.PromotionCandidates.RemoveRange(pendingForExcludedRole);
            }
            return true;
        }

        if (!RankRules.IsKnownClanRank(player.CurrentRank) ||
            RankRules.RankOrder(player.EligibleRank) <= RankRules.RankOrder(player.CurrentRank))
        {
            return false;
        }

        var hasCurrentPromotion = await PendingPromotionLifecycle.RefreshAsync(
            db, player, snapshot.Timestamp, "manual-pets", dismissReached: false, CancellationToken.None);
        if (hasCurrentPromotion) return false;

        db.PromotionCandidates.Add(new PromotionCandidate
        {
            PlayerId = player.Id,
            OldRank = player.CurrentRank,
            NewRank = player.EligibleRank,
            Reason = rankResult.Explanation,
            CandidateType = RankRules.ClassifyPromotionCandidate(player.EligibleRank, womRole),
            WomRoleAtEvaluation = string.IsNullOrWhiteSpace(womRole) ? null : RankRules.NormalizeRankName(womRole),
            Status = PromotionStatus.PENDING,
            CreatedAt = DateTimeOffset.UtcNow
        });
        return false;
    }

}

public sealed record DiscordRankAuditPlayer(
    int Id,
    string Username,
    string CurrentRank,
    PlayerStatus Status,
    bool WomRankMismatchIgnored = false);

public sealed record DiscordRankRole(string Rank, ulong RoleId, string RoleName);

public sealed record DiscordRankRoleUpdateResult(IReadOnlyList<DiscordRankRole> RemovedRoles, bool AddedRole);

public sealed record DiscordRankRoleConfiguration(
    IReadOnlyDictionary<string, DiscordRankRole> RolesByRank,
    IReadOnlyDictionary<ulong, string> RankByRoleId,
    IReadOnlyList<string> MissingRanks);

public sealed record DiscordRankAuditResult(
    int PlayerId,
    string Username,
    PlayerStatus PlayerStatus,
    bool WomRankMismatchIgnored,
    string DatabaseRank,
    string Verdict,
    string Details,
    ulong? DiscordUserId,
    string? DiscordDisplayName,
    string? DiscordMention,
    ulong? ExpectedRoleId,
    string? ExpectedRoleName,
    IReadOnlyList<ulong> FoundRoleIds,
    IReadOnlyList<string> FoundRoleNames,
    string? MatchStrength,
    string? MatchedField,
    string? MatchedValue,
    string? PlayerAlias)
{
    public string MatchSummary =>
        string.IsNullOrWhiteSpace(MatchedField) || string.IsNullOrWhiteSpace(MatchedValue)
            ? ""
            : $"{MatchStrength} via {MatchedField} `{MatchedValue}`";

    public static DiscordRankAuditResult Skipped(DiscordRankAuditPlayer player, string verdict, string details) =>
        new(
            player.Id,
            player.Username,
            player.Status,
            player.WomRankMismatchIgnored,
            player.CurrentRank,
            verdict,
            details,
            null,
            null,
            null,
            null,
            null,
            [],
            [],
            null,
            null,
            null,
            null);

    public static DiscordRankAuditResult WithMatch(
        DiscordRankAuditPlayer player,
        string verdict,
        string details,
        DiscordRankRole expectedRole,
        IReadOnlyList<DiscordRankRole> foundRoles,
        DiscordMemberGuessMatch match) =>
        new(
            player.Id,
            player.Username,
            player.Status,
            player.WomRankMismatchIgnored,
            player.CurrentRank,
            verdict,
            details,
            match.UserId,
            match.DisplayLabel,
            match.Mention,
            expectedRole.RoleId,
            expectedRole.RoleName,
            foundRoles.Select(x => x.RoleId).ToList(),
            foundRoles.Select(x => x.RoleName).ToList(),
            match.Strength.ToString(),
            match.MatchedField,
            match.MatchedValue,
            match.PlayerAlias);
}

public sealed record UngnomifyRow(
    string Username,
    string CurrentRank,
    string SpecialRank);

public record WomRoleChoice(string Label, string Value);
