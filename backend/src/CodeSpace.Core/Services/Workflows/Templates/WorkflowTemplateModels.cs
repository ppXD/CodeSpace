using System.Text.Json;
using CodeSpace.Messages.Commands.Workflows;
using CodeSpace.Messages.Dtos.Workflows;
using CodeSpace.Messages.Failures;

namespace CodeSpace.Core.Services.Workflows.Templates;

public sealed record WorkflowTemplateRequest
{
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

public sealed record WorkflowTemplateBuildOutput
{
    public required WorkflowDefinition Definition { get; init; }
    public JsonElement? ExternalTriggerSamplePayload { get; init; }
}

public sealed record WorkflowTemplateDescriptor
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public bool RequiresSetup { get; init; }
    public IReadOnlyList<string> SourceModes { get; init; } = Array.Empty<string>();
    public bool DefaultEnabled { get; init; }
    public required JsonElement ConfigSchema { get; init; }
    public required Func<WorkflowTemplateRequest, WorkflowTemplateBuildOutput> Build { get; init; }
}

public sealed record WorkflowTemplateInstance
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required bool Enabled { get; init; }
    public required WorkflowDefinition Definition { get; init; }
    public required IReadOnlyList<WorkflowActivationInput> Activations { get; init; }
    public JsonElement? ExternalTriggerSamplePayload { get; init; }
}

public sealed class WorkflowTemplateValidationException : Exception, IFailure
{
    public FailureKind Kind => FailureKind.Invalid;
    public string Code => FailureCodes.InvalidRequest;
    public IReadOnlyDictionary<string, object?>? Details => null;

    public WorkflowTemplateValidationException(string message) : base(message)
    {
    }
}
