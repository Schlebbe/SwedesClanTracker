using System.Text.Json;
using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Worker;

// Clan players outside the in-game clan stay on Wise Old Man only because the
// people who sync list them by name in the plugin. After a rename, one sync with
// an old list swaps the real player for an empty profile under the old name. So
// the card stays until every one of those people has the new list.
public partial class DiscordPromotionBotWorker
{
    private const string WomListPostedEventType = "WOM_LIST_UPDATE_DISCORD_POSTED";
    // One row with the names that belong on the list. Once a name is gone from WOM,
    // nothing there says that it was ever kept by the list.
    private const string WomListNamesEventType = "WOM_LIST_NAMES";
    private const string ListChanged = "changed";
    private const string ListStale = "stale";
    private static readonly TimeSpan WomListNoticeWindow = TimeSpan.FromDays(30);
    private static readonly TimeSpan WomListMemberWait = TimeSpan.FromMinutes(10);
    // Presses and scans write the same row and edit the same message.
    private readonly SemaphoreSlim _womListGate = new(1, 1);

    private sealed record WomListPair(int RequiredEventId, int PlayerId, string Previous, string New, DateTimeOffset At);
    private sealed record WomListChange(string Previous, string New);
    private sealed record WomListNames(string[] Names);

    private sealed record WomListCard(string Kind, WomListChange[] Changes, string[] Names)
    {
        // Players who left while the list was being taken. They are not in Names.
        public WomListChange[] Left { get; init; } = [];
        // Outside players who are new on the list.
        public string[] Joined { get; init; } = [];
        public Dictionary<ulong, string> People { get; init; } = [];
        public Dictionary<ulong, DateTimeOffset> Updated { get; init; } = [];
        // Set when nobody has to act on this card any more.
        public string? ClosedText { get; init; }
        public ulong ChannelId { get; init; }
        public ulong? DiscordMessageId { get; init; }

        public bool Has(string previous, string next) => Changes.Any(x =>
            WomNameChanges.SameName(x.Previous, previous) && WomNameChanges.SameName(x.New, next));
        // Without a readable role there is no list of people, so one admin settles it.
        public bool Finished => Kind == ListChanged && (People.Count > 0 ? People.Keys.All(Updated.ContainsKey) : Updated.Count > 0);
    }

    private static WomListCard? ReadWomListCard(LifecycleEvent row)
    {
        try { return JsonSerializer.Deserialize<WomListCard>(row.MetadataJson); }
        catch (JsonException) { return null; }
    }

    private static async Task<IReadOnlyList<(string Previous, string New)>> ReadStaleWomListNamesAsync(TrackerDbContext db, CancellationToken ct)
    {
        var rows = await db.LifecycleEvents.AsNoTracking()
            .Where(x => x.EventType == WomListPostedEventType && x.Status == "OPEN").ToListAsync(ct);
        return rows.Select(ReadWomListCard).Where(x => x is { Kind: ListStale, ClosedText: null })
            .SelectMany(x => x!.Changes).Select(x => (x.Previous, x.New)).ToList();
    }

    private async Task UpdateWomListCardsAsync(TrackerDbContext db, IServiceProvider services, IMessageChannel channel,
        IReadOnlyDictionary<string, string>? womRoles, CancellationToken ct)
    {
        await _womListGate.WaitAsync(ct);
        try
        {
            if (womRoles is not null) await QueueWomListCardsAsync(db, services, womRoles, ct);
            var open = await db.LifecycleEvents.Where(x => x.EventType == WomListPostedEventType && x.Status == "OPEN")
                .OrderBy(x => x.Id).ToListAsync(ct);
            foreach (var row in open) await RenderWomListCardAsync(db, channel, row, pressed: false, ct);
        }
        finally { _womListGate.Release(); }
    }

    private async Task QueueWomListCardsAsync(TrackerDbContext db, IServiceProvider services,
        IReadOnlyDictionary<string, string> womRoles, CancellationToken ct)
    {
        var since = DateTimeOffset.UtcNow - WomListNoticeWindow;
        var rows = await db.LifecycleEvents.AsNoTracking().Where(x => x.CreatedAt >= since &&
                (x.EventType == TempleNameChangeReviewEventTypes.Required || x.EventType == TempleNameChangeReviewEventTypes.ActionApplied))
            .OrderByDescending(x => x.Id).ToListAsync(ct);
        var pairs = rows.Where(x => x.EventType == TempleNameChangeReviewEventTypes.Required)
            .Select(x => (Row: x, Pair: ReadTempleDetection(x), Confirmed: IsTempleNameChangeConfirmed(ReadLifecycleMetadata(x.MetadataJson))))
            .Where(x => x.Pair is not null && RankRules.IsWomMember(x.Pair.WomRole) && (x.Confirmed || x.Pair.WomNameChangeId.HasValue))
            .Where(x => !rows.Any(e => e.EventType == TempleNameChangeReviewEventTypes.ActionApplied &&
                MetadataStringEquals(e.MetadataJson, "Action", "decline") && MetadataIntEquals(e.MetadataJson, "RequiredEventId", x.Row.Id)))
            .Select(x => new WomListPair(x.Row.Id, x.Row.PlayerId, x.Pair!.PreviousUsername, x.Pair.NewUsername, x.Row.CreatedAt))
            .DistinctBy(x => (x.Previous.ToLowerInvariant(), x.New.ToLowerInvariant())).OrderBy(x => x.RequiredEventId).ToList();

        var cards = (await db.LifecycleEvents.Where(x => x.EventType == WomListPostedEventType &&
                (x.CreatedAt >= since || x.Status == "OPEN")).OrderBy(x => x.Id).ToListAsync(ct))
            .Select(x => (Row: x, Card: ReadWomListCard(x)!)).Where(x => x.Card is not null).ToList();

        // Follow later renames, so that nobody is told to use a name that is gone too.
        string Current(WomListPair pair)
        {
            var name = pair.New;
            foreach (var later in pairs.Where(x => x.RequiredEventId > pair.RequiredEventId))
                if (WomNameChanges.SameName(later.Previous, name)) name = later.New;
            return name;
        }
        bool OnWom(string name) => WomNameChanges.FindName(womRoles.Keys, name) is not null;
        bool Warned(WomListPair pair) => cards.Any(x => x.Row.Status == "OPEN" && x.Card is { Kind: ListStale, ClosedText: null } &&
            x.Card.Changes.Any(change => WomNameChanges.SameName(change.Previous, pair.Previous)));

        var stale = new List<WomListPair>();
        var changed = pairs.Where(x => WomNameChanges.SameName(Current(x), x.New)).ToList();
        foreach (var pair in pairs.Where(x => !WomNameChanges.SameName(x.Previous, Current(x)) && OnWom(x.Previous) && !OnWom(Current(x))))
        {
            // Not an old list if the player really took the old name back. One lookup settles it.
            var back = pair with { Previous = Current(pair), New = pair.Previous };
            var changedBack = cards.Any(x => x.Row.CreatedAt >= pair.At && x.Card.Kind == ListChanged && x.Card.Has(back.Previous, back.New)) ? true
                : Warned(pair) ? false : await ChangedBackAsync(services, pair, back.Previous, ct);
            if (changedBack is null) return;
            if (changedBack.Value) changed.Add(back);
            else stale.Add(pair);
        }

        // Member alone does not mean that the list keeps someone: /add starts everybody as
        // Member until a promotion or an in-game sync gives them a rank. An outside player is
        // one marked with /outside, or whose Member role an admin chose to ignore. Not the latter
        // while a promotion waits, because approving it is what gives a new clan member their rank.
        var tracked = await db.Players.AsNoTracking().Where(x => x.Status != PlayerStatus.REMOVED_CONFIRMED)
            .Select(x => new { x.Id, x.Username }).ToListAsync(ct);
        await MarkRequestedOutsidePlayersAsync(db, womRoles, ct);
        var ignores = (await db.LifecycleEvents.Where(x => x.EventType == OutsidePlayers.IgnoredEventType && x.Status == "OPEN").ToListAsync(ct))
            .Where(x => OutsidePlayers.IsMarked(x) || OutsidePlayers.IgnoresMember(x)).ToList();
        var ignored = ignores.Select(x => x.PlayerId).ToHashSet();
        var marked = ignores.Where(OutsidePlayers.IsMarked).Select(x => x.PlayerId).ToHashSet();
        var promoting = (await db.PromotionCandidates.AsNoTracking().Where(x => x.Status == PromotionStatus.PENDING)
            .Select(x => x.PlayerId).ToListAsync(ct)).ToHashSet();
        var outside = tracked.Where(x => marked.Contains(x.Id) || ignored.Contains(x.Id) && !promoting.Contains(x.Id)).Select(x => x.Username).ToList();

        // The first time, everybody on the list is already known to the people who sync.
        var remembered = await db.LifecycleEvents.FirstOrDefaultAsync(x => x.EventType == WomListNamesEventType, ct);
        var before = remembered is not null ? JsonSerializer.Deserialize<WomListNames>(remembered.MetadataJson)?.Names ?? []
            : [.. womRoles.Where(x => RankRules.IsWomMember(x.Value)).Select(x => x.Key)
                .Union(tracked.Where(x => ignored.Contains(x.Id)).Select(x => x.Username), StringComparer.OrdinalIgnoreCase)];
        // Gone from WOM without a decision. The player may be there under a name nobody knows yet.
        var gone = before.Where(name => !OnWom(name) && !stale.Any(x => WomNameChanges.SameName(Current(x), name)) &&
            !pairs.Any(x => WomNameChanges.SameName(x.Previous, name))).ToList();
        var renamedUnseen = gone.Any(name => tracked.Any(x => WomNameChanges.SameName(x.Username, name)));

        bool Listed(string name) => WomNameChanges.FindName(before, name) is not null || WomNameChanges.FindName(outside, name) is not null ||
            changed.Any(x => WomNameChanges.SameName(x.New, name));
        // Marked after a promotion was approved: WOM shows the rank until the next sync.
        var ranked = tracked.Where(x => marked.Contains(x.Id)).Select(x => WomNameChanges.FindName(womRoles.Keys, x.Username));
        var members = womRoles.Where(x => RankRules.IsWomMember(x.Value)).Select(x => x.Key)
            .Union(ranked.OfType<string>(), StringComparer.OrdinalIgnoreCase).ToList();
        var names = members.Where(name => Listed(name) || renamedUnseen)
            .Where(name => !stale.Any(x => WomNameChanges.SameName(x.Previous, name)))
            .Concat(stale.Select(Current)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();

        foreach (var (row, card) in cards.Where(x => x.Row.Status == "OPEN" && x.Card is { Kind: ListStale, ClosedText: null }))
            if (card.Changes.All(change => !OnWom(change.Previous) || OnWom(change.New)))
                Save(row, card with { ClosedText = "Fixed: Wise Old Man has the right name again." });
            // People copy the list from this card too, so it must not undo a newer change.
            else if (!card.Names.SequenceEqual(names)) Save(row, card with { Names = names });

        // The list that people are taking right now must not bring back someone who left.
        var waiting = cards.Where(x => x.Row.Status == "OPEN" && x.Card is { Kind: ListChanged, ClosedText: null }).ToList();
        var left = new List<WomListChange>();
        foreach (var name in waiting.SelectMany(x => x.Card.Names).Distinct(StringComparer.OrdinalIgnoreCase))
            if (!OnWom(name) && !stale.Any(x => WomNameChanges.SameName(Current(x), name)) && await HasLeftAsync(name))
                left.Add(LeftAs(name));

        // Nobody is taking a list right now. A name can also be gone because somebody
        // synced a list that never had it, so wait until an admin has removed the player.
        foreach (var name in gone)
            if (!left.Any(x => WomNameChanges.SameName(x.New, name)) && await HasLeftAsync(name, confirmed: true)) left.Add(LeftAs(name));
        // From here on their promotions leave WOM alone.
        foreach (var row in ignores.Where(x => !OutsidePlayers.IsMarked(x)))
            if (tracked.FirstOrDefault(x => x.Id == row.PlayerId)?.Username is { } name && Listed(name)) OutsidePlayers.Mark(row, null);

        // A renamed player is announced by the rename, not as somebody new.
        var joined = members.Where(name => WomNameChanges.FindName(outside, name) is not null && WomNameChanges.FindName(before, name) is null &&
            !pairs.Any(x => WomNameChanges.SameName(x.New, name) || WomNameChanges.SameName(x.Previous, name))).ToList();
        string[] now = [.. names.Where(name => Listed(name) || stale.Any(x => WomNameChanges.SameName(Current(x), name))), .. gone.Where(name => !left.Any(x => WomNameChanges.SameName(x.New, name)))];
        if (remembered is null)
            db.LifecycleEvents.Add(new LifecycleEvent
            {
                EventType = WomListNamesEventType, Status = "DONE", CreatedAt = DateTimeOffset.UtcNow, MetadataJson = JsonUtil.Serialize(new WomListNames(now))
            });
        else if (!now.SequenceEqual(before)) remembered.MetadataJson = JsonUtil.Serialize(new WomListNames(now));

        WomListChange LeftAs(string name) => new(pairs.LastOrDefault(x => WomNameChanges.SameName(x.New, name))?.Previous ?? name, name);
        async Task<bool> HasLeftAsync(string name, bool confirmed = false)
        {
            var required = rows.FirstOrDefault(x => x.EventType == TempleNameChangeReviewEventTypes.Required &&
                MetadataStringEquals(x.MetadataJson, "NewUsername", name));
            if (required is not null && !string.IsNullOrWhiteSpace(PickLifecycleValue(ReadLifecycleMetadata(required.MetadataJson), "LeftAt"))) return true;
            var players = await db.Players.AsNoTracking().Where(x => x.Status == PlayerStatus.REMOVED_CONFIRMED ||
                x.Status == PlayerStatus.MISSING_PENDING_REVIEW).Select(x => new { x.Id, x.Username, x.Status }).ToListAsync(ct);
            // Without a rename on record, a name that is gone from WOM has left.
            return players.FirstOrDefault(x => WomNameChanges.SameName(x.Username, name)) is { } player &&
                (player.Status == PlayerStatus.REMOVED_CONFIRMED || !confirmed &&
                 await WomRenameLookup.LatestAsync(db, player.Id, player.Username, ct) is { CheckedAt: not null, RecordId: null });
        }

        // Someone who left and came back is missing from the list that people have now.
        bool Told(WomListPair pair)
        {
            bool Gone(WomListCard card) => card.Left.Any(x => WomNameChanges.SameName(x.New, pair.New));
            var latest = cards.Select(x => x.Card).LastOrDefault(x => x.Kind == ListChanged && (x.Has(pair.Previous, pair.New) || Gone(x)));
            return latest is not null && !Gone(latest);
        }
        var unposted = changed.Where(x => OnWom(x.New) && !Told(x)).ToList();
        var added = unposted.Select(x => new WomListChange(x.Previous, x.New));
        // WOM's roster can show a new name before the rename itself is known. Whoever
        // took that list has this name too, so nobody has to do it again.
        var newest = cards.LastOrDefault(x => x.Card.Kind == ListChanged);
        if (unposted.Count + joined.Count > 0 && newest.Card is not null &&
            newest.Card.Names.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(names))
        {
            Save(newest.Row, newest.Card with { Changes = [.. newest.Card.Changes, .. added], Joined = [.. newest.Card.Joined.Union(joined, StringComparer.OrdinalIgnoreCase)] });
        }
        else if (unposted.Count > 0 || left.Count > 0 || joined.Count > 0)
        {
            // One card to act on at a time. A newer list replaces the one still waiting,
            // and everybody has to take it, also those who had updated to the old one.
            var changes = waiting.SelectMany(x => x.Card.Changes).Where(x => !left.Any(leaver => WomNameChanges.SameName(leaver.New, x.New)))
                .Concat(added).ToArray();
            var leavers = waiting.SelectMany(x => x.Card.Left).Where(x => !OnWom(x.New)).Concat(left).ToArray();
            var arrivals = waiting.SelectMany(x => x.Card.Joined).Union(joined, StringComparer.OrdinalIgnoreCase)
                .Where(name => WomNameChanges.FindName(names, name) is not null).ToArray();
            foreach (var (row, card) in waiting) Save(row, card with { ClosedText = "Replaced by a newer list." });
            var subject = left.FirstOrDefault()?.New ?? joined.FirstOrDefault() ?? "";
            var about = unposted.LastOrDefault()?.PlayerId ?? waiting.LastOrDefault().Row?.PlayerId ??
                pairs.LastOrDefault(x => WomNameChanges.SameName(x.New, subject))?.PlayerId ??
                (await db.Players.AsNoTracking().Select(x => new { x.Id, x.Username }).ToListAsync(ct))
                    .FirstOrDefault(x => WomNameChanges.SameName(x.Username, subject))?.Id ?? 0;
            Add(about, new WomListCard(ListChanged, changes, names) { Left = leavers, Joined = arrivals });
        }
        // One sync can bring back several old names. That is still one thing to fix.
        var unwarned = stale.Where(x => !Warned(x)).ToList();
        if (unwarned.Count > 0)
            Add(unwarned[0].PlayerId, new WomListCard(ListStale, [.. unwarned.Select(x => new WomListChange(x.Previous, Current(x)))], names));
        await db.SaveChangesAsync(ct);

        void Add(int playerId, WomListCard card) => db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = playerId, EventType = WomListPostedEventType, Status = "OPEN", CreatedAt = DateTimeOffset.UtcNow,
            MetadataJson = JsonUtil.Serialize(card with { ChannelId = _options.ChannelId })
        });
    }

    private static void Save(LifecycleEvent row, WomListCard card) => row.MetadataJson = JsonUtil.Serialize(card);

    // Null means that WOM could not say, so nobody is told anything yet.
    private async Task<bool?> ChangedBackAsync(IServiceProvider services, WomListPair pair, string current, CancellationToken ct)
    {
        if (services.GetService(typeof(IWomNameChangeClient)) is not IWomNameChangeClient wom) return false;
        var key = $"list:{pair.RequiredEventId}";
        if (_renameNotBefore.TryGetValue(key, out var notBefore) && DateTimeOffset.UtcNow < notBefore) return null;
        try
        {
            return WomNameChanges.ChangedBack(await wom.FindNameChangesAsync(pair.Previous, ct), pair.Previous, current, pair.At.AddDays(-1));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or
            WiseOldManRateLimitException or OperationCanceledException)
        {
            _renameNotBefore[key] = DateTimeOffset.UtcNow.AddMinutes(5);
            return null;
        }
    }

    // Everyone in the role right now. While Discord's member list is still loading,
    // keep the people already on the card: a missing name must not finish it early.
    // Null means that nothing is known yet.
    private Dictionary<ulong, string>? ReadWomListPeople(Dictionary<ulong, string> known) => ReadWomListPeople(known, out _);

    private Dictionary<ulong, string>? ReadWomListPeople(Dictionary<ulong, string> known, out bool complete)
    {
        complete = true;
        if (_options.WomListRoleId == 0) return [];
        IReadOnlyDictionary<ulong, string>? people;
        if (testHooks?.ReadWomListPeople is { } read)
        {
            (people, complete) = read();
        }
        else
        {
            var guild = _client?.GetGuild(_options.GuildId);
            people = guild?.GetRole(_options.WomListRoleId)?.Members.Where(x => !x.IsBot)
                .ToDictionary(x => x.Id, x => x.DisplayName);
            complete = guild is { IsConnected: true, HasAllMembers: true };
        }
        if (complete) return new(people ?? new Dictionary<ulong, string>());
        var all = new Dictionary<ulong, string>(known);
        foreach (var (id, name) in people ?? new Dictionary<ulong, string>()) all[id] = name;
        return all.Count == 0 ? null : all;
    }

    private async Task RenderWomListCardAsync(
        TrackerDbContext db, IMessageChannel? channel, LifecycleEvent row, bool pressed, CancellationToken ct)
    {
        if (ReadWomListCard(row) is not { } card)
        {
            row.Status = "DONE";
            await db.SaveChangesAsync(ct);
            return;
        }
        if (card.ClosedText is null)
        {
            if (ReadWomListPeople(card.People, out var complete) is not { } people) return;
            // Right after a restart only some of the role may be loaded. Posting then would
            // leave the others untagged, and the card could finish without them.
            if (!complete && card.DiscordMessageId is null && DateTimeOffset.UtcNow - row.CreatedAt < WomListMemberWait) return;
            card = card with { People = people };
            // Someone may have left the role, which can leave nobody to wait for.
            if (card.Finished)
                card = card with { ClosedText = people.Count > 0 ? "Done: everyone has the new list." : "Done: the list is updated." };
            Save(row, card);
            await db.SaveChangesAsync(ct);
        }

        var closed = card.ClosedText is not null;
        var embed = BuildWomListEmbed(card);
        var buttons = new ComponentBuilder();
        if (!closed && card.Kind == ListChanged) buttons.WithButton("I've updated my list", $"womlist:done:{row.Id}", ButtonStyle.Success);
        var fingerprint = ComputeRenderFingerprint(new { card.Kind, card.Changes, card.Left, card.Joined, card.Names, card.ClosedText,
            People = card.People.OrderBy(x => x.Key).Select(x => new { x.Key, x.Value, Updated = card.Updated.ContainsKey(x.Key) }) });
        void ShowCard(MessageProperties props)
        {
            props.Content = "";
            props.Embed = embed;
            props.Components = buttons.Build();
        }
        try
        {
            var lookupKey = $"wom-list:{row.Id}";
            IUserMessage? message = null;
            if (card.DiscordMessageId.HasValue)
            {
                if (IsLookupBackoffActive(lookupKey)) return;
                (var state, message, _, _) = await TryGetPostedUserMessageAsync(row, lookupKey);
                if (state == PostedMessageLookupState.Unknown)
                {
                    SetLookupBackoff(lookupKey);
                    return;
                }
            }

            if (message is not null)
            {
                if (closed || !ShouldSkipMessagePatch(message.Id, fingerprint, bypassCooldown: pressed))
                {
                    await message.ModifyAsync(ShowCard);
                    RecordMessagePatched(message.Id, fingerprint);
                }
            }
            else if (!closed && channel is not null)
            {
                // Name the people instead of the role: that also works for a role nobody may mention.
                // Discord notifies nobody for a tag inside a card, so they are tagged above it when
                // it is sent. The card shows the same names, so the line above goes right after.
                var waiting = card.People.Keys.Where(x => !card.Updated.ContainsKey(x)).ToList();
                message = await channel.SendMessageAsync(
                    text: waiting.Count == 0 ? null : string.Join(' ', waiting.Select(x => $"<@{x}>")), embed: embed,
                    allowedMentions: new AllowedMentions { UserIds = waiting }, components: buttons.Build());
                Save(row, card with { ChannelId = _options.ChannelId, DiscordMessageId = message.Id });
                await db.SaveChangesAsync(ct);
                // If this edit fails, the next scan makes it: the message isn't recorded as current yet.
                if (waiting.Count > 0) await message.ModifyAsync(ShowCard);
                RecordMessagePatched(message.Id, fingerprint);
            }

            if (closed)
            {
                row.Status = "DONE";
                if (message is not null)
                {
                    InvalidateMessagePatchFingerprint(message.Id);
                    ScheduleChannelMessageDelete(db, row.PlayerId, card.ChannelId, message.Id,
                        "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED", new { Reason = "wom-list-finished" });
                }
            }
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not DbUpdateException)
        {
            // The row stays open, so the next scan tries again.
            logger.LogWarning(ex, "Could not show Wise Old Man list card {Id}.", row.Id);
        }
    }

    private static Embed BuildWomListEmbed(WomListCard card)
    {
        var list = card.Names.Length == 0 ? "The list is empty now." : $"```\n{string.Join(", ", card.Names)}\n```";
        var builder = new EmbedBuilder();
        if (card.Kind == ListStale)
        {
            var returned = string.Join("\n", card.Changes.Select(x =>
                $"`{x.Previous}` is back on Wise Old Man and `{x.New}` is gone. They are the same player."));
            builder.WithTitle("Someone synced with an old list").WithColor(new Color(239, 68, 68)).WithDescription(
                $"{returned}\n\n" +
                $"Replace the **Always Included** list in the Wise Old Man plugin with the one below, then sync again.\n{list}\n" +
                "This message goes away by itself when Wise Old Man is right again." +
                (card.People.Count == 0 ? "" : "\n\n" + string.Join(' ', card.People.OrderBy(x => x.Value, StringComparer.OrdinalIgnoreCase).Select(x => $"<@{x.Key}>"))));
        }
        else
        {
            var renames = string.Join("\n", card.Changes.Select(x => $"`{x.Previous}` is now called `{x.New}`.")
                .Concat(card.Joined.Select(x => $"`{x}` is new on the list."))
                .Concat(card.Left.Select(x => $"`{x.New}`{(WomNameChanges.SameName(x.Previous, x.New) ? "" : $" (was `{x.Previous}`)")} has left and is no longer on the list.")));
            builder.WithTitle("Update your Always Included list").WithColor(new Color(59, 130, 246)).WithDescription(
                $"{renames}\n\n" +
                "1. Replace the **Always Included** list in the Wise Old Man plugin with the one below, **before you sync again**.\n" +
                $"2. Press **I've updated my list**.\n{list}");
            if (card.People.Count > 0)
                builder.AddField($"Updated ({card.People.Keys.Count(card.Updated.ContainsKey)} of {card.People.Count})",
                    string.Join("\n", card.People.OrderBy(x => x.Value, StringComparer.OrdinalIgnoreCase).Select(x =>
                        card.Updated.ContainsKey(x.Key) ? $"✅ <@{x.Key}>: updated" : $"❌ <@{x.Key}>: not yet")));
        }
        builder.WithTimestamp(DateTimeOffset.Now);
        return card.ClosedText is null ? builder.Build() : BuildHandledEmbed(builder.Build(), card.ClosedText, "approve");
    }

    private async Task HandleWomListButtonAsync(SocketMessageComponent component, string[] parts)
    {
        if (parts.Length != 3 || parts[1] != "done" || !int.TryParse(parts[2], out var id))
        {
            await RespondToComponentAsync(component, "Unknown action.", ephemeral: true);
            return;
        }
        string? reply;
        var ct = CancellationToken.None;
        await _womListGate.WaitAsync(ct);
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
            var row = await db.LifecycleEvents.SingleOrDefaultAsync(x => x.Id == id && x.EventType == WomListPostedEventType, ct);
            reply = await MarkWomListUpdatedAsync(db, row, component.User, ct);
        }
        finally { _womListGate.Release(); }
        // The card itself shows a successful press.
        if (reply is not null) await RespondToComponentAsync(component, reply, ephemeral: true);
    }

    private async Task<string?> MarkWomListUpdatedAsync(TrackerDbContext db, LifecycleEvent? row, SocketUser user, CancellationToken ct)
    {
        if (row is not { Status: "OPEN" } || ReadWomListCard(row) is not { Kind: ListChanged, ClosedText: null } card)
            return "This list is finished or has been replaced by a newer one.";
        if (ReadWomListPeople(card.People) is not { } people)
            return "The bot is still loading the server's members. Try again in a minute.";
        if (people.Count > 0 ? !people.ContainsKey(user.Id) : !HasDiscordAdminRole(user))
            return people.Count > 0 ? "Only the people named on this card can press this." : "You need the Swedes admin Discord role to use this action.";
        if (card.Updated.ContainsKey(user.Id)) return "You're already marked as updated.";

        Save(row, card with { People = people, Updated = new(card.Updated) { [user.Id] = DateTimeOffset.UtcNow } });
        await db.SaveChangesAsync(ct);
        await RenderWomListCardAsync(db, null, row, pressed: true, ct);
        return null;
    }
}
