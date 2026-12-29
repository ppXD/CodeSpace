using Autofac;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Messages.Agents;
using Microsoft.EntityFrameworkCore;
using States = CodeSpace.Messages.Agents.AgentDispatchStates;

namespace CodeSpace.Core.Services.Agents.Dispatch;

public sealed partial class AgentDispatchService
{
    private const string PullRequestBranchPrefix = "codespace/";
    private const int MaxPullRequestBranchLength = 512;

    public async Task<OpenPullRequestResult> OpenPullRequestAsync(
        AuthenticatedAgentInstance instance,
        OpenPullRequestCommand command,
        CancellationToken cancellationToken = default)
    {
        if (!instance.CanMaintainLease)
            return new OpenPullRequestResult("Stale");

        // Do not hold a FOR UPDATE lock while calling external GitHub/GitLab APIs.
        await using var scope = owner.BeginLifetimeScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var dispatch = await db.AgentRunDispatch.AsNoTracking()
            .SingleOrDefaultAsync(
                row => row.TeamId == instance.TeamId && row.AgentRunId == command.AgentRunId,
                cancellationToken);
        if (dispatch == null)
            return new OpenPullRequestResult("Stale");

        var now = db.Database.IsRelational()
            ? await NowAsync(db, cancellationToken)
            : DateTimeOffset.UtcNow;

        if (dispatch.TeamId != instance.TeamId
            || dispatch.AgentInstanceId != instance.AgentInstanceId
            || dispatch.LeaseId != command.LeaseId
            || dispatch.LeaseGeneration != command.LeaseGeneration
            || dispatch.DispatchState is not (States.Leased or States.StartGranted or States.Started)
            || dispatch.LeaseExpiresAt is not { } expiresAt
            || expiresAt <= now)
        {
            return new OpenPullRequestResult("Stale");
        }

        if (dispatch.SourceKind != AgentDispatchSourceKinds.BoardCard || dispatch.SourceId == Guid.Empty)
            return new OpenPullRequestResult("Ineligible");

        var sourceBranch = command.SourceBranch?.Trim() ?? string.Empty;
        var title = command.Title?.Trim() ?? string.Empty;
        if (title.Length == 0
            || sourceBranch.Length <= PullRequestBranchPrefix.Length
            || sourceBranch.Length > MaxPullRequestBranchLength
            || !sourceBranch.StartsWith(PullRequestBranchPrefix, StringComparison.Ordinal)
            || sourceBranch.Any(char.IsWhiteSpace))
        {
            return new OpenPullRequestResult("Invalid");
        }

        var pullRequests = scope.Resolve<IBoardPullRequestService>();
        try
        {
            var opened = await pullRequests.OpenForCardAsync(new OpenBoardCardPullRequestInput
            {
                TeamId = dispatch.TeamId,
                CardId = dispatch.SourceId,
                SourceBranch = sourceBranch,
                TargetBranch = command.TargetBranch,
                Title = title,
                Body = command.Body,
                Draft = command.Draft,
                ActorUserId = null,
                ActorLabel = $"agent:{instance.AgentInstanceId:N}",
            }, cancellationToken);

            return new OpenPullRequestResult(
                Error: null,
                PrUrl: opened.PrUrl,
                Number: opened.Number,
                Reused: opened.Reused,
                TargetBranch: opened.TargetBranch);
        }
        catch (BoardException ex)
        {
            return new OpenPullRequestResult(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return new OpenPullRequestResult(ex.Message);
        }
    }
}
