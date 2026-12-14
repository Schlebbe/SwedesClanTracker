using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Worker;

public partial class DiscordPromotionBotWorker
{
    private const string RequeueCommand = "requeue-review-card";
    private const string CardChanged = "No matching current card. Check the name and open review, then run /requeue-review-card without replace for a fresh check.";
    private const string RecoveryBusy = "This review is busy. No replacement was requested. Try again after the next scan.";
    private const string NoDestination = "I couldn't verify the configured review channel. Check the guild, channel, and my read, send and embed permissions. No card was replaced.";
    private const string UnknownDelivery = "Couldn't verify the original message. Nothing was queued. Retry /requeue-review-card shortly or use the web review if available.";

    private static SlashCommandBuilder BuildRequeueCommand() => new SlashCommandBuilder()
        .WithName(RequeueCommand)
        .WithDescription("Check and refresh a current review card. Run without replace first.")
        .AddOption("player", ApplicationCommandOptionType.String, "Player username", isRequired: true)
        .AddOption("replace", ApplicationCommandOptionType.String,
            "Replace one inaccessible or moved card using the code from your private check");

    private sealed record RecoveryCard(
        string Kind, string Subject, LifecycleEvent Required, LifecycleEvent Post, string Version,
        ulong OldChannel, ulong OldMessage);

    // Mirror each poster's slot. WOM-only shares a storage anchor across
    // unrelated subjects. Merge history is scoped to one requirement too.
    private static async Task<LifecycleEvent?> LatestReviewPostAsync(TrackerDbContext db, LifecycleEvent required,
        string type, CancellationToken ct)
    {
        // Sync can move a WOM-only requirement between arbitrary player rows.
        // Its globally unique requirement ID, not either anchor, owns the post.
        var query = db.LifecycleEvents.AsNoTracking().Where(x => x.EventType == type &&
                (type == "WOM_ONLY_DISCORD_POSTED" || x.PlayerId == required.PlayerId))
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id);
        if (type is not ("WOM_ONLY_DISCORD_POSTED" or "MERGE_DISCORD_POSTED"))
            return await query.FirstOrDefaultAsync(ct);
        return (await query.ToListAsync(ct))
            .FirstOrDefault(x => MetadataIntEquals(x.MetadataJson, "RequiredEventId", required.Id));
    }

    // Use the decision lock for a real send as well as operator recovery.
    // Recheck the observed slot after waiting on Discord or acquiring a lease:
    // a competing scan can already have registered a newer receipt.
    private static async Task<(bool Current, IDbContextTransaction? Tx)> LockReviewSlotAsync(
        TrackerDbContext db, LifecycleEvent required, string type, LifecycleEvent? observed, CancellationToken ct)
    {
        var (acquired, tx) = await ReviewCases.LockMissingAsync(db, required.PlayerId, ct);
        if (!acquired) return (false, null);
        try
        {
            if (tx is not null)
            {
                var oldId = observed?.Id ?? 0;
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    SELECT "Id" FROM "LifecycleEvents" WHERE "Id" IN ({required.Id}, {oldId})
                    ORDER BY "Id" FOR UPDATE NOWAIT
                    """, ct);
            }
            var latest = await LatestReviewPostAsync(db, required, type, ct);
            var active = latest?.Id == observed?.Id && latest?.MetadataJson == observed?.MetadataJson &&
                await db.LifecycleEvents.AsNoTracking().AnyAsync(x => x.Id == required.Id && x.Status == "OPEN" &&
                    x.PlayerId == required.PlayerId && x.EventType == required.EventType && x.MetadataJson == required.MetadataJson, ct);
            return (active, tx);
        }
        catch (Exception ex)
        {
            if (tx is not null) await tx.DisposeAsync();
            if (ex is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.LockNotAvailable })
                return (false, null);
            throw;
        }
    }

    private static bool SameWomOnlyCard(LifecycleEvent required, LifecycleEvent post) =>
        ExtractString(required.MetadataJson, "Username") is { Length: > 0 } expected &&
        ExtractString(post.MetadataJson, "Username") is { Length: > 0 } posted &&
        SameRankUsername(expected, posted);

    private static bool IsPendingActivation(LifecycleEvent? post) =>
        post is not null && MetadataStringEquals(post.MetadataJson, "ActivationPending", "true");

    private static Task<(bool Current, IDbContextTransaction? Tx)> LockActivationAsync(
        TrackerDbContext db, LifecycleEvent required, LifecycleEvent post, CancellationToken ct) =>
        IsPendingActivation(post) ? LockReviewSlotAsync(db, required, post.EventType, post, ct)
            : Task.FromResult<(bool, IDbContextTransaction?)>((true, null));

    // The placeholder can survive a restart and a channel change. Re-read the
    // slot and current case *after* Discord lookup, before publishing controls.
    private async Task<bool> CanActivateAsync(TrackerDbContext db, LifecycleEvent required, LifecycleEvent post,
        IUserMessage message, string subject, CancellationToken ct, ReviewCase? review = null, string? rank = null)
    {
        if (!IsPendingActivation(post)) return true;
        if (!IsRecoveryChannel(message.Channel, _options.ChannelId) ||
            !MetadataUlongEquals(post.MetadataJson, "GuildId", _options.GuildId) ||
            !MetadataUlongEquals(post.MetadataJson, "ChannelId", _options.ChannelId) ||
            !IsOwnCard(message, ExtractUlong(post.MetadataJson, "DiscordMessageId") ?? 0, _options.ChannelId,
                ExtractUlong(post.MetadataJson, "BotId") ?? 0)) return false;
        if (review is not null && !await review.IsCurrentAsync(db, ct)) return false;
        if (rank is not null && !await db.Players.AsNoTracking().AnyAsync(x =>
                x.Id == required.PlayerId && x.CurrentRank == rank, ct)) return false;
        return (await ReadRecoveryCardsAsync(db, subject, ct)).Any(x => x.Post.Id == post.Id &&
            x.Post.MetadataJson == post.MetadataJson && x.Required.Id == required.Id &&
            x.Required.MetadataJson == required.MetadataJson);
    }

    private async Task<List<RecoveryCard>> ReadRecoveryCardsAsync(TrackerDbContext db, string name, CancellationToken ct)
    {
        var cards = new List<RecoveryCard>();
        var cases = await ReviewCases.ReadAsync(db, ct);
        if (cases.IsAmbiguous(name)) return cards;
        var identity = cases.Find(name);
        var review = identity is null ? null : cases.Get(identity.Id);
        var open = await db.LifecycleEvents.AsNoTracking().Where(x => x.Status == "OPEN" &&
            (x.EventType == "WOM_ONLY_ACTION_REQUIRED" || x.EventType == "WOM_ONLY_IGNORED" ||
             x.EventType == "WOM_RANK_MISMATCH_REQUIRED" || x.EventType == "WOM_RANK_MISMATCH_IGNORED" ||
             x.EventType == "TEMPLE_MISSING_ACTION_REQUIRED" || x.EventType == "WOM_MISSING_ACTION_REQUIRED" ||
             x.EventType == "MERGE_ACTION_REQUIRED")).ToListAsync(ct);

        async Task IncludeAsync(string kind, string type, LifecycleEvent required, string subject, object version)
        {
            var post = await LatestReviewPostAsync(db, required, type, ct);
            if (post is null || WasRequeued(post) || post.Status != "DONE" ||
                ExtractInt(post.MetadataJson, "RequiredEventId") is not int previousId || previousId <= 0 ||
                ExtractUlong(post.MetadataJson, "ChannelId") is not ulong channel || channel == 0 ||
                ExtractUlong(post.MetadataJson, "DiscordMessageId") is not ulong message || message == 0) return;
            var metadata = ReadLifecycleMetadata(post.MetadataJson);
            var rendered = PickLifecycleValue(metadata, "Player", "Username", "NewPlayer");
            if ((metadata.ContainsKey("GuildId") && !MetadataUlongEquals(post.MetadataJson, "GuildId", _options.GuildId)) ||
                (rendered is not null && !SameRankUsername(subject, rendered)) ||
                (type == "WOM_ONLY_DISCORD_POSTED" && !SameWomOnlyCard(required, post))) return;

            // Missing/rank posters share a slot across successive episodes.
            // Permit an older blocking receipt only for a proven closed
            // predecessor of this same subject, owner and requirement family.
            LifecycleEvent? previous = null;
            if (previousId != required.Id)
            {
                if (type is not ("TEMPLE_MISSING_DISCORD_POSTED" or "WOM_MISSING_DISCORD_POSTED" or "WOM_RANK_MISMATCH_DISCORD_POSTED") ||
                    // A live edit can reuse an even older receipt row. Both IDs
                    // must predate the new case, not necessarily each other.
                    rendered is null || previousId >= required.Id || post.Id >= required.Id ||
                    open.Count(x => x.EventType == required.EventType && x.PlayerId == required.PlayerId) != 1) return;
                previous = await db.LifecycleEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == previousId &&
                    x.PlayerId == required.PlayerId && x.EventType == required.EventType && x.Status == "DONE", ct);
                if (previous is null) return;
                foreach (var episode in new[] { previous, required })
                    if (PickLifecycleValue(ReadLifecycleMetadata(episode.MetadataJson), "Username", "Player") is { } expected &&
                        !SameRankUsername(subject, expected)) return;
            }
            var code = ReviewCases.Fingerprint(new
            {
                _options.GuildId, _options.ChannelId, subject, version,
                Required = new { required.PlayerId, required.Id, required.EventType, required.MetadataJson },
                Previous = previous is null ? null : new { previous.Id, previous.MetadataJson },
                Posted = new { post.Id, post.PlayerId, post.EventType, post.MetadataJson }
            });
            cards.Add(new(kind, subject, required, post, code, channel, message));
        }

        if (review is not null && !cases.IsControlled(review.Player))
        {
            var owned = open.Where(x => x.PlayerId == review.Player.Id).ToArray();
            foreach (var ev in owned)
            {
                if (review.IsMissing && ev.Id == review.TempleRequiredId && ev.EventType == "TEMPLE_MISSING_ACTION_REQUIRED")
                    await IncludeAsync("Temple missing", "TEMPLE_MISSING_DISCORD_POSTED", ev, review.Player.Username, review.Version);
                if (review.IsMissing && ev.Id == review.WomRequiredId && ev.EventType == "WOM_MISSING_ACTION_REQUIRED")
                    await IncludeAsync("WOM missing", "WOM_MISSING_DISCORD_POSTED", ev, review.Player.Username, review.Version);
                if (ev.Id == review.MergeRequiredId && ev.EventType == "MERGE_ACTION_REQUIRED")
                    await IncludeAsync("Rename", "MERGE_DISCORD_POSTED", ev, review.Player.Username, review.Version);
                if (ev.EventType == "WOM_RANK_MISMATCH_REQUIRED" &&
                    owned.Count(x => x.EventType is "WOM_RANK_MISMATCH_REQUIRED" or "WOM_RANK_MISMATCH_IGNORED") == 1 &&
                    (PickLifecycleValue(ReadLifecycleMetadata(ev.MetadataJson), "Username", "Player") is not { } expected ||
                     SameRankUsername(name, expected)))
                {
                    var rank = await db.Players.AsNoTracking().Where(x => x.Id == ev.PlayerId)
                        .Select(x => x.CurrentRank).SingleOrDefaultAsync(ct);
                    if (rank is not null)
                        await IncludeAsync("WOM rank", "WOM_RANK_MISMATCH_DISCORD_POSTED", ev, review.Player.Username, new { review.Version, rank });
                }
            }
        }

        var womOnly = open.Where(x => ReviewCases.ReferencesWomOnlySubject(x, name)).ToArray();
        var subject = cases.WomRoleSubject(name);
        if (womOnly is [{ EventType: "WOM_ONLY_ACTION_REQUIRED" } required] && !subject.Ambiguous && !subject.Reserved &&
            subject.Owner is null or { Status: PlayerStatus.REMOVED_CONFIRMED } &&
            ExtractString(required.MetadataJson, "Username") is { } username && SameRankUsername(name, username))
            await IncludeAsync("WOM only", "WOM_ONLY_DISCORD_POSTED", required, username, new { subject.Owner });
        return cards;
    }

    private static RequestOptions RecoveryRequest(CancellationToken ct) =>
        new() { Timeout = 8000, CancelToken = ct, RetryMode = RetryMode.AlwaysFail };

    private async Task<IMessageChannel?> ReadRecoveryChannelAsync(ulong id, CancellationToken ct)
    {
        // Do not collapse HTTP errors to null, or trust a stale gateway channel.
        if (testHooks?.ResolveMessageChannelAsync is { } resolve)
            return await resolve(id) as IMessageChannel;
        var channel = await _client!.Rest.GetChannelAsync(id, RecoveryRequest(ct));
        if (channel is null) return null; // Discord.Net maps a channel 404 to null.
        return channel as IMessageChannel ?? throw new InvalidOperationException("Not a message channel.");
    }

    private bool IsRecoveryChannel(IMessageChannel? channel, ulong id) =>
        id > 0 && _options.GuildId > 0 && channel is IGuildChannel guild &&
        guild.GuildId == _options.GuildId && channel.Id == id;

    private static bool IsOwnCard(IMessage? message, ulong id, ulong channel, ulong author) =>
        message is IUserMessage && id > 0 && message.Id == id && message.Channel.Id == channel &&
        author > 0 && message.Author.Id == author;

    private enum OriginalCard { Unknown, Live, Missing, Unverified, Inaccessible, Invalid }

    private async Task<OriginalCard> CheckOriginalAsync(RecoveryCard card, ulong author, CancellationToken ct)
    {
        try
        {
            var channel = await ReadRecoveryChannelAsync(card.OldChannel, ct);
            if (channel is null)
                return testHooks?.ResolveMessageChannelAsync is null ? OriginalCard.Inaccessible : OriginalCard.Unknown;
            if (!IsRecoveryChannel(channel, card.OldChannel)) return OriginalCard.Invalid;
            var message = await channel.GetMessageAsync(card.OldMessage, options: RecoveryRequest(ct));
            // Discord.Net maps different 404s to null. A reachable channel
            // alone cannot turn that into proof of message deletion.
            if (message is null) return OriginalCard.Unverified;
            return IsOwnCard(message, card.OldMessage, channel.Id, author) ? OriginalCard.Live : OriginalCard.Invalid;
        }
        catch (Discord.Net.HttpException ex) when (ex.DiscordCode == DiscordErrorCode.UnknownMessage)
        {
            return OriginalCard.Missing;
        }
        catch (Discord.Net.HttpException ex) when (ex.HttpCode == System.Net.HttpStatusCode.Forbidden ||
            ex.DiscordCode == DiscordErrorCode.UnknownChannel)
        {
            return OriginalCard.Inaccessible;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unconfirmed Discord card lookup for receipt {Id}.", card.Post.Id);
            return OriginalCard.Unknown;
        }
    }

    private async Task HandleRequeueReviewCardSlashCommandAsync(SocketSlashCommand command)
    {
        var name = command.Data.Options.FirstOrDefault(x => x.Name == "player")?.Value?.ToString()?.Trim();
        var code = command.Data.Options.FirstOrDefault(x => x.Name == "replace")?.Value?.ToString()?.Trim();
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(name) || _options.GuildId == 0 || _options.ChannelId == 0 ||
            command.GuildId != _options.GuildId || command.User is not SocketGuildUser user || user.Guild.Id != _options.GuildId)
        {
            await RespondAndAutoDeleteAsync(command, "Use a player name in the configured Discord guild and verify the review channel.");
            return;
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
            var cards = await ReadRecoveryCardsAsync(db, name, limit.Token);
            foreach (var card in cards.Where(x => code is null || x.Version == code))
            {
                var result = await RecoverCardAsync(card, command.ApplicationId, user.Id, code is not null, limit.Token);
                results.Add($"{card.Kind}: {result}");
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to finish Discord review card recovery.");
            results.Add("Recovery couldn't be confirmed. Check the channel and run /requeue-review-card without replace before retrying.");
        }
        await RespondAndAutoDeleteAsync(command, results.Count == 0 ? CardChanged : string.Join("\n", results));
    }

    private async Task<string> RecoverCardAsync(RecoveryCard card, ulong botId, ulong adminId, bool replace, CancellationToken ct)
    {
        var state = await CheckOriginalAsync(card, botId, ct);
        if (state == OriginalCard.Invalid) return CardChanged;
        if (state == OriginalCard.Unknown) return UnknownDelivery;
        var moved = card.OldChannel != _options.ChannelId;
        if (state == OriginalCard.Inaccessible && !moved)
            return "The current review channel is inaccessible. Restore read and message history access first. Nothing was queued.";

        IMessageChannel? destination;
        try
        {
            destination = await ReadRecoveryChannelAsync(_options.ChannelId, ct);
            if (destination is null || !IsRecoveryChannel(destination, _options.ChannelId)) return NoDestination;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not verify the configured Discord review destination.");
            return NoDestination;
        }

        if (state != OriginalCard.Missing && (moved || state == OriginalCard.Unverified) && !replace)
        {
            var reason = state switch
            {
                OriginalCard.Inaccessible => "I can't access the old card",
                OriginalCard.Unverified => "Discord didn't return the card, but deletion isn't confirmed",
                _ => "The original is live in another channel"
            };
            return $"{reason}. To retire its controls and replace it in <#{destination.Id}>, rerun /requeue-review-card for the same player with `replace:{card.Version}`. The old message may stay visible.";
        }
        if (replace && !moved && state == OriginalCard.Live) return CardChanged;

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var (current, transaction) = await LockReviewSlotAsync(db, card.Required, card.Post.EventType, card.Post, ct);
        await using var tx = transaction;
        if (!current) return RecoveryBusy;
        async Task<bool> IsCurrentAsync() =>
            (await ReadRecoveryCardsAsync(db, card.Subject, ct)).Any(x => x.Version == card.Version);
        if (!await IsCurrentAsync()) return CardChanged;

        var old = await db.LifecycleEvents.SingleAsync(x => x.Id == card.Post.Id, ct);
        var data = ParseLifecycleMetadataObject(card.Post.MetadataJson);
        if (state == OriginalCard.Live && !moved)
        {
            // Refresh a reachable current card in place, never delete it first.
            data["RefreshRequested"] = true;
            old.MetadataJson = data.ToJsonString();
            InvalidateMessagePatchFingerprint(card.OldMessage);
            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
            return $"[Card is live](https://discord.com/channels/{_options.GuildId}/{destination.Id}/{card.OldMessage}). Requested an in-place refresh on the next eligible scan.";
        }

        // The send and the DB commit cannot be atomic. Never send controls
        // until registration is durable. An orphaned placeholder is inert.
        IUserMessage sent;
        try
        {
            sent = await destination.SendMessageAsync(
                embed: new EmbedBuilder().WithTitle("Checking review")
                    .WithDescription("No action yet. Controls appear here after the next successful review check.").Build(),
                options: RecoveryRequest(ct), allowedMentions: AllowedMentions.None);
            if (sent is null || sent.Id == card.OldMessage || !IsOwnCard(sent, sent.Id, destination.Id, botId) ||
                !IsOwnCard(await destination.GetMessageAsync(sent.Id, options: RecoveryRequest(ct)), sent.Id, destination.Id, botId))
                return NoDestination;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed sending or reading a Discord review placeholder for receipt {Id}.", old.Id);
            return NoDestination;
        }

        if (!await IsCurrentAsync() || old.MetadataJson != card.Post.MetadataJson) return CardChanged;
        var now = DateTimeOffset.UtcNow;
        data["RequeuedAt"] = now;
        data["ReplacedByDiscordMessageId"] = sent.Id;
        old.MetadataJson = data.ToJsonString();
        // Never carry earlier decision evidence into the successor's receipt.
        if (!MetadataIntEquals(old.MetadataJson, "RequiredEventId", card.Required.Id))
        {
            data.Clear();
            data["Player"] = card.Subject;
            data["RequiredEventId"] = card.Required.Id;
        }
        data.Remove("RequeuedAt");
        data.Remove("ReplacedByDiscordMessageId");
        data.Remove("ReviewVersion");
        data.Remove("RenderFingerprint");
        data.Remove("InlinePromotionCard");
        data["ChannelId"] = destination.Id;
        data["DiscordMessageId"] = sent.Id;
        data["GuildId"] = _options.GuildId;
        data["BotId"] = botId;
        data["ActivationPending"] = true;
        data["RefreshRequested"] = true;
        db.Add(new LifecycleEvent
        {
            PlayerId = card.Required.PlayerId, EventType = old.EventType, Status = "DONE", MetadataJson = data.ToJsonString(),
            CreatedAt = now < old.CreatedAt ? old.CreatedAt : now
        });
        db.Add(new LifecycleEvent
        {
            PlayerId = card.Required.PlayerId, EventType = ReviewCases.ReplacedCard, Status = "DONE", CreatedAt = now,
            MetadataJson = JsonUtil.Serialize(new
            {
                RequiredEventId = card.Required.Id, PreviousPostId = old.Id, card.OldChannel, card.OldMessage,
                card.Kind, Player = card.Subject, HandledByDiscordUserId = adminId, ChannelId = destination.Id,
                DiscordMessageId = sent.Id, Reason = state.ToString()
            })
        });
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return $"[Replacement posted](https://discord.com/channels/{_options.GuildId}/{destination.Id}/{sent.Id}). Old controls retired. The next eligible scan adds current controls. Refresh any open web review.";
    }
}
