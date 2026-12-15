using CodeSpace.Messages.Authorization;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Dtos.AgentInstances;
using CodeSpace.Messages.Mediation;

namespace CodeSpace.Messages.Commands.Agents;

public sealed record SubmitAgentInstanceTrialCommand(Guid Id, Guid RepositoryId, Guid RequestId)
    : ICommand<AgentInstanceTrialResult>, IRequireTeamPermission, IRequireRepositoryAccess
{
    public string RequiredPermission => TeamPermissions.AgentsWrite;
}
