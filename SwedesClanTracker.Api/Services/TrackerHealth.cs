using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Api.Contracts;
using SwedesClanTracker.Api.Controllers;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Api.Services;

/// <summary>Observations only. No live integration calls or configuration values in the response.</summary>
internal sealed record TrackerHealth(ConsoleHealthSummaryResponse Health, ConsoleConfigurationCheckResponse[] Configuration)
{
    public static async Task<TrackerHealth> ReadAsync(
        TrackerDbContext db, IConfiguration config, DateTimeOffset now, CancellationToken ct, bool diagnosticsOnly = false)
    {
        ct.ThrowIfCancellationRequested();
        var checks = ConfigurationChecks(config);
        var configured = checks.Count(x => x.State == "configured");
        var readiness = new ConsoleReadinessSummaryResponse(
            configured == checks.Length ? "configured" : configured == 0 ? "unavailable" : "unknown",
            $"{configured} of {checks.Length} client settings configured in the API. Provider reachability is not tested.",
            configured, checks.Length);
        var api = new ConsoleHealthComponentResponse("healthy", "Authenticated API is responding.", now, null);

        try
        {
            var components = await AppStatusReader.ReadAsync(db, now, ct);
            var tracker = Component(components, "Tracker");
            var discord = Component(components, "Discord");
            var players = db.Players.AsNoTracking().Where(x => x.Status != PlayerStatus.REMOVED_CONFIRMED);
            var latest = await players.Where(x => x.LastSynced.HasValue)
                .OrderByDescending(x => x.LastSynced).ThenBy(x => x.Id)
                .Select(x => new { x.Username, x.LastSynced })
                .FirstOrDefaultAsync(ct);
            var cutoff = now.AddHours(-24);
            var latestSync = latest?.LastSynced is { } at
                ? new ConsoleHealthComponentResponse(at > now.AddMinutes(2) ? "unknown" : at < cutoff ? "stale" : "healthy",
                    $"{latest.Username} at {Timestamp(at)}.", at, latest.Username)
                : new ConsoleHealthComponentResponse("unavailable", "No player sync timestamp is available.", null, null);

            var counts = await players.GroupBy(_ => 1)
                .Select(g => new
                {
                    Total = g.Count(),
                    Overdue = g.Count(x => x.LastSynced < cutoff),
                    Never = g.Count(x => !x.LastSynced.HasValue),
                    Oldest = g.Min(x => x.LastSynced)
                })
                .SingleOrDefaultAsync(ct);
            var roster = counts is null
                ? new ConsoleRosterSyncResponse("unavailable", "No non-removed players to check.", 0, 0, 0, null)
                : new ConsoleRosterSyncResponse(
                    counts.Overdue + counts.Never > 0 ? "stale" : latestSync.State,
                    $"{counts.Total} non-removed players: {counts.Overdue} over 24h, {counts.Never} never synced.",
                    counts.Total, counts.Overdue, counts.Never, counts.Oldest);

            var healthy = tracker.State is "healthy" or "working" or "syncing" &&
                discord.State is "healthy" or "working" or "disabled" &&
                latestSync.State == "healthy" && roster.State == "healthy" && readiness.State == "configured";
            var database = new ConsoleHealthComponentResponse("healthy", "Status and roster queries completed.", now, null);
            return new(new(healthy ? "healthy" : "warning", api, tracker, database, latestSync, readiness, discord, roster), checks);
        }
        catch (Exception ex) when (diagnosticsOnly && !ct.IsCancellationRequested &&
            (ex is DbException or TimeoutException || ex.InnerException is DbException))
        {
            // A diagnostic page can explicitly represent missing observations. The main
            // overview cannot: returning an empty work queue would look like success.
            var database = new ConsoleHealthComponentResponse("unavailable", "Database read failed.", now, null);
            var missing = new ConsoleHealthComponentResponse("unavailable", "Database observation unavailable.", null, null);
            var roster = new ConsoleRosterSyncResponse("unavailable", missing.Detail, null, null, null, null);
            return new(new("warning", api, missing, database, missing, readiness, missing, roster), checks);
        }
    }

    private static ConsoleHealthComponentResponse Component(IReadOnlyList<LiveStatusDto> components, string name)
    {
        var row = components.FirstOrDefault(x => x.Component.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (row?.HeartbeatAt is not { } at)
            return new("unknown", $"No valid {name} heartbeat is available.", null, null);

        var state = (name, row.State.ToLowerInvariant()) switch
        {
            ("Discord", "disabled") => "disabled",
            ("Discord", "misconfigured") => "misconfigured",
            _ when row.IsOffline => "offline",
            _ when row.IsStale => "stale",
            (_, "error") => "error",
            (_, "starting") => "starting",
            (_, "waiting") or ("Discord", "online") => "healthy",
            ("Tracker", "processing player") or ("Discord", "working") => "working",
            ("Tracker", "syncing roster" or "roster synced") => "syncing",
            _ => "unknown"
        };
        var description = state == "unknown" ? "Unknown state" : row.State;
        if (state == "error" && name == "Tracker" && row.Message == AppStatusConstants.TempleStatsOnly)
            description = AppStatusConstants.TempleStatsOnly;
        return new(state, $"{name}: {description}; reported {Timestamp(at)}.", at, row.CurrentPlayer)
        {
            ReportedState = state == "unknown" ? null : row.State
        };
    }

    private static string Timestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    private static ConsoleConfigurationCheckResponse[] ConfigurationChecks(IConfiguration config)
    {
        static ConsoleConfigurationCheckResponse Check(string key, string label, bool valid) =>
            valid ? new(key, "configured", $"{label} is configured; value hidden.")
                : new(key, "unavailable", $"{label} is missing or invalid.");

        return
        [
            Check("TempleOsrs:ApiKey", "Temple API key", !string.IsNullOrWhiteSpace(config["TempleOsrs:ApiKey"])),
            Check("TempleOsrs:GroupId", "Explicit Temple group ID", TempleRoster.GetGroupId(config, requireExplicit: true) > 0),
            Check("WiseOldMan:VerificationCode", "Wise Old Man verification code", !string.IsNullOrWhiteSpace(config["WiseOldMan:VerificationCode"])),
            Check("WiseOldMan:GroupId", "Wise Old Man group ID",
                int.TryParse(config["WiseOldMan:GroupId"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var group) && group > 0)
        ];
    }
}
