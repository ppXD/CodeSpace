using System.Text.Json;
using System.Text.Json.Serialization;
using CodeSpace.Messages.Commands.Boards;
using CodeSpace.Messages.Queries.Boards;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CodeSpace.Api.Controllers;

/// <summary>
/// Card detail, edit, archive, review-decision and live SSE timeline endpoints for the Web AI Board.
/// Manual card creation is served by <c>POST /api/boards/{boardId}/cards</c> (and
/// <c>…/cards/create-and-dispatch</c>); workflow nodes (<c>board.*</c>) retain their own entry points.
/// </summary>
[ApiController]
[Route("api/board-cards")]
public class BoardCardsController : ControllerBase
{
    private static readonly JsonSerializerOptions SseJson = CreateSseJsonOptions();

    private readonly IMediator _mediator;

    public BoardCardsController(IMediator mediator) { _mediator = mediator; }

    [HttpGet("{cardId:guid}")]
    public async Task<IActionResult> GetDetail([FromRoute] Guid cardId, CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(new GetBoardCardDetailQuery { CardId = cardId }, cancellationToken).ConfigureAwait(false);
        return result == null ? NotFound() : Ok(result);
    }

    [HttpPut("{cardId:guid}")]
    public async Task<IActionResult> Update(
        [FromRoute] Guid cardId,
        [FromBody] UpdateBoardCardCommand command,
        CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(command with { CardId = cardId }, cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }

    [HttpPost("{cardId:guid}/archive")]
    public async Task<IActionResult> Archive(
        [FromRoute] Guid cardId,
        [FromBody] ArchiveBoardCardCommand command,
        CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(command with { CardId = cardId }, cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }

    [HttpPost("{cardId:guid}/review/confirm")]
    public async Task<IActionResult> ConfirmReview(
        [FromRoute] Guid cardId,
        [FromBody] ConfirmBoardCardReviewCommand command,
        CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(command with { CardId = cardId }, cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }

    [HttpPost("{cardId:guid}/review/return")]
    public async Task<IActionResult> ReturnReview(
        [FromRoute] Guid cardId,
        [FromBody] ReturnBoardCardReviewCommand command,
        CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(command with { CardId = cardId }, cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }

    [HttpPost("{cardId:guid}/dispatch")]
    public async Task<IActionResult> Dispatch(
        [FromRoute] Guid cardId,
        [FromBody] DispatchBoardCardCommand command,
        CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(command with { CardId = cardId }, cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }

    [HttpPost("{cardId:guid}/dispatch/close")]
    public async Task<IActionResult> CloseDispatch(
        [FromRoute] Guid cardId,
        [FromBody] CloseBoardCardDispatchCommand command,
        CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(command with { CardId = cardId }, cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }

    [HttpPost("{cardId:guid}/open-pull-request")]
    public async Task<IActionResult> OpenPullRequest(
        [FromRoute] Guid cardId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] OpenBoardCardPullRequestCommand? command,
        CancellationToken cancellationToken)
    {
        var result = await _mediator.Send((command ?? new OpenBoardCardPullRequestCommand()) with { CardId = cardId }, cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }

    /// <summary>
    /// Live SSE tail of one card's append-only timeline (<c>board_card_event</c>) beyond <c>?after={sequence}</c>
    /// (or <c>Last-Event-ID</c>). Team-scoped before any header is written; returns 404 for foreign or missing
    /// cards. Immediately flushes an initial <c>: connected</c> comment frame so clients receive HTTP 200
    /// headers without waiting for the first idle keepalive, then emits <c>id:</c> (sequence), <c>event:</c>
    /// (eventType), <c>data:</c> (JSON BoardCardEventDto), and periodic <c>: keepalive</c> frames.
    /// </summary>
    [HttpGet("{cardId:guid}/events/stream")]
    public async Task<IActionResult> StreamEvents([FromRoute] Guid cardId, [FromQuery] long? after, CancellationToken cancellationToken)
    {
        var afterSequence = after ?? ParseLastEventId(Request.Headers["Last-Event-ID"].FirstOrDefault());
        if (afterSequence < 0) afterSequence = 0;

        var tail = await _mediator.Send(new StreamBoardCardEventsQuery { CardId = cardId, AfterSequence = afterSequence }, cancellationToken).ConfigureAwait(false);
        if (tail == null) return NotFound();

        Response.Headers.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";

        try
        {
            // Flush response headers immediately so clients opening an idle card drawer see HTTP 200
            // and enter Live state right away instead of waiting for the first keepalive interval.
            await Response.WriteAsync(": connected\n\n", cancellationToken).ConfigureAwait(false);
            await Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);

            await foreach (var ev in tail.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if (ev == null)
                {
                    await Response.WriteAsync(": keepalive\n\n", cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    var data = JsonSerializer.Serialize(ev, SseJson);
                    await Response.WriteAsync($"id: {ev.Sequence}\nevent: {ev.EventType}\ndata: {data}\n\n", cancellationToken).ConfigureAwait(false);
                }
                await Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal client disconnect (drawer closed / navigation).
        }
        catch (Exception ex) when (Response.HasStarted)
        {
            // Never let a mid-stream I/O or transient DB error escape to GlobalExceptionFilter after
            // SSE headers have already been flushed; log and close so the client can reconnect cleanly.
            if (!cancellationToken.IsCancellationRequested)
            {
                HttpContext.RequestServices?.GetService<ILogger<BoardCardsController>>()
                    ?.LogWarning(ex, "Board card SSE stream terminated mid-stream for card {CardId}", cardId);
            }
        }

        return new EmptyResult();
    }

    private static long ParseLastEventId(string? header) =>
        long.TryParse(header, out var parsed) && parsed > 0 ? parsed : 0;

    private static JsonSerializerOptions CreateSseJsonOptions()
    {
        var opts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        opts.Converters.Add(new JsonStringEnumConverter());
        return opts;
    }
}
