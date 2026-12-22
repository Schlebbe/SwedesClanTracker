using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Api.Controllers;

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/promotions/wom-attempts")]
public sealed class WomAttemptsController(PromotionWomRecovery recovery) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct) => Ok(await recovery.ListAsync(ct));

    [HttpPost("{id:int}/reconcile")]
    public async Task<IActionResult> Reconcile(int id, [FromBody] ReconcileWomRequest request, CancellationToken ct)
    {
        if (!request.ConfirmObservation || string.IsNullOrWhiteSpace(request.ReviewVersion))
            return BadRequest("Confirm the exact attempt and supply its current reviewVersion.");
        var actor = User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(actor)) return Forbid();
        var result = await recovery.ReconcileAsync(id, request.ReviewVersion, actor, ct);
        return result.Reconciled ? Ok(result) : StatusCode(result.Retryable ? 503 : 409, result);
    }
}

public sealed record ReconcileWomRequest(string? ReviewVersion, bool ConfirmObservation);
