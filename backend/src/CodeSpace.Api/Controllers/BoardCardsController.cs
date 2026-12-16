using CodeSpace.Messages.Queries.Boards;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace CodeSpace.Api.Controllers;

/// <summary>
/// Read-only card detail endpoint for the Web AI Board.
/// Card creation, updates, comments, archive/restore and status transitions are governed
/// strictly by workflow nodes (<c>board.*</c>) and the local-agent lease API (<c>/api/board-dispatch/*</c>).
/// </summary>
[ApiController]
[Route("api/board-cards")]
public class BoardCardsController : ControllerBase
{
    private readonly IMediator _mediator;

    public BoardCardsController(IMediator mediator) { _mediator = mediator; }

    [HttpGet("{cardId:guid}")]
    public async Task<IActionResult> GetDetail([FromRoute] Guid cardId, CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(new GetBoardCardDetailQuery { CardId = cardId }, cancellationToken).ConfigureAwait(false);
        return result == null ? NotFound() : Ok(result);
    }
}
