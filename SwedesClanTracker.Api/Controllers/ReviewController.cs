using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Security.Claims;
using System.Text;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/review")]
public class ReviewController(TrackerDbContext db, IConfiguration config, IHttpClientFactory httpClientFactory, IMergeReviewService mergeReviewService) : ControllerBase
{
    [HttpGet("queue")]
    public async Task<IActionResult> Queue(CancellationToken ct)
    {
        var players = await db.Players
            .Where(x => x.Status == PlayerStatus.NEW_PENDING_REVIEW || x.Status == PlayerStatus.MISSING_PENDING_REVIEW || x.Status == PlayerStatus.MERGE_SUGGESTED)
            .OrderBy(x => x.Username)
            .ToListAsync(ct);

        var playerIds = players.Select(x => x.Id).ToList();
        var lifecycle = playerIds.Count == 0
            ? []
            : await db.LifecycleEvents
                .Where(x => playerIds.Contains(x.PlayerId))
                .OrderByDescending(x => x.CreatedAt)
                .ThenByDescending(x => x.Id)
                .ToListAsync(ct);
        var cases = await ReviewCases.ReadAsync(db, ct);

        var rows = players.Select(player =>
        {
            string cardState = "Handled";
            if (player.Status is PlayerStatus.NEW_PENDING_REVIEW or PlayerStatus.MISSING_PENDING_REVIEW or PlayerStatus.MERGE_SUGGESTED)
            {
                var eventsForPlayer = lifecycle.Where(x => x.PlayerId == player.Id).ToList();
                var suppressedByMerge = cases.IsControlled(new(player.Id, player.Username, player.Status));
                var hasOpenRequirement =
                    !suppressedByMerge && eventsForPlayer.Any(x => x.Status == "OPEN" &&
                        (x.EventType == "TEMPLE_MISSING_ACTION_REQUIRED" ||
                         x.EventType == "WOM_MISSING_ACTION_REQUIRED" ||
                         x.EventType == "WOM_ONLY_ACTION_REQUIRED" ||
                         x.EventType == "MERGE_ACTION_REQUIRED"));
                var latestPosted = eventsForPlayer.FirstOrDefault(x =>
                    x.EventType == "TEMPLE_MISSING_DISCORD_POSTED" ||
                    x.EventType == "WOM_MISSING_DISCORD_POSTED" ||
                    x.EventType == "WOM_ONLY_DISCORD_POSTED" ||
                    x.EventType == "MERGE_DISCORD_POSTED");
                var latestMissingSignal = eventsForPlayer.FirstOrDefault(x => x.EventType == "DISCORD_POSTED_MESSAGE_MISSING");

                cardState = suppressedByMerge
                    ? "Suppressed by rename review"
                    : hasOpenRequirement
                    ? latestPosted is null
                        ? "Card missing (reposting)"
                        : latestMissingSignal is not null && latestMissingSignal.CreatedAt > latestPosted.CreatedAt
                            ? "Card missing (reposting)"
                            : "Card live"
                    : "Handled";
            }

            var review = cases.Get(player.Id);
            // Never issue a version for data from a different read of the identity.
            if (review?.Player.Username != player.Username || review.Player.Status != player.Status)
                review = null;
            if (review is null) cardState = "Review evidence incomplete or conflicting";
            return new ReviewQueueRowDto(
                player.Id,
                player.Username,
                player.Status.ToString(),
                player.CurrentRank,
                player.EligibleRank,
                player.LastSeen,
                cardState,
                review?.SuggestionMetadata,
                review?.Version,
                review?.TempleRequiredId,
                review?.WomRequiredId,
                review?.MergeRequiredId);
        });

        return Ok(rows);
    }

    [HttpGet("players/{id:int}/version")]
    public async Task<IActionResult> Version(int id, CancellationToken ct)
    {
        var review = (await ReviewCases.ReadAsync(db, ct)).Get(id);
        if (review is null) return Conflict(ReviewCases.Stale);
        return Ok(new { review.Player.Id, review.Player.Username, Status = review.Player.Status.ToString(),
            ReviewVersion = review.Version, review.SuggestionMetadata });
    }

    [HttpPost("players/{id:int}/status")]
    public async Task<IActionResult> SetStatus(int id, [FromBody] SetStatusRequest req, CancellationToken ct, [FromQuery] string? reviewVersion = null)
    {
        await using var tx = await ReviewCases.LockAsync(db, ct, id);
        var cases = await ReviewCases.ReadAsync(db, ct);
        var review = cases.Get(id);
        var p = await db.Players.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (p is null) return NotFound();
        if (review is null || !review.Matches(reviewVersion) || cases.IsControlled(review.Player) ||
            p.Username != review.Player.Username || p.Status != review.Player.Status)
            return Conflict(ReviewCases.Stale);
        var handledBy = User.FindFirstValue(ClaimTypes.Name) ?? "web-admin";
        p.Status = req.Status;
        await CloseReviewLifecycleEventsResolvedByStatusAsync(p, review, handledBy, ct);
        if (req.Status == PlayerStatus.MERGE_SUGGESTED)
        {
            var candidate = await db.PromotionCandidates
                .Where(x => x.PlayerId == p.Id && x.Status == PromotionStatus.PENDING)
                .OrderByDescending(x => x.CreatedAt)
                .FirstOrDefaultAsync(ct);
            if (candidate is not null)
            {
                QueueDiscordMessageUpdate(p.Id, candidate.Id, "rename");
            }
        }
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = p.Id,
            EventType = "STATUS_UPDATED",
            MetadataJson = JsonUtil.Serialize(new { req.Status, HandledBy = handledBy, Source = "web" }),
            Status = "DONE",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return Ok();
    }

    [HttpPost("players/{id:int}/temple-missing/add")]
    public async Task<IActionResult> AddBackToTemple(int id, CancellationToken ct, [FromQuery] string? reviewVersion = null)
    {
        await using var tx = await ReviewCases.LockAsync(db, ct, id);
        var cases = await ReviewCases.ReadAsync(db, ct);
        var review = cases.Get(id);
        var p = await db.Players.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (p is null) return NotFound();
        if (review is null || !review.Matches(reviewVersion) || cases.IsControlled(review.Player) ||
            p.Username != review.Player.Username || p.Status != review.Player.Status ||
            !review.IsMissing || !review.TempleRequiredId.HasValue)
            return Conflict(ReviewCases.Stale);
        var templeGroupId = TempleRoster.GetGroupId(config);
        if (templeGroupId <= 0) return BadRequest("Temple group ID is invalid.");
        var templeApiKey = config["TempleOsrs:ApiKey"] ?? "";
        var womGroupId = config.GetValue<int?>("WiseOldMan:GroupId") ?? 0;
        var womVerificationCode = config["WiseOldMan:VerificationCode"] ?? "";
        if (string.IsNullOrWhiteSpace(templeApiKey)) return BadRequest("Temple API key missing.");

        var client = httpClientFactory.CreateClient();
        var templeBody = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["id"] = templeGroupId.ToString(),
            ["key"] = templeApiKey,
            ["players"] = p.Username
        });
        var templeResp = await client.PostAsync("https://templeosrs.com/api/add_group_member.php", templeBody, ct);
        if (!templeResp.IsSuccessStatusCode) return BadRequest($"Temple add failed ({(int)templeResp.StatusCode}).");

        if (womGroupId > 0 && !string.IsNullOrWhiteSpace(womVerificationCode))
        {
            if (!await review.IsCurrentAsync(db, ct)) return Conflict(ReviewCases.ChangedDuringRequest);
            var womBody = JsonSerializer.Serialize(new
            {
                verificationCode = womVerificationCode,
                members = new[] { new { username = p.Username, role = "member" } }
            });
            var womReq = new HttpRequestMessage(HttpMethod.Post, $"https://api.wiseoldman.net/v2/groups/{womGroupId}/members")
            {
                Content = new StringContent(womBody, Encoding.UTF8, "application/json")
            };
            var womResp = await client.SendAsync(womReq, ct);
            if (!womResp.IsSuccessStatusCode)
            {
                var alreadyInWom = await IsPlayerInWiseOldManGroupAsync(client, p.Username, womGroupId, ct);
                if (alreadyInWom is not true)
                {
                    return BadRequest(alreadyInWom is null
                        ? "WiseOldMan add failed and membership could not be verified."
                        : $"WiseOldMan add failed ({(int)womResp.StatusCode}).");
                }
            }
        }

        if (!await review.IsCurrentAsync(db, ct)) return Conflict(ReviewCases.ChangedDuringRequest);
        p.Status = PlayerStatus.ACTIVE;
        await CloseReviewLifecycleEventsResolvedByStatusAsync(p, review, User.FindFirstValue(ClaimTypes.Name) ?? "web-admin", ct);
        QueueTempleMissingDiscordUpdate(review, "add");
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return Ok(new { player = p.Username, action = "added_to_temple_and_wom" });
    }

    [HttpPost("players/{id:int}/temple-missing/remove-db")]
    public async Task<IActionResult> RemoveFromDb(int id, CancellationToken ct, [FromQuery] string? reviewVersion = null)
    {
        await using var tx = await ReviewCases.LockAsync(db, ct, id);
        var cases = await ReviewCases.ReadAsync(db, ct);
        var review = cases.Get(id);
        var p = await db.Players.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (p is null) return NotFound();
        if (review is null || !review.Matches(reviewVersion) || cases.IsControlled(review.Player) ||
            p.Username != review.Player.Username || p.Status != review.Player.Status ||
            !review.IsMissing || !review.TempleRequiredId.HasValue)
            return Conflict(ReviewCases.Stale);
        var womGroupId = config.GetValue<int?>("WiseOldMan:GroupId") ?? 0;
        var womVerificationCode = config["WiseOldMan:VerificationCode"] ?? "";
        if (womGroupId > 0 && !string.IsNullOrWhiteSpace(womVerificationCode))
        {
            var client = httpClientFactory.CreateClient();
            var womBody = JsonSerializer.Serialize(new
            {
                verificationCode = womVerificationCode,
                members = new[] { p.Username }
            });
            var womReq = new HttpRequestMessage(HttpMethod.Delete, $"https://api.wiseoldman.net/v2/groups/{womGroupId}/members")
            {
                Content = new StringContent(womBody, Encoding.UTF8, "application/json")
            };
            var womResp = await client.SendAsync(womReq, ct);
            if (!womResp.IsSuccessStatusCode)
            {
                var stillInWom = await IsPlayerInWiseOldManGroupAsync(client, p.Username, womGroupId, ct);
                if (stillInWom is not false)
                {
                    return BadRequest(stillInWom is null
                        ? "WiseOldMan remove failed and membership could not be verified."
                        : $"WiseOldMan remove failed ({(int)womResp.StatusCode}).");
                }
            }
        }

        if (!await review.IsCurrentAsync(db, ct)) return Conflict(ReviewCases.ChangedDuringRequest);
        QueueTempleMissingDiscordUpdate(review, "remove");

        // Keep the player row, snapshots, and lifecycle evidence as a tombstone.
        // A rename can be reported by WOM shortly after this action; deleting the
        // history here makes that delayed signal impossible to reconcile safely.
        p.Status = PlayerStatus.REMOVED_CONFIRMED;
        await CloseReviewLifecycleEventsResolvedByStatusAsync(
            p, review,
            User.FindFirstValue(ClaimTypes.Name) ?? "web-admin",
            ct);
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return Ok(new { player = p.Username, action = "removed_from_wom_and_tombstoned" });
    }

    [HttpPost("players/{id:int}/requeue-discord-card")]
    public async Task<IActionResult> RequeueDiscordCard(int id, CancellationToken ct, [FromQuery] string? reviewVersion = null)
    {
        var p = await db.Players.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (p is null) return NotFound();
        var cases = await ReviewCases.ReadAsync(db, ct);
        var review = cases.Get(id);
        if (review is null || !review.Matches(reviewVersion) || cases.IsControlled(review.Player))
            return Conflict(ReviewCases.Stale);
        var snapshot = await review.CapturePostsAsync(db, ct);

        var handledBy = User.FindFirstValue(ClaimTypes.Name) ?? "web-admin";
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = p.Id,
            EventType = "DISCORD_REVIEW_REQUEUE_REQUESTED",
            MetadataJson = JsonUtil.Serialize(new
            {
                Player = p.Username,
                PostsVersion = snapshot.Version,
                HandledBy = handledBy,
                Source = "web"
            }),
            Status = "OPEN",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(ct);
        return Ok(new { player = p.Username, action = "requeue_discord_card" });
    }

    [HttpPost("players/{id:int}/merge/confirm")]
    public async Task<IActionResult> ConfirmMergeSuggested(int id, CancellationToken ct, [FromQuery] string? reviewVersion = null)
    {
        var handledBy = User.FindFirstValue(ClaimTypes.Name) ?? "web-admin";
        var result = await mergeReviewService.ConfirmSuggestedAsync(id, handledBy, "web", ct, reviewVersion);
        if (!result.Success) return result.Stale ? Conflict(result.Message) : BadRequest(result.Message);
        return Ok(new { message = result.Message });
    }

    [HttpPost("players/{id:int}/merge/reassign")]
    public async Task<IActionResult> ReassignMerge(int id, [FromBody] MergeReassignRequest req, CancellationToken ct, [FromQuery] string? reviewVersion = null)
    {
        var handledBy = User.FindFirstValue(ClaimTypes.Name) ?? "web-admin";
        if (string.IsNullOrWhiteSpace(req.PreviousVersion)) return Conflict(ReviewCases.Stale);
        var result = await mergeReviewService.ReassignAsync(id, req.PreviousUsername ?? "", handledBy, "web", ct, reviewVersion, req.PreviousVersion);
        if (!result.Success) return result.Stale ? Conflict(result.Message) : BadRequest(result.Message);
        return Ok(new { message = result.Message });
    }

    [HttpPost("players/{id:int}/merge/manual")]
    public async Task<IActionResult> ManualMerge(int id, [FromBody] MergeReassignRequest req, CancellationToken ct, [FromQuery] string? reviewVersion = null)
    {
        var handledBy = User.FindFirstValue(ClaimTypes.Name) ?? "web-admin";
        if (string.IsNullOrWhiteSpace(reviewVersion)) return Conflict(ReviewCases.Stale);
        var result = await mergeReviewService.ManualReassignAsync(id, req.PreviousUsername ?? "", handledBy, "web-manual", ct, reviewVersion);
        if (!result.Success) return result.Stale ? Conflict(result.Message) : BadRequest(result.Message);
        return Ok(new { message = result.Message });
    }

    [HttpPost("players/{id:int}/merge/abort")]
    public async Task<IActionResult> AbortMerge(int id, CancellationToken ct, [FromQuery] string? reviewVersion = null)
    {
        var handledBy = User.FindFirstValue(ClaimTypes.Name) ?? "web-admin";
        var result = await mergeReviewService.AbortAsync(id, handledBy, "web", ct, reviewVersion);
        if (!result.Success) return result.Stale ? Conflict(result.Message) : BadRequest(result.Message);
        return Ok(new { message = result.Message });
    }

    private static async Task<bool?> IsPlayerInWiseOldManGroupAsync(HttpClient client, string username, int groupId, CancellationToken ct)
    {
        try
        {
            var csv = await client.GetStringAsync($"https://api.wiseoldman.net/v2/groups/{groupId}/csv", ct);
            var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (var i = 1; i < lines.Length; i++)
            {
                var firstField = lines[i].Split(',', 2)[0].Trim().Trim('"');
                if (string.Equals(firstField, username, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private void QueueDiscordMessageUpdate(int playerId, int candidateId, string action)
    {
        var handledBy = User.FindFirstValue(ClaimTypes.Name) ?? "web-admin";
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = playerId,
            EventType = "PROMOTION_DISCORD_ACTION_APPLIED",
            MetadataJson = JsonUtil.Serialize(new
            {
                CandidateId = candidateId,
                Action = action,
                HandledBy = handledBy,
                Source = "web"
            }),
            Status = "OPEN",
            CreatedAt = DateTimeOffset.UtcNow
        });
    }

    private void QueueTempleMissingDiscordUpdate(ReviewCase review, string action)
    {
        var handledBy = User.FindFirstValue(ClaimTypes.Name) ?? "web-admin";
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = review.Player.Id,
            EventType = "TEMPLE_MISSING_ACTION_APPLIED",
            MetadataJson = JsonUtil.Serialize(new
            {
                Player = review.Player.Username,
                RequiredEventId = review.TempleRequiredId,
                ReviewVersion = review.Version,
                Action = action,
                HandledBy = handledBy,
                Source = "web"
            }),
            Status = "OPEN",
            CreatedAt = DateTimeOffset.UtcNow
        });
    }

    private async Task CloseReviewLifecycleEventsResolvedByStatusAsync(Player player, ReviewCase review, string handledBy, CancellationToken ct)
    {
        var eventTypes = new List<string>
        {
            "DISCORD_MARK_RENAME_SUSPECT"
        };
        if (player.Status != PlayerStatus.NEW_PENDING_REVIEW)
        {
            eventTypes.Add("NEW_PLAYER");
        }
        if (player.Status != PlayerStatus.MERGE_SUGGESTED)
        {
            eventTypes.Add("MERGE_SUGGESTED");
            eventTypes.Add("MERGE_ACTION_REQUIRED");
        }
        else
        {
            await EnsureOpenMergeSuggestedEventAsync(player, handledBy, ct);
        }
        if (player.Status != PlayerStatus.MISSING_PENDING_REVIEW)
        {
            eventTypes.AddRange([
                "MISSING_IN_ROSTER",
                "TEMPLE_MISSING_ACTION_REQUIRED",
                "WOM_MISSING_ACTION_REQUIRED"
            ]);
        }
        if (player.Status == PlayerStatus.REMOVED_CONFIRMED)
        {
            var pending = await db.PromotionCandidates
                .Where(x => x.PlayerId == player.Id && x.Status == PromotionStatus.PENDING)
                .ToListAsync(ct);
            foreach (var candidate in pending) candidate.Status = PromotionStatus.DISMISSED;
            eventTypes.AddRange([
                "WOM_RANK_MISMATCH_REQUIRED",
                "WOM_RANK_MISMATCH_IGNORED"
            ]);
        }

        await CloseOpenLifecycleEventsAsync(review, ct, eventTypes.Distinct().ToArray());
    }

    private async Task EnsureOpenMergeSuggestedEventAsync(Player player, string handledBy, CancellationToken ct)
    {
        var hasOpenMerge = await db.LifecycleEvents.AnyAsync(x =>
            x.PlayerId == player.Id &&
            x.EventType == "MERGE_SUGGESTED" &&
            x.Status == "OPEN", ct);
        if (hasOpenMerge) return;

        // A newly authored manual review must be actionable immediately, not
        // depend on a later sync to create its missing companion.
        var metadata = JsonUtil.Serialize(new { player.Username, NewPlayerId = player.Id, Source = "web", HandledBy = handledBy });
        foreach (var eventType in new[] { "MERGE_SUGGESTED", "MERGE_ACTION_REQUIRED" })
        {
            db.LifecycleEvents.Add(new LifecycleEvent
            {
                PlayerId = player.Id,
                EventType = eventType,
                MetadataJson = metadata,
                Status = "OPEN",
                CreatedAt = DateTimeOffset.UtcNow
            });
        }
    }

    private async Task CloseOpenLifecycleEventsAsync(ReviewCase review, CancellationToken ct, params string[] eventTypes)
    {
        var events = await db.LifecycleEvents
            .Where(x => x.PlayerId == review.Player.Id && x.Status == "OPEN" && eventTypes.Contains(x.EventType) &&
                (review.EventIds.Contains(x.Id) ||
                 x.EventType == "WOM_RANK_MISMATCH_REQUIRED" || x.EventType == "WOM_RANK_MISMATCH_IGNORED"))
            .ToListAsync(ct);
        foreach (var ev in events)
        {
            ev.Status = "DONE";
        }
    }
}

public record SetStatusRequest(PlayerStatus Status);
public record ReviewQueueRowDto(
    int Id,
    string Username,
    string Status,
    string CurrentRank,
    string EligibleRank,
    DateTimeOffset LastSeen,
    string DiscordCardState,
    string? MergeMetadataJson,
    string? ReviewVersion,
    int? TempleRequiredId,
    int? WomRequiredId,
    int? MergeRequiredId);
public record MergeReassignRequest(string? PreviousUsername, string? PreviousVersion = null);
