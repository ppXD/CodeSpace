using System.Text.Json;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Providers.Resilience;
using CodeSpace.Core.Services.PullRequests;
using CodeSpace.Messages.Commands.Boards;
using CodeSpace.Messages.Dtos.Providers;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Exceptions;
using CodeSpace.Messages.Failures;
using Microsoft.EntityFrameworkCore;

namespace CodeSpace.Core.Services.Boards;

/// <summary>
/// Server-managed, idempotent PR/MR opener for board cards. Reuses the repository's managed
/// credential via <see cref="IPullRequestService"/>, reuses an existing open PR for the same
/// <c>sourceBranch -&gt; targetBranch</c>, persists <see cref="BoardCard.PrUrl"/> and
/// <see cref="BoardCard.ProducedBranch"/>, and appends a <see cref="BoardCardEvent"/> timeline entry.
/// </summary>
public sealed class BoardPullRequestService : IBoardPullRequestService
{
    private const string BranchPrefix = "codespace/";
    private const int MaxBranchLength = 512;
    private const int PullRequestPageSize = 100;
    private const int MaxListPages = 5;
    private const string PullRequestOpenedEventType = "PullRequestOpened";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly CodeSpaceDbContext _db;
    private readonly IPullRequestService _pullRequests;

    public BoardPullRequestService(CodeSpaceDbContext db, IPullRequestService pullRequests)
    {
        _db = db;
        _pullRequests = pullRequests;
    }

    public async Task<OpenBoardCardPullRequestResult> OpenForCardAsync(
        OpenBoardCardPullRequestInput input,
        CancellationToken cancellationToken)
    {
        var card = await (
                from c in _db.BoardCard.AsNoTracking()
                join b in _db.Board.AsNoTracking() on c.BoardId equals b.Id
                join g in _db.BoardGroup.AsNoTracking() on b.GroupId equals g.Id
                where c.Id == input.CardId
                      && c.TeamId == input.TeamId
                      && c.DeletedDate == null
                      && b.DeletedDate == null
                      && g.DeletedDate == null
                select c)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false)
            ?? throw BoardException.NotFound("未找到看板卡片。");

        if (card.ArchivedAt.HasValue)
            throw BoardException.Conflict("已归档卡片不能创建 PR。");

        if (!card.RepositoryId.HasValue)
            throw BoardException.Invalid("卡片未绑定代码仓库，无法创建 PR。");

        var repository = await _db.Repository.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == card.RepositoryId.Value && r.TeamId == input.TeamId && r.DeletedDate == null, cancellationToken)
            .ConfigureAwait(false)
            ?? throw BoardException.NotFound("卡片关联的代码仓库不存在或已删除。");

        var sourceBranch = ValidateSourceBranch(input.SourceBranch);
        var targetBranch = ValidateTargetBranch(input.TargetBranch, repository.DefaultBranch);

        if (string.Equals(sourceBranch, targetBranch, StringComparison.Ordinal))
            throw BoardException.Invalid($"sourceBranch 不能与目标分支 {targetBranch} 相同。");

        var title = input.Title?.Trim();
        if (string.IsNullOrEmpty(title))
            throw BoardException.Invalid("PR 标题不能为空。");

        var actorLabel = string.IsNullOrWhiteSpace(input.ActorLabel)
            ? (input.ActorUserId.HasValue ? "user" : "system")
            : input.ActorLabel.Trim();

        RemotePullRequest pr;
        bool reused;
        try
        {
            var comparison = await _pullRequests.CompareBranchesAsync(
                    repository.Id,
                    input.TeamId,
                    targetBranch,
                    sourceBranch,
                    cancellationToken)
                .ConfigureAwait(false);

            if (!comparison.SourceBranchExists)
                throw BoardException.Invalid($"远端仓库中尚不存在分支 {sourceBranch}，请先将代码提交并推送到远端后再创建 PR。");
            if (!comparison.TargetBranchExists)
                throw BoardException.Invalid($"远端仓库中不存在目标分支 {targetBranch}，请检查目标分支名称后重试。");
            if (comparison.AheadBy <= 0)
                throw BoardException.Invalid($"远端分支 {sourceBranch} 相对目标分支 {targetBranch} 没有任何新提交，无法创建空 PR。");
            if (comparison.ChangedFilesCount == 0)
                throw BoardException.Invalid($"远端分支 {sourceBranch} 相对目标分支 {targetBranch} 没有有效文件变更，无法创建空 PR。");

            var existing = await FindExistingOpenPrAsync(
                    repository.Id,
                    input.TeamId,
                    sourceBranch,
                    targetBranch,
                    cancellationToken)
                .ConfigureAwait(false);

            if (existing != null)
            {
                pr = existing;
                reused = true;
            }
            else
            {
                // Always pass null actorUserId so IPullRequestService uses the repository's managed credential.
                pr = await _pullRequests.OpenPullRequestAsync(
                        repository.Id,
                        input.TeamId,
                        new OpenPullRequestInput
                        {
                            Title = title,
                            SourceBranch = sourceBranch,
                            TargetBranch = targetBranch,
                            Body = input.Body,
                            Draft = input.Draft ?? false,
                        },
                        actorUserId: null,
                        cancellationToken)
                    .ConfigureAwait(false);
                reused = false;
            }
        }
        catch (Exception ex) when (
            ex is ProviderInsufficientScopeException
                or ProviderApiException
                or ProviderRateLimitedException
                or ProviderBaseUrlRedirectsException
                or ProviderEndpointUnreachableException
                or ProviderPlanRequirementException
                or HttpRequestException
                or InvalidOperationException
            || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw MapProviderException(ex, sourceBranch, targetBranch);
        }

        var prUrl = BoardInputRules.OptionalHttpUrl(pr.WebUrl, "prUrl")
            ?? throw new BoardException(FailureKind.Unavailable, FailureCodes.ProviderError, "代码托管平台未返回有效的 PR URL。");

        // Re-load the card after external HTTP calls so concurrent updates don't trip xmin optimistic concurrency.
        var trackedCard = await (
                from c in _db.BoardCard
                join b in _db.Board on c.BoardId equals b.Id
                join g in _db.BoardGroup on b.GroupId equals g.Id
                where c.Id == input.CardId
                      && c.TeamId == input.TeamId
                      && c.DeletedDate == null
                      && b.DeletedDate == null
                      && g.DeletedDate == null
                select c)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false)
            ?? throw BoardException.NotFound("未找到看板卡片。");

        if (trackedCard.ArchivedAt.HasValue)
            throw BoardException.Conflict("已归档卡片不能创建 PR。");

        var now = DateTimeOffset.UtcNow;
        trackedCard.PrUrl = prUrl;
        trackedCard.ProducedBranch = sourceBranch;
        trackedCard.LastModifiedDate = now;

        var actorNameSnapshot = actorLabel.Length > BoardInputRules.AgentNameMaxLength
            ? actorLabel[..BoardInputRules.AgentNameMaxLength]
            : actorLabel;

        _db.BoardCardEvent.Add(new BoardCardEvent
        {
            Id = Guid.NewGuid(),
            TeamId = input.TeamId,
            CardId = trackedCard.Id,
            EventType = PullRequestOpenedEventType,
            ActorType = input.ActorUserId.HasValue ? BoardEventActorType.User : BoardEventActorType.System,
            ActorId = input.ActorUserId,
            ActorNameSnapshot = actorNameSnapshot,
            BodyMd = reused
                ? $"已复用现有 PR #{pr.Number}（{sourceBranch} → {targetBranch}）：{prUrl}"
                : $"已创建 PR #{pr.Number}（{sourceBranch} → {targetBranch}）：{prUrl}",
            PayloadJson = JsonSerializer.Serialize(new
            {
                source = actorLabel,
                number = pr.Number,
                prUrl,
                sourceBranch,
                targetBranch,
                reused,
            }, JsonOptions),
            CreatedDate = now,
        });

        await _db.SaveBoardChangesAsync(cancellationToken).ConfigureAwait(false);

        return new OpenBoardCardPullRequestResult
        {
            PrUrl = prUrl,
            Number = pr.Number,
            SourceBranch = sourceBranch,
            TargetBranch = targetBranch,
            Reused = reused,
        };
    }

    private async Task<RemotePullRequest?> FindExistingOpenPrAsync(
        Guid repositoryId,
        Guid teamId,
        string sourceBranch,
        string targetBranch,
        CancellationToken cancellationToken)
    {
        for (var page = 1; page <= MaxListPages; page++)
        {
            var openPrs = await _pullRequests.ListAsync(
                    repositoryId,
                    teamId,
                    PullRequestState.Open,
                    page,
                    PullRequestPageSize,
                    cancellationToken)
                .ConfigureAwait(false);

            var match = openPrs.FirstOrDefault(pr =>
                pr.State == PullRequestState.Open
                && string.Equals(pr.SourceBranch, sourceBranch, StringComparison.Ordinal)
                && string.Equals(pr.TargetBranch, targetBranch, StringComparison.Ordinal));
            if (match != null)
                return match;

            if (openPrs.Count < PullRequestPageSize)
                break;
        }

        return null;
    }

    private static string ValidateSourceBranch(string? raw)
    {
        var branch = raw?.Trim() ?? string.Empty;
        if (branch.Length == 0)
            throw BoardException.Invalid("sourceBranch 不能为空。");
        if (branch.Length > MaxBranchLength)
            throw BoardException.Invalid($"sourceBranch 长度不能超过 {MaxBranchLength} 个字符。");
        if (branch.Any(char.IsWhiteSpace))
            throw BoardException.Invalid("sourceBranch 不能包含空白字符。");
        if (!branch.StartsWith(BranchPrefix, StringComparison.Ordinal) || branch.Length == BranchPrefix.Length)
            throw BoardException.Invalid($"sourceBranch 必须以 {BranchPrefix} 开头。");
        return branch;
    }

    private static string ValidateTargetBranch(string? raw, string? defaultBranch)
    {
        var branch = string.IsNullOrWhiteSpace(raw) ? defaultBranch?.Trim() : raw.Trim();
        if (string.IsNullOrEmpty(branch))
            throw BoardException.Invalid("仓库缺少默认分支，请显式指定 targetBranch。");
        if (branch.Length > MaxBranchLength)
            throw BoardException.Invalid($"targetBranch 长度不能超过 {MaxBranchLength} 个字符。");
        if (branch.Any(char.IsWhiteSpace))
            throw BoardException.Invalid("targetBranch 不能包含空白字符。");
        return branch;
    }

    private static BoardException MapProviderException(Exception ex, string sourceBranch, string targetBranch) => ex switch
    {
        ProviderInsufficientScopeException scopeEx => new BoardException(
            FailureKind.Unprocessable,
            FailureCodes.OAuthInsufficientScope,
            $"仓库凭据缺少创建 PR 所需的权限范围（{string.Join(", ", scopeEx.MissingScopes)}），请在仓库或连接设置中重新授权并补齐写权限后重试。"),
        ProviderApiException apiEx when apiEx.StatusCode == 403 => new BoardException(
            FailureKind.Forbidden,
            FailureCodes.ProviderUnauthorized,
            $"代码托管平台拒绝访问或创建 PR（HTTP 403），请确认仓库凭据具备写权限且分支允许创建 PR：{apiEx.ProviderMessage}"),
        ProviderApiException apiEx when apiEx.StatusCode == 401 => new BoardException(
            FailureKind.Unprocessable,
            FailureCodes.ProviderUnauthorized,
            $"仓库凭据认证失败（HTTP 401），请重新连接或更新凭据后重试：{apiEx.ProviderMessage}"),
        ProviderApiException apiEx when apiEx.StatusCode == 404 => new BoardException(
            FailureKind.NotFound,
            FailureCodes.NotFound,
            $"未找到仓库或分支（HTTP 404），请确认分支 {sourceBranch} 与 {targetBranch} 已推送到远端：{apiEx.ProviderMessage}"),
        ProviderApiException apiEx when apiEx.StatusCode == 429 => new BoardException(
            FailureKind.Unavailable,
            FailureCodes.ProviderError,
            $"代码托管平台触发限流（HTTP 429），请稍后重试：{apiEx.ProviderMessage}"),
        ProviderApiException apiEx when apiEx.StatusCode is >= 400 and < 500 => new BoardException(
            FailureKind.Unprocessable,
            FailureCodes.ProviderError,
            $"代码托管平台拒绝创建 PR（HTTP {apiEx.StatusCode}）：{apiEx.ProviderMessage}"),
        ProviderApiException apiEx => new BoardException(
            FailureKind.Unavailable,
            FailureCodes.ProviderError,
            $"代码托管平台暂时不可用（HTTP {apiEx.StatusCode}）：{apiEx.ProviderMessage}"),
        ProviderRateLimitedException => new BoardException(
            FailureKind.Exhausted,
            FailureCodes.RateLimited,
            "代码托管平台请求过于频繁（触发本地限流），请稍后重试。"),
        ProviderBaseUrlRedirectsException redirectEx => new BoardException(
            FailureKind.Unavailable,
            FailureCodes.ProviderError,
            $"代码托管平台地址发生跨域重定向，无法创建 PR，请检查连接配置：{redirectEx.Message}"),
        ProviderEndpointUnreachableException unreachableEx => new BoardException(
            FailureKind.Unavailable,
            FailureCodes.ProviderError,
            $"无法连接代码托管平台，请检查网络或服务地址后重试：{unreachableEx.Message}"),
        ProviderPlanRequirementException planEx => new BoardException(
            FailureKind.Unprocessable,
            FailureCodes.ProviderError,
            $"代码托管平台当前套餐不支持此操作：{planEx.Message}"),
        HttpRequestException httpEx => new BoardException(
            FailureKind.Unavailable,
            FailureCodes.ProviderError,
            $"请求代码托管平台网络失败，请稍后重试：{httpEx.Message}"),
        TaskCanceledException => new BoardException(
            FailureKind.Unavailable,
            FailureCodes.ProviderError,
            "请求代码托管平台超时，请稍后重试。"),
        InvalidOperationException invalidEx when invalidEx.Message.Contains("no bound credential", StringComparison.OrdinalIgnoreCase) =>
            BoardException.Invalid($"仓库尚未绑定有效凭据，请先在仓库设置中绑定凭据后重试：{invalidEx.Message}"),
        InvalidOperationException invalidEx =>
            BoardException.Invalid($"无法为仓库创建 PR：{invalidEx.Message}"),
        _ => new BoardException(FailureKind.Unavailable, FailureCodes.ProviderError, "创建 PR 失败，请稍后重试。"),
    };
}
