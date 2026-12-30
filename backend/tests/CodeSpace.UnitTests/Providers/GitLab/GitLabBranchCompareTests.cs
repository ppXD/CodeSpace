using System.Text.Json;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Providers;
using CodeSpace.Core.Services.Providers.Auth;
using CodeSpace.Core.Services.Providers.Errors;
using CodeSpace.Core.Services.Providers.Events;
using CodeSpace.Core.Services.Providers.GitLab;
using CodeSpace.Core.Services.Providers.Resilience;
using CodeSpace.IntegrationTests.Webhooks;
using CodeSpace.Messages.Dtos.Providers;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Exceptions;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using static CodeSpace.IntegrationTests.Webhooks.StubProviderHost;

namespace CodeSpace.UnitTests.Providers.GitLab;

[Trait("Category", "Unit")]
public sealed class GitLabBranchCompareTests : IDisposable
{
    private const string TokenSecret = "glpat-loopback-secret-token";
    private readonly StubProviderHost _gitlab = new();

    public void Dispose() => _gitlab.Dispose();

    [Fact]
    public async Task Returns_ahead_commits_and_diff_count_and_encodes_branch_slash()
    {
        const string branchPath = "/api/v4/projects/4242/repository/branches/codespace%2Frun-123";
        const string comparePath = "/api/v4/projects/4242/repository/compare?from=master&to=codespace%2Frun-123&straight=false";
        _gitlab.Answer("GET", branchPath, _ => new StubReply(200, """{"name":"codespace/run-123"}"""));
        _gitlab.Answer("GET", comparePath, _ => new StubReply(200, JsonSerializer.Serialize(new
        {
            commits = new[] { new { id = "a1" }, new { id = "b2" } },
            diffs = new[] { new { new_path = "README.md" } },
            compare_timeout = false,
        })));

        var result = await Provider().CompareBranchesAsync(Context(), Repository, "master", "codespace/run-123", CancellationToken.None);

        result.SourceBranchExists.ShouldBeTrue();
        result.TargetBranchExists.ShouldBeTrue();
        result.AheadBy.ShouldBe(2);
        result.ChangedFilesCount.ShouldBe(1);
        _gitlab.Sent("GET", branchPath).ShouldBe(1);
        _gitlab.Sent("GET", comparePath).ShouldBe(1);
    }

    [Fact]
    public async Task Returns_source_missing_without_calling_compare_when_branch_is_404()
    {
        const string branchPath = "/api/v4/projects/4242/repository/branches/codespace%2Fmissing";
        _gitlab.Answer("GET", branchPath, _ => new StubReply(404, """{"message":"404 Branch Not Found"}"""));

        var result = await Provider().CompareBranchesAsync(Context(), Repository, "master", "codespace/missing", CancellationToken.None);

        result.SourceBranchExists.ShouldBeFalse();
        result.TargetBranchExists.ShouldBeTrue();
        result.AheadBy.ShouldBe(0);
        _gitlab.Sent("GET", branchPath).ShouldBe(1);
        _gitlab.Sent("GET", "/repository/compare").ShouldBe(0);
    }

    [Fact]
    public async Task Returns_target_missing_when_compare_is_404()
    {
        _gitlab.Answer("GET", "/api/v4/projects/4242/repository/branches/codespace%2Frun-1", _ => new StubReply(200, """{"name":"codespace/run-1"}"""));
        _gitlab.Answer("GET", "/api/v4/projects/4242/repository/compare", _ => new StubReply(404, """{"message":"404 Target Not Found"}"""));

        var result = await Provider().CompareBranchesAsync(Context(), Repository, "nonexistent", "codespace/run-1", CancellationToken.None);

        result.SourceBranchExists.ShouldBeTrue();
        result.TargetBranchExists.ShouldBeFalse();
        result.AheadBy.ShouldBe(0);
    }

    [Fact]
    public async Task Returns_zero_commits_and_zero_files_when_compare_is_empty()
    {
        _gitlab.Answer("GET", "/api/v4/projects/4242/repository/branches/codespace%2Fempty", _ => new StubReply(200, """{"name":"codespace/empty"}"""));
        _gitlab.Answer("GET", "/api/v4/projects/4242/repository/compare", _ => new StubReply(200, """{"commits":[],"diffs":[],"compare_timeout":false}"""));

        var result = await Provider().CompareBranchesAsync(Context(), Repository, "master", "codespace/empty", CancellationToken.None);

        result.SourceBranchExists.ShouldBeTrue();
        result.TargetBranchExists.ShouldBeTrue();
        result.AheadBy.ShouldBe(0);
        result.ChangedFilesCount.ShouldBe(0);
    }

    [Fact]
    public async Task Returns_null_changed_files_count_when_compare_times_out()
    {
        _gitlab.Answer("GET", "/api/v4/projects/4242/repository/branches/codespace%2Flarge", _ => new StubReply(200, """{"name":"codespace/large"}"""));
        _gitlab.Answer("GET", "/api/v4/projects/4242/repository/compare", _ => new StubReply(200, """{"commits":[{"id":"c1"}],"diffs":[],"compare_timeout":true}"""));

        var result = await Provider().CompareBranchesAsync(Context(), Repository, "master", "codespace/large", CancellationToken.None);

        result.SourceBranchExists.ShouldBeTrue();
        result.TargetBranchExists.ShouldBeTrue();
        result.AheadBy.ShouldBe(1);
        result.ChangedFilesCount.ShouldBeNull();
    }

    [Fact]
    public async Task Maps_insufficient_scope_403_to_typed_exception()
    {
        _gitlab.Answer("GET", "/api/v4/projects/4242/repository/branches/codespace%2Fscope", _ => new StubReply(403, """{"error":"insufficient_scope","scope":"read_api"}"""));

        var ex = await Should.ThrowAsync<ProviderInsufficientScopeException>(() =>
            Provider().CompareBranchesAsync(Context(), Repository, "master", "codespace/scope", CancellationToken.None));

        ex.MissingScopes.ShouldContain("read_api");
    }

    [Theory]
    [InlineData(403)]
    [InlineData(500)]
    public async Task Scrubs_credential_token_from_api_error_messages(int statusCode)
    {
        _gitlab.Answer("GET", "/api/v4/projects/4242/repository/branches/codespace%2Ferr", _ => new StubReply(statusCode, $"{{\"message\":\"echo {TokenSecret}\"}}"));

        var ex = await Should.ThrowAsync<ProviderApiException>(() =>
            Provider().CompareBranchesAsync(Context(), Repository, "master", "codespace/err", CancellationToken.None));

        ex.StatusCode.ShouldBe(statusCode);
        ex.ProviderMessage.ShouldNotContain(TokenSecret);
        ex.ProviderMessage.ShouldNotContain("GitLab returned HTTP");
        ex.InnerException.ShouldBeOfType<HttpRequestException>();
    }

    private static readonly RemoteRepository Repository = new()
    {
        ExternalId = "4242",
        NamespacePath = "acme",
        Name = "api",
        FullPath = "acme/api",
        DefaultBranch = "master",
        Visibility = RepositoryVisibility.Private,
        WebUrl = "https://gitlab.test/acme/api"
    };

    private ProviderContext Context() => new(
        new ProviderInstance
        {
            Id = Guid.NewGuid(),
            TeamId = Guid.NewGuid(),
            Provider = ProviderKind.GitLab,
            DisplayName = "loopback",
            BaseUrl = _gitlab.BaseUrl
        },
        new Credential
        {
            Id = Guid.NewGuid(),
            AuthType = AuthType.Pat,
            DisplayName = "pat",
            EncryptedPayload = "unused"
        });

    private static GitLabRepositoryProvider Provider()
    {
        var resilience = new ExternalCallResilience(
            new ProviderErrorMapperRegistry(new IProviderErrorMapper[] { new GitLabErrorMapper() }),
            NullLogger<ExternalCallResilience>.Instance);
        var normalizer = new GitLabEventNormalizer(
            new ProviderEventSubscriptionRegistry(Array.Empty<IProviderEventSubscription>()));

        return new GitLabRepositoryProvider(
            new StaticTokenAuth(),
            resilience,
            new GitLabSignatureVerifier(),
            normalizer,
            new GitLabWebhookRepositoryIdentifier());
    }

    private sealed class StaticTokenAuth : IProviderAuthResolver
    {
        public Task<ResolvedAuth> ResolveAsync(ProviderContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new ResolvedAuth { Token = TokenSecret });
    }
}
