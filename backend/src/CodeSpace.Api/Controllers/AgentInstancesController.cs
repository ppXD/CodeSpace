using CodeSpace.Messages.Commands.Agents;
using CodeSpace.Messages.Queries.Agents;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace CodeSpace.Api.Controllers;

[ApiController]
[Route("api/agent-instances")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AgentInstancesController(IMediator mediator) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] ListAgentInstancesQuery query, CancellationToken ct) =>
        Ok(await mediator.Send(query, ct));

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct) => Ok(await mediator.Send(new GetAgentInstanceQuery(id), ct));

    [HttpGet("{id:guid}/runs")]
    public async Task<IActionResult> Runs(Guid id, [FromQuery] string? cursor, CancellationToken ct) =>
        Ok(await mediator.Send(new ListAgentInstanceRunsQuery(id, cursor), ct));

    [HttpGet("{id:guid}/board-tasks")]
    public async Task<IActionResult> BoardTasks(Guid id, [FromQuery] Guid? boardId, [FromQuery] string? cursor,
        [FromQuery] int? limit, CancellationToken ct) =>
        Ok(await mediator.Send(new ListAgentInstanceBoardTasksQuery(id, boardId, cursor, limit), ct));

    public sealed record RotateInput(long Version);
    public sealed record LabelsInput(long Version, IReadOnlyList<string> Labels);
    public sealed record GrantsInput(long Version, IReadOnlyList<Guid> RepositoryIds);

    [HttpPost("bindings")]
    public async Task<IActionResult> Register([FromBody] RegisterAgentInstanceCommand command, CancellationToken ct) =>
        Ok(await mediator.Send(command, ct));

    [HttpPost("{id:guid}/credentials/rotate")]
    public async Task<IActionResult> Rotate(Guid id, [FromBody] RotateInput body, CancellationToken ct) =>
        Ok(await mediator.Send(new RotateAgentInstanceCredentialCommand(id, body.Version), ct));

    [HttpPut("{id:guid}/labels")]
    public async Task<IActionResult> Labels(Guid id, [FromBody] LabelsInput body, CancellationToken ct) =>
        Ok(await mediator.Send(new ReplaceAgentInstanceLabelsCommand(id, body.Version, body.Labels), ct));

    [HttpPut("{id:guid}/repository-grants")]
    public async Task<IActionResult> Grants(Guid id, [FromBody] GrantsInput body, CancellationToken ct) =>
        Ok(await mediator.Send(new ReplaceAgentInstanceGrantsCommand(id, body.Version, body.RepositoryIds), ct));

    public sealed record StateInput(long Version, string? PauseReason = null, bool? AutoAcceptEnabled = null, string? Model = null,
        string? DisplayName = null, string? Description = null, string? HostDeviceKey = null,
        bool? RequireLabelMatch = null, CodeSpace.Messages.Dtos.AgentInstances.AgentInstanceCapabilitiesSummary? CapabilitiesSummary = null,
        int? MaxConcurrentRuns = null, string? DispatchScope = null);
    public sealed record TrialInput(string? Prompt = null, Guid? RequestId = null);

    [HttpPatch("{id:guid}/settings")]
    public async Task<IActionResult> Settings(Guid id, [FromBody] StateInput body, CancellationToken ct) =>
        Ok(await mediator.Send(new ChangeAgentInstanceStateCommand(id, body.Version, "settings",
            AutoAcceptEnabled: body.AutoAcceptEnabled, Model: body.Model,
            DisplayName: body.DisplayName, Description: body.Description, HostDeviceKey: body.HostDeviceKey,
            RequireLabelMatch: body.RequireLabelMatch, CapabilitiesSummary: body.CapabilitiesSummary,
            MaxConcurrentRuns: body.MaxConcurrentRuns, DispatchScope: body.DispatchScope), ct));

    [HttpPost("{id:guid}/trials")]
    public async Task<IActionResult> SubmitTrial(Guid id, [FromBody] TrialInput? body, CancellationToken ct) =>
        Ok(await mediator.Send(new SubmitAgentInstanceTrialCommand(id, body?.Prompt, body?.RequestId), ct));

    public sealed record ForceReleaseInput(string Reason);

    [HttpPost("{id:guid}/runs/{agentRunId:guid}/cancel")]
    public async Task<IActionResult> CancelRun(Guid id, Guid agentRunId, CancellationToken ct) =>
        Ok(await mediator.Send(new RequestAgentRunCancelCommand(id, agentRunId), ct));

    [HttpPost("{id:guid}/runs/{agentRunId:guid}/force-release")]
    public async Task<IActionResult> ForceReleaseRun(Guid id, Guid agentRunId, [FromBody] ForceReleaseInput body,
        CancellationToken ct) =>
        Ok(await mediator.Send(new ForceReleaseAgentRunCommand(id, agentRunId, body.Reason), ct));

    [HttpPost("{id:guid}/{operation:regex(^(pause|resume|revoke)$)}")]
    public async Task<IActionResult> Change(Guid id, string operation, [FromBody] StateInput body, CancellationToken ct) =>
        Ok(await mediator.Send(new ChangeAgentInstanceStateCommand(id, body.Version, operation, body.PauseReason), ct));
}
