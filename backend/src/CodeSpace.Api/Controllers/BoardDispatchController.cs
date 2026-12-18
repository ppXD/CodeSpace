using CodeSpace.Messages.Commands.Boards;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace CodeSpace.Api.Controllers;

/// <summary>
/// Remote lease-dispatch API consumed by the CodeSpace local plugin running multiple user agents.
/// Authenticated via standard Bearer JWT + <c>X-Team-Id</c> header.
/// </summary>
[ApiController]
[Route("api/board-dispatch")]
public class BoardDispatchController : ControllerBase
{
    private readonly IMediator _mediator;

    public BoardDispatchController(IMediator mediator) { _mediator = mediator; }

    [HttpPost("lease")]
    public async Task<IActionResult> ClaimLease([FromBody] ClaimBoardCardLeaseCommand command, CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(command, cancellationToken).ConfigureAwait(false);
        return result == null ? NoContent() : Ok(result);
    }

    [HttpPost("leases/{leaseId:guid}/heartbeat")]
    public async Task<IActionResult> Heartbeat([FromRoute] Guid leaseId, [FromBody] HeartbeatBoardCardLeaseCommand command, CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(command with { LeaseId = leaseId }, cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }

    [HttpPost("leases/{leaseId:guid}/release")]
    public async Task<IActionResult> Release([FromRoute] Guid leaseId, [FromBody] ReleaseBoardCardLeaseCommand command, CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(command with { LeaseId = leaseId }, cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }

    [HttpPost("leases/{leaseId:guid}/deliver")]
    public async Task<IActionResult> Deliver([FromRoute] Guid leaseId, [FromBody] DeliverBoardCardLeaseCommand command, CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(command with { LeaseId = leaseId }, cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }

    [HttpPost("leases/{leaseId:guid}/progress")]
    public async Task<IActionResult> ReportProgress([FromRoute] Guid leaseId, [FromBody] ReportBoardCardProgressCommand command, CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(command with { LeaseId = leaseId }, cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }
}
