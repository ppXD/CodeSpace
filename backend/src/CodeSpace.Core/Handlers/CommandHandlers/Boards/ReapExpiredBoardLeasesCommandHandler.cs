using CodeSpace.Core.Services.Boards;
using CodeSpace.Messages.Commands.Boards;
using MediatR;

namespace CodeSpace.Core.Handlers.CommandHandlers.Boards;

public sealed class ReapExpiredBoardLeasesCommandHandler : IRequestHandler<ReapExpiredBoardLeasesCommand, ReapExpiredBoardLeasesResponse>
{
    private readonly IBoardDispatchService _dispatchService;

    public ReapExpiredBoardLeasesCommandHandler(IBoardDispatchService dispatchService)
    {
        _dispatchService = dispatchService;
    }

    public async Task<ReapExpiredBoardLeasesResponse> Handle(ReapExpiredBoardLeasesCommand request, CancellationToken cancellationToken)
    {
        var reaped = await _dispatchService.ReapExpiredLeasesAsync(cancellationToken).ConfigureAwait(false);
        return new ReapExpiredBoardLeasesResponse { Reaped = reaped };
    }
}
