using System.Text.Json;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Agents;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Dtos.AgentInstances;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Queries.Agents;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CodeSpace.Core.Handlers.QueryHandlers.Agents;

public sealed class AgentInstanceQueryHandlers(AgentInstanceProjection projection, AgentInstanceAccess access, CodeSpaceDbContext db,
    BoardDispatchLifecycleService boardDispatches)
    : IRequestHandler<GetAgentInstanceQuery, AgentInstanceDto>,
      IRequestHandler<ListAgentInstancesQuery, AgentInstancePage<AgentInstanceDto>>,
      IRequestHandler<ListAgentInstanceRunsQuery, AgentInstancePage<AgentInstanceRunDto>>,
      IRequestHandler<ListAgentInstanceBoardTasksQuery, AgentInstanceBoardTaskPage>
{
    public Task<AgentInstanceDto> Handle(GetAgentInstanceQuery request, CancellationToken ct) => projection.GetAsync(request.Id, ct);
    public Task<AgentInstancePage<AgentInstanceDto>> Handle(ListAgentInstancesQuery request, CancellationToken ct) =>
        projection.PageAsync(request, null, ct);

    public async Task<AgentInstanceBoardTaskPage> Handle(ListAgentInstanceBoardTasksQuery request, CancellationToken ct)
    {
        var team = access.TeamId;
        var user = access.UserId;
        await access.RoleAsync(ct);
        var instance = await db.AgentInstance.AsNoTracking().SingleOrDefaultAsync(row =>
            row.TeamId == team && row.Id == request.Id, ct);
        if (instance == null || instance.OwnerUserId != user || instance.LifecycleStatus == "Revoked")
            throw AgentInstanceException.Missing();
        var limit = request.Limit ?? 200;
        if (limit is < 1 or > 500) throw AgentInstanceException.Invalid();
        return await boardDispatches.ListBoardTasksAsync(instance, request.BoardId, request.Cursor, limit, ct);
    }

    private sealed record NameSnapshot(string? DisplayName);

    public async Task<AgentInstancePage<AgentInstanceRunDto>> Handle(ListAgentInstanceRunsQuery request, CancellationToken ct)
    {
        var team = access.TeamId;
        var role = await access.RoleAsync(ct);
        var instance = await db.AgentInstance.AsNoTracking().SingleOrDefaultAsync(i => i.Id == request.Id && i.TeamId == team, ct)
            ?? throw AgentInstanceException.Missing();
        if (instance.OwnerUserId != access.UserId && role is not (TeamRole.Owner or TeamRole.Admin)) throw AgentInstanceException.Denied();
        var runs = db.AgentRun.AsNoTracking().Where(r => r.TeamId == team && r.AgentInstanceId == request.Id);
        if (request.Cursor != null)
        {
            var (when, key) = InstanceCursor.Parse(request.Cursor);
            runs = runs.Where(r => r.CreatedDate < when || r.CreatedDate == when && r.Id.CompareTo(key) > 0);
        }
        var query = from r in runs join d in db.AgentRunDispatch on r.Id equals d.AgentRunId
            where d.TeamId == team && d.AgentInstanceId == request.Id
            orderby r.CreatedDate descending, r.Id
            select new { r.Id, r.CreatedDate, r.AgentInstanceSnapshotJson, r.AgentHostType, r.Harness, r.Status, r.TaskJson,
                d.DispatchState, d.SourceKind };
        var result = new List<AgentInstanceRunDto>();
        string? next = null;
        // 按批次验证运行时仓库仍属于当前团队。不可见记录不占页数。
        var batch = await query.Take(InstanceCursor.Size + 1).ToListAsync(ct);
        while (batch.Count > 0)
        {
            var mapped = batch.Select(r => new { Row = r, Repo = JsonSerializer.Deserialize<AgentTask>(r.TaskJson, AgentJson.Options)?.RepositoryId }).ToArray();
            var repositories = mapped.Where(x => x.Repo.HasValue).Select(x => x.Repo!.Value).Distinct().ToArray();
            var allowed = await db.Repository.Where(r => r.TeamId == team && r.DeletedDate == null && repositories.Contains(r.Id))
                .Select(r => r.Id).ToListAsync(ct);
            foreach (var entry in mapped)
            {
                if (entry.Repo is Guid repo && !allowed.Contains(repo)) continue;
                if (result.Count == InstanceCursor.Size)
                {
                    next = InstanceCursor.Format(result[^1].CreatedAt, result[^1].AgentRunId);
                    break;
                }
                var r = entry.Row;
                var name = r.AgentInstanceSnapshotJson is { } json
                    ? JsonSerializer.Deserialize<NameSnapshot>(json, AgentJson.Options)?.DisplayName : null;
                if (string.IsNullOrWhiteSpace(name)) name = r.AgentHostType == AgentHostTypes.Cloud ? "云端执行端" : "执行端";
                result.Add(new(r.Id, r.CreatedDate, name, r.AgentHostType, r.Harness, r.Status, r.DispatchState, r.SourceKind, []));
            }
            if (next != null || batch.Count <= InstanceCursor.Size) break;
            var last = batch[^1];
            batch = await query.Where(r => r.CreatedDate < last.CreatedDate || r.CreatedDate == last.CreatedDate && r.Id.CompareTo(last.Id) > 0)
                .Take(InstanceCursor.Size + 1).ToListAsync(ct);
        }
        if (result.Count == 0) return new([], next);
        var ids = result.Select(r => r.AgentRunId).ToArray();
        var events = (await db.AgentRunDispatchEvent.Where(e => ids.Contains(e.AgentRunId)).OrderBy(e => e.EventSeq)
            .Select(e => new { e.AgentRunId, e.EventSeq, e.EventKind, e.CreatedAt, e.PayloadJson }).ToListAsync(ct))
            .ToLookup(e => e.AgentRunId, e => new AgentInstanceRunEventDto(e.EventSeq, e.EventKind, e.CreatedAt, ExtractEventMessage(e.PayloadJson)));
        return new(result.Select(r => r with { Events = events[r.AgentRunId].ToArray() }).ToArray(), next);
    }

    private static string? ExtractEventMessage(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            return TryGetString(doc.RootElement, "progress", "message")
                ?? TryGetString(doc.RootElement, "result", "summary")
                ?? TryGetString(doc.RootElement, "result", "reason")
                ?? TryGetString(doc.RootElement, "message")
                ?? TryGetString(doc.RootElement, "summary")
                ?? TryGetString(doc.RootElement, "reason");
        }
        catch (JsonException) { }
        return null;
    }

    private static string? TryGetString(JsonElement root, string key)
    {
        if (!root.TryGetProperty(key, out var prop) || prop.ValueKind != JsonValueKind.String) return null;
        var text = prop.GetString()?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static string? TryGetString(JsonElement root, string parentKey, string childKey) =>
        root.TryGetProperty(parentKey, out var parent) && parent.ValueKind == JsonValueKind.Object
            ? TryGetString(parent, childKey)
            : null;
}
