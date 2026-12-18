using CodeSpace.Messages.Commands.Boards;
using CodeSpace.Messages.Queries.Boards;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace CodeSpace.Api.Controllers;

[ApiController]
[Route("api/board-groups")]
public class BoardGroupsController : ControllerBase
{
    private readonly IMediator _mediator;

    public BoardGroupsController(IMediator mediator) { _mediator = mediator; }

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(new ListBoardGroupsQuery(), cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }

    [HttpGet("{idOrSlug}")]
    public async Task<IActionResult> Get([FromRoute] string idOrSlug, CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(new GetBoardGroupByRefQuery { IdOrSlug = idOrSlug }, cancellationToken).ConfigureAwait(false);
        return result == null ? NotFound() : Ok(result);
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateBoardGroupCommand command, CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(command, cancellationToken).ConfigureAwait(false);
        return CreatedAtAction(nameof(Get), new { idOrSlug = result.Slug }, result);
    }

    [HttpPut("{groupId:guid}")]
    public async Task<IActionResult> Update([FromRoute] Guid groupId, [FromBody] UpdateBoardGroupCommand command, CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(command with { GroupId = groupId }, cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }

    [HttpDelete("{groupId:guid}")]
    public async Task<IActionResult> Delete([FromRoute] Guid groupId, CancellationToken cancellationToken)
    {
        await _mediator.Send(new DeleteBoardGroupCommand { GroupId = groupId }, cancellationToken).ConfigureAwait(false);
        return NoContent();
    }

    [HttpPost("{groupId:guid}/boards")]
    public async Task<IActionResult> CreateBoard([FromRoute] Guid groupId, [FromBody] CreateBoardCommand command, CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(command with { GroupId = groupId }, cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }

    [HttpPut("{groupId:guid}/boards/order")]
    public async Task<IActionResult> ReorderBoards([FromRoute] Guid groupId, [FromBody] ReorderBoardsCommand command, CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(command with { GroupId = groupId }, cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }
}
