using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Providers;
using CodeSpace.Core.Services.Providers.Capabilities;
using CodeSpace.Core.Services.Providers.Identity;
using CodeSpace.Core.Services.Providers.Scopes;
using CodeSpace.Messages.Dtos.Providers;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace CodeSpace.Core.Services.PullRequests;

public sealed class PullRequestService : IPullRequestService, IScopedDependency
{
    private readonly CodeSpaceDbContext _db;
    private readonly IProviderRegistry _registry;
    private readonly IScopeChecker _scopeChecker;
    private readonly IActorCredentialProvider _actorCredentials;

    public PullRequestService(CodeSpaceDbContext db, IProviderRegistry registry, IScopeChecker scopeChecker, IActorCredentialProvider actorCredentials)
    {
        _db = db;
        _registry = registry;
        _scopeChecker = scopeChecker;
        _actorCredentials = actorCredentials;
    }

    public async Task<IReadOnlyList<RemotePullRequest>> ListAsync(Guid repositoryId, Guid teamId, PullRequestState? state, int page, int perPage, CancellationToken cancellationToken)
    {
        var (catalog, context, remote) = await ResolveAsync(repositoryId, teamId, cancellationToken).ConfigureAwait(false);
        return await catalog.ListPullRequestsAsync(context, remote, state, page, perPage, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemotePullRequest> GetAsync(Guid repositoryId, Guid teamId, int number, CancellationToken cancellationToken)
    {
        var (catalog, context, remote) = await ResolveAsync(repositoryId, teamId, cancellationToken).ConfigureAwait(false);
        return await catalog.GetPullRequestAsync(context, remote, number, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemoteBranchComparison> CompareBranchesAsync(Guid repositoryId, Guid teamId, string targetBranch, string sourceBranch, CancellationToken cancellationToken)
    {
        var (catalog, context, remote) = await ResolveAsync(repositoryId, teamId, cancellationToken).ConfigureAwait(false);
        return await catalog.CompareBranchesAsync(context, remote, targetBranch, sourceBranch, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RemotePullRequestCommit>> ListCommitsAsync(Guid repositoryId, Guid teamId, int number, CancellationToken cancellationToken)
    {
        var (catalog, context, remote) = await ResolveAsync(repositoryId, teamId, cancellationToken).ConfigureAwait(false);
        return await catalog.ListPullRequestCommitsAsync(context, remote, number, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RemotePullRequestFile>> ListFilesAsync(Guid repositoryId, Guid teamId, int number, CancellationToken cancellationToken)
    {
        var (catalog, context, remote) = await ResolveAsync(repositoryId, teamId, cancellationToken).ConfigureAwait(false);
        return await catalog.ListPullRequestFilesAsync(context, remote, number, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemotePullRequestCounts> GetCountsAsync(Guid repositoryId, Guid teamId, CancellationToken cancellationToken)
    {
        var (catalog, context, remote) = await ResolveAsync(repositoryId, teamId, cancellationToken).ConfigureAwait(false);
        return await catalog.CountPullRequestsAsync(context, remote, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RemotePullRequestCheck>> ListChecksAsync(Guid repositoryId, Guid teamId, int number, CancellationToken cancellationToken)
    {
        var (catalog, context, remote) = await ResolveAsync(repositoryId, teamId, cancellationToken).ConfigureAwait(false);
        return await catalog.ListChecksAsync(context, remote, number, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemotePullRequestComment> PostCommentAsync(Guid repositoryId, Guid teamId, int number, string body, CancellationToken cancellationToken)
    {
        // Comment WRITE preflight uses the same repo/credential lookup but enforces the
        // narrower IPullRequestCommentCapability scope (e.g. GitLab requires `api`, not just `read_api`).
        var repo = await LoadRepositoryAsync(repositoryId, teamId, cancellationToken).ConfigureAwait(false);
        EnsureCredentialBound(repo);
        _scopeChecker.EnsureCapability(repo.Credential!, repo.ProviderInstance.Provider, typeof(IPullRequestCommentCapability));

        var commentCap = _registry.Require<IPullRequestCommentCapability>(repo.ProviderInstance.Provider);
        var context = new ProviderContext(repo.ProviderInstance, repo.Credential!);
        var remote = repo.ToRemoteRepository();

        return await commentCap.PostCommentAsync(context, remote, number, body, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemotePullRequestReview> SubmitReviewAsync(Guid repositoryId, Guid teamId, int number, SubmitPullRequestReviewInput input, Guid? actorUserId, CancellationToken cancellationToken)
    {
        // A comment / request-changes verdict needs something to say; approve may stand alone (LGTM).
        if (input.Verdict != PullRequestReviewVerdict.Approve && string.IsNullOrWhiteSpace(input.Body))
            throw new InvalidOperationException($"A '{input.Verdict}' review requires a non-empty body.");

        var repo = await LoadRepositoryAsync(repositoryId, teamId, cancellationToken).ConfigureAwait(false);
        EnsureCredentialBound(repo);

        // Per-user attribution (Model B): act AS the actor's own linked identity when one is wired,
        // else fall back to the repo's connection credential (unchanged behaviour). Scope is checked
        // against whichever credential actually makes the call.
        var credential = await ResolveActingCredentialAsync(repo, actorUserId, cancellationToken).ConfigureAwait(false);
        _scopeChecker.EnsureCapability(credential, repo.ProviderInstance.Provider, typeof(IPullRequestReviewCapability));

        var reviewCap = _registry.Require<IPullRequestReviewCapability>(repo.ProviderInstance.Provider);
        var context = new ProviderContext(repo.ProviderInstance, credential);
        var remote = repo.ToRemoteRepository();

        await EnsureUnmovedAsync(context, remote, number, new PullRequestPin(input.ExpectedHeadSha, BaseBranch: null), cancellationToken).ConfigureAwait(false);

        return await reviewCap.SubmitReviewAsync(context, remote, number, input, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemotePullRequest> OpenPullRequestAsync(Guid repositoryId, Guid teamId, OpenPullRequestInput input, Guid? actorUserId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(input.Title)) throw new InvalidOperationException("A pull request requires a title.");
        if (string.IsNullOrWhiteSpace(input.SourceBranch) || string.IsNullOrWhiteSpace(input.TargetBranch))
            throw new InvalidOperationException("A pull request requires both a source and a target branch.");
        if (string.Equals(input.SourceBranch, input.TargetBranch, StringComparison.Ordinal))
            throw new InvalidOperationException("The source and target branch must differ.");

        var repo = await LoadRepositoryAsync(repositoryId, teamId, cancellationToken).ConfigureAwait(false);
        EnsureCredentialBound(repo);

        // Per-user attribution (Model B), same as SubmitReviewAsync: open AS the actor's own linked identity
        // when wired, else the repo's connection credential. Scope + role are checked against whichever acts.
        var credential = await ResolveActingCredentialAsync(repo, actorUserId, cancellationToken).ConfigureAwait(false);
        _scopeChecker.EnsureCapability(credential, repo.ProviderInstance.Provider, typeof(IPullRequestWriteCapability));

        var writeCap = _registry.Require<IPullRequestWriteCapability>(repo.ProviderInstance.Provider);
        var context = new ProviderContext(repo.ProviderInstance, credential);
        var remote = repo.ToRemoteRepository();

        return await writeCap.OpenPullRequestAsync(context, remote, input, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemotePullRequestMergeResult> MergePullRequestAsync(Guid repositoryId, Guid teamId, int number, MergePullRequestInput input, Guid? actorUserId, CancellationToken cancellationToken)
    {
        var repo = await LoadRepositoryAsync(repositoryId, teamId, cancellationToken).ConfigureAwait(false);
        EnsureCredentialBound(repo);

        var credential = await ResolveActingCredentialAsync(repo, actorUserId, cancellationToken).ConfigureAwait(false);
        _scopeChecker.EnsureCapability(credential, repo.ProviderInstance.Provider, typeof(IPullRequestWriteCapability));

        var writeCap = _registry.Require<IPullRequestWriteCapability>(repo.ProviderInstance.Provider);
        var context = new ProviderContext(repo.ProviderInstance, credential);
        var remote = repo.ToRemoteRepository();

        await EnsureUnmovedAsync(context, remote, number, new PullRequestPin(input.ExpectedHeadSha, input.ExpectedBaseBranch), cancellationToken).ConfigureAwait(false);

        return await writeCap.MergePullRequestAsync(context, remote, number, input, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the pull request again, with the credential about to write, just before a write pinned to what a reviewer
    /// saw, and refuses when it moved: a head that is another commit, a base that is another branch. The provider's own
    /// precondition (a merge's or an approval's sha) closes the rest of the window for the head; neither provider takes
    /// the base as one, so for the base this read is the check. Nothing to read when nothing is pinned.
    /// </summary>
    private async Task EnsureUnmovedAsync(ProviderContext context, RemoteRepository remote, int number, PullRequestPin pin, CancellationToken cancellationToken)
    {
        if (pin is { HeadSha: null, BaseBranch: null }) return;

        var catalog = _registry.Require<IPullRequestCatalogCapability>(context.Instance.Provider);
        var current = await catalog.GetPullRequestAsync(context, remote, number, cancellationToken).ConfigureAwait(false);

        if (Moved(current, pin) is { } moved) throw moved;
    }

    /// <summary>How <paramref name="current"/> moved from <paramref name="pin"/>, or null when it did not: a head compared as git compares a sha (any case), a base exactly, as git compares a branch. A head the provider no longer reports has moved.</summary>
    internal static PullRequestMovedException? Moved(RemotePullRequest current, PullRequestPin pin)
    {
        if (pin.HeadSha is { } head && !string.Equals(current.HeadSha, head, StringComparison.OrdinalIgnoreCase))
            return new PullRequestMovedException(current.Number, "head", head, current.HeadSha ?? "unknown");

        if (pin.BaseBranch is { } branch && !string.Equals(current.TargetBranch, branch, StringComparison.Ordinal))
            return new PullRequestMovedException(current.Number, "base", branch, current.TargetBranch);

        return null;
    }

    /// <summary>What a write was pinned to: the pull request's head commit and its base branch, each optional.</summary>
    internal readonly record struct PullRequestPin(string? HeadSha, string? BaseBranch);

    /// <summary>Actor's own credential when <paramref name="actorUserId"/> is set (throws
    /// ActorIdentityRequiredException if they haven't linked one); otherwise the repo's connection credential.</summary>
    private async Task<Credential> ResolveActingCredentialAsync(Repository repo, Guid? actorUserId, CancellationToken cancellationToken) =>
        actorUserId is { } uid
            ? await _actorCredentials.RequireAsync(uid, repo.ProviderInstance, cancellationToken).ConfigureAwait(false)
            : repo.Credential!;

    /// <summary>
    /// Shared preflight for every PR call: repo lookup → credential null-check →
    /// scope check → capability + provider-context + remote-repository shape.
    /// Throws InvalidOperationException (mapped to 400) or
    /// ProviderInsufficientScopeException (422) on failure.
    /// </summary>
    private async Task<(IPullRequestCatalogCapability Catalog, ProviderContext Context, RemoteRepository Remote)> ResolveAsync(Guid repositoryId, Guid teamId, CancellationToken cancellationToken)
    {
        var repo = await LoadRepositoryAsync(repositoryId, teamId, cancellationToken).ConfigureAwait(false);
        EnsureCredentialBound(repo);
        EnsureScopeCovered(repo);

        var catalog = _registry.Require<IPullRequestCatalogCapability>(repo.ProviderInstance.Provider);
        var context = new ProviderContext(repo.ProviderInstance, repo.Credential!);
        var remote = repo.ToRemoteRepository();

        return (catalog, context, remote);
    }

    // Fail-closed tenant scope: the repo is resolved ONLY within the caller's team, so a model-supplied /
    // untrusted repositoryId (a git node, or — over MCP — a model) can never reach another tenant's repo and
    // its bound credential. A repo in another team falls out of the filter → the same non-leaking "not found"
    // as a missing repo (no existence oracle). teamId is non-nullable; Guid.Empty matches no real repo.
    private async Task<Repository> LoadRepositoryAsync(Guid repositoryId, Guid teamId, CancellationToken cancellationToken) =>
        await _db.Repository
            .Include(r => r.ProviderInstance)
            .Include(r => r.Credential)
            .SingleOrDefaultAsync(r => r.Id == repositoryId && r.TeamId == teamId && r.DeletedDate == null, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Repository {repositoryId} not found");

    private static void EnsureCredentialBound(Repository repo)
    {
        if (repo.Credential == null)
            throw new InvalidOperationException($"Repository {repo.Id} has no bound credential — relink first.");
    }

    private void EnsureScopeCovered(Repository repo) =>
        _scopeChecker.EnsureCapability(repo.Credential!, repo.ProviderInstance.Provider, typeof(IPullRequestCatalogCapability));
}
