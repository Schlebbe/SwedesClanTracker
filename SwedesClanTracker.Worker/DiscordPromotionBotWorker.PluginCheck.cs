using Discord;
using Discord.WebSocket;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Worker;

public partial class DiscordPromotionBotWorker
{
    private const string PluginCheckCommand = "plugin-check";
    private int _pluginCheckRunning;
    private Task _pluginCheckRun = Task.CompletedTask;
    private PluginCheck.Result? _pluginCheckResult;

    private async Task HandlePluginCheckSlashCommandAsync(SocketSlashCommand command)
    {
        IReadOnlyList<WomMemberActivity> members;
        try
        {
            members = await ReadWomActivityAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed handling /{Command}.", command.Data.Name);
            await RespondAndAutoDeleteAsync(command,
                DiscordCommandErrorMessages.Format(ex, "Couldn't read the group from Wise Old Man. Try again in a few minutes."), ephemeral: false);
            return;
        }
        if (members.Count == 0)
        {
            await RespondAndAutoDeleteAsync(command, "Wise Old Man didn't say how much XP the members have. Try again later.", ephemeral: false);
            return;
        }

        var now = _cleanupClock.GetUtcNow();
        if (_pluginCheckResult is { } earlier && now - earlier.At < PluginCheck.KeepResult)
        {
            await PostPluginCheckListAsync(command, PluginCheck.Describe(earlier, members, now));
            return;
        }
        if (Interlocked.CompareExchange(ref _pluginCheckRunning, 1, 0) != 0)
        {
            await RespondAndAutoDeleteAsync(command, "A check is already running. The list is posted where it was started.", ephemeral: false);
            return;
        }
        try
        {
            var due = PluginCheck.Due(members, now);
            var minutes = PluginCheck.Minutes(due.Count);
            var progress = await RespondAndAutoDeleteAsync(command,
                $"Checking {due.Count} of {members.Count} members against the hiscores. The rest had an update on Wise Old Man this week. " +
                $"The list comes here in about {minutes} {(minutes == 1 ? "minute" : "minutes")}.", ephemeral: false);
            // Commands are handled on Discord's own connection, which must not wait for this.
            _pluginCheckRun = Task.Run(() => RunPluginCheckAsync(command, members, due, progress));
        }
        catch
        {
            Interlocked.Exchange(ref _pluginCheckRunning, 0);
            throw;
        }
    }

    private async Task RunPluginCheckAsync(SocketSlashCommand command, IReadOnlyList<WomMemberActivity> members,
        IReadOnlyCollection<WomMemberActivity> due, IDeletable progress)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var result = await PluginCheck.RunAsync(scope.ServiceProvider.GetRequiredService<IHiscoresClient>(), due, _cleanupClock, CancellationToken.None);
            if (result.IsReusable) _pluginCheckResult = result;
            logger.LogInformation("Plugin check: {Answered} of {Due} members answered by the hiscores.", result.Xp.Count, due.Count);
            await PostPluginCheckListAsync(command, PluginCheck.Describe(result, await ReadNewerActivityAsync(), _cleanupClock.GetUtcNow()));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The plugin check failed.");
            await TryAsync(() => RespondAndAutoDeleteAsync(command, "The check failed. Try again later.", ephemeral: false));
        }
        finally
        {
            Interlocked.Exchange(ref _pluginCheckRunning, 0);
        }
        // This one also deletes itself like every other reply, for when the bot restarts in between.
        await TryAsync(() => progress.DeleteAsync());

        // Someone may have had an update meanwhile. That is no reason to lose the list, or to
        // wait until Discord no longer takes the answer.
        async Task<IReadOnlyList<WomMemberActivity>> ReadNewerActivityAsync()
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                return await ReadWomActivityAsync(timeout.Token) is { Count: > 0 } newer ? newer : members;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "The plugin check uses the Wise Old Man data from its start.");
                return members;
            }
        }

        async Task TryAsync(Func<Task> action)
        {
            try { await action(); }
            catch (Exception ex) { logger.LogWarning(ex, "Could not update the plugin check's messages."); }
        }
    }

    // Admins work through the list for days, so unlike every other reply it stays until
    // one of them deletes it or runs /clear.
    private static Task PostPluginCheckListAsync(SocketSlashCommand command, Embed list) =>
        command.FollowupAsync(embed: list, ephemeral: false);

    private async Task<IReadOnlyList<WomMemberActivity>> ReadWomActivityAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IWiseOldManClient>().GetMemberActivityAsync(ct);
    }
}
