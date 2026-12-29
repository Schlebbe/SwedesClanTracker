using System.Globalization;
using System.Text;
using Discord;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Worker;

// Finds members whose play never reaches Wise Old Man. RuneLite's XP Updater reports a
// player at logout after 10,000 XP, so a bigger gap that is left standing means that it
// is off, that they play on mobile, or that RuneLite still sends the name they had before.
public static class PluginCheck
{
    public const string Title = "Who isn't sending XP to Wise Old Man?";
    public const long MissingXp = 10_000;
    public static readonly TimeSpan Quiet = TimeSpan.FromDays(7);
    public static readonly TimeSpan KeepResult = TimeSpan.FromHours(3);
    // The answer has to be posted before Discord's 15 minutes for a command run out.
    public static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(12);
    private static readonly TimeSpan Pace = TimeSpan.FromSeconds(1);
    // Even on a good day the hiscores answer about one request in six with a random error.
    private const double ExpectedRetries = 1.2;
    private const int MaxAttempts = 4;
    // On their own, no more than a handful of members get an update within the same few minutes.
    private const int GroupUpdateSize = 25;
    private static readonly TimeSpan GroupUpdateLength = TimeSpan.FromMinutes(5);
    private const int MaxFailuresInARow = 10;

    /// <summary>XP by WOM name, or null for a name that isn't on the hiscores.</summary>
    public sealed record Result(DateTimeOffset At, IReadOnlyDictionary<string, long?> Xp, int Unanswered)
    {
        // A few names without an answer are not worth another round for everybody.
        public bool IsReusable => Unanswered * 20 <= Xp.Count;
    }

    public static List<WomMemberActivity> Due(IEnumerable<WomMemberActivity> members, DateTimeOffset now) =>
        members.Where(x => x.LastUpdated is not { } updated || updated <= now - Quiet).ToList();

    /// <summary>A finished list. The message that says a check is running has no title.</summary>
    public static bool IsList(IMessage message) =>
        message.Source != MessageSource.User && message.Embeds.Any(x => x.Title == Title);

    public static int Minutes(int count) => Math.Max(1, (int)Math.Round(count * ExpectedRetries * Pace.TotalMinutes));

    // One request a second, and none after the hiscores refuse us or keep failing.
    public static async Task<Result> RunAsync(IHiscoresClient hiscores, IReadOnlyCollection<WomMemberActivity> due, TimeProvider clock, CancellationToken ct)
    {
        var started = clock.GetTimestamp();
        var found = new Dictionary<string, long?>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<(string Name, int Attempt)>(due.Select(x => (x.Username, 1)));
        var failures = 0;
        while (queue.TryDequeue(out var next) && clock.GetElapsedTime(started) < MaxDuration)
        {
            var asked = clock.GetTimestamp();
            var answer = await hiscores.GetOverallXpAsync(next.Name, ct);
            if (answer.Status == HiscoreStatus.Refused) break;
            if (answer.Status == HiscoreStatus.Unavailable)
            {
                // Names that need more tries gather at the end, where they would look like an outage.
                if (next.Attempt == 1 && ++failures >= MaxFailuresInARow) break;
                if (next.Attempt < MaxAttempts) queue.Enqueue((next.Name, next.Attempt + 1));
            }
            else
            {
                failures = 0;
                found[next.Name] = answer.Status == HiscoreStatus.Found ? answer.Xp : null;
            }
            var wait = Pace - clock.GetElapsedTime(asked);
            if (queue.Count > 0 && wait > TimeSpan.Zero) await Task.Delay(wait, clock, ct);
        }
        return new(clock.GetUtcNow(), found, due.Count - found.Count);
    }

    /// <summary>
    /// The biggest burst of updates this week, if it looks like "Update all" on WOM. That fills in
    /// the missing XP and makes everyone look active, so nobody it touched can be judged for a week.
    /// </summary>
    public static (int Count, DateTimeOffset At)? GroupUpdate(IEnumerable<WomMemberActivity> members, DateTimeOffset now)
    {
        var times = members.Select(x => x.LastUpdated).OfType<DateTimeOffset>().Where(x => x > now - Quiet).Order().ToList();
        (int Count, DateTimeOffset At)? biggest = null;
        for (int first = 0, last = 0; last < times.Count; last++)
        {
            while (times[last] - times[first] > GroupUpdateLength) first++;
            var count = last - first + 1;
            if (count >= GroupUpdateSize && count > (biggest?.Count ?? 0)) biggest = (count, times[last]);
        }
        return biggest;
    }

    // WOM's side is read again for an earlier result, so someone who has fixed it drops off.
    public static Embed Describe(Result result, IReadOnlyCollection<WomMemberActivity> members, DateTimeOffset now)
    {
        var due = Due(members, now);
        var behind = due.Where(x => result.Xp.TryGetValue(x.Username, out var xp) && xp - x.Xp > MissingXp)
            .Select(x => (Member: x, Missing: result.Xp[x.Username]!.Value - x.Xp))
            .OrderBy(x => x.Member.LastUpdated ?? DateTimeOffset.MinValue).ThenByDescending(x => x.Missing).ToList();
        var gone = due.Where(x => result.Xp.TryGetValue(x.Username, out var xp) && xp is null)
            .Select(x => $"`{x.Username.Replace('`', '\'')}`").ToList();

        var after = new StringBuilder();
        if (behind.Count > 0)
            after.Append("\nThis isn't proof, so ask them first. XP Updater can be off or missing the tick for Wise Old Man, " +
                "they can be playing on mobile, or they haven't restarted RuneLite after changing name.");
        if (gone.Count > 0)
            after.Append($"\n\nNot on the hiscores: {string.Join(", ", gone.Take(20))}{(gone.Count > 20 ? $" and {gone.Count - 20} more" : "")}. They may have changed name.");
        if (result.Unanswered > 0)
            after.Append($"\n\n⚠️ The hiscores didn't answer for {result.Unanswered} {(result.Unanswered == 1 ? "player" : "players")}, so the list isn't complete.{(result.IsReusable ? "" : " Try again later.")}");
        after.Append($"\n\nChecked <t:{result.At.ToUnixTimeSeconds()}:R>.");

        var text = new StringBuilder();
        if (GroupUpdate(members, now) is { } update)
            text.Append($"⚠️ {update.Count} members were updated at the same time <t:{update.At.ToUnixTimeSeconds()}:R>, probably with **Update all** on Wise Old Man. " +
                $"They can't be checked until <t:{(update.At + Quiet).ToUnixTimeSeconds()}:D>, so people can be missing here.\n\n");
        if (behind.Count == 0) text.Append("Nobody that I could check is missing over 10,000 XP on Wise Old Man after a week without an update.");
        else
        {
            text.Append($"**{behind.Count} of {members.Count}** members have over 10,000 XP that Wise Old Man never got, and no update there for a week.\n```\n");
            text.Append($"{"Player",-12} {"Missing",8} {"Updated",9}\n");
            var shown = 0;
            foreach (var (member, missing) in behind)
            {
                var days = member.LastUpdated is { } updated ? $"{(int)(now - updated).TotalDays}d ago" : "never";
                var line = $"{member.Username.Replace('`', '\''),-12} {Short(missing),8} {days,9}{(member.Role.Equals("imp", StringComparison.OrdinalIgnoreCase) ? " imp" : "")}\n";
                if (text.Length + line.Length + after.Length + 40 > EmbedBuilder.MaxDescriptionLength) break;
                text.Append(line);
                shown++;
            }
            text.Append("```");
            if (shown < behind.Count) text.Append($"\n…and {behind.Count - shown} more.");
        }
        return new EmbedBuilder().WithTitle(Title).WithColor(new Color(59, 130, 246))
            .WithDescription(text.Append(after).ToString()).Build();
    }

    private static string Short(long xp) => xp >= 1_000_000
        ? (xp / 1_000_000d).ToString("0.0", CultureInfo.InvariantCulture) + "M"
        : (xp / 1_000).ToString(CultureInfo.InvariantCulture) + "k";
}
