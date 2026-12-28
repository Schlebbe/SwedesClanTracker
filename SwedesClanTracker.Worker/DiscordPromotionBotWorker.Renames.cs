using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Worker;

// A rename from Wise Old Man's record to the finished merge. WOM says who became
// whom, an admin updates Temple by hand, and Temple itself has to show the result
// before anything is merged. The older matching on rank and stats only fills in
// where WOM has no record, and its cards say so.
public partial class DiscordPromotionBotWorker
{
    private const string WomSubmitEventType = "WOM_NAME_CHANGE_SUBMIT";
    private const string TrackerName = "SwedesClanTracker";
    private static readonly TimeSpan UndoCoolOff = TimeSpan.FromHours(1);
    private static readonly TimeSpan FirstLookupGrace = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan[] WomSubmitRetryAfter =
        [TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10), TimeSpan.FromHours(1), TimeSpan.FromHours(6)];
    private readonly ConcurrentDictionary<string, DateTimeOffset> _renameNotBefore = new(StringComparer.Ordinal);

    private enum TempleRenameState { Updated, NotUpdated, NameTaken, StatsDiffer, Unavailable }

    private sealed record TempleRenameCheck(TempleRenameState State, string Text, TempleRosterLookupResult Roster);

    // ---- Finding renames ----

    private async Task<IReadOnlyDictionary<string, string>?> ReadWomRolesForRenamesAsync(IServiceProvider services, CancellationToken ct)
    {
        if (services.GetService<IWiseOldManClient>() is not { } wom) return null;
        // The shared five-minute roster. This never adds a WOM request of its own.
        try { return await wom.GetMemberRolesAsync(ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or
            WiseOldManRateLimitException or InvalidOperationException or OperationCanceledException)
        {
            logger.LogDebug("Wise Old Man roster unavailable for the rename scan ({Reason}).", ex.GetType().Name);
            return null;
        }
    }

    private async Task DiscoverRenamesAsync(TrackerDbContext db, IServiceProvider services, IMessageChannel channel,
        IReadOnlyDictionary<string, string>? womRoles, TempleRosterLookupResult temple, CancellationToken ct)
    {
        if (services.GetService<IWomNameChangeClient>() is { } lookups)
        {
            // Without WOM's roster nothing can be said about where the new name is.
            await WomRenameLookup.RunAsync(db, lookups, womRoles is null ? [] : [.. womRoles.Keys, .. temple.Usernames],
                logger, DateTimeOffset.UtcNow, ct);
            if (womRoles is not null && temple.Succeeded) await CloseRenamesOfLeaversAsync(db, womRoles, temple, ct);
            foreach (var pair in await FindRenamesRecordedByWomAsync(db, womRoles, temple, ct))
                await ReserveTempleNameChangeAsync(db, pair, ct);
        }
        await UpdateWomListCardsAsync(db, services, channel, womRoles, ct);

        var guess = DetectUniqueTempleNameChangeCandidate(await BuildTempleNameChangeDetectionInputAsync(db, ct))
            ?? await MemberRenameEvidence.VerifiedAsync(db, ct);
        if (guess is not null && await MayGuessRenameAsync(db, services, guess, ct))
            await ReserveTempleNameChangeAsync(db, guess, ct);
    }

    // Someone can leave between their rename and the Temple update. Following the card
    // would then put them back, and it would hold back the missing card that fits.
    private static async Task CloseRenamesOfLeaversAsync(TrackerDbContext db, IReadOnlyDictionary<string, string> womRoles,
        TempleRosterLookupResult temple, CancellationToken ct)
    {
        var open = await db.LifecycleEvents.AsNoTracking().Where(x =>
            x.EventType == TempleNameChangeReviewEventTypes.Required && x.Status == "OPEN").ToListAsync(ct);
        foreach (var shown in open)
        {
            if (ReadTempleDetection(shown) is not { WomNameChangeId: not null } pair || IsTempleNameChangeConfirmed(ReadLifecycleMetadata(shown.MetadataJson)) ||
                WomNameChanges.FindName(womRoles.Keys, pair.NewUsername) is not null || WomNameChanges.FindName(womRoles.Keys, pair.PreviousUsername) is not null ||
                WomNameChanges.FindName(temple.Usernames, pair.NewUsername) is not null) continue;
            var removed = await db.Players.AnyAsync(x => x.Id == pair.PreviousPlayerId && x.Status == PlayerStatus.REMOVED_CONFIRMED, ct);
            if (!removed && !await WomRenameLookup.IsGoneAsync(db, pair.PreviousPlayerId, pair.PreviousUsername, pair.NewUsername, ct)) continue;

            await using var tx = await ReviewCases.LockAsync(db, ct, shown.PlayerId);
            var required = await db.LifecycleEvents.SingleAsync(x => x.Id == shown.Id, ct);
            await db.Entry(required).ReloadAsync(ct);
            // Somebody may have pressed the button in the meantime.
            if (required.Status != "OPEN" || required.MetadataJson != shown.MetadataJson) continue;
            var metadata = JsonNode.Parse(required.MetadataJson)!.AsObject();
            metadata["LeftAt"] = DateTimeOffset.UtcNow;
            required.MetadataJson = metadata.ToJsonString();
            required.Status = "DONE";
            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
        }
    }

    // The name WOM has for a missing player, unless an admin said that it is wrong.
    // Adding them back under the old name would only create an empty profile.
    private static async Task<string?> ReadChangedNameAsync(TrackerDbContext db, Player player, CancellationToken ct)
    {
        if (await WomRenameLookup.LatestAsync(db, player.Id, player.Username, ct) is not { RecordId: { } id, NewUsername: { } name }) return null;
        var decisions = await db.LifecycleEvents.AsNoTracking().Where(x => x.PlayerId == player.Id &&
            x.EventType == TempleNameChangeReviewEventTypes.ActionApplied).ToListAsync(ct);
        return decisions.Any(x => MetadataStringEquals(x.MetadataJson, "Action", "decline") &&
            MetadataStringEquals(x.MetadataJson, "WomNameChangeId", id.ToString())) ? null : name;
    }

    // A card can be older than what the bot knows now, and so can its buttons.
    private static async Task<string?> WhyMissingActionIsWrongAsync(TrackerDbContext db, int playerId, bool adding, CancellationToken ct)
    {
        var player = await db.Players.AsNoTracking().SingleAsync(x => x.Id == playerId, ct);
        if ((await ReadStaleWomListNamesAsync(db, ct)).Any(x => WomNameChanges.SameName(x.New, player.Username))) return StaleListAction;
        return adding && await ReadChangedNameAsync(db, player, ct) is { } name
            ? $"Wise Old Man says `{EscapeInlineCode(player.Username)}` is now called `{EscapeInlineCode(name)}`. Adding the old name back would only create an empty profile. " +
              "If they are still in the clan, add the new name instead."
            : null;
    }

    private const string StaleListAction = "Someone synced with an old Always Included list, and that is the only reason for this card. " +
        "Nothing was changed. Follow the red message about the old list instead.";

    private static void AddChangedNameField(EmbedBuilder builder, string? changedName)
    {
        if (changedName is not null)
            builder.AddField("Changed name", $"Wise Old Man says they are now called `{EscapeInlineCode(changedName)}`.");
    }

    private static async Task<IReadOnlyList<TempleNameChangeDetection>> FindRenamesRecordedByWomAsync(
        TrackerDbContext db, IReadOnlyDictionary<string, string>? womRoles, TempleRosterLookupResult temple, CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-14);
        var rows = await db.LifecycleEvents.AsNoTracking()
            .Where(x => x.EventType == WomRenameLookup.EventType && x.CreatedAt >= cutoff)
            .OrderByDescending(x => x.Id).ToListAsync(ct);
        var latest = rows.GroupBy(x => x.PlayerId).Select(x => (PlayerId: x.Key, State: WomRenameLookup.Read(x.First())))
            .Where(x => x.State?.RecordId is not null).ToList();
        if (latest.Count == 0) return [];

        var ids = latest.Select(x => x.PlayerId).ToArray();
        var players = await db.Players.AsNoTracking().Where(x => ids.Contains(x.Id) &&
                (x.Status == PlayerStatus.MISSING_PENDING_REVIEW || x.Status == PlayerStatus.REMOVED_CONFIRMED))
            .Select(x => new { x.Id, x.Username, x.CurrentRank, x.Status }).ToDictionaryAsync(x => x.Id, ct);
        var evidence = await db.LifecycleEvents.AsNoTracking().Where(x =>
                (ids.Contains(x.PlayerId) && (x.EventType == "WOM_MISSING_ACTION_REQUIRED" ||
                    x.EventType == "TEMPLE_MISSING_ACTION_REQUIRED" || x.EventType == TempleNameChangeReviewEventTypes.ActionApplied)) ||
                (x.EventType == "WOM_ONLY_ACTION_REQUIRED" && x.Status == "OPEN"))
            .OrderByDescending(x => x.Id).ToListAsync(ct);

        var found = new List<TempleNameChangeDetection>();
        foreach (var (playerId, state) in latest)
        {
            if (!players.TryGetValue(playerId, out var player) || !WomNameChanges.SameName(player.Username, state!.Username)) continue;
            // An admin who said no to WOM's own record is not asked about it again.
            if (evidence.Any(x => x.PlayerId == playerId && x.EventType == TempleNameChangeReviewEventTypes.ActionApplied &&
                    MetadataStringEquals(x.MetadataJson, "Action", "decline") &&
                    MetadataStringEquals(x.MetadataJson, "WomNameChangeId", state.RecordId.ToString()!))) continue;

            // Renamed and gone from both rosters means they left. The missing card fits that.
            var onWom = womRoles is null ? null : WomNameChanges.FindName(womRoles.Keys, state.NewUsername);
            var newName = onWom ?? WomNameChanges.FindName(temple.Usernames, state.NewUsername);
            if (newName is null) continue;
            newName = NormalizeUsername(newName);

            int? Latest(string type) => evidence.FirstOrDefault(x => x.PlayerId == playerId && x.EventType == type &&
                (x.Status == "OPEN" || player.Status == PlayerStatus.REMOVED_CONFIRMED))?.Id;
            found.Add(new TempleNameChangeDetection(playerId, NormalizeUsername(player.Username), newName, player.CurrentRank,
                onWom is null ? "" : womRoles![onWom], Latest("WOM_MISSING_ACTION_REQUIRED"), Latest("TEMPLE_MISSING_ACTION_REQUIRED"),
                evidence.FirstOrDefault(x => x.EventType == "WOM_ONLY_ACTION_REQUIRED" &&
                    ReviewCases.ReferencesWomOnlySubject(x, newName))?.Id)
            { WomNameChangeId = state.RecordId });
        }
        return found;
    }

    private static async Task<bool> MayGuessRenameAsync(
        TrackerDbContext db, IServiceProvider services, TempleNameChangeDetection guess, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var state = await WomRenameLookup.LatestAsync(db, guess.PreviousPlayerId, guess.PreviousUsername, ct);
        // WOM's record decides, both when it names someone else and after a decline.
        if (state?.RecordId is not null) return false;
        // Ask WOM first, but don't stay silent when it cannot be reached.
        if (services.GetService<IWomNameChangeClient>() is not null && state is { CheckedAt: null } &&
            now - state.MissingAt < FirstLookupGrace) return false;

        if ((await ReadStaleWomListNamesAsync(db, ct)).Any(x =>
            WomNameChanges.SameName(x.New, guess.PreviousUsername) && WomNameChanges.SameName(x.Previous, guess.NewUsername)))
            return false;

        // Rosters lag behind a rename that has just been finished, which looks like
        // the reverse one. People do change back, so only wait a while.
        var since = now - UndoCoolOff;
        if (state?.RenamedFromAt >= since && WomNameChanges.SameName(state.RenamedFrom, guess.NewUsername)) return false;
        var finished = await db.LifecycleEvents.AsNoTracking().Where(x => x.PlayerId == guess.PreviousPlayerId && x.CreatedAt >= since &&
            (x.EventType == "MERGE_ACTION_APPLIED" || x.EventType == TempleNameChangeResolvedByLiveCheckEventType)).ToListAsync(ct);
        return !finished.Any(x =>
        {
            var metadata = ReadLifecycleMetadata(x.MetadataJson);
            return WomNameChanges.SameName(PickLifecycleValue(metadata, "PreviousPlayer", "PreviousUsername"), guess.NewUsername) &&
                WomNameChanges.SameName(PickLifecycleValue(metadata, "NewPlayer", "NewUsername"), guess.PreviousUsername);
        });
    }

    // ---- Checking Temple and finishing ----

    private async Task<TempleRenameCheck> CheckTempleRenameAsync(TrackerDbContext db, IServiceProvider services,
        TempleNameChangeDetection pair, CancellationToken ct, TempleRosterLookupResult? roster = null)
    {
        var (previous, next) = (pair.PreviousUsername, pair.NewUsername);
        roster ??= await TryGetTempleGroupUsernamesAsync(TempleRoster.GetGroupId(configuration), ct, forceRefresh: true);
        TempleRenameCheck Result(TempleRenameState state, string text) => new(state, text, roster);
        var unavailable = Result(TempleRenameState.Unavailable,
            "Temple didn't answer, so nothing was checked or saved. Try again in a minute.");
        if (!roster.Succeeded) return unavailable;
        if (await NewNameIsAnotherPlayerAsync(db, pair, ct))
            return Result(TempleRenameState.NameTaken, NameTakenText(pair));

        var hasPrevious = WomNameChanges.FindName(roster.Usernames, previous) is not null;
        var onTemple = WomNameChanges.FindName(roster.Usernames, next);
        if (hasPrevious && onTemple is not null)
            return Result(TempleRenameState.NotUpdated, $"Temple has both `{previous}` and `{next}`, so the rename isn't finished there. " +
                $"Change `{previous}` to `{next}` on Temple, then press the button again.");
        if (hasPrevious)
            return Result(TempleRenameState.NotUpdated, $"Temple still shows `{previous}`. Change the name on Temple, then press the button again.");
        if (onTemple is null)
            return Result(TempleRenameState.NotUpdated, $"Neither `{previous}` nor `{next}` is in our Temple group. " +
                $"Add `{next}` there, then press the button again. If they have left the clan, do nothing: this card goes away by itself.");

        var saved = await db.PlayerSnapshots.AsNoTracking().Where(x => x.PlayerId == pair.PreviousPlayerId)
            .OrderByDescending(x => x.Timestamp).ThenByDescending(x => x.Id).FirstOrDefaultAsync(ct);
        if (saved is null)
            // WOM and Temple agree without it. A guess has nothing else to stand on.
            return pair.WomNameChangeId.HasValue ? Result(TempleRenameState.Updated, "") : Result(TempleRenameState.StatsDiffer,
                $"There are no saved stats for `{previous}`, so the tracker can't tell whether this is the same player.");

        PlayerStatsDto? stats;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            stats = services.GetService<ITempleProbeClient>() is { } probe
                ? await probe.GetPlayerStatsOnceAsync(onTemple, timeout.Token) : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Temple stats unavailable for a rename check ({Reason}).", ex.GetType().Name);
            stats = null;
        }
        if (stats is null) return unavailable;
        return WomNameChanges.CanBeSameAccount(saved, stats, DateTimeOffset.UtcNow)
            ? Result(TempleRenameState.Updated, "")
            : Result(TempleRenameState.StatsDiffer, $"The stats don't fit the same player, so nothing was merged. " +
                $"`{previous}` had total level {saved.TotalLevel}, {saved.Ehp:0} EHP and {saved.Ehb:0} EHB. " +
                $"`{next}` has {stats.TotalLevel}, {stats.Ehp:0} EHP and {stats.Ehb:0} EHB.");
    }

    private static string NameTakenText(TempleNameChangeDetection pair) =>
        $"`{pair.NewUsername}` is still another player in the tracker, who has probably changed name too. " +
        $"Update that player's name on Temple first, and then `{pair.PreviousUsername}`.";

    // One clan player can take the name another one just left. Merging then would
    // delete the player who had it. A row for the new name is only this same player
    // if it appeared once the old name was gone.
    private static async Task<bool> NewNameIsAnotherPlayerAsync(TrackerDbContext db, TempleNameChangeDetection pair, CancellationToken ct)
    {
        var players = await db.Players.AsNoTracking()
            .Where(x => x.Id != pair.PreviousPlayerId && x.Status != PlayerStatus.REMOVED_CONFIRMED)
            .Select(x => new { x.Id, x.Username }).ToListAsync(ct);
        if (players.FirstOrDefault(x => WomNameChanges.SameName(x.Username, pair.NewUsername)) is not { } owner) return false;

        var missingAt = (await WomRenameLookup.LatestAsync(db, pair.PreviousPlayerId, pair.PreviousUsername, ct))?.MissingAt;
        if (missingAt is null) return false;
        var known = missingAt.Value.AddHours(-1);
        return await db.PlayerSnapshots.AsNoTracking().AnyAsync(x => x.PlayerId == owner.Id && x.Timestamp < known, ct);
    }

    // Record a decision for the exact pair that was shown. A confirmation must
    // already have passed the Temple check; the merge follows from the same record.
    private async Task<bool> DecideRenameAsync(TrackerDbContext db, int requiredEventId, string version, string action,
        string handledBy, ulong? userId, ulong? channelId, ulong? messageId, CancellationToken ct)
    {
        var owner = await db.LifecycleEvents.AsNoTracking().Where(x => x.Id == requiredEventId)
            .Select(x => x.PlayerId).SingleOrDefaultAsync(ct);
        await using var tx = await ReviewCases.LockAsync(db, ct, owner);
        var required = await db.LifecycleEvents.SingleOrDefaultAsync(x => x.Id == requiredEventId &&
            x.EventType == TempleNameChangeReviewEventTypes.Required, ct);
        if (required is null) return false;
        await db.Entry(required).ReloadAsync(ct);
        if (required.PlayerId != owner || await ReadPendingTempleRenameAsync(db, required, ct) is not { } pending ||
            pending.Version != version) return false;

        var now = DateTimeOffset.UtcNow;
        var pair = pending.Detection;
        if (action == "confirm")
        {
            await CloseReviewedEventsAsync(db, pending.Previous, ct);
            if (pair.WomOnlyEventId is { } womOnlyId &&
                await db.LifecycleEvents.SingleOrDefaultAsync(x => x.Id == womOnlyId, ct) is { } linkedWom)
                linkedWom.Status = "DONE";

            var metadata = JsonNode.Parse(required.MetadataJson)!.AsObject();
            // Rank only supports a guess. It must not stop a rename WOM recorded.
            if (pair.WomNameChangeId.HasValue) metadata.Remove("Rank");
            metadata.Remove("LastCheck");
            metadata["NewPlayerId"] = pending.CurrentId;
            metadata["ConfirmedPreviousStatus"] = pending.Previous.Player.Status.ToString();
            metadata["ConfirmedAt"] = now;
            metadata["ConfirmedBy"] = handledBy;
            metadata["ConfirmedByDiscordUserId"] = userId;
            metadata["TempleCheckedAt"] = now;
            metadata["Source"] = "discord";
            required.MetadataJson = metadata.ToJsonString();

            // Wise Old Man missed this one. A person confirmed it and Temple agrees.
            if (!pair.WomNameChangeId.HasValue && userId.HasValue &&
                !string.IsNullOrWhiteSpace(configuration["WiseOldMan:VerificationCode"]) &&
                !WomNameChanges.SameName((await WomRenameLookup.LatestAsync(db, owner, pair.PreviousUsername, ct))?.PendingNewUsername, pair.NewUsername))
                db.LifecycleEvents.Add(new LifecycleEvent
                {
                    PlayerId = owner, EventType = WomSubmitEventType, Status = "OPEN", CreatedAt = now,
                    MetadataJson = JsonUtil.Serialize(new { pair.PreviousUsername, pair.NewUsername, RequiredEventId = required.Id, ConfirmedBy = handledBy, Attempts = 0 })
                });
        }
        else
        {
            required.Status = "DONE";
        }

        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = owner,
            EventType = TempleNameChangeReviewEventTypes.ActionApplied,
            MetadataJson = JsonUtil.Serialize(new
            {
                pair.PreviousUsername,
                pair.NewUsername,
                Action = action,
                RequiredEventId = required.Id,
                pair.WomNameChangeId,
                HandledBy = handledBy,
                HandledByDiscordUserId = userId,
                Source = userId.HasValue ? "discord" : "temple-live-check",
                ChannelId = channelId,
                DiscordMessageId = messageId
            }),
            Status = "DONE",
            CreatedAt = now
        });
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return true;
    }

    // Temple can be updated without anyone pressing the button. WOM's record and
    // Temple then agree, and the same check applies.
    private async Task<bool> TryFinishRenameAsync(TrackerDbContext db, IServiceProvider services, PendingTempleRename pending,
        TempleRosterLookupResult temple, CancellationToken ct)
    {
        var pair = pending.Detection;
        if (pair.WomNameChangeId.HasValue && !MetadataStringEquals(pending.Required.MetadataJson, "LastCheck", NameTakenText(pair)) &&
            await NewNameIsAnotherPlayerAsync(db, pair, ct))
        {
            // Say so before anyone follows the steps on the card in the wrong order.
            await SaveRenameCheckAsync(db, pending.Required.Id, NameTakenText(pair), ct);
            return false;
        }
        if (!pair.WomNameChangeId.HasValue || !temple.Succeeded || WomNameChanges.FindName(temple.Usernames, pair.NewUsername) is null ||
            WomNameChanges.FindName(temple.Usernames, pair.PreviousUsername) is not null) return false;
        var key = $"check:{pending.Required.Id}";
        if (_renameNotBefore.TryGetValue(key, out var notBefore) && DateTimeOffset.UtcNow < notBefore) return false;
        _renameNotBefore[key] = DateTimeOffset.UtcNow.AddMinutes(10);

        var check = await CheckTempleRenameAsync(db, services, pair, ct, temple);
        if (check.State != TempleRenameState.Updated)
        {
            if (check.State == TempleRenameState.StatsDiffer) await SaveRenameCheckAsync(db, pending.Required.Id, check.Text, ct);
            return false;
        }
        if (!await DecideRenameAsync(db, pending.Required.Id, pending.Version, "confirm", TrackerName, null, null, null, ct)) return false;
        _renameNotBefore.TryRemove(key, out _);
        await FinishConfirmedRenamesAsync(db, temple, ct);

        var posts = await db.LifecycleEvents.Where(x => x.PlayerId == pending.Required.PlayerId &&
            x.EventType == TempleNameChangeReviewEventTypes.DiscordPosted).ToListAsync(ct);
        foreach (var post in posts.Where(x => MetadataIntEquals(x.MetadataJson, "RequiredEventId", pending.Required.Id)))
            await SuppressTempleNameChangeNoisyCardAsync(db, pending.Required, post, pair.PreviousUsername, pair.NewUsername, ct,
                RenameFinishedText(pair.PreviousUsername, pair.NewUsername), finished: true);
        await db.SaveChangesAsync(ct);
        return true;
    }

    private static string RenameFinishedText(string previous, string next) =>
        $"Done: Temple is updated and {previous} is now {next}.";

    // The rename is proven, so there is nothing left to ask. If the merge cannot be
    // saved, the open review becomes an ordinary merge card.
    private async Task MergeCheckedRenameAsync(int newPlayerId, int previousPlayerId, string handledBy, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<IMergeReviewService>() is not { } merges) return;
        try
        {
            var result = await merges.CompleteVerifiedRenameAsync(newPlayerId, previousPlayerId, handledBy, "temple-live-check", ct);
            if (!result.Success)
                logger.LogWarning("Checked rename into player {PlayerId} was not merged: {Reason} A merge card will follow.", previousPlayerId, result.Message);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Checked rename into player {PlayerId} was not merged. A merge card will follow.", previousPlayerId);
        }
    }

    // ---- The card ----

    private static async Task SaveRenameCheckAsync(TrackerDbContext db, int requiredEventId, string text, CancellationToken ct)
    {
        var owner = await db.LifecycleEvents.AsNoTracking().Where(x => x.Id == requiredEventId).Select(x => x.PlayerId).SingleAsync(ct);
        await using var tx = await ReviewCases.LockAsync(db, ct, owner);
        var required = await db.LifecycleEvents.SingleAsync(x => x.Id == requiredEventId, ct);
        await db.Entry(required).ReloadAsync(ct);
        if (required.Status != "OPEN" || IsTempleNameChangeConfirmed(ReadLifecycleMetadata(required.MetadataJson))) return;
        var metadata = JsonNode.Parse(required.MetadataJson)!.AsObject();
        metadata["LastCheck"] = text;
        required.MetadataJson = metadata.ToJsonString();
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
    }

    private async Task HandleTempleNameChangeButtonAsync(SocketMessageComponent component, string[] parts)
    {
        var action = parts[1];
        if (action is not ("confirm" or "decline") || !int.TryParse(parts[2], out var requiredEventId))
        {
            await RespondToComponentAsync(component, "Unknown action.", ephemeral: true);
            return;
        }

        var ct = CancellationToken.None;
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var required = await db.LifecycleEvents.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == requiredEventId && x.EventType == TempleNameChangeReviewEventTypes.Required);
        if (required is null || required.Status != "OPEN")
        {
            await RespondToComponentAsync(component, required is null
                ? "This rename review no longer exists." : "This rename review was already handled.", ephemeral: true);
            return;
        }
        if (parts.Length != 4 || await ReadPendingTempleRenameAsync(db, required, ct) is not { } pending || pending.Version != parts[3])
        {
            await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
            return;
        }

        var pair = pending.Detection;
        TempleRenameCheck? check = null;
        if (action == "confirm")
        {
            // Never hold a lock while Temple answers. The decision re-reads everything.
            check = await CheckTempleRenameAsync(db, scope.ServiceProvider, pair, ct);
            if (check.State == TempleRenameState.Unavailable)
            {
                await RespondToComponentAsync(component, check.Text, ephemeral: true);
                return;
            }
            if (check.State != TempleRenameState.Updated)
            {
                await SaveRenameCheckAsync(db, requiredEventId, check.Text, ct);
                var response = await RespondToComponentAsync(component, $"<@{component.User.Id}> {check.Text}", ephemeral: false);
                if (response is null) return;
                ScheduleChannelMessageDelete(db, pair.PreviousPlayerId, component.Channel.Id, response.Id,
                    "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED", new { Reason = "rename-check-result" });
                await db.SaveChangesAsync();
                return;
            }
        }

        if (!await DecideRenameAsync(db, requiredEventId, pending.Version, action, component.User.Username, component.User.Id,
                component.Channel.Id, component.Message.Id, ct))
        {
            await RespondToComponentAsync(component, ReviewCases.Stale, ephemeral: true);
            return;
        }

        var handledText = $"Declined by {component.User.Username}. The normal review cards will resume.";
        if (check is not null)
        {
            await FinishConfirmedRenamesAsync(db, check.Roster, ct);
            var finished = await db.LifecycleEvents.AsNoTracking().AnyAsync(x => x.Id == requiredEventId && x.Status == "DONE");
            handledText = (finished ? RenameFinishedText(pair.PreviousUsername, pair.NewUsername)
                : "Temple is updated. The tracker finishes this on its next scan.") + $" Confirmed by {component.User.Username}.";
        }
        await UpdateComponentMessageAsync(component,
            BuildHandledEmbed(component.Message.Embeds.FirstOrDefault(), handledText, action == "confirm" ? "approve" : "dismiss"));

        ScheduleChannelMessageDelete(db, pair.PreviousPlayerId, component.Channel.Id, component.Message.Id,
            "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED",
            new
            {
                Reason = "temple-name-change-action-handled",
                Action = action,
                pair.PreviousUsername,
                pair.NewUsername
            });
        await db.SaveChangesAsync();
    }

    private static Embed BuildTempleNameChangeNeededEmbed(TempleNameChangeDetection pair, WomRenameLookup.State? lookup, string? lastCheck,
        DiscordMemberGuessResult previousDiscordGuess, DiscordMemberGuessResult newDiscordGuess)
    {
        var (previous, next) = (pair.PreviousUsername, pair.NewUsername);
        var known = pair.WomNameChangeId.HasValue;
        var builder = new EmbedBuilder().WithColor(known ? new Color(59, 130, 246) : new Color(234, 179, 8));
        if (known)
        {
            builder.WithTitle("Update Temple: a player changed name").WithDescription(
                $"Wise Old Man confirms that `{previous}` is now `{next}`.\n\n" +
                $"1. Change `{previous}` to `{next}` on Temple.\n" +
                "2. Press **I've updated Temple**.\n\n" +
                "The tracker checks Temple and does the rest.");
        }
        else
        {
            var why = RankRules.IsWomMember(pair.WomRole)
                ? "their Temple stats are close"
                : $"both are {pair.Rank}, and one left Wise Old Man when the other appeared";
            var womSays = lookup is null || lookup.CheckedAt is null ? "Wise Old Man couldn't be asked yet."
                : WomNameChanges.SameName(lookup.PendingNewUsername, next) ? "Wise Old Man has received this rename but hasn't approved it."
                : WomNameChanges.SameName(lookup.RenamedFrom, next) ? $"Wise Old Man's latest record says the opposite: `{next}` became `{previous}`."
                : "Wise Old Man has no record of it.";
            builder.WithTitle("Maybe a rename: check first").WithDescription(
                $"The tracker is guessing that `{previous}` is now `{next}`, because {why}. **{womSays}**\n\n" +
                "This guess can be wrong. If you aren't sure, leave this card alone.\n\n" +
                $"If you know it's the same player, change `{previous}` to `{next}` on Temple, then press **Same player, Temple updated**.");
        }
        if (!string.IsNullOrWhiteSpace(lastCheck)) builder.AddField("Last check", lastCheck);
        AddDiscordGuessField(builder, "Previous name", previousDiscordGuess);
        AddDiscordGuessField(builder, "New name", newDiscordGuess);
        return builder.WithTimestamp(DateTimeOffset.Now).Build();
    }

    private static MessageComponent BuildTempleNameChangeNeededComponents(int requiredEventId, string version, bool known) =>
        new ComponentBuilder()
            .WithButton(known ? "I've updated Temple" : "Same player, Temple updated", $"templename:confirm:{requiredEventId}:{version}",
                known ? ButtonStyle.Success : ButtonStyle.Secondary)
            .WithButton("Not the same player", $"templename:decline:{requiredEventId}:{version}",
                known ? ButtonStyle.Secondary : ButtonStyle.Danger)
            .Build();

    // ---- Telling Wise Old Man ----

    private async Task SubmitConfirmedRenamesAsync(TrackerDbContext db, IServiceProvider services, CancellationToken ct)
    {
        // A copied database can hold submissions that only the real setup may send.
        if (string.IsNullOrWhiteSpace(configuration["WiseOldMan:VerificationCode"])) return;
        var open = await db.LifecycleEvents.Where(x => x.EventType == WomSubmitEventType && x.Status == "OPEN")
            .OrderBy(x => x.Id).ToListAsync(ct);
        if (open.Count == 0 || services.GetService<IWomNameChangeClient>() is not { } wom) return;
        foreach (var row in open)
        {
            var metadata = JsonNode.Parse(row.MetadataJson)!.AsObject();
            var now = DateTimeOffset.UtcNow;
            if (metadata["NextAttemptAt"]?.GetValue<DateTimeOffset>() > now) continue;
            var attempts = metadata["Attempts"]!.GetValue<int>();
            var (final, result, retryAt) = (false, "", (DateTimeOffset?)null);
            try
            {
                var answer = await wom.SubmitNameChangeAsync(metadata["PreviousUsername"]!.GetValue<string>(),
                    metadata["NewUsername"]!.GetValue<string>(), ct);
                (final, result) = (answer.Final, answer.Details);
                metadata["Accepted"] = answer.Accepted;
                attempts++;
            }
            catch (WiseOldManRateLimitException ex)
            {
                (result, retryAt) = (ex.GetType().Name, ex.RetryAfterUtc); // Not sent, so not an attempt.
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
            {
                result = ex.GetType().Name;
                attempts++;
            }
            metadata["Attempts"] = attempts;
            metadata["Result"] = result;
            if (final || attempts > WomSubmitRetryAfter.Length) row.Status = "DONE";
            else metadata["NextAttemptAt"] = retryAt ?? now + WomSubmitRetryAfter[Math.Max(0, attempts - 1)];
            row.MetadataJson = metadata.ToJsonString();
            logger.LogInformation("Name change submission {Id} to Wise Old Man: {Result}", row.Id, result);
            await db.SaveChangesAsync(ct);
        }
    }

    // ---- Cards nobody needs any more ----

    // A rename card can also be closed without a press: WOM's record names someone
    // else, or the case changed. It must not stay behind with working buttons.
    private async Task RemoveClosedRenameCardsAsync(TrackerDbContext db, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var since = now.AddDays(-30);
        var posts = await db.LifecycleEvents.Where(x => x.EventType == TempleNameChangeReviewEventTypes.DiscordPosted &&
            x.CreatedAt >= since).ToListAsync(ct);
        if (posts.Count == 0) return;
        var ids = posts.Select(x => ExtractInt(x.MetadataJson, "RequiredEventId")).Where(x => x.HasValue).Select(x => x!.Value).Distinct().ToArray();
        var closed = await db.LifecycleEvents.AsNoTracking().Where(x => ids.Contains(x.Id) &&
            x.EventType == TempleNameChangeReviewEventTypes.Required && x.Status != "OPEN").ToDictionaryAsync(x => x.Id, ct);
        if (closed.Count == 0) return;

        var handled = await db.LifecycleEvents.AsNoTracking().Where(x => x.CreatedAt >= since &&
            (x.EventType == TempleNameChangeReviewEventTypes.SuppressedCard || x.EventType == TempleNameChangeReviewEventTypes.ActionApplied ||
             x.EventType == "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED")).ToListAsync(ct);
        var scheduled = handled.Where(x => x.EventType == "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED" && !DiscordDeleteScheduleMatcher.IsCancelled(x))
            .Select(x => ExtractUlong(x.MetadataJson, "DiscordMessageId")).ToHashSet();
        foreach (var post in posts)
        {
            if (ExtractInt(post.MetadataJson, "RequiredEventId") is not { } id || !closed.TryGetValue(id, out var required) ||
                ReadTempleDetection(required) is not { } pair || scheduled.Contains(ExtractUlong(post.MetadataJson, "DiscordMessageId")) ||
                handled.Any(x => x.EventType == TempleNameChangeReviewEventTypes.SuppressedCard && MetadataIntEquals(x.MetadataJson, "PostedEventId", post.Id)) ||
                // Whoever pressed the button is still writing the result on it.
                handled.Any(x => x.EventType == TempleNameChangeReviewEventTypes.ActionApplied && x.CreatedAt > now.AddMinutes(-2) &&
                    MetadataIntEquals(x.MetadataJson, "RequiredEventId", id))) continue;
            await SuppressTempleNameChangeNoisyCardAsync(db, required, post, pair.PreviousUsername, pair.NewUsername, ct,
                string.IsNullOrWhiteSpace(PickLifecycleValue(ReadLifecycleMetadata(required.MetadataJson), "LeftAt"))
                    ? "No longer needed: something changed. If there is more to do, a newer card says so."
                    : $"No longer needed: {pair.NewUsername} has left the clan.", finished: true);
            await db.SaveChangesAsync(ct);
        }
    }
}
