using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Worker;

public partial class DiscordPromotionBotWorker
{
    private const string OutsideCommand = "outside";
    // Right after /add the tracker doesn't know the player yet, so the request waits for them.
    private const string OutsideRequestedEventType = "OUTSIDE_PLAYER_REQUESTED";
    private static readonly TimeSpan OutsideRequestLifetime = TimeSpan.FromDays(1);

    private async Task HandleOutsideSlashCommandAsync(SocketSlashCommand command)
    {
        var names = ParsePlayers(command);
        if (names.Count == 0)
        {
            await RespondAndAutoDeleteAsync(command, "Please provide one or more valid player names.", ephemeral: false);
            return;
        }
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        await RespondAndAutoDeleteAsync(command, await RequestOutsideAsync(db, names, command.User.Username, CancellationToken.None), ephemeral: false);
    }

    // The next scan sets the mark and posts the list, with the roster it reads anyway.
    private static async Task<string> RequestOutsideAsync(TrackerDbContext db, IReadOnlyList<string> names, string handledBy, CancellationToken ct)
    {
        var players = await ReadOutsideCandidatesAsync(db, ct);
        var marked = (await db.LifecycleEvents.AsNoTracking().Where(x => x.EventType == OutsidePlayers.IgnoredEventType && x.Status == "OPEN")
            .ToListAsync(ct)).Where(OutsidePlayers.IsMarked).Select(x => x.PlayerId).ToHashSet();
        var lines = new List<string>();
        foreach (var name in names)
        {
            var player = players.FirstOrDefault(x => WomNameChanges.SameName(x.Username, name));
            var shown = $"`{EscapeInlineCode(player?.Username ?? name)}`";
            if (player is not null && marked.Contains(player.Id))
            {
                lines.Add($"{shown} is already marked as outside the in-game clan.");
                continue;
            }
            db.LifecycleEvents.Add(new LifecycleEvent
            {
                PlayerId = player?.Id ?? 0, EventType = OutsideRequestedEventType, Status = "OPEN", CreatedAt = DateTimeOffset.UtcNow,
                MetadataJson = JsonUtil.Serialize(new { Username = name, HandledBy = handledBy })
            });
            lines.Add(player is null
                ? $"{shown} isn't in the tracker yet. I'll mark them as outside when they show up, if that happens within a day."
                : $"{shown} will be marked as outside the in-game clan in a moment. The new Always Included list follows.");
        }
        await db.SaveChangesAsync(ct);
        return string.Join("\n", lines);
    }

    private static async Task MarkRequestedOutsidePlayersAsync(TrackerDbContext db, IReadOnlyDictionary<string, string> womRoles, CancellationToken ct)
    {
        var requests = await db.LifecycleEvents.Where(x => x.EventType == OutsideRequestedEventType && x.Status == "OPEN")
            .OrderBy(x => x.Id).ToListAsync(ct);
        if (requests.Count == 0) return;
        var players = await ReadOutsideCandidatesAsync(db, ct);
        foreach (var request in requests)
        {
            var metadata = ReadLifecycleMetadata(request.MetadataJson);
            var name = PickLifecycleValue(metadata, "Username") ?? "";
            if (players.FirstOrDefault(x => WomNameChanges.SameName(x.Username, name)) is not { } player)
            {
                if (DateTimeOffset.UtcNow - request.CreatedAt > OutsideRequestLifetime) request.Status = "EXPIRED";
                continue;
            }
            request.Status = "DONE";
            request.PlayerId = player.Id;
            var row = await db.LifecycleEvents.FirstOrDefaultAsync(x => x.PlayerId == player.Id &&
                x.EventType == OutsidePlayers.IgnoredEventType && x.Status == "OPEN", ct);
            if (row is null)
            {
                row = new LifecycleEvent
                {
                    PlayerId = player.Id, EventType = OutsidePlayers.IgnoredEventType, Status = "OPEN", CreatedAt = DateTimeOffset.UtcNow,
                    MetadataJson = JsonUtil.Serialize(new { Player = player.Username, ExpectedRank = player.CurrentRank,
                        IgnoredBy = PickLifecycleValue(metadata, "HandledBy"), HandledBy = PickLifecycleValue(metadata, "HandledBy"),
                        IgnoredAt = DateTimeOffset.UtcNow })
                };
                db.LifecycleEvents.Add(row);
            }
            OutsidePlayers.Mark(row, WomNameChanges.FindName(womRoles.Keys, player.Username) is { } key ? womRoles[key] : null);
            await db.SaveChangesAsync(ct);
        }
        await db.SaveChangesAsync(ct);
    }

    private static Task<List<Player>> ReadOutsideCandidatesAsync(TrackerDbContext db, CancellationToken ct) =>
        db.Players.AsNoTracking().Where(x => x.Status != PlayerStatus.REMOVED_CONFIRMED).ToListAsync(ct);
}
