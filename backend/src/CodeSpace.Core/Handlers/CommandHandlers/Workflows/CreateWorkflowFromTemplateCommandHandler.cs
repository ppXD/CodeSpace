using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Identity;
using CodeSpace.Core.Services.Workflows;
using CodeSpace.Core.Services.Workflows.Templates;
using CodeSpace.Messages.Commands.Workflows;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CodeSpace.Core.Handlers.CommandHandlers.Workflows;

public sealed class CreateWorkflowFromTemplateCommandHandler : IRequestHandler<CreateWorkflowFromTemplateCommand, CreateWorkflowFromTemplateResult>
{
    private readonly WorkflowTemplateInstantiator _instantiator;
    private readonly IWorkflowService _workflowService;
    private readonly ICurrentTeam _currentTeam;
    private readonly CodeSpaceDbContext _db;

    public CreateWorkflowFromTemplateCommandHandler(
        WorkflowTemplateInstantiator instantiator,
        IWorkflowService workflowService,
        ICurrentTeam currentTeam,
        CodeSpaceDbContext db)
    {
        _instantiator = instantiator;
        _workflowService = workflowService;
        _currentTeam = currentTeam;
        _db = db;
    }

    public async Task<CreateWorkflowFromTemplateResult> Handle(CreateWorkflowFromTemplateCommand request, CancellationToken cancellationToken)
    {
        var teamId = _currentTeam.Id!.Value;
        var instance = _instantiator.Build(new WorkflowTemplateRequest
        {
            TemplateId = request.TemplateId,
            Name = request.Name,
            SourceMode = request.SourceMode,
            BoardId = request.BoardId,
            ProjectId = request.ProjectId,
            RepositoryId = request.RepositoryId,
            DispatchMode = request.DispatchMode,
            AssigneeUserId = request.AssigneeUserId,
            TargetAgentInstanceId = request.TargetAgentInstanceId,
            AgentDefinitionId = request.AgentDefinitionId,
            BindSourceUrl = request.BindSourceUrl,
            EnableOnCreate = request.EnableOnCreate,
        });

        await ValidateResourceOwnershipAsync(
            teamId,
            request.BoardId,
            request.ProjectId,
            request.RepositoryId,
            request.AssigneeUserId,
            request.TargetAgentInstanceId,
            request.AgentDefinitionId,
            cancellationToken).ConfigureAwait(false);

        var workflowId = await _workflowService.CreateAsync(
            teamId,
            instance.Name,
            instance.Description,
            instance.Definition,
            instance.Activations,
            instance.Enabled,
            cancellationToken).ConfigureAwait(false);

        var created = await _workflowService.GetAsync(workflowId, teamId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Created workflow {workflowId} could not be reloaded.");

        return new CreateWorkflowFromTemplateResult
        {
            Id = created.Id,
            Slug = created.Slug,
            Name = created.Name,
            Enabled = created.Enabled,
            ExternalTriggerSamplePayload = instance.ExternalTriggerSamplePayload,
        };
    }

    private async Task ValidateResourceOwnershipAsync(
        Guid teamId,
        Guid? boardId,
        Guid? projectId,
        Guid? repositoryId,
        Guid? assigneeUserId,
        Guid? targetAgentInstanceId,
        Guid? agentDefinitionId,
        CancellationToken cancellationToken)
    {
        if (boardId.HasValue && boardId.Value != Guid.Empty)
        {
            var boardExists = await _db.Board.AsNoTracking()
                .AnyAsync(b => b.Id == boardId.Value
                    && b.TeamId == teamId
                    && b.DeletedDate == null
                    && _db.BoardGroup.Any(g => g.Id == b.GroupId && g.TeamId == teamId && g.DeletedDate == null),
                    cancellationToken)
                .ConfigureAwait(false);
            if (!boardExists)
                throw new WorkflowTemplateValidationException($"Board '{boardId.Value}' was not found in the current team.");
        }

        var hasProject = projectId.HasValue && projectId.Value != Guid.Empty;
        if (hasProject)
        {
            var projectExists = await _db.Project.AsNoTracking()
                .AnyAsync(p => p.Id == projectId!.Value && p.TeamId == teamId && p.DeletedDate == null, cancellationToken)
                .ConfigureAwait(false);
            if (!projectExists)
                throw new WorkflowTemplateValidationException($"Project '{projectId!.Value}' was not found in the current team.");
        }

        var hasRepository = repositoryId.HasValue && repositoryId.Value != Guid.Empty;
        if (hasRepository)
        {
            var repositoryExists = await _db.Repository.AsNoTracking()
                .AnyAsync(r => r.Id == repositoryId!.Value && r.TeamId == teamId && r.DeletedDate == null, cancellationToken)
                .ConfigureAwait(false);
            if (!repositoryExists)
                throw new WorkflowTemplateValidationException($"Repository '{repositoryId!.Value}' was not found in the current team.");
        }

        if (hasProject && hasRepository)
        {
            var linkExists = await _db.ProjectRepository.AsNoTracking()
                .AnyAsync(pr => pr.ProjectId == projectId!.Value
                    && pr.RepositoryId == repositoryId!.Value
                    && pr.TeamId == teamId
                    && pr.DeletedDate == null,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!linkExists)
                throw new WorkflowTemplateValidationException($"Repository '{repositoryId!.Value}' is not linked to project '{projectId!.Value}' in the current team.");
        }

        if (assigneeUserId.HasValue && assigneeUserId.Value != Guid.Empty)
        {
            var memberExists = await _db.TeamMembership.AsNoTracking()
                .AnyAsync(m => m.TeamId == teamId && m.UserId == assigneeUserId.Value, cancellationToken)
                .ConfigureAwait(false);
            if (!memberExists)
                throw new WorkflowTemplateValidationException($"Assignee user '{assigneeUserId.Value}' is not a member of the current team.");
        }

        if (targetAgentInstanceId.HasValue && targetAgentInstanceId.Value != Guid.Empty)
        {
            var instanceExists = await _db.AgentInstance.AsNoTracking()
                .AnyAsync(i => i.Id == targetAgentInstanceId.Value
                    && i.TeamId == teamId
                    && i.LifecycleStatus != "Revoked",
                    cancellationToken)
                .ConfigureAwait(false);
            if (!instanceExists)
                throw new WorkflowTemplateValidationException($"Agent instance '{targetAgentInstanceId.Value}' was not found or has been revoked in the current team.");
        }

        if (agentDefinitionId.HasValue && agentDefinitionId.Value != Guid.Empty)
        {
            var definitionExists = await _db.AgentDefinition.AsNoTracking()
                .AnyAsync(d => d.Id == agentDefinitionId.Value
                    && d.TeamId == teamId
                    && d.DeletedDate == null,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!definitionExists)
                throw new WorkflowTemplateValidationException($"Agent definition '{agentDefinitionId.Value}' was not found in the current team.");
        }
    }
}
