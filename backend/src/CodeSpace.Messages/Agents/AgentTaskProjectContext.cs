namespace CodeSpace.Messages.Agents;

/// <summary>
/// 轻量项目与仓库上下文包，随派工载荷（<see cref="AgentTask"/>）一次性下发给执行端。
/// 所有字符串字段均经去空白处理，且 <see cref="ProjectDescription"/> 截断至
/// <see cref="MaxDescriptionLength"/> 字符；绝不携带凭据、令牌或整仓文件树。
/// </summary>
public sealed record AgentTaskProjectContext
{
    public const int MaxDescriptionLength = 500;
    public const string DeliveryModeCode = "Code";
    public const string DeliveryModeAnalysis = "Analysis";

    public Guid? ProjectId { get; init; }
    public string? ProjectSlug { get; init; }
    public string? ProjectName { get; init; }
    public string? ProjectDescription { get; init; }
    public string? RepositoryName { get; init; }
    public string? RepositoryFullPath { get; init; }
    public string? RepositoryWebUrl { get; init; }
    public string? DefaultBranch { get; init; }
    public string? SourceType { get; init; }
    public string? SourceId { get; init; }
    public string? SourceUrl { get; init; }

    /// <summary>"Code"（有仓库代码交付）或 "Analysis"（无仓库分析任务）。</summary>
    public required string DeliveryMode { get; init; }

    public static AgentTaskProjectContext Build(
        Guid? projectId = null,
        string? projectSlug = null,
        string? projectName = null,
        string? projectDescription = null,
        Guid? repositoryId = null,
        string? repositoryName = null,
        string? repositoryFullPath = null,
        string? repositoryWebUrl = null,
        string? defaultBranch = null,
        string? sourceType = null,
        string? sourceId = null,
        string? sourceUrl = null)
    {
        var hasRepository = repositoryId.HasValue && repositoryId.Value != Guid.Empty;
        var normalizedDescription = Normalize(projectDescription);
        if (normalizedDescription != null && normalizedDescription.Length > MaxDescriptionLength)
        {
            var truncateLength = char.IsHighSurrogate(normalizedDescription[MaxDescriptionLength - 1])
                ? MaxDescriptionLength - 1
                : MaxDescriptionLength;
            normalizedDescription = normalizedDescription[..truncateLength];
        }

        return new AgentTaskProjectContext
        {
            ProjectId = projectId.HasValue && projectId.Value != Guid.Empty ? projectId : null,
            ProjectSlug = Normalize(projectSlug),
            ProjectName = Normalize(projectName),
            ProjectDescription = normalizedDescription,
            RepositoryName = hasRepository ? Normalize(repositoryName) : null,
            RepositoryFullPath = hasRepository ? Normalize(repositoryFullPath) : null,
            RepositoryWebUrl = hasRepository ? Normalize(repositoryWebUrl) : null,
            DefaultBranch = hasRepository ? Normalize(defaultBranch) : null,
            SourceType = Normalize(sourceType),
            SourceId = Normalize(sourceId),
            SourceUrl = Normalize(sourceUrl),
            DeliveryMode = hasRepository ? DeliveryModeCode : DeliveryModeAnalysis
        };
    }

    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
