using CodeSpace.Core.Authorization;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Identity;
using CodeSpace.Messages.Authorization;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Dtos.AgentInstances;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Failures;
using Microsoft.EntityFrameworkCore;

namespace CodeSpace.Core.Services.Agents.Instances;

public abstract class AgentInstanceException(string message) : Exception(message), IFailure
{
    public abstract string Code { get; }
    public FailureKind Kind => AgentInstanceErrorCodes.KindFor(Code);
    public static AgentInstanceException Missing() => new MissingException();
    public static AgentInstanceException Invalid() => new InvalidInputException();
    public static AgentInstanceException Denied() => new AccessDeniedException();
    public static AgentInstanceException LoginRequired() => new LoginRequiredException();
    public static AgentInstanceException VersionConflict() => new VersionConflictException();
    public static AgentInstanceException IdempotencyConflict() => new IdempotencyConflictException();
    public static AgentInstanceException Conflict(string message = "当前执行端状态不允许该操作。") =>
        new StateConflictException(message);

    private sealed class MissingException() : AgentInstanceException("资源不存在。")
    {
        public override string Code => FailureCodes.NotFound;
    }

    private sealed class InvalidInputException() : AgentInstanceException("执行端参数无效。")
    {
        public override string Code => FailureCodes.InvalidRequest;
    }

    private sealed class AccessDeniedException() : AgentInstanceException("没有此执行端的操作权限。")
    {
        public override string Code => FailureCodes.Forbidden;
    }

    private sealed class LoginRequiredException() : AgentInstanceException("请先登录。")
    {
        public override string Code => FailureCodes.Unauthorized;
    }

    private sealed class VersionConflictException() : AgentInstanceException("执行端已更新，请刷新后重试。")
    {
        public override string Code => AgentInstanceErrorCodes.VersionConflict;
    }

    private sealed class IdempotencyConflictException() : AgentInstanceException("请求标识已用于其他试运行。")
    {
        public override string Code => AgentInstanceErrorCodes.IdempotencyConflict;
    }

    private sealed class StateConflictException(string message) : AgentInstanceException(message)
    {
        public override string Code => AgentInstanceErrorCodes.StateConflict;
    }
}

public sealed class AgentInstanceAccess(CodeSpaceDbContext db, ICurrentTeam team, ICurrentUser user,
    TeamMembershipResolver membership) : IScopedDependency
{
    public Guid TeamId => team.Id ?? throw AgentInstanceException.Missing();
    public Guid UserId => user.Id ?? throw AgentInstanceException.LoginRequired();

    public async Task<TeamRole> RoleAsync(CancellationToken ct)
    {
        // 全局管理员会绕过成员关系解析，仍需校验团队和用户状态。
        if (!await db.User.AnyAsync(u => u.Id == UserId && u.DeletedDate == null && u.DeactivatedAt == null && !u.IsBot
            && db.Team.Any(t => t.Id == TeamId && t.DeletedDate == null), ct))
            throw AgentInstanceException.Denied();
        return await membership.ResolveRoleAsync(TeamId, ct);
    }

    public async Task RequireWriterAsync(CancellationToken ct)
    {
        if (!TeamPermissionMatrix.IsGranted(await RoleAsync(ct), TeamPermissions.AgentsWrite))
            throw AgentInstanceException.Denied();
    }

    internal static Task<AgentInstance?> LockAsync(CodeSpaceDbContext db, Guid teamId, Guid id, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction == null) throw new InvalidOperationException("执行端写入需要事务。");
        return db.AgentInstance.FromSql($"SELECT * FROM agent_instance WHERE team_id = {teamId} AND id = {id} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
    }

    public async Task<AgentInstance> RequireOwnedAsync(Guid id, CancellationToken ct)
    {
        await RequireWriterAsync(ct);
        var item = await LockAsync(db, TeamId, id, ct) ?? throw AgentInstanceException.Missing();
        if (item.OwnerUserId != UserId) throw AgentInstanceException.Denied();
        return item;
    }

    public static void EnsureMutable(AgentInstance item, long version)
    {
        if (item.Version != version) throw AgentInstanceException.VersionConflict();
        if (item.LifecycleStatus == "Revoked") throw AgentInstanceException.Conflict();
    }

    public IReadOnlyList<string> GetAllowedActions(AgentInstance item, TeamRole role, bool hasUnsettledDispatch, bool online)
    {
        if (item.TeamId != TeamId || item.OwnerUserId != UserId || item.LifecycleStatus == "Revoked"
            || !TeamPermissionMatrix.IsGranted(role, TeamPermissions.AgentsWrite)) return [];
        var actions = new List<string> { "labels", "repository-grants", "settings", "revoke",
            item.LifecycleStatus == "Active" ? "pause" : "resume" };
        if (!hasUnsettledDispatch) actions.Add("rotate");
        if (online && item.LifecycleStatus == "Active") actions.Add("trial");
        return actions;
    }
}
