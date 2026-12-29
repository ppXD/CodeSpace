using System.Text.Json;
using CodeSpace.Messages.Authorization;
using CodeSpace.Messages.Mediation;

namespace CodeSpace.Messages.Queries.Workflows;

/// <summary>
/// Returns the backend-managed catalog of preset workflow templates so web UI, plugins, and MCP tools
/// share a single validator-checked source of truth.
/// </summary>
public sealed record ListWorkflowTemplatesQuery : IQuery<IReadOnlyList<WorkflowTemplateDto>>, IRequireAuthenticatedUser
{
}

public sealed record WorkflowTemplateDto
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public bool RequiresSetup { get; init; }
    public IReadOnlyList<string> SourceModes { get; init; } = Array.Empty<string>();
    public bool DefaultEnabled { get; init; }
    public required JsonElement ConfigSchema { get; init; }
}
