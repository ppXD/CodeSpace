using CodeSpace.Api.Http;
using CodeSpace.Messages.Commands.Boards;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Queries.Boards;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace CodeSpace.Api.Controllers;

[ApiController]
[Route("api/boards")]
public class BoardsController : ControllerBase
{
    private readonly IMediator _mediator;

    public BoardsController(IMediator mediator) { _mediator = mediator; }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] Guid? groupId, CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(new ListBoardsQuery { GroupId = groupId }, cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }

    [HttpPut("{boardId:guid}")]
    public async Task<IActionResult> Update([FromRoute] Guid boardId, [FromBody] UpdateBoardCommand command, CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(command with { BoardId = boardId }, cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }

    [HttpDelete("{boardId:guid}")]
    public async Task<IActionResult> Delete([FromRoute] Guid boardId, CancellationToken cancellationToken)
    {
        await _mediator.Send(new DeleteBoardCommand { BoardId = boardId }, cancellationToken).ConfigureAwait(false);
        return NoContent();
    }

    [HttpGet("{boardId:guid}/cards")]
    public async Task<IActionResult> ListCards(
        [FromRoute] Guid boardId,
        [FromQuery] BoardCardStatus? status,
        [FromQuery] string? sourceId,
        [FromQuery] string? prUrl,
        [FromQuery] string? label,
        [FromQuery] string[]? labels,
        [FromQuery] string? labelMatch,
        [FromQuery] string? q,
        [FromQuery] bool includeArchived,
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken cancellationToken)
    {
        var page = await _mediator.Send(new ListBoardCardsPageQuery
        {
            BoardId = boardId,
            Status = status,
            SourceId = sourceId,
            PrUrl = prUrl,
            Labels = MergeLabels(label, labels),
            MatchAnyLabel = ParseLabelMatch(labelMatch),
            Search = q,
            IncludeArchived = includeArchived,
            Cursor = cursor,
            Limit = limit ?? CodeSpace.Core.Services.Boards.BoardInputRules.MaxCardPageSize,
        }, cancellationToken).ConfigureAwait(false);

        Response.Headers[BoardCardsHttpHeaders.HasMore] = page.HasMore ? "true" : "false";
        if (page.NextCursor != null)
            Response.Headers[BoardCardsHttpHeaders.NextCursor] = page.NextCursor;

        return Ok(page.Items);
    }

    [HttpGet("{boardId:guid}/cards/page")]
    public async Task<IActionResult> ListCardsPage(
        [FromRoute] Guid boardId,
        [FromQuery] BoardCardStatus? status,
        [FromQuery] string? sourceId,
        [FromQuery] string? prUrl,
        [FromQuery] string? label,
        [FromQuery] string[]? labels,
        [FromQuery] string? labelMatch,
        [FromQuery] string? q,
        [FromQuery] bool includeArchived,
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken cancellationToken)
    {
        var page = await _mediator.Send(new ListBoardCardsPageQuery
        {
            BoardId = boardId,
            Status = status,
            SourceId = sourceId,
            PrUrl = prUrl,
            Labels = MergeLabels(label, labels),
            MatchAnyLabel = ParseLabelMatch(labelMatch),
            Search = q,
            IncludeArchived = includeArchived,
            Cursor = cursor,
            Limit = limit,
        }, cancellationToken).ConfigureAwait(false);
        return Ok(page);
    }

    [HttpPost("{boardId:guid}/cards")]
    public async Task<IActionResult> CreateCard(
        [FromRoute] Guid boardId,
        [FromBody] CreateBoardCardCommand command,
        CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(command with { BoardId = boardId }, cancellationToken).ConfigureAwait(false);
        return Created($"/api/board-cards/{result.Id}", result);
    }

    [HttpPost("{boardId:guid}/cards/create-and-dispatch")]
    public async Task<IActionResult> CreateAndDispatchCard(
        [FromRoute] Guid boardId,
        [FromBody] CreateAndDispatchBoardCardCommand command,
        CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(command with { BoardId = boardId }, cancellationToken).ConfigureAwait(false);
        return Created($"/api/board-cards/{result.Card.Id}", result);
    }

    private static bool ParseLabelMatch(string? labelMatch)
    {
        if (string.IsNullOrWhiteSpace(labelMatch) || string.Equals(labelMatch.Trim(), "all", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.Equals(labelMatch.Trim(), "any", StringComparison.OrdinalIgnoreCase))
            return true;
        throw CodeSpace.Core.Services.Boards.BoardException.Invalid("labelMatch must be 'all' or 'any'.");
    }

    private static IReadOnlyList<string>? MergeLabels(string? single, string[]? multiple)
    {
        if (string.IsNullOrWhiteSpace(single) && (multiple == null || multiple.Length == 0))
            return null;
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(single)) list.Add(single);
        if (multiple != null)
        {
            foreach (var item in multiple)
            {
                if (!string.IsNullOrWhiteSpace(item)) list.Add(item);
            }
        }
        return list.Count > 0 ? list : null;
    }
}
