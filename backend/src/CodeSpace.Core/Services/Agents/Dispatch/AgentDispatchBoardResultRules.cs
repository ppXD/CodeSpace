using System.Text;
using System.Text.Json;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Messages.Enums;

namespace CodeSpace.Core.Services.Agents.Dispatch;

/// <summary>首次看板结算的结果校验：保留缺省 prUrl 兼容，并核对仓库及 PR/MR 路径。</summary>
internal static class AgentDispatchBoardResultRules
{
    private const int UrlMaxLength = 2048;

    public static bool TryValidateFirstCompletion(AgentRunStatus status, JsonElement result,
        Repository? repository = null, Guid? expectedRepositoryId = null)
    {
        if (result.ValueKind != JsonValueKind.Object) return false;
        // 新回报不能包含歧义字段，避免 JSONB 持久化后丢弃重复键或改变读取顺序。
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in result.EnumerateObject())
            if (!names.Add(property.Name)) return false;
        if (!HasRequiredSummary(result)) return false;
        if (!TryReadOutcome(result, out var outcome)) return false;
        if (outcome != null && !OutcomeMatches(status, outcome)) return false;
        return HasValidPrUrl(result, repository, expectedRepositoryId);
    }

    internal static bool TryGetPropertyIgnoreCase(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.TryGetProperty(propertyName, out value)) return true;
        foreach (var property in element.EnumerateObject())
        {
            if (!string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase)) continue;
            value = property.Value;
            return true;
        }
        value = default;
        return false;
    }

    private static bool HasRequiredSummary(JsonElement result)
    {
        if (!result.TryGetProperty("summary", out var value) || value.ValueKind != JsonValueKind.String)
            return false;
        return !string.IsNullOrWhiteSpace(value.GetString());
    }

    private static bool TryReadOutcome(JsonElement result, out string? outcome)
    {
        outcome = null;
        if (!TryGetPropertyIgnoreCase(result, "outcome", out var value) || value.ValueKind == JsonValueKind.Null)
            return true;
        if (value.ValueKind != JsonValueKind.String) return false;
        var text = value.GetString()?.Trim();
        if (string.IsNullOrEmpty(text)) return true;
        outcome = text.ToLowerInvariant();
        return outcome is "completed" or "blocked" or "needs_input";
    }

    private static bool OutcomeMatches(AgentRunStatus status, string outcome) =>
        status switch
        {
            AgentRunStatus.Succeeded => outcome == "completed",
            AgentRunStatus.Failed => outcome is "blocked" or "needs_input",
            _ => false
        };

    private static bool HasValidPrUrl(JsonElement result, Repository? repository, Guid? expectedRepositoryId)
    {
        if (!TryGetPropertyIgnoreCase(result, "prUrl", out var value) || value.ValueKind == JsonValueKind.Null)
            return true;
        if (value.ValueKind != JsonValueKind.String) return false;
        var text = value.GetString();
        if (string.IsNullOrWhiteSpace(text)) return true;
        var trimmed = text.Trim();
        if (trimmed.Length > UrlMaxLength || Encoding.UTF8.GetByteCount(trimmed) > UrlMaxLength)
            return false;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(uri.UserInfo))
            return false;
        if (expectedRepositoryId == null && repository == null)
            return HasCanonicalPullRequestPath(uri);
        return repository != null
            && repository.Id == expectedRepositoryId
            && MatchesRepositoryAndPullRequest(uri, repository);
    }

    private static bool HasCanonicalPullRequestPath(Uri candidate)
    {
        var segments = candidate.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length < 4) return false;
        if (segments[^2] == "pull")
            return IsPositiveDecimal(segments[^1]);
        return segments.Length >= 5
            && segments[^3] == "-"
            && segments[^2] == "merge_requests"
            && IsPositiveDecimal(segments[^1]);
    }

    private static bool MatchesRepositoryAndPullRequest(Uri candidate, Repository repository)
    {
        var expected = RepositoryUri(repository);
        if (expected == null
            || !string.Equals(candidate.IdnHost, expected.IdnHost, StringComparison.OrdinalIgnoreCase))
            return false;

        var repositorySegments = expected.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var candidateSegments = candidate.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (repositorySegments.Length == 0
            || !candidateSegments.Take(repositorySegments.Length)
                .SequenceEqual(repositorySegments, StringComparer.OrdinalIgnoreCase))
            return false;

        var kind = repository.ProviderInstance.Provider;
        var marker = repositorySegments.Length;
        switch (kind)
        {
            case ProviderKind.GitHub:
                return candidateSegments.Length == marker + 2
                    && string.Equals(candidateSegments[marker], "pull", StringComparison.Ordinal)
                    && IsPositiveDecimal(candidateSegments[marker + 1]);
            case ProviderKind.GitLab:
                if (candidateSegments.Length != marker + 3
                    || !string.Equals(candidateSegments[marker], "-", StringComparison.Ordinal))
                    return false;
                marker++;
                return string.Equals(candidateSegments[marker], "merge_requests", StringComparison.Ordinal)
                    && IsPositiveDecimal(candidateSegments[marker + 1]);
            default:
                return false;
        }
    }

    private static Uri? RepositoryUri(Repository repository)
    {
        if (!Uri.TryCreate(repository.WebUrl?.Trim(), UriKind.Absolute, out var web)
            || (web.Scheme != Uri.UriSchemeHttp && web.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(web.UserInfo)
            || !string.IsNullOrEmpty(web.Query)
            || !string.IsNullOrEmpty(web.Fragment))
            return null;

        var webPath = web.AbsolutePath.TrimEnd('/');
        var fullPath = repository.FullPath?.Trim().Trim('/');
        var path = string.IsNullOrEmpty(fullPath)
            ? webPath
            : webPath.EndsWith("/" + fullPath, StringComparison.OrdinalIgnoreCase)
                ? webPath
                : "/" + fullPath;
        return new UriBuilder(web)
        {
            Path = path,
            Query = string.Empty,
            Fragment = string.Empty
        }.Uri;
    }

    private static bool IsPositiveDecimal(string value)
    {
        if (value.Length == 0 || value[0] == '0') return false;
        foreach (var character in value)
        {
            if (character is < '0' or > '9') return false;
        }
        return true;
    }

}
