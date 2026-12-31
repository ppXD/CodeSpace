using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Commands.Agents;
using CodeSpace.Messages.Dtos.AgentInstances;
using CodeSpace.Messages.Queries.Agents;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace CodeSpace.Api.Controllers;

[ApiController]
[Route("api/agent-pools")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AgentPoolsController(IMediator mediator) : ControllerBase
{
    public sealed record UpdateInput(
        long Version,
        string? Name = null,
        string? Description = null,
        string? RoutingStrategy = null,
        BoardDispatchSelector? DefaultSelector = null);

    public sealed record ReplaceMembersInput(
        long Version,
        IReadOnlyList<AgentPoolMemberInput> Members);

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct) =>
        Ok(await mediator.Send(new ListAgentPoolsQuery(), ct));

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct) =>
        Ok(await mediator.Send(new GetAgentPoolQuery(id), ct));

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateAgentPoolCommand command, CancellationToken ct)
    {
        var result = await mediator.Send(command, ct);
        return Created($"/api/agent-pools/{result.Id}", result);
    }

    [HttpPatch("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateInput body, CancellationToken ct) =>
        Ok(await mediator.Send(new UpdateAgentPoolCommand
        {
            Id = id,
            Version = body.Version,
            Name = body.Name,
            Description = body.Description,
            RoutingStrategy = body.RoutingStrategy,
            DefaultSelector = body.DefaultSelector,
        }, ct));

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        await mediator.Send(new DeleteAgentPoolCommand(id), ct);
        return NoContent();
    }

    [HttpPut("{id:guid}/members")]
    public async Task<IActionResult> ReplaceMembers(Guid id, [FromBody] ReplaceMembersInput body, CancellationToken ct) =>
        Ok(await mediator.Send(new ReplaceAgentPoolMembersCommand(id, body.Version, body.Members), ct));
}
