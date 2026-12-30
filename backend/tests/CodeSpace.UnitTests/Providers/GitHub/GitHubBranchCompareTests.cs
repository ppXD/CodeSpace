using System.Text.Json;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Providers;
using CodeSpace.Core.Services.Providers.Auth;
using CodeSpace.Core.Services.Providers.Errors;
using CodeSpace.Core.Services.Providers.Events;
using CodeSpace.Core.Services.Providers.GitHub;
using CodeSpace.Core.Services.Providers.Resilience;
using CodeSpace.IntegrationTests.Webhooks;
using CodeSpace.Messages.Dtos.Providers;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Exceptions;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using static CodeSpace.IntegrationTests.Webhooks.StubProviderHost;

namespace CodeSpace.UnitTests.Providers.GitHub;

[Trait("Category", "Unit")]
public sealed class GitHubBranchCompareTests : IDisposable
{
    private readonly StubProviderHost _github = new();

    public void Dispose() => _github.Dispose();

    [Fact]
    public async Task Returns_ahead_commits_and_changed_files_when_branch_exists()
    {
        const string branchPath = "/repos/acme/api/branches/codespace/run-1";
        string? capturedComparePath = null;
        _github.Answer("GET", branchPath, _ => new StubReply(200, """{"name":"codespace/run-1","commit":{"sha":"abc123"}}"""));
        _github.Answer("GET", "/repos/acme/api/compare/", req =>
        {
            capturedComparePath = req.PathAndQuery;
            return new StubReply(200, JsonSerializer.Serialize(new
            {
                status = "ahead",
                ahead_by = 2,
                behind_by = 0,
                total_commits = 2,
                commits = Array.Empty<object>(),
                files = new[] { new { filename = "README.md", status = "modified", additions = 1, deletions = 0, changes = 1 } },
            }));
        });

        var result = await Provider().CompareBranchesAsync(Context(), Repository, "main", "codespace/run-1", CancellationToken.None);

        result.SourceBranchExists.ShouldBeTrue();
        result.TargetBranchExists.ShouldBeTrue();
        result.AheadBy.ShouldBe(2);
        result.ChangedFilesCount.ShouldBe(1);
        capturedComparePath.ShouldNotBeNull();
        capturedComparePath.ShouldContain("main...");
        capturedComparePath.ShouldContain("run-1");
    }

    [Fact]
    public async Task Returns_source_missing_without_calling_compare_when_branch_is_404()
    {
        _github.Answer("GET", "/repos/acme/api/branches/", _ => new StubReply(404, """{"message":"Branch not found"}"""));

        var result = await Provider().CompareBranchesAsync(Context(), Repository, "main", "codespace/missing", CancellationToken.None);

        result.SourceBranchExists.ShouldBeFalse();
        result.TargetBranchExists.ShouldBeTrue();
        result.AheadBy.ShouldBe(0);
        _github.Sent("GET", "/repos/acme/api/compare/").ShouldBe(0);
    }

    [Fact]
    public async Task Returns_target_missing_when_compare_is_404()
    {
        _github.Answer("GET", "/repos/acme/api/branches/", _ => new StubReply(200, """{"name":"codespace/run-1","commit":{"sha":"abc123"}}"""));
        _github.Answer("GET", "/repos/acme/api/compare/", _ => new StubReply(404, """{"message":"Not Found"}"""));

        var result = await Provider().CompareBranchesAsync(Context(), Repository, "missing-base", "codespace/run-1", CancellationToken.None);

        result.SourceBranchExists.ShouldBeTrue();
        result.TargetBranchExists.ShouldBeFalse();
        result.AheadBy.ShouldBe(0);
    }

    [Fact]
    public async Task Returns_zero_commits_and_zero_files_when_compare_is_empty()
    {
        _github.Answer("GET", "/repos/acme/api/branches/", _ => new StubReply(200, """{"name":"codespace/empty","commit":{"sha":"abc123"}}"""));
        _github.Answer("GET", "/repos/acme/api/compare/", _ => new StubReply(200, JsonSerializer.Serialize(new
        {
            status = "identical",
            ahead_by = 0,
            behind_by = 0,
            total_commits = 0,
            commits = Array.Empty<object>(),
            files = Array.Empty<object>(),
        })));

        var result = await Provider().CompareBranchesAsync(Context(), Repository, "main", "codespace/empty", CancellationToken.None);

        result.SourceBranchExists.ShouldBeTrue();
        result.TargetBranchExists.ShouldBeTrue();
        result.AheadBy.ShouldBe(0);
        result.ChangedFilesCount.ShouldBe(0);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task Maps_auth_failures_to_provider_api_exception_without_double_wrapping(int statusCode)
    {
        _github.Answer("GET", "/repos/acme/api/branches/", _ => new StubReply(statusCode, """{"message":"Bad credentials"}"""));

        var ex = await Should.ThrowAsync<ProviderApiException>(() =>
            Provider().CompareBranchesAsync(Context(), Repository, "main", "codespace/auth", CancellationToken.None));

        ex.StatusCode.ShouldBe(statusCode);
        ex.ProviderMessage.ShouldNotContain("GitHub returned HTTP");
    }

    private static readonly RemoteRepository Repository = new()
    {
        ExternalId = "4242",
        NamespacePath = "acme",
        Name = "api",
        FullPath = "acme/api",
        DefaultBranch = "main",
        Visibility = RepositoryVisibility.Private,
        WebUrl = "https://github.test/acme/api"
    };

    private ProviderContext Context() => new(
        new ProviderInstance
        {
            Id = Guid.NewGuid(),
            TeamId = Guid.NewGuid(),
            Provider = ProviderKind.GitHub,
            DisplayName = "loopback",
            BaseUrl = _github.BaseUrl
        },
        new Credential
        {
            Id = Guid.NewGuid(),
            AuthType = AuthType.Pat,
            DisplayName = "pat",
            EncryptedPayload = "unused"
        });

    private static GitHubRepositoryProvider Provider()
    {
        var resilience = new ExternalCallResilience(
            new ProviderErrorMapperRegistry(new IProviderErrorMapper[] { new GitHubErrorMapper() }),
            NullLogger<ExternalCallResilience>.Instance);
        var normalizer = new GitHubEventNormalizer(
            new ProviderEventSubscriptionRegistry(Array.Empty<IProviderEventSubscription>()));

        return new GitHubRepositoryProvider(
            new StaticTokenAuth(),
            resilience,
            new GitHubSignatureVerifier(),
            normalizer,
            new GitHubWebhookRepositoryIdentifier());
    }

    private sealed class StaticTokenAuth : IProviderAuthResolver
    {
        public Task<ResolvedAuth> ResolveAsync(ProviderContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new ResolvedAuth { Token = "ghp_loopback" });
    }
}
