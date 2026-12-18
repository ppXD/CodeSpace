using CodeSpace.Messages.Commands.Boards;
using Hangfire;
using MediatR;

namespace CodeSpace.Core.Jobs.RecurringJobs;

/// <summary>
/// Every minute, dispatches <see cref="ReapExpiredBoardLeasesCommand"/> to reclaim expired AI Board
/// card leases and return stranded InProgress cards back to the PendingDispatch queue.
/// </summary>
public sealed class BoardLeaseReaperRecurringJob : IRecurringJob
{
    private readonly IMediator _mediator;

    public BoardLeaseReaperRecurringJob(IMediator mediator)
    {
        _mediator = mediator;
    }

    public string JobId => nameof(BoardLeaseReaperRecurringJob);
    public string CronExpression => Cron.Minutely();

    public async Task Execute() => await _mediator.Send(new ReapExpiredBoardLeasesCommand()).ConfigureAwait(false);
}
