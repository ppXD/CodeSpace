using System.Text.Json;
using CodeSpace.Messages.Authorization;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Mediation;

namespace CodeSpace.Messages.Commands.Workflows;

/// <summary>
/// Instantiates a preset workflow template into a persisted team workflow after passing
/// <c>DefinitionValidator</c> and deriving trigger activations from the template's trigger node.
/// </summary>
public sealed record CreateWorkflowFromTemplateCommand : ICommand<CreateWorkflowFromTemplateResult>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.WorkflowsWrite;

    public required string TemplateId { get; init; }
    public string? Name { get; init; }
    public string? SourceMode { get; init; }
    public Guid? BoardId { get; init; }
    public Guid? ProjectId { get; init; }
    public Guid? RepositoryId { get; init; }
    public string? DispatchMode { get; init; }
    public Guid? AssigneeUserId { get; init; }
    public Guid? TargetAgentInstanceId { get; init; }
    public Guid? AgentDefinitionId { get; init; }
    public bool BindSourceUrl { get; init; }
    public bool? EnableOnCreate { get; init; }
}

public sealed record CreateWorkflowFromTemplateResult
{
    public required Guid Id { get; init; }
    public required string Slug { get; init; }
    public required string Name { get; init; }
    public required bool Enabled { get; init; }
    public JsonElement? ExternalTriggerSamplePayload { get; init; }
}
