using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CodeSpace.Core.Services.Providers.Auth;
using CodeSpace.Core.Services.Providers.Capabilities;
using CodeSpace.Core.Services.Providers.Diagnostics;
using CodeSpace.Core.Services.Providers.Markdown;
using CodeSpace.Core.Services.Providers.Resilience;
using CodeSpace.Core.Services.Providers.Source;
using CodeSpace.Core.Services.Redaction;
using CodeSpace.Messages.Dtos.Providers;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Events;
using CodeSpace.Messages.Exceptions;
using NGitLab;
using NGitLab.Models;
using GitLabMergeRequestState = NGitLab.Models.MergeRequestState;
// Both CodeSpace.Messages.Enums and NGitLab.Models define an `IssueState`; the alias pins the
// unqualified name to our neutral enum and gives NGitLab's a distinct name for IssueQuery.State.
using GitLabIssueState = NGitLab.Models.IssueState;
using IssueState = CodeSpace.Messages.Enums.IssueState;
using ProviderInstance = CodeSpace.Core.Persistence.Entities.ProviderInstance;

namespace CodeSpace.Core.Services.Providers.GitLab;

public sealed partial class GitLabRepositoryProvider : IRepositoryCatalogCapability, IPullRequestCatalogCapability, IPullRequestCommentCapability, IPullRequestReviewCapability, IPullRequestWriteCapability, IIssueCatalogCapability, IIssueWriteCapability, IReleaseCatalogCapability, IRepositoryAccessCapability, IRepositorySourceCapability, IRepositoryInsightsCapability, IRepositoryHistoryCapability, IRepositoryMarkdownRenderCapability, ICredentialProbeCapability, IWebhookRegistrationCapability, IWebhookSignatureVerifier, IWebhookEventNormalizer
{
    private readonly IProviderAuthResolver _authResolver;
    private readonly IExternalCallResilience _resilience;
    private readonly GitLabSignatureVerifier _signatureVerifier;
    private readonly GitLabEventNormalizer _eventNormalizer;
    private readonly GitLabWebhookRepositoryIdentifier _repositoryIdentifier;

    public GitLabRepositoryProvider(IProviderAuthResolver authResolver, IExternalCallResilience resilience, GitLabSignatureVerifier signatureVerifier, GitLabEventNormalizer eventNormalizer, GitLabWebhookRepositoryIdentifier repositoryIdentifier)
    {
        _authResolver = authResolver;
        _resilience = resilience;
        _signatureVerifier = signatureVerifier;
        _eventNormalizer = eventNormalizer;
        _repositoryIdentifier = repositoryIdentifier;
    }

    public ProviderKind Kind => ProviderKind.GitLab;

    public async Task<RemoteRepository> GetByExternalIdAsync(ProviderContext context, string externalId, CancellationToken cancellationToken)
    {
        var client = await BuildClientAsync(context, cancellationToken).ConfigureAwait(false);

        return await _resilience.ExecuteAsync(context.Instance, nameof(GetByExternalIdAsync), _ =>
        {
            var project = client.Projects.GetById(int.Parse(externalId), new SingleProjectQuery());
            return Task.FromResult(ToRemoteRepository(project));
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemoteRepository> ResolveByPathAsync(ProviderContext context, string namespacePath, string name, CancellationToken cancellationToken)
    {
        var client = await BuildClientAsync(context, cancellationToken).ConfigureAwait(false);

        return await _resilience.ExecuteAsync(context.Instance, nameof(ResolveByPathAsync), _ =>
        {
            var fullPath = $"{namespacePath}/{name}";
            var project = client.Projects[fullPath];
            return Task.FromResult(ToRemoteRepository(project));
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemoteRepositoryPage> PagedListAccessibleAsync(ProviderContext context, string? search, int page, int perPage, CancellationToken cancellationToken)
    {
        var client = await BuildClientAsync(context, cancellationToken).ConfigureAwait(false);

        return await _resilience.ExecuteAsync(context.Instance, nameof(PagedListAccessibleAsync), async _ =>
        {
            var trimmedSearch = string.IsNullOrWhiteSpace(search) ? null : search.Trim();

            // GitLab's /projects endpoint accepts both `?search=` and `?per_page=` natively,
            // so server-side filter+page work in one call. Scope=Accessible maps to
            // `membership=true` on the wire — exactly the visibility the picker wants.
            //
            // Heads-up for any future caller passing `search`: GitLab silently rejects
            // search queries shorter than 3 characters on self-hosted instances unless the
            // `project_searchable_with_short_query` feature flag is enabled (off by default).
            // Verified empirically: `search=a` returns 0 even when the membership list has
            // hundreds of "a"-containing projects, while `search=abc` returns the expected
            // hits. The SPA's picker therefore eager-fetches and filters client-side, but if
            // you call this directly with a 1–2 char term you'll get an empty page — that's
            // GitLab, not us.
            //
            // Skip+Take trade-off — NGitLab doesn't expose a `?page=` knob
            // on ProjectQuery, so paging to page N still walks pages 1..N internally. Fine for
            // "Load more once or twice", a known limitation for jump-to-last navigation.
            var query = new ProjectQuery
            {
                Scope = ProjectQueryScope.Accessible,
                Search = trimmedSearch,
                PerPage = perPage,
                OrderBy = "last_activity_at"
            };

            var skip = (page - 1) * perPage;
            var itemsTask = Task.Run(() => client.Projects.Get(query)
                .Skip(skip)
                .Take(perPage)
                .Select(ToRemoteRepository)
                .ToList(), _);

            // GraphQL gives us a real total in one round-trip — `projects(membership: true)`
            // matches the REST `scope=accessible` visibility. Run in parallel with the REST
            // page fetch; a GraphQL failure (older self-hosted instance, missing scope)
            // degrades to null so the SPA's open-ended pager still works.
            var countTask = TryCountAccessibleAsync(client, trimmedSearch, _);

            await Task.WhenAll(itemsTask, countTask).ConfigureAwait(false);

            return new RemoteRepositoryPage
            {
                Items = itemsTask.Result,
                TotalCount = countTask.Result
            };
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// GraphQL count for projects the current user can access, optionally filtered by name.
    /// Mirrors the REST <c>scope=accessible</c> visibility via <c>membership: true</c>.
    /// Returns null on any GraphQL failure — the SPA falls back to the open-ended pager.
    /// </summary>
    private static async Task<int?> TryCountAccessibleAsync(GitLabClient client, string? search, CancellationToken cancellationToken)
    {
        try
        {
            var query = new GraphQLQuery
            {
                Query = """
                    query AccessibleCount($search: String) {
                      projects(search: $search, membership: true) {
                        count
                      }
                    }
                """
            };
            query.Variables["search"] = search ?? string.Empty;

            var response = await client.GraphQL.ExecuteAsync<GitLabProjectsCountResponse>(query, cancellationToken).ConfigureAwait(false);
            return response?.Projects?.Count;
        }
        catch
        {
            return null;
        }
    }

    private sealed record GitLabProjectsCountResponse(GitLabProjectsCountConnection? Projects);
    private sealed record GitLabProjectsCountConnection(int Count);

    /// <summary>GitLab's largest page: a <c>per_page</c> above it is answered with this many.</summary>
    private const int GitLabMaxPageSize = 100;

    /// <summary>The most rows of each finished state a Closed page reads, so a Closed page is at most two requests a state.</summary>
    private const int ClosedOrMergedHeadroom = 200;

    /// <summary>
    /// One page of the project's merge requests. Every request it sends asks GitLab for one page by <c>page</c> and
    /// <c>per_page</c> and is its own call through the connection's limiter, cancelled with its caller: a far page is one
    /// request, not a walk through every page before it, so the page a caller names cannot multiply what the connection
    /// spends.
    /// </summary>
    public async Task<IReadOnlyList<RemotePullRequest>> ListPullRequestsAsync(ProviderContext context, RemoteRepository repository, PullRequestState? stateFilter, int page, int perPage, CancellationToken cancellationToken)
    {
        var (_, host, credential) = await BuildAuthedAsync(context, cancellationToken).ConfigureAwait(false);
        var reader = new ProjectListReader(context.Instance, GitLabHttp.NewApi(host, credential).Get(), int.Parse(repository.ExternalId));

        // GitLab's `state=closed` is NOT the same as GitHub's `Closed` — it excludes
        // merged MRs, which on GitLab are a distinct state (`merged`), not closed-with-flag.
        // Our two-bucket UI (Open / Closed) treats both closed and merged as "no longer
        // open" to match GitHub's convention and to align with our own counts call (which
        // sums closed + merged). So when the caller asks for `Closed`, we read both states
        // (state=closed, state=merged), merge by UpdatedAt desc, and paginate locally.
        // Open / Draft / Merged go through the single-state page.
        var mrs = stateFilter == PullRequestState.Closed
            ? await ReadClosedOrMergedPageAsync(reader, page, perPage, cancellationToken).ConfigureAwait(false)
            : await ReadMergeRequestPageAsync(reader, MapStateFilterToGitLab(stateFilter), page, perPage, cancellationToken).ConfigureAwait(false);

        // GitLab labels are bare names; colour lives on the project-labels endpoint.
        var labelColors = await ReadLabelColorsAsync(reader, cancellationToken).ConfigureAwait(false);

        return mrs.Select(mr => ToRemotePullRequest(mr, labelColors)).ToList();
    }

    /// <summary>What a list's reads of one project share: the connection whose limiter each request is charged to, a GET requestor carrying its token, and the project.</summary>
    private sealed record ProjectListReader(ProviderInstance Instance, IHttpRequestor Requestor, int ProjectId);

    /// <summary>One page of the project's merge requests in <paramref name="state"/> (every state when null), newest activity first.</summary>
    private async Task<IReadOnlyCollection<MergeRequest>> ReadMergeRequestPageAsync(ProjectListReader reader, GitLabMergeRequestState? state, int page, int perPage, CancellationToken cancellationToken) =>
        await ReadPageAsync<MergeRequest>(reader, nameof(ListPullRequestsAsync), MergeRequestPageUrl(reader.ProjectId, state, page, perPage), cancellationToken).ConfigureAwait(false);

    private static string MergeRequestPageUrl(int projectId, GitLabMergeRequestState? state, int page, int perPage)
    {
        var stateParameter = state is { } named ? $"state={named}&" : "";

        return $"/projects/{projectId}/merge_requests?{stateParameter}order_by=updated_at&sort=desc&per_page={perPage}&page={page}";
    }

    /// <summary>
    /// A page of Closed: GitLab's closed and merged together, newest activity first. Each state's newest page × perPage
    /// rows (at most <see cref="ClosedOrMergedHeadroom"/>) fill the page even when one state dominates the other.
    /// </summary>
    private async Task<List<MergeRequest>> ReadClosedOrMergedPageAsync(ProjectListReader reader, int page, int perPage, CancellationToken cancellationToken)
    {
        var headroom = Math.Min(page * perPage, ClosedOrMergedHeadroom);

        var closed = await ReadNewestMergeRequestsAsync(reader, GitLabMergeRequestState.closed, headroom, cancellationToken).ConfigureAwait(false);
        var merged = await ReadNewestMergeRequestsAsync(reader, GitLabMergeRequestState.merged, headroom, cancellationToken).ConfigureAwait(false);

        return closed.Concat(merged).OrderByDescending(mr => mr.UpdatedAt).Skip((page - 1) * perPage).Take(perPage).ToList();
    }

    /// <summary>The newest <paramref name="count"/> merge requests in <paramref name="state"/>, read in pages of up to GitLab's largest until there are enough or GitLab has no more.</summary>
    private async Task<List<MergeRequest>> ReadNewestMergeRequestsAsync(ProjectListReader reader, GitLabMergeRequestState state, int count, CancellationToken cancellationToken)
    {
        var pageSize = Math.Min(count, GitLabMaxPageSize);
        var rows = new List<MergeRequest>();

        for (var page = 1; rows.Count < count; page++)
        {
            var batch = await ReadMergeRequestPageAsync(reader, state, page, pageSize, cancellationToken).ConfigureAwait(false);
            rows.AddRange(batch);

            if (batch.Count < pageSize) break;
        }

        return rows.Take(count).ToList();
    }

    /// <summary>
    /// The project's label colours for a list, best-effort like <see cref="TryFetchProjectLabelColors"/>: a list that cannot
    /// read them shows its labels without colour. One request of GitLab's largest page — a label past the first hundred
    /// shows without colour rather than costing the list another request.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string?>> ReadLabelColorsAsync(ProjectListReader reader, CancellationToken cancellationToken)
    {
        try
        {
            var url = $"/projects/{reader.ProjectId}/labels?include_ancestor_groups=true&per_page={GitLabMaxPageSize}";

            return LabelColors(await ReadPageAsync<Label>(reader, "ListProjectLabels", url, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return EmptyLabelColors;
        }
    }

    /// <summary>One GET of one page, as its own call through the connection's limiter, cancelled with its caller.</summary>
    private async Task<IReadOnlyCollection<T>> ReadPageAsync<T>(ProjectListReader reader, string operationName, string url, CancellationToken cancellationToken) =>
        await _resilience.ExecuteAsync(reader.Instance, operationName, async ct => (await reader.Requestor.PageAsync<T>(url, ct).ConfigureAwait(false)).Page, cancellationToken).ConfigureAwait(false);

    public async Task<RemotePullRequest?> FindPullRequestByBranchAsync(ProviderContext context, RemoteRepository repository, string sourceBranch, string targetBranch, CancellationToken cancellationToken)
    {
        var client = await BuildClientAsync(context, cancellationToken).ConfigureAwait(false);

        return await _resilience.ExecuteAsync(context.Instance, nameof(FindPullRequestByBranchAsync), _ => Task.FromResult(FindOpenMergeRequest(client, int.Parse(repository.ExternalId), sourceBranch, targetBranch)), cancellationToken).ConfigureAwait(false);
    }

    private static RemotePullRequest? FindOpenMergeRequest(GitLabClient client, int projectId, string sourceBranch, string targetBranch)
    {
        // GitLab's own source_branch filter. OPEN only — a bind-or-create check that found an
        // already-MERGED/CLOSED MR and returned it as if freshly "Opened" would misreport a done or
        // rejected change as still pending review. Naming why create failed against an inactive MR is a
        // different, diagnostic concern this method does not serve. The target_branch filter too: one source
        // can be open into several targets, and a one-item page filtered by source alone can hand back another's.
        var query = new MergeRequestQuery { SourceBranch = sourceBranch, TargetBranch = targetBranch, State = GitLabMergeRequestState.opened, PerPage = 1 };
        var mr = client.GetMergeRequest(projectId).Get(query).FirstOrDefault();

        if (mr is null) return null;

        var labelColors = TryFetchProjectLabelColors(client, projectId);
        return ToRemotePullRequest(mr, labelColors);
    }

    public async Task<RemoteBranchComparison> CompareBranchesAsync(ProviderContext context, RemoteRepository repository, string targetBranch, string sourceBranch, CancellationToken cancellationToken)
    {
        var (_, host, credential) = await BuildAuthedAsync(context, cancellationToken).ConfigureAwait(false);
        var projectId = int.Parse(repository.ExternalId);
        var encodedHost = host.TrimEnd('/');

        return await _resilience.ExecuteAsync(context.Instance, nameof(CompareBranchesAsync), async ct =>
        {
            var branchUrl = $"{encodedHost}/api/v4/projects/{projectId}/repository/branches/{Uri.EscapeDataString(sourceBranch)}";
            using (var branchRequest = new HttpRequestMessage(HttpMethod.Get, branchUrl))
            using (var branchResponse = await GitLabHttp.SendAsync(branchRequest, credential, ct).ConfigureAwait(false))
            {
                if (branchResponse.StatusCode == HttpStatusCode.NotFound)
                {
                    return new RemoteBranchComparison
                    {
                        SourceBranchExists = false,
                        TargetBranchExists = true,
                        AheadBy = 0,
                    };
                }

                if (!branchResponse.IsSuccessStatusCode)
                    throw await BuildCompareFailureAsync(branchResponse, credential, ct).ConfigureAwait(false);
            }

            var compareUrl = $"{encodedHost}/api/v4/projects/{projectId}/repository/compare?from={Uri.EscapeDataString(targetBranch)}&to={Uri.EscapeDataString(sourceBranch)}&straight=false";
            using var compareRequest = new HttpRequestMessage(HttpMethod.Get, compareUrl);
            using var compareResponse = await GitLabHttp.SendAsync(compareRequest, credential, ct).ConfigureAwait(false);

            if (compareResponse.StatusCode == HttpStatusCode.NotFound)
            {
                return new RemoteBranchComparison
                {
                    SourceBranchExists = true,
                    TargetBranchExists = false,
                    AheadBy = 0,
                };
            }

            if (!compareResponse.IsSuccessStatusCode)
                throw await BuildCompareFailureAsync(compareResponse, credential, ct).ConfigureAwait(false);

            var json = await compareResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var compare = JsonSerializer.Deserialize<GitLabCompareJson>(json, _snakeCaseJson);
            var aheadBy = compare?.Commits?.Count ?? 0;
            var changedFilesCount = compare?.CompareTimeout == true ? (int?)null : compare?.Diffs?.Count ?? 0;

            return new RemoteBranchComparison
            {
                SourceBranchExists = true,
                TargetBranchExists = true,
                AheadBy = aheadBy,
                ChangedFilesCount = changedFilesCount,
            };
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<Exception> BuildCompareFailureAsync(HttpResponseMessage response, GitLabCredential credential, CancellationToken cancellationToken)
    {
        var statusCode = (int)response.StatusCode;
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var scrubbed = CredentialNeedles.Strike(body, [credential.Token]);

        var scopeGap = _unapproveScopeClassifier.ClassifyScope(statusCode, scrubbed, scrubbed, nameof(CompareBranchesAsync));
        if (scopeGap != null) return scopeGap;

        var detail = string.IsNullOrWhiteSpace(scrubbed) ? $"compare failed (HTTP {statusCode})" : scrubbed;
        return new ProviderApiException(ProviderKind.GitLab, statusCode, nameof(CompareBranchesAsync), detail, new HttpRequestException($"GitLab compare returned HTTP {statusCode}"));
    }

    private sealed record GitLabCompareJson(List<JsonElement>? Commits, List<JsonElement>? Diffs, bool? CompareTimeout);

    public async Task<RemotePullRequest> GetPullRequestAsync(ProviderContext context, RemoteRepository repository, int number, CancellationToken cancellationToken)
    {
        var client = await BuildClientAsync(context, cancellationToken).ConfigureAwait(false);

        return await _resilience.ExecuteAsync(context.Instance, nameof(GetPullRequestAsync), async _ =>
        {
            var projectId = int.Parse(repository.ExternalId);
            var labelColors = TryFetchProjectLabelColors(client, projectId);
            var mr = await client.GetMergeRequest(projectId).GetByIidAsync(number, new SingleMergeRequestQuery(), _).ConfigureAwait(false);
            return ToRemotePullRequestDetail(mr, labelColors) with { HeadRepositoryFullPath = await SourceProjectPathAsync(client, mr, repository, _).ConfigureAwait(false) };
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The path of the project a merge request's source branch lives in: this repository's own, or a fork's, read by id.
    /// Null when the fork cannot be read with this connection (deleted, or private to its owner) — a head that is not named
    /// is not this repository either.
    /// </summary>
    private static async Task<string?> SourceProjectPathAsync(GitLabClient client, MergeRequest mr, RemoteRepository repository, CancellationToken cancellationToken)
    {
        if (mr.SourceProjectId == mr.TargetProjectId) return repository.FullPath;

        try
        {
            return (await client.Projects.GetByIdAsync(mr.SourceProjectId, new SingleProjectQuery(), cancellationToken).ConfigureAwait(false)).PathWithNamespace;
        }
        catch (GitLabException)
        {
            return null;
        }
    }

    public async Task<RemotePullRequest> OpenPullRequestAsync(ProviderContext context, RemoteRepository repository, OpenPullRequestInput input, CancellationToken cancellationToken)
    {
        var (client, _, credential) = await BuildAuthedAsync(context, cancellationToken).ConfigureAwait(false);
        var projectId = int.Parse(repository.ExternalId);

        // GitLab marks a draft via a "Draft:" title prefix (the modern replacement for work_in_progress);
        // the event normalizer maps that back to PullRequestState.Draft on read.
        var create = new MergeRequestCreate
        {
            SourceBranch = input.SourceBranch,
            TargetBranch = input.TargetBranch,
            Title = input.Draft ? $"Draft: {input.Title}" : input.Title,
            Description = input.Body,
        };

        try
        {
            // A freshly-opened MR carries no labels, so no project-label-colour lookup is needed.
            return await _resilience.ExecuteNonIdempotentAsync(context.Instance, nameof(OpenPullRequestAsync),
                ResentOnceIfRefused(credential, _ => Task.FromResult(ToRemotePullRequestDetail(client.GetMergeRequest(projectId).Create(create), EmptyLabelColors))),
                _ => Task.FromResult(FindOpenedMergeRequest(client, projectId, input)),
                cancellationToken).ConfigureAwait(false);
        }
        catch (ProviderApiException ex) when (ex.StatusCode is >= 400 and < 500)
        {
            // DC-2c (bind-or-create idempotency): GitLab returns a 4xx (typically 409 Conflict) when a merge
            // request already exists for this exact source/target branch pair — this repo is GitLab-primary, so
            // this rung is the one that actually matters day to day. Rather than trust a specific status code
            // (unverified from source; GitLab's own docs say 409 but this stays robust either way), ask directly:
            // if an OPEN MR for this source branch exists AND targets the SAME base this create asked for, this
            // create was a harmless repeat — bind to it instead of failing. A mismatched target branch is NOT
            // the same request — never silently bind to the wrong base. Found nothing, or a target mismatch →
            // the failure was real → rethrow it untouched. Scoped to 4xx — a 5xx that exhausted retries is an
            // infra outage, not a duplicate-branch signal.
            var existing = await FindPullRequestByBranchAsync(context, repository, input.SourceBranch, input.TargetBranch, cancellationToken).ConfigureAwait(false);

            if (existing is not null && existing.TargetBranch == input.TargetBranch) return existing;

            throw;
        }
    }

    /// <summary>
    /// The merge request an earlier attempt of this call opened. GitLab allows one open merge request per source →
    /// target pair (a second is refused with 409), so that pair identifies it without a description marker — the same
    /// rule the DC-2c bind above adopts by.
    /// </summary>
    private static RemotePullRequest? FindOpenedMergeRequest(GitLabClient client, int projectId, OpenPullRequestInput input)
    {
        var open = FindOpenMergeRequest(client, projectId, input.SourceBranch, input.TargetBranch);

        return open?.TargetBranch == input.TargetBranch ? open : null;
    }

    public async Task<RemotePullRequestMergeResult> MergePullRequestAsync(ProviderContext context, RemoteRepository repository, int number, MergePullRequestInput input, CancellationToken cancellationToken)
    {
        var (client, _, credential) = await BuildAuthedAsync(context, cancellationToken).ConfigureAwait(false);
        var mergeRequests = client.GetMergeRequest(int.Parse(repository.ExternalId));

        // GitLab's Accept covers merge + squash + remove-source-branch in one call. Rebase-merge isn't a
        // single Accept option, so it maps to a regular merge for the neutral model (Squash only when asked).
        var merge = new MergeRequestMerge
        {
            Squash = input.Method == PullRequestMergeMethod.Squash,
            ShouldRemoveSourceBranch = input.DeleteSourceBranch,
            MergeCommitMessage = input.CommitMessage,
            // GitLab refuses with 409 when the source branch's head is no longer this commit, so a pinned merge never takes commits pushed after it was approved.
            Sha = input.ExpectedHeadSha,
        };

        // A merge is one-way: re-sent after it landed, GitLab answers 405 and fails a merge that succeeded. So a
        // retry first re-reads the merge request and takes an existing merge as the answer.
        var accepted = await _resilience.ExecuteNonIdempotentAsync(context.Instance, nameof(MergePullRequestAsync),
            ResentOnceIfRefused(credential, _ => Task.FromResult(mergeRequests.Accept(number, merge))),
            ct => FindMergedAsync(mergeRequests, number, ct),
            cancellationToken).ConfigureAwait(false);

        var merged = string.Equals(accepted.State, "merged", StringComparison.OrdinalIgnoreCase) || accepted.MergeCommitSha != null;
        var result = new RemotePullRequestMergeResult { Merged = merged, Sha = accepted.MergeCommitSha };

        if (!input.DeleteSourceBranch || !merged) return result;

        return result with { SourceBranchDeletion = SourceBranchDeletion.Requested, SourceBranchDetail = SourceBranchRequestedDetail(accepted) };
    }

    /// <summary>GitLab deletes the source branch itself, from the merge request's own source project (a fork's branch in the fork, never a same-named branch of the target), and only when the merging identity may push there.</summary>
    private static string SourceBranchRequestedDetail(MergeRequest accepted) =>
        $"Asked GitLab to delete '{accepted.SourceBranch}' from the merge request's own source project once the merge completes; GitLab does so when the merging identity may push there.";

    /// <summary>The merge an earlier attempt landed, read back from the merge request.</summary>
    private static async Task<MergeRequest?> FindMergedAsync(IMergeRequestClient mergeRequests, int iid, CancellationToken cancellationToken)
    {
        var mr = await mergeRequests.GetByIidAsync(iid, new SingleMergeRequestQuery(), cancellationToken).ConfigureAwait(false);

        return string.Equals(mr.State, "merged", StringComparison.OrdinalIgnoreCase) ? mr : null;
    }

    /// <summary>
    /// One page of the project's issues, newest first, as one request for that page by <c>page</c> and <c>per_page</c> under
    /// the caller's token — never a walk through every page before a far one — through the connection's limiter like the
    /// merge-request list. Issues are opened or closed only, so one state's page is the page (none: every state).
    /// </summary>
    public async Task<IReadOnlyList<RemoteIssue>> ListIssuesAsync(ProviderContext context, RemoteRepository repository, IssueState? stateFilter, int page, int perPage, CancellationToken cancellationToken)
    {
        var (_, host, credential) = await BuildAuthedAsync(context, cancellationToken).ConfigureAwait(false);
        var reader = new ProjectListReader(context.Instance, GitLabHttp.NewApi(host, credential).Get(), int.Parse(repository.ExternalId));

        var issues = await ReadPageAsync<Issue>(reader, nameof(ListIssuesAsync), IssuePageUrl(reader.ProjectId, MapIssueStateFilterToGitLab(stateFilter), page, perPage), cancellationToken).ConfigureAwait(false);

        return issues.Select(ToRemoteIssue).ToList();
    }

    private static string IssuePageUrl(int projectId, GitLabIssueState? state, int page, int perPage)
    {
        var stateParameter = state is { } named ? $"state={named}&" : "";

        return $"/projects/{projectId}/issues?{stateParameter}order_by=created_at&sort=desc&per_page={perPage}&page={page}";
    }

    public async Task<RemoteIssueCounts> CountIssuesAsync(ProviderContext context, RemoteRepository repository, CancellationToken cancellationToken)
    {
        var client = await BuildClientAsync(context, cancellationToken).ConfigureAwait(false);

        return await _resilience.ExecuteAsync(context.Instance, nameof(CountIssuesAsync), async _ =>
        {
            // GitLab GraphQL exposes issues(state){count} directly — one round-trip for both buckets.
            // Mirrors CountPullRequestsAsync; falls back to REST X-Total when GraphQL is unavailable
            // (token lacks read_api → project comes back null).
            var query = new GraphQLQuery
            {
                Query = """
                    query CountIssues($fullPath: ID!) {
                      project(fullPath: $fullPath) {
                        opened: issues(state: opened) { count }
                        closed: issues(state: closed) { count }
                      }
                    }
                """
            };
            query.Variables["fullPath"] = repository.FullPath;

            var response = await client.GraphQL.ExecuteAsync<GitLabIssueCountsResponse>(query, _).ConfigureAwait(false);
            var project = response?.Project;

            if (project != null)
            {
                return new RemoteIssueCounts
                {
                    Open = project.Opened?.Count ?? 0,
                    Closed = project.Closed?.Count ?? 0
                };
            }

            return await CountIssuesViaXTotalAsync(context, int.Parse(repository.ExternalId), _).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private sealed record GitLabIssueCountsResponse(GitLabIssueCountsProject? Project);
    private sealed record GitLabIssueCountsProject(GitLabCountsBucket? Opened, GitLabCountsBucket? Closed);

    /// <summary>Issue counts via the REST <c>X-Total</c> header — the read_api-less fallback, mirroring <see cref="CountViaXTotalAsync"/> for MRs.</summary>
    private async Task<RemoteIssueCounts> CountIssuesViaXTotalAsync(ProviderContext context, int projectId, CancellationToken cancellationToken)
    {
        var (host, credential) = await ResolveCredentialAsync(context, cancellationToken).ConfigureAwait(false);

        var openTask = FetchStateCountAsync(host, projectId, "issues", "opened", credential, cancellationToken);
        var closedTask = FetchStateCountAsync(host, projectId, "issues", "closed", credential, cancellationToken);

        await Task.WhenAll(openTask, closedTask).ConfigureAwait(false);

        return new RemoteIssueCounts { Open = openTask.Result, Closed = closedTask.Result };
    }

    private static GitLabIssueState? MapIssueStateFilterToGitLab(IssueState? state) => state switch
    {
        null => null,
        IssueState.Open => GitLabIssueState.opened,
        IssueState.Closed => GitLabIssueState.closed,
        _ => null
    };

    public async Task<RemoteIssue> CreateIssueAsync(ProviderContext context, RemoteRepository repository, CreateIssueInput input, CancellationToken cancellationToken)
    {
        var (client, _, credential) = await BuildAuthedAsync(context, cancellationToken).ConfigureAwait(false);
        var projectId = int.Parse(repository.ExternalId);
        var marker = IdempotencyMarker.New();

        // NGitLab's IssueCreate.Labels is a single comma-separated string (Octokit takes a list) — the
        // neutral CreateIssueInput.Labels is a list precisely to bridge that difference.
        var create = new IssueCreate
        {
            ProjectId = projectId,
            Title = input.Title,
            Description = IdempotencyMarker.Append(input.Body, marker),
            Labels = input.Labels.Count > 0 ? string.Join(",", input.Labels) : null,
        };

        var issue = await _resilience.ExecuteNonIdempotentAsync(context.Instance, nameof(CreateIssueAsync),
            ResentOnceIfRefused(credential, _ => Task.FromResult(client.Issues.Create(create))),
            _ => Task.FromResult(FindMarkedIssue(client, projectId, marker)),
            cancellationToken).ConfigureAwait(false);

        return ToRemoteIssue(issue);
    }

    /// <summary>The issue an earlier attempt of this call opened: among the project's newest, the one carrying this call's marker.</summary>
    private static Issue? FindMarkedIssue(GitLabClient client, int projectId, string marker)
    {
        var newestFirst = new IssueQuery { OrderBy = "created_at", Sort = "desc", PerPage = 100 };

        return client.Issues.Get(projectId, newestFirst).Take(100).FirstOrDefault(i => IdempotencyMarker.IsIn(i.Description, marker));
    }

    // GitLab's issue list returns label NAMES only (no colour, unlike the MR-detail project-label lookup),
    // and the project-scoped human number is the iid. State is a raw string ("opened" / "closed").
    private static RemoteIssue ToRemoteIssue(Issue issue) => new()
    {
        ExternalId = issue.Id.ToString(),
        Number = (int)issue.IssueId,
        Title = issue.Title,
        State = string.Equals(issue.State, "closed", StringComparison.OrdinalIgnoreCase)
            ? CodeSpace.Messages.Enums.IssueState.Closed
            : CodeSpace.Messages.Enums.IssueState.Open,
        Body = IdempotencyMarker.Strip(issue.Description),
        AuthorLogin = issue.Author?.Username,
        Labels = (issue.Labels ?? Array.Empty<string>()).Select(n => new LabelRef { Name = n, Color = null }).ToList(),
        Assignees = (issue.Assignees ?? Array.Empty<Assignee>()).Select(a => a.Username).Where(u => !string.IsNullOrEmpty(u)).ToList(),
        CommentsCount = issue.UserNotesCount,
        MilestoneTitle = issue.Milestone?.Title,
        CreatedDate = new DateTimeOffset(DateTime.SpecifyKind(issue.CreatedAt, DateTimeKind.Utc), TimeSpan.Zero),
        // ClosedAt is a non-nullable DateTime on NGitLab — default(DateTime) is the only "not closed" signal.
        ClosedDate = issue.ClosedAt == default ? null : new DateTimeOffset(DateTime.SpecifyKind(issue.ClosedAt, DateTimeKind.Utc), TimeSpan.Zero),
        WebUrl = issue.WebUrl
    };

    public async Task<RemoteIssue> GetIssueAsync(ProviderContext context, RemoteRepository repository, int number, CancellationToken cancellationToken)
    {
        var client = await BuildClientAsync(context, cancellationToken).ConfigureAwait(false);

        return await _resilience.ExecuteAsync(context.Instance, nameof(GetIssueAsync), _ =>
        {
            var projectId = int.Parse(repository.ExternalId);
            // Issues.Get(projectId, issueIid) — `number` is the per-repo iid shown to users.
            var issue = client.Issues.Get(projectId, number);
            return Task.FromResult(ToRemoteIssue(issue));
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RemoteIssueComment>> ListIssueCommentsAsync(ProviderContext context, RemoteRepository repository, int number, CancellationToken cancellationToken)
    {
        var client = await BuildClientAsync(context, cancellationToken).ConfigureAwait(false);

        return await _resilience.ExecuteAsync(context.Instance, nameof(ListIssueCommentsAsync), _ =>
        {
            var projectId = int.Parse(repository.ExternalId);
            // GitLab issue "notes" carry both human comments and system events; the Conversation wants only
            // the human ones (System == false). Oldest-first for the timeline.
            var notes = client.GetProjectIssueNoteClient(projectId).ForIssue(number)
                .Where(n => !n.System)
                .OrderBy(n => n.CreatedAt);

            return Task.FromResult((IReadOnlyList<RemoteIssueComment>)notes.Select(n => new RemoteIssueComment
            {
                ExternalId = n.NoteId.ToString(),
                Body = IdempotencyMarker.Strip(n.Body),
                AuthorName = n.Author?.Username ?? "unknown",
                CreatedAt = new DateTimeOffset(DateTime.SpecifyKind(n.CreatedAt, DateTimeKind.Utc), TimeSpan.Zero),
                WebUrl = null
            }).ToList());
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RemoteIssueEvent>> ListIssueEventsAsync(ProviderContext context, RemoteRepository repository, int number, CancellationToken cancellationToken)
    {
        var client = await BuildClientAsync(context, cancellationToken).ConfigureAwait(false);

        return await _resilience.ExecuteAsync(context.Instance, nameof(ListIssueEventsAsync), _ =>
        {
            var projectId = int.Parse(repository.ExternalId);
            // GitLab's activity is the SYSTEM notes — whose body is already the human line we want
            // ("assigned to @x", "changed milestone to %1.1.1", "mentioned in merge request !84").
            var notes = client.GetProjectIssueNoteClient(projectId).ForIssue(number)
                .Where(n => n.System)
                .OrderBy(n => n.CreatedAt);

            return Task.FromResult((IReadOnlyList<RemoteIssueEvent>)notes.Select(n => new RemoteIssueEvent
            {
                ExternalId = n.NoteId.ToString(),
                Kind = ClassifyGitLabSystemNote(n.Body),
                Summary = n.Body,
                ActorLogin = n.Author?.Username,
                CreatedDate = new DateTimeOffset(DateTime.SpecifyKind(n.CreatedAt, DateTimeKind.Utc), TimeSpan.Zero)
            }).ToList());
        }, cancellationToken).ConfigureAwait(false);
    }

    // Keyword-classify a GitLab system-note body into the same Kind vocabulary GitHub's structured events use,
    // purely to pick the timeline icon — the Summary text itself is the note body verbatim.
    private static string ClassifyGitLabSystemNote(string? body)
    {
        var b = (body ?? string.Empty).ToLowerInvariant();
        if (b.Contains("assigned")) return "assigned";
        if (b.Contains("milestone")) return "milestoned";
        if (b.Contains("label")) return "labeled";
        if (b.Contains("mentioned") || b.Contains("merge request")) return "mentioned";
        if (b.Contains("closed")) return "closed";
        if (b.Contains("reopened")) return "reopened";
        if (b.Contains("changed the description") || b.Contains("changed title")) return "renamed";
        return "other";
    }

    public async Task<RemoteIssueComment> CommentIssueAsync(ProviderContext context, RemoteRepository repository, int number, string body, CancellationToken cancellationToken)
    {
        var (client, _, credential) = await BuildAuthedAsync(context, cancellationToken).ConfigureAwait(false);
        var marker = IdempotencyMarker.New();

        // GitLab issue comments are "notes" on a separate client; IssueId here is the iid (the `number`).
        var notes = client.GetProjectIssueNoteClient(int.Parse(repository.ExternalId));

        var note = await _resilience.ExecuteNonIdempotentAsync(context.Instance, nameof(CommentIssueAsync),
            ResentOnceIfRefused(credential, _ => Task.FromResult(notes.Create(new ProjectIssueNoteCreate { IssueId = number, Body = IdempotencyMarker.Append(body, marker) }))),
            _ => Task.FromResult(notes.ForIssue(number).FirstOrDefault(n => IdempotencyMarker.IsIn(n.Body, marker))),
            cancellationToken).ConfigureAwait(false);

        return new RemoteIssueComment
        {
            ExternalId = note.NoteId.ToString(),
            Body = IdempotencyMarker.Strip(note.Body),
            AuthorName = note.Author?.Username ?? "unknown",
            CreatedAt = new DateTimeOffset(DateTime.SpecifyKind(note.CreatedAt, DateTimeKind.Utc), TimeSpan.Zero),
            WebUrl = null   // GitLab issue notes carry no web URL
        };
    }

    public async Task<RemoteIssue> CloseIssueAsync(ProviderContext context, RemoteRepository repository, int number, CancellationToken cancellationToken)
    {
        var (client, _, credential) = await BuildAuthedAsync(context, cancellationToken).ConfigureAwait(false);

        return await _resilience.ExecuteAsync(context.Instance, nameof(CloseIssueAsync), ResentOnceIfRefused(credential, _ =>
        {
            var projectId = int.Parse(repository.ExternalId);

            // GitLab closes via the state_event wire field ("close"/"reopen") — NOT the read-side
            // state enum. IssueId here is the iid (the `number`).
            var closed = client.Issues.Edit(new IssueEdit
            {
                ProjectId = projectId,
                IssueId = number,
                State = "close",
            });

            return Task.FromResult(ToRemoteIssue(closed));
        }), cancellationToken).ConfigureAwait(false);
    }

    private static readonly IReadOnlyDictionary<string, string?> EmptyLabelColors = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Best-effort lookup of project + ancestor-group labels keyed by name → colour
    /// (hex without <c>#</c>). NGitLab's <c>Labels.ForProject</c> uses the
    /// <c>?include_ancestor_groups=true</c> default, so labels defined on the parent
    /// group apply too — important because most GitLab workflows define labels once
    /// at the group level and reuse them across projects.
    /// Returns an empty dictionary on any failure; callers degrade gracefully.
    /// </summary>
    private static Dictionary<string, string?> TryFetchProjectLabelColors(GitLabClient client, int projectId)
    {
        try
        {
            return LabelColors(client.Labels.ForProject(projectId).ToList());
        }
        catch
        {
            return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>Label name → colour, as hex without the leading <c>#</c>; a label without one maps to null.</summary>
    private static Dictionary<string, string?> LabelColors(IEnumerable<Label> labels)
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in labels)
        {
            if (string.IsNullOrEmpty(l.Name)) continue;
            // GitLab returns "#ED9121" with the leading hash; strip it so the wire
            // contract matches GitHub's (Octokit returns the hex without #).
            var colour = l.Color;
            if (!string.IsNullOrEmpty(colour) && colour[0] == '#') colour = colour[1..];
            map[l.Name] = string.IsNullOrWhiteSpace(colour) ? null : colour;
        }
        return map;
    }

    public async Task<IReadOnlyList<RemotePullRequestCommit>> ListPullRequestCommitsAsync(ProviderContext context, RemoteRepository repository, int number, CancellationToken cancellationToken)
    {
        var client = await BuildClientAsync(context, cancellationToken).ConfigureAwait(false);

        return await _resilience.ExecuteAsync(context.Instance, nameof(ListPullRequestCommitsAsync), _ =>
        {
            var projectId = int.Parse(repository.ExternalId);
            // GitLab returns commits newest-first by default; reverse so the UI ordering
            // (oldest-first, top-to-bottom = chronological history) matches GitHub.
            var commits = client.GetMergeRequest(projectId).Commits(number).All.Reverse().Select(ToRemotePullRequestCommit).ToList();
            return Task.FromResult((IReadOnlyList<RemotePullRequestCommit>)commits);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RemotePullRequestFile>> ListPullRequestFilesAsync(ProviderContext context, RemoteRepository repository, int number, CancellationToken cancellationToken)
    {
        var client = await BuildClientAsync(context, cancellationToken).ConfigureAwait(false);

        return await _resilience.ExecuteAsync(context.Instance, nameof(ListPullRequestFilesAsync), _ =>
        {
            var projectId = int.Parse(repository.ExternalId);
            var changes = client.GetMergeRequest(projectId).Changes(number).MergeRequestChange.Changes;
            var files = (changes ?? Array.Empty<NGitLab.Models.Change>()).Select(ToRemotePullRequestFile).ToList();
            return Task.FromResult((IReadOnlyList<RemotePullRequestFile>)files);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemotePullRequestCounts> CountPullRequestsAsync(ProviderContext context, RemoteRepository repository, CancellationToken cancellationToken)
    {
        var client = await BuildClientAsync(context, cancellationToken).ConfigureAwait(false);

        return await _resilience.ExecuteAsync(context.Instance, nameof(CountPullRequestsAsync), async _ =>
        {
            // NGitLab's REST `Get(query)` returns IEnumerable and hides X-Total
            // headers — but GitLab's GraphQL exposes mergeRequests(state){count}
            // directly. One round-trip returns all three buckets:
            //
            //   project(fullPath) { open: mergeRequests(state: opened) { count }
            //                       closed: mergeRequests(state: closed) { count }
            //                       merged: mergeRequests(state: merged) { count } }
            //
            // We then sum closed + merged to match the SPA's two-bucket model
            // (Open includes Draft; Closed includes Merged).
            var query = new GraphQLQuery
            {
                Query = """
                    query CountMrs($fullPath: ID!) {
                      project(fullPath: $fullPath) {
                        opened: mergeRequests(state: opened) { count }
                        closed: mergeRequests(state: closed) { count }
                        merged: mergeRequests(state: merged) { count }
                      }
                    }
                """
            };
            // GraphQLQuery.Variables exposes a get-only dictionary that NGitLab
            // pre-allocates; populate it in place rather than reassigning.
            query.Variables["fullPath"] = repository.FullPath;

            var response = await client.GraphQL.ExecuteAsync<GitLabCountsResponse>(query, _).ConfigureAwait(false);
            var project = response?.Project;

            // GraphQL on GitLab requires the `read_api` (or `api`) OAuth scope. Tokens
            // limited to `read_repository` can list/read merge requests via REST but
            // hit a permissions wall on GraphQL — NGitLab surfaces that as a successful
            // response with `project: null` rather than an exception. When we see the
            // null, fall back to a REST-based count using the same endpoint the PR list
            // already uses, which only needs `read_repository`. Slower (walks the
            // iterator + Count()), but works on any token scope where the list works.
            if (project != null)
            {
                return new RemotePullRequestCounts
                {
                    Open = project.Opened?.Count ?? 0,
                    Closed = (project.Closed?.Count ?? 0) + (project.Merged?.Count ?? 0)
                };
            }

            return await CountViaXTotalAsync(context, int.Parse(repository.ExternalId), _).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private sealed record GitLabCountsResponse(GitLabCountsProject? Project);
    private sealed record GitLabCountsProject(GitLabCountsBucket? Opened, GitLabCountsBucket? Closed, GitLabCountsBucket? Merged);
    private sealed record GitLabCountsBucket(int Count);

    /// <summary>
    /// Counts via GitLab's REST <c>X-Total</c> response header — one round-trip per state,
    /// no iterator walking. Used when GraphQL is unavailable (token lacks read_api).
    /// <para>
    /// Calls <c>GET /api/v4/projects/:id/merge_requests?state=&amp;per_page=1</c> three times
    /// in parallel, reads the <c>X-Total</c> header from each. GitLab omits this header
    /// when the unpaginated total would exceed 10,000 rows (documented performance cap) —
    /// for that pathological case we degrade to <c>10000+</c> conceptually by reporting
    /// the cap.
    /// </para>
    /// <para>
    /// Same scope footprint as the working PR list — <c>read_repository</c> alone suffices
    /// for the REST endpoint, which is the whole point of having this fallback at all.
    /// </para>
    /// </summary>
    private async Task<RemotePullRequestCounts> CountViaXTotalAsync(ProviderContext context, int projectId, CancellationToken cancellationToken)
    {
        var (host, credential) = await ResolveCredentialAsync(context, cancellationToken).ConfigureAwait(false);

        var openTask = FetchStateCountAsync(host, projectId, "merge_requests", "opened", credential, cancellationToken);
        var closedTask = FetchStateCountAsync(host, projectId, "merge_requests", "closed", credential, cancellationToken);
        var mergedTask = FetchStateCountAsync(host, projectId, "merge_requests", "merged", credential, cancellationToken);

        await Task.WhenAll(openTask, closedTask, mergedTask).ConfigureAwait(false);

        Serilog.Log.Information(
            "[GitLabRepoProvider] CountViaXTotalAsync projectId={ProjectId}: opened={Open} closed={Closed} merged={Merged}",
            projectId, openTask.Result, closedTask.Result, mergedTask.Result);

        return new RemotePullRequestCounts
        {
            Open = openTask.Result,
            Closed = closedTask.Result + mergedTask.Result
        };
    }

    /// <summary>
    /// Hits the project <paramref name="resource"/> REST endpoint (<c>merge_requests</c> / <c>issues</c>)
    /// with PerPage=1, parses the <c>X-Total</c> header. Returns 0 when the header is missing (GitLab's
    /// >10k pagination cutoff) or the response is non-success — counts should never error out the whole call.
    /// </summary>
    private static async Task<int> FetchStateCountAsync(string host, int projectId, string resource, string state, GitLabCredential credential, CancellationToken cancellationToken)
    {
        var url = $"{host.TrimEnd('/')}/api/v4/projects/{projectId}/{resource}?state={state}&per_page=1";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        try
        {
            using var response = await GitLabHttp.SendAsync(request, credential, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return 0;

            if (response.Headers.TryGetValues("X-Total", out var values) && int.TryParse(values.FirstOrDefault(), out var total))
            {
                return total;
            }
            // No X-Total → GitLab dropped it because the unpaginated set is >10k rows.
            // We can't get an exact number without walking, so report 10000 as the
            // floor; the SPA shows it as "10,000" which honestly conveys "lots".
            return 10000;
        }
        catch
        {
            return 0;
        }
    }

    public async Task<IReadOnlyList<RemotePullRequestCheck>> ListChecksAsync(ProviderContext context, RemoteRepository repository, int number, CancellationToken cancellationToken)
    {
        var client = await BuildClientAsync(context, cancellationToken).ConfigureAwait(false);
        var projectId = int.Parse(repository.ExternalId);

        // No catch: workflows gate merges on this list, so a read that fails — rate limit, outage, refused token, dropped
        // connection, a payload NGitLab cannot parse — leaves as a failure. Turned into "no checks" it reads as green CI.
        return await _resilience.ExecuteAsync(context.Instance, nameof(ListChecksAsync), _ => Task.FromResult(ReadLatestPipelineChecks(client, projectId, number)), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The jobs of the merge request's latest pipeline (GitLab lists them newest-first; older pipelines are history), floored
    /// by that pipeline's own status. Empty only when GitLab confirms the merge request has no pipeline to show.
    /// </summary>
    private static IReadOnlyList<RemotePullRequestCheck> ReadLatestPipelineChecks(IGitLabClient client, int projectId, int number)
    {
        var latest = client.GetMergeRequest(projectId).GetPipelines(number).FirstOrDefault();
        if (latest == null) return ConfirmNoPipeline(client, projectId, number);

        var jobs = client.GetPipelines(projectId).GetJobs(latest.Id).Select(ToRemoteCheck).ToList();

        return FloorByPipelineStatus(jobs, ToPipelineCheck(latest));
    }

    /// <summary>
    /// GitLab answers a merge request's pipeline list with [] both when no pipeline ran and when this credential may read none
    /// of them: the list is filtered by read_pipeline, not refused. The read here can use a different credential from the
    /// merge (the connection's versus the actor's), so a blind read must not open the gate. [] stands as "no checks" only when
    /// CI is off for the project, or when the credential may read the project's pipelines and the merge request names no
    /// head pipeline the list left out (one in a fork the credential cannot see).
    /// </summary>
    private static IReadOnlyList<RemotePullRequestCheck> ConfirmNoPipeline(IGitLabClient client, int projectId, int number)
    {
        if (IsCiDisabled(client, projectId)) return Array.Empty<RemotePullRequestCheck>();

        EnsurePipelinesReadable(client, projectId);
        EnsureNoUnlistedHeadPipeline(client, projectId, number);

        return Array.Empty<RemotePullRequestCheck>();
    }

    /// <summary>CI/CD turned off for the project: no pipeline can run, and the project's own pipeline list refuses every credential.</summary>
    private static bool IsCiDisabled(IGitLabClient client, int projectId) => client.Projects.GetById(projectId, new SingleProjectQuery()).BuildsAccessLevel == "disabled";

    /// <summary>
    /// The project's own pipeline list refuses with 403 a credential that may not read pipelines (or jobs), where the merge
    /// request's list answers it []. Reading one page is the check; a refusal leaves as one.
    /// </summary>
    private static void EnsurePipelinesReadable(IGitLabClient client, int projectId) => _ = client.GetPipelines(projectId).Search(new PipelineQuery { PerPage = 1 }).FirstOrDefault();

    private static void EnsureNoUnlistedHeadPipeline(IGitLabClient client, int projectId, int number)
    {
        if (client.GetMergeRequest(projectId)[number].HeadPipeline is { } head)
            throw new InvalidOperationException($"GitLab lists no pipeline for merge request !{number}, yet names its head pipeline #{head.Id} ({head.Status.ToString().ToLowerInvariant()}) — a pipeline this credential may not read, so the merge request's checks cannot be read");
    }

    /// <summary>
    /// The pipeline's verdict is a floor under its jobs: when no job carries it — a downstream pipeline failed, a job is
    /// missing from the list, the job holding a blocked pipeline reads as an optional manual one — the pipeline joins the list
    /// as a check of its own, so a pipeline GitLab does not call success never reads green.
    /// </summary>
    private static IReadOnlyList<RemotePullRequestCheck> FloorByPipelineStatus(List<RemotePullRequestCheck> jobs, RemotePullRequestCheck pipeline) =>
        jobs.Any(job => job.Status == pipeline.Status) ? jobs : jobs.Append(pipeline).ToList();

    public async Task<RemotePullRequestComment> PostCommentAsync(ProviderContext context, RemoteRepository repository, int number, string body, CancellationToken cancellationToken)
    {
        var (client, _, credential) = await BuildAuthedAsync(context, cancellationToken).ConfigureAwait(false);
        var marker = IdempotencyMarker.New();

        // NGitLab v11: IMergeRequestClient.Comments(iid) returns IMergeRequestCommentClient.
        // Add(MergeRequestCommentCreate) returns the persisted comment. The mrClient
        // is keyed by projectId; the comments client is then keyed by mrIid.
        var commentsClient = client.GetMergeRequest(int.Parse(repository.ExternalId)).Comments(number);

        var comment = await _resilience.ExecuteNonIdempotentAsync(context.Instance, nameof(PostCommentAsync),
            ResentOnceIfRefused(credential, _ => Task.FromResult(commentsClient.Add(new NGitLab.Models.MergeRequestCommentCreate { Body = IdempotencyMarker.Append(body, marker) }))),
            _ => Task.FromResult(commentsClient.All.FirstOrDefault(c => IdempotencyMarker.IsIn(c.Body, marker))),
            cancellationToken).ConfigureAwait(false);

        return new RemotePullRequestComment
        {
            ExternalId = comment.Id.ToString(),
            Body = IdempotencyMarker.Strip(comment.Body),
            AuthorName = comment.Author?.Username ?? "unknown",
            CreatedAt = new DateTimeOffset(DateTime.SpecifyKind(comment.CreatedAt, DateTimeKind.Utc), TimeSpan.Zero),
            WebUrl = null
        };
    }

    public async Task<RemotePullRequestReview> SubmitReviewAsync(ProviderContext context, RemoteRepository repository, int number, SubmitPullRequestReviewInput input, CancellationToken cancellationToken)
    {
        var (client, host, credential) = await BuildAuthedAsync(context, cancellationToken).ConfigureAwait(false);
        var projectId = int.Parse(repository.ExternalId);
        var verdict = input.Verdict;
        var body = input.Body;
        var action = GitLabReviewPlan.ActionFor(verdict);

        // request_changes → retract any existing approval first. Raw call (NGitLab has no unapprove),
        // made OUTSIDE the resilience wrapper: it throws ALREADY-classified provider exceptions, which
        // the wrapper's duck-typed status-code mapper would otherwise double-wrap (and a 5xx re-retry).
        if (action == GitLabApprovalAction.Unapprove)
            await UnapproveAsync(host, credential, projectId, number, cancellationToken).ConfigureAwait(false);

        // approve → read the MR's current approval state first (GitLab's approve isn't idempotent).
        // Already-approved becomes a no-op; ineligible (author / low role) fails clearly outside the
        // wrapper (so the typed 403 isn't re-wrapped) instead of firing an approve GitLab rejects 401.
        var approveDecision = action == GitLabApprovalAction.Approve
            ? await ReadApproveDecisionAsync(context.Instance, client, projectId, number, cancellationToken).ConfigureAwait(false)
            : (GitLabApproveDecision?)null;

        if (approveDecision == GitLabApproveDecision.CannotApprove)
            throw new ProviderApiException(ProviderKind.GitLab, 403, nameof(SubmitReviewAsync), $"You can't approve merge request !{number} — you may be its author, or your role is below Developer.", new InvalidOperationException("UserCanApprove=false"));

        // approve → native GitLab approval (green badge, counts toward required approvals). Skipped
        // when already approved — re-running the node is then an idempotent no-op, not a 401. A pinned head
        // is sent as the approval's sha: GitLab refuses with 409 when the source branch moved, before the note.
        if (approveDecision == GitLabApproveDecision.Approve)
            await ApproveOnceAsync(context.Instance, client.GetMergeRequest(projectId), number, input.ExpectedHeadSha, cancellationToken).ConfigureAwait(false);

        return await _resilience.ExecuteAsync(context.Instance, nameof(SubmitReviewAsync), _ =>
        {
            var mergeRequest = client.GetMergeRequest(projectId);

            // Post the verdict note as an UPSERT — one living review note per MR. Find our prior
            // (marker-carrying) note and edit it in place; only create on the first run. The note
            // carries the reasoning a native approve has no field for.
            var comments = mergeRequest.Comments(number);
            var noteBody = GitLabReviewPlan.ReviewNoteBody(verdict, body);
            var existingNoteId = GitLabReviewPlan.FindOwnReviewNoteId(comments.All.Select(c => (c.Id, (string?)c.Body)));

            var comment = existingNoteId is { } noteId
                ? comments.Edit(noteId, new MergeRequestCommentEdit { Body = noteBody })
                : comments.Add(new MergeRequestCommentCreate { Body = noteBody });

            return Task.FromResult(new RemotePullRequestReview { Verdict = verdict, ExternalId = comment.Id.ToString(), WebUrl = null });
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The approve, retried on its own and never sent twice: GitLab refuses a second approve by the same user with a
    /// bare 401, so a retry after a lost answer first re-reads the approvals and takes an approval already in place
    /// as done. A step of its own, so a retry of the review note can never re-send it. The approve's answer is not
    /// read — only that exactly one approve is in place — hence the untyped result.
    /// </summary>
    private async Task ApproveOnceAsync(ProviderInstance instance, IMergeRequestClient mergeRequest, int iid, string? expectedHeadSha, CancellationToken cancellationToken)
    {
        await _resilience.ExecuteNonIdempotentAsync<object>(instance, nameof(SubmitReviewAsync) + "/approve",
            _ => Task.FromResult<object>(mergeRequest.Approve(iid, new MergeRequestApprove { Sha = expectedHeadSha })),
            _ => Task.FromResult<object?>(mergeRequest.ApprovalClient(iid).Approvals is { UserHasApproved: true } approvals ? approvals : null),
            cancellationToken).ConfigureAwait(false);
    }

    // Read the actor's current approval standing on the MR and decide whether to approve. The read is
    // wrapped (NGitLab call → mapped on failure); the pure DecideApprove turns the two state flags into
    // {approve | already-approved no-op | can't-approve} so re-runs are idempotent. GitLab's basic
    // approvals GET is Free-tier (only approval RULES are Premium), so this works on all tiers.
    private async Task<GitLabApproveDecision> ReadApproveDecisionAsync(ProviderInstance instance, GitLabClient client, int projectId, int iid, CancellationToken cancellationToken)
        => await _resilience.ExecuteAsync(instance, nameof(SubmitReviewAsync) + "/approvals", _ =>
        {
            var approvals = client.GetMergeRequest(projectId).ApprovalClient(iid).Approvals;
            return Task.FromResult(GitLabReviewPlan.DecideApprove(approvals.UserHasApproved, approvals.UserCanApprove));
        }, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Retract this token's approval on an MR via <c>POST /api/v4/projects/:id/merge_requests/:iid/unapprove</c>.
    /// NGitLab 11.7 wraps approve but NOT unapprove (only <c>ResetApprovals</c>, which nukes EVERYONE's
    /// approvals — wrong semantic), so this mirrors the raw-HTTP pattern used by the scope probe.
    /// </summary>
    private async Task UnapproveAsync(string host, GitLabCredential credential, int projectId, int iid, CancellationToken cancellationToken)
    {
        var url = $"{host.TrimEnd('/')}/api/v4/projects/{projectId}/merge_requests/{iid}/unapprove";

        using var request = new HttpRequestMessage(HttpMethod.Post, url);

        using var response = await GitLabHttp.SendAsync(request, credential, cancellationToken).ConfigureAwait(false);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        // The body becomes the failure's detail and scope hint, which reach external_call.failed and the node's error —
        // this raw call never passes the resilience translation that strikes an echo, so the token it presented is
        // struck here, before classification (which reads only the status and the scope tag).
        var failure = ClassifyUnapproveResponse((int)response.StatusCode, CredentialNeedles.Strike(responseBody, [credential.Token]));
        if (failure != null) throw failure;
    }

    /// <summary>
    /// Pure classification of a raw <c>/unapprove</c> response. Returns null when the desired end-state
    /// already holds — 2xx (retracted) or 404 (this token hadn't approved → idempotent no-op); otherwise
    /// the typed exception to throw, classified the SAME way <c>ExternalCallResilience</c> classifies an
    /// NGitLab failure: a 403 tagged <c>insufficient_scope</c> → scope gap, every other 4xx/5xx →
    /// <see cref="ProviderApiException"/> carrying the status (so the node renders an accurate message).
    /// </summary>
    internal static Exception? ClassifyUnapproveResponse(int statusCode, string body)
    {
        if (statusCode is (>= 200 and < 300) or 404) return null;

        const string operation = nameof(SubmitReviewAsync) + "/unapprove";

        var scopeGap = _unapproveScopeClassifier.ClassifyScope(statusCode, body, body, operation);
        if (scopeGap != null) return scopeGap;

        var detail = string.IsNullOrWhiteSpace(body) ? "unapprove failed" : body;
        return new ProviderApiException(ProviderKind.GitLab, statusCode, operation, detail, new HttpRequestException($"GitLab unapprove returned HTTP {statusCode}"));
    }

    // Stateless pure classifier, reused for the raw /unapprove path — the resilience wrapper only maps
    // NGitLab's own exception type, which a raw HttpClient call never throws.
    private static readonly GitLabErrorMapper _unapproveScopeClassifier = new();

    private static RemotePullRequestCheck ToRemoteCheck(NGitLab.Models.Job job)
    {
        var status = MapJobStatus(job.Status);

        // NGitLab's StartedAt / FinishedAt are non-nullable DateTime — default(DateTime)
        // is the only signal that the field was absent on the wire. Treat that as
        // "no timestamp" rather than rendering "0001-01-01" in the UI.
        var startedAt = job.StartedAt == default ? (DateTimeOffset?)null : new DateTimeOffset(DateTime.SpecifyKind(job.StartedAt, DateTimeKind.Utc), TimeSpan.Zero);
        var completedAt = job.FinishedAt == default ? (DateTimeOffset?)null : new DateTimeOffset(DateTime.SpecifyKind(job.FinishedAt, DateTimeKind.Utc), TimeSpan.Zero);

        int? duration = null;
        if (startedAt.HasValue && completedAt.HasValue)
        {
            duration = (int)(completedAt.Value - startedAt.Value).TotalSeconds;
        }

        return new RemotePullRequestCheck
        {
            // GitLab jobs name a stage AND a job — combining gives the same "stage / job"
            // shape GitHub's check_run names tend to follow (e.g. "build / test").
            Name = string.IsNullOrEmpty(job.Stage) ? job.Name : $"{job.Stage} / {job.Name}",
            Status = status,
            Conclusion = job.Status.ToString().ToLowerInvariant(),
            StartedAt = startedAt,
            CompletedAt = completedAt,
            DurationSeconds = duration,
            DetailsUrl = job.WebUrl
        };
    }

    /// <summary>The pipeline itself as a check — what <see cref="FloorByPipelineStatus"/> adds when no job carries the pipeline's verdict.</summary>
    private static RemotePullRequestCheck ToPipelineCheck(PipelineBasic pipeline) => new()
    {
        Name = "pipeline",
        Status = MapPipelineStatus(pipeline.Status),
        Conclusion = pipeline.Status.ToString().ToLowerInvariant(),
        DetailsUrl = pipeline.WebUrl
    };

    /// <summary>
    /// A pipeline passes only when GitLab calls it success. NGitLab types its status as a job status, but the two read
    /// differently: a manual or delayed job is optional (Skipped), while a pipeline whose status is manual is blocked on a
    /// manual job and one that is scheduled waits on a delayed job — neither is done, so both are Pending. A skipped pipeline
    /// ran nothing, and GitLab's own merge check does not count it as success unless the project opts in, so it is
    /// Cancelled. Anything else that is not success or failed (created, pending, running, an unknown status) is Pending.
    /// </summary>
    private static PullRequestCheckStatus MapPipelineStatus(JobStatus status) => status switch
    {
        JobStatus.Success => PullRequestCheckStatus.Success,
        JobStatus.Failed => PullRequestCheckStatus.Failure,
        JobStatus.Canceled or JobStatus.Canceling or JobStatus.Skipped => PullRequestCheckStatus.Cancelled,
        _ => PullRequestCheckStatus.Pending
    };

    // GitLab JobStatus: Unknown, Running, Pending, Failed, Success, Created, Canceled, Skipped,
    // Manual, NoBuild, Preparing, WaitingForResource, Scheduled, Canceling. Note `Canceled` —
    // single L — not `Cancelled`.
    private static PullRequestCheckStatus MapJobStatus(JobStatus status) => status switch
    {
        JobStatus.Success => PullRequestCheckStatus.Success,
        JobStatus.Failed => PullRequestCheckStatus.Failure,
        JobStatus.Canceled or JobStatus.Canceling => PullRequestCheckStatus.Cancelled,
        JobStatus.Skipped or JobStatus.Manual or JobStatus.Scheduled => PullRequestCheckStatus.Skipped,
        JobStatus.Running or JobStatus.Pending or JobStatus.Created or JobStatus.WaitingForResource or JobStatus.Preparing => PullRequestCheckStatus.Pending,
        // NoBuild + Unknown + anything NGitLab adds later — neutral so an unrecognised
        // status never crashes the PR detail view.
        _ => PullRequestCheckStatus.Neutral
    };

    public async Task<CredentialProbeResult> ProbeCredentialAsync(ProviderContext context, CancellationToken cancellationToken)
    {
        try
        {
            var identity = await ReadIdentityAsync(context, cancellationToken).ConfigureAwait(false);

            var self = await TryReadTokenSelfAsync(context, cancellationToken).ConfigureAwait(false);

            return new CredentialProbeResult
            {
                IsValid = self?.Active != false,
                IsRejected = self?.Active == false,
                Error = self?.Active == false ? "GitLab reports the token is no longer active (revoked or expired)" : null,
                AuthenticatedUserExternalId = identity.Id,
                AuthenticatedUserName = identity.Name,
                GrantedScopes = self?.Scopes,
                ExpiresAt = self?.ExpiresAt,
                Active = self?.Active
            };
        }
        catch (Exception ex)
        {
            return CredentialProbeResult.FromFailure(ex);
        }
    }

    /// <summary>
    /// Who the token is, from <c>GET /api/v4/user</c> — asked over the raw client rather than NGitLab's <c>Users.Current</c>,
    /// which is synchronous: it ignores the caller's token, blocks its thread for the HTTP client's five minutes and, being
    /// a connection that never answered, is retried twice more, so a probe's deadline could not stop it. A 401 to an OAuth
    /// credential is answered as every raw call answers it (<see cref="GitLabHttp.SendAsync(HttpRequestMessage, GitLabCredential, CancellationToken)"/>).
    /// A refusal is raised here, outside the resilience layer, already classified — as <see cref="GetMemberStandingAsync"/> raises
    /// its own — so the layer does not wrap it again or ask a 4xx twice; only a 5xx is thrown inside it, to be asked again.
    /// </summary>
    private async Task<(string Id, string Name)> ReadIdentityAsync(ProviderContext context, CancellationToken cancellationToken)
    {
        var (host, credential) = await ResolveCredentialAsync(context, cancellationToken).ConfigureAwait(false);
        var url = $"{host.TrimEnd('/')}/api/v4/user";

        var answer = await _resilience.ExecuteAsync(context.Instance, nameof(ProbeCredentialAsync), async ct => await AskIdentityAsync(url, credential, ct).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

        return answer.Refusal is { } refusal ? throw refusal : ParseIdentity(answer.Body!);
    }

    private static async Task<IdentityAnswer> AskIdentityAsync(string url, GitLabCredential credential, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await GitLabHttp.SendAsync(request, credential, cancellationToken).ConfigureAwait(false);

        if ((int)response.StatusCode >= 500) throw new HttpRequestException(StatusLine(response), null, response.StatusCode);

        if (response.IsSuccessStatusCode) return new IdentityAnswer(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false), null);

        return new IdentityAnswer(null, await IdentityRefusalAsync(response, credential, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// GitLab's refusal of the identity call: a 403 tagged <c>insufficient_scope</c> is the scope gap it names (the body is
    /// read for that tag, with the token struck from it), any other answer is its status and reason phrase — never its body,
    /// which an error page can fill with what it was sent.
    /// </summary>
    private static async Task<Exception> IdentityRefusalAsync(HttpResponseMessage response, GitLabCredential credential, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        var refused = new ProviderApiException(ProviderKind.GitLab, status, nameof(ProbeCredentialAsync), StatusLine(response), new HttpRequestException(StatusLine(response), null, response.StatusCode));

        if (status != 403) return refused;

        var body = CredentialNeedles.Strike(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false), [credential.Token]);

        return (Exception?)_unapproveScopeClassifier.ClassifyScope(status, body, body, nameof(ProbeCredentialAsync)) ?? refused;
    }

    private static string StatusLine(HttpResponseMessage response) => $"{(int)response.StatusCode} {response.ReasonPhrase}".TrimEnd();

    /// <summary>What the identity call came back with: the user's body, or the refusal to raise.</summary>
    private sealed record IdentityAnswer(string? Body, Exception? Refusal);

    /// <summary>The user's id and username from the <c>/user</c> body; anything else is not a GitLab user and fails the probe without saying anything about the token.</summary>
    internal static (string Id, string Name) ParseIdentity(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("id", out var id) && id.TryGetInt64(out var userId) && root.TryGetProperty("username", out var name) && name.ValueKind == JsonValueKind.String)
                return (userId.ToString(System.Globalization.CultureInfo.InvariantCulture), name.GetString()!);
        }
        catch (JsonException)
        {
            // Not JSON: the same answer as JSON that is not a user.
        }

        throw new InvalidOperationException("GitLab answered GET /user with something that is not a user");
    }

    /// <summary>
    /// Reads the token's OWN record via <c>GET /api/v4/personal_access_tokens/self</c>: the scopes it was granted, so
    /// capability warnings reflect the real PAT (GitLab returns the exact scope list the user ticked), and when it expires
    /// and whether it is still live, which nothing else tells CodeSpace — GitLab gives every new personal, project and
    /// group token an expiry, and a token that reaches it answers 401 to everything. Best-effort: the endpoint is
    /// token-only, so OAuth / impersonation tokens get 401/403 — any non-success or failure returns null, which reads as
    /// "unknown" (no false warnings, no false expiry) rather than "no scopes". Mirrors the raw-HTTP pattern used by
    /// CountViaXTotalAsync.
    /// </summary>
    private async Task<GitLabTokenSelf?> TryReadTokenSelfAsync(ProviderContext context, CancellationToken cancellationToken)
    {
        var (host, resolved) = await ResolveCredentialAsync(context, cancellationToken).ConfigureAwait(false);
        var url = $"{host.TrimEnd('/')}/api/v4/personal_access_tokens/self";

        // Without the way to ask for a replacement: an OAuth token is answered 401 here by design, and that 401 says nothing
        // about the token — asking would rotate a working pair every time the credential is probed.
        var credential = new GitLabCredential(resolved.Token, resolved.Type);

        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        try
        {
            using var response = await GitLabHttp.SendAsync(request, credential, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseTokenSelf(json);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>What <c>personal_access_tokens/self</c> says about a token. Each part is null when the body does not say it.</summary>
    internal sealed record GitLabTokenSelf(IReadOnlyList<string>? Scopes, DateTimeOffset? ExpiresAt, bool? Active);

    /// <summary>
    /// Pure parse of the <c>personal_access_tokens/self</c> body: the scopes (<see cref="ParseTokenScopes"/>), <c>expires_at</c>
    /// — a date, which GitLab takes as midnight UTC at its start, or a timestamp — and whether the token is live: <c>active</c>,
    /// and never when <c>revoked</c> is true. Null (not a default) for whatever is absent or malformed, so a caller never
    /// reads "does not say" as "never expires" or "not active".
    /// </summary>
    internal static GitLabTokenSelf ParseTokenSelf(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.ValueKind != JsonValueKind.Object) return new GitLabTokenSelf(null, null, null);

            return new GitLabTokenSelf(ParseTokenScopes(json), ReadExpiry(root), ReadActive(root));
        }
        catch (JsonException)
        {
            return new GitLabTokenSelf(null, null, null);
        }
    }

    private static DateTimeOffset? ReadExpiry(JsonElement root)
    {
        if (!root.TryGetProperty("expires_at", out var value) || value.ValueKind != JsonValueKind.String) return null;

        return DateTimeOffset.TryParse(value.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var at) ? at : null;
    }

    private static bool? ReadActive(JsonElement root)
    {
        if (root.TryGetProperty("revoked", out var revoked) && revoked.ValueKind == JsonValueKind.True) return false;
        if (root.TryGetProperty("active", out var active) && active.ValueKind is JsonValueKind.True or JsonValueKind.False) return active.GetBoolean();

        return null;
    }

    /// <summary>
    /// Pure parse of GitLab's <c>personal_access_tokens/self</c> body → the <c>scopes</c> array.
    /// Returns null (not empty) when the field is absent, empty, or the JSON is malformed, so callers
    /// treat the result as "unknown" rather than "zero scopes".
    /// </summary>
    internal static IReadOnlyList<string>? ParseTokenScopes(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("scopes", out var scopesEl) || scopesEl.ValueKind != JsonValueKind.Array) return null;

            var scopes = scopesEl.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();

            return scopes.Count > 0 ? scopes : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<RepositoryActorAccess> GetActorAccessAsync(ProviderContext context, RemoteRepository repository, CancellationToken cancellationToken)
    {
        // MEMBERSHIP only: report the actor's effective ROLE on this project. Whether that role is ENOUGH is
        // decided by the gate against the node's declared capability — not here. The token's SCOPE
        // (api/read_api) is a separate axis the gate checks too, so this stays "what role does this person
        // hold", independent of which write they do.
        var (host, credential) = await ResolveCredentialAsync(context, cancellationToken).ConfigureAwait(false);
        var url = $"{host.TrimEnd('/')}/api/v4/projects/{Uri.EscapeDataString(repository.ExternalId)}";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        try
        {
            using var response = await GitLabHttp.SendAsync(request, credential, cancellationToken).ConfigureAwait(false);
            Serilog.Log.Information("[preflight-gitlab] GET projects/{Id} → HTTP {Status}", repository.ExternalId, (int)response.StatusCode);

            // Can't even see the project → not a member / no access at all.
            if ((int)response.StatusCode is 403 or 404)
                return RepositoryActorAccess.Of(RepositoryRole.None);

            // Inconclusive (transient / unexpected) — never block a legitimate click on a flaky probe; the write stays the backstop.
            if (!response.IsSuccessStatusCode) return RepositoryActorAccess.Inconclusive;

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var level = ParseProjectAccessLevel(json);
            Serilog.Log.Information("[preflight-gitlab] project {Id} access_level={Level}", repository.ExternalId, level?.ToString() ?? "(null)");

            // Report the role; the gate compares it to what the capability needs. GitLab levels:
            // Guest 10, Reporter 20, Developer 30, Maintainer 40, Owner 50 → Read/Triage/Write/Maintain/Admin.
            return RepositoryActorAccess.Of(MapAccessLevel(level), GitLabRoleName(level));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Network blip / DNS / unexpected — don't block a legitimate click on an inconclusive probe.
            Serilog.Log.Warning(ex, "[preflight-gitlab] access probe for project {Id} failed — degrading to inconclusive", repository.ExternalId);
            return RepositoryActorAccess.Inconclusive;
        }
    }

    /// <summary>
    /// Maps a GitLab access_level to the neutral <see cref="RepositoryRole"/> ladder. null / unknown → None.
    /// Guest 10 → Read, Reporter 20 → Triage, Developer 30 → Write, Maintainer 40 → Maintain, Owner 50 → Admin.
    /// </summary>
    internal static RepositoryRole MapAccessLevel(int? level) => level switch
    {
        >= 50 => RepositoryRole.Admin,
        >= 40 => RepositoryRole.Maintain,
        >= 30 => RepositoryRole.Write,
        >= 20 => RepositoryRole.Triage,
        >= 10 => RepositoryRole.Read,
        _ => RepositoryRole.None
    };

    /// <summary>The GitLab-native role name for an access_level — phrases the gate's deny message in the
    /// terms the user sees in GitLab. null when there's no membership grant.</summary>
    private static string? GitLabRoleName(int? level) => level switch
    {
        >= 50 => "Owner",
        >= 40 => "Maintainer",
        >= 30 => "Developer",
        >= 20 => "Reporter",
        >= 10 => "Guest",
        _ => null
    };

    /// <summary>
    /// Pure parse of GitLab's <c>GET /projects/:id</c> body → the caller's effective access level: the max
    /// of <c>permissions.project_access.access_level</c> and <c>permissions.group_access.access_level</c>.
    /// Null when neither is present (a visible project the user holds no membership grant on) or the JSON
    /// is malformed — callers map null to RepositoryRole.None (no membership grant).
    /// </summary>
    internal static int? ParseProjectAccessLevel(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("permissions", out var perms) || perms.ValueKind != JsonValueKind.Object) return null;

            int? Read(string key) =>
                perms.TryGetProperty(key, out var access) && access.ValueKind == JsonValueKind.Object
                && access.TryGetProperty("access_level", out var lvl) && lvl.ValueKind == JsonValueKind.Number
                    ? lvl.GetInt32() : null;

            var project = Read("project_access");
            var group = Read("group_access");

            return project == null && group == null ? null : Math.Max(project ?? 0, group ?? 0);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<RemoteWebhook?> FindWebhookByCallbackUrlAsync(ProviderContext context, RemoteRepository repository, string callbackUrl, CancellationToken cancellationToken)
    {
        var (client, host, credential) = await BuildAuthedAsync(context, cancellationToken).ConfigureAwait(false);
        var projectId = int.Parse(repository.ExternalId);

        try
        {
            // GitLab's IProjectHooksClient exposes All as IEnumerable<ProjectHook>; we
            // scan once and pick the entry whose Url matches the callback we set at
            // registration time.
            return await _resilience.ExecuteAsync(context.Instance, nameof(FindWebhookByCallbackUrlAsync),
                _ => Task.FromResult(MatchHookByCallbackUrl(client.GetRepository(projectId).ProjectHooks.All, callbackUrl)),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Failing to LIST hooks fails the registration exactly as surely as failing to create
            // one, and for the same reasons (revoked token, no permission, instance down) — so the
            // operator gets the same evidence from either step.
            throw new ProviderWebhookRegistrationException(DescribeHookFailure(ex, CaptureHookRequest("GET", host, projectId, credential, null), credential.Token), ex);
        }
    }

    /// <summary>
    /// The wire URL is set via Uri so we compare strings via OrdinalIgnoreCase (the host component
    /// is case-insensitive; we tolerate trailing-slash drift the same way).
    /// </summary>
    private static RemoteWebhook? MatchHookByCallbackUrl(IEnumerable<ProjectHook> hooks, string callbackUrl)
    {
        foreach (var hook in hooks)
        {
            var hookUrl = hook.Url?.ToString();
            if (string.IsNullOrEmpty(hookUrl) || !string.Equals(hookUrl, callbackUrl, StringComparison.OrdinalIgnoreCase)) continue;

            // GitLab ProjectHook doesn't expose the flag-style "subscribed_events" string array we
            // model — events are individual booleans on the hook record. Named through the shared
            // mapping so a hook read back here and one we staged locally describe their events
            // identically; while this listed its own short names, "the set has grown" could never be
            // decided by comparing them.
            var subscribed = GitLabHookEvents.Names(hook.PushEvents, hook.MergeRequestsEvents, hook.IssuesEvents);

            return new RemoteWebhook { ExternalId = hook.Id.ToString(), CallbackUrl = hookUrl, SubscribedEvents = subscribed, Active = true };
        }

        return null;
    }

    public async Task<RemoteWebhook> RegisterWebhookAsync(ProviderContext context, RemoteRepository repository, WebhookRegistration request, CancellationToken cancellationToken)
    {
        var (client, host, credential) = await BuildAuthedAsync(context, cancellationToken).ConfigureAwait(false);
        var projectId = int.Parse(repository.ExternalId);
        var upsert = BuildHookUpsert(request);
        var payload = JsonSerializer.Serialize(upsert);
        var url = $"{host.TrimEnd('/')}/api/v4/projects/{projectId}/hooks";

        try
        {
            // GitLab takes a second hook at a URL a hook already has, and this create is raw HTTP, not NGitLab: a dropped
            // connection or a timeout reaches the wrapper as transient, and a blind re-send of a create that landed leaves
            // two hooks. A retry first looks for the hook at this registration's callback URL, which carries the row's own
            // id. A 4xx/5xx answer is thrown below as the registration's failure, which is not retried.
            return await _resilience.ExecuteNonIdempotentAsync(context.Instance, nameof(RegisterWebhookAsync), async _ =>
            {
                using var message = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json") };

                using var response = await GitLabHttp.SendAsync(message, credential, cancellationToken).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    // The refusal's body becomes last_error and the attempt's error, which any member can read: strike the token it may echo.
                    var refusal = CredentialNeedles.Strike(body, [credential.Token]);

                    throw new ProviderWebhookRegistrationException(
                        DescribeHookFailure(new HttpRequestException($"GitLab refused the hook with {(int)response.StatusCode}: {refusal}"), CaptureHookRequest("POST", host, projectId, credential, payload), credential.Token),
                        new HttpRequestException($"{(int)response.StatusCode}: {refusal}"));
                }

                return new RemoteWebhook
                {
                    ExternalId = JsonDocument.Parse(body).RootElement.GetProperty("id").GetRawText(),
                    CallbackUrl = request.CallbackUrl,
                    SubscribedEvents = GitLabHookEvents.ProjectHookAttributes.ToList(),
                    Active = true
                };
            }, _ => Task.FromResult(MatchHookByCallbackUrl(client.GetRepository(projectId).ProjectHooks.All, request.CallbackUrl)), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var sent = CaptureHookRequest("POST", host, projectId, credential, payload);
            throw new ProviderWebhookRegistrationException(DescribeHookFailure(ex, sent, credential.Token), ex);
        }
    }

    /// <summary>
    /// Every event a project hook can carry, subscribed. See
    /// <see cref="GitLabHookEvents.ProjectHookAttributes"/> for why the set is the provider's rather
    /// than the three this system reads.
    ///
    /// <para>NGitLab's <c>ProjectHookUpsert</c> types only a handful of the booleans, so the ones it
    /// does expose are set here and the rest are unreachable through it. That is why registration
    /// posts the body itself — a typed model that silently omits an attribute is the same failure as
    /// a substring test that silently omits one.</para>
    /// </summary>
    private static Dictionary<string, object> BuildHookUpsert(WebhookRegistration request)
    {
        var body = new Dictionary<string, object>
        {
            ["url"] = request.CallbackUrl,
            ["token"] = request.Secret,
            ["enable_ssl_verification"] = true
        };

        foreach (var attribute in GitLabHookEvents.ProjectHookAttributes) body[attribute] = true;

        return body;
    }

    /// <summary>
    /// What we sent, for an operator to read months later. NGitLab hands back neither the URL it
    /// composed nor the payload it serialised, so both are reproduced here — verified against a
    /// live instance: <c>{host}/api/v4/projects/{id}/hooks</c>, authenticated in the header the credential's type names
    /// (<see cref="GitLabCredential"/>), body serialised snake_case (which is why <see cref="_snakeCaseJson"/> reproduces it exactly).
    ///
    /// <para>The credential is masked because <c>PRIVATE-TOKEN</c> and <c>Authorization</c> are credential headers; the
    /// webhook secret is masked because it rides in a field named <c>token</c>. Two independent
    /// rules in <see cref="ProviderCallCapture"/>, so neither secret depends on the other's rule.</para>
    /// </summary>
    private static CapturedProviderRequest CaptureHookRequest(string method, string host, int projectId, GitLabCredential credential, string? body)
    {
        var headers = new Dictionary<string, string> { [credential.HeaderName] = credential.HeaderValue };

        return ProviderCallCapture.CaptureRedacted(method, $"{host.TrimEnd('/')}/api/v4/projects/{projectId}/hooks", headers, body, new[] { credential.Token });
    }

    /// <summary>
    /// Pull the status and the response body back out of whatever the call threw. The SDK exception
    /// is rarely the one we caught — the resilience layer translates it and the scope mapper replaces
    /// it — so we look down the chain for the shape that still knows what GitLab said. Finding
    /// nothing is itself informative: no status means the call never got an answer.
    ///
    /// <para>The body is the SDK's raw copy of GitLab's answer — the resilience translation strikes only the message —
    /// so the <paramref name="token"/> the request presented is struck from it here: the attempt row is readable by any
    /// member of the team, and a GitLab (or a proxy) that quotes the credential it rejected would hand it to all of them.</para>
    /// </summary>
    private static ProviderCallDiagnostic DescribeHookFailure(Exception exception, CapturedProviderRequest request, string token)
    {
        var gitLab = ProviderCallCapture.FindInChain<GitLabException>(exception);

        return new ProviderCallDiagnostic
        {
            StatusCode = gitLab == null ? null : (int)gitLab.StatusCode,
            ResponseBody = ProviderCallCapture.Clamp(CredentialNeedles.Strike(ReadErrorBody(gitLab), [token])),
            Request = request
        };
    }

    /// <summary>NGitLab keeps the parsed error body in ErrorObject; ErrorMessage is what it could salvage when the body wasn't the shape it expected.</summary>
    private static string? ReadErrorBody(GitLabException? exception)
    {
        if (exception == null) return null;

        return exception.ErrorObject == null ? exception.ErrorMessage : JsonSerializer.Serialize(exception.ErrorObject);
    }

    public async Task DeleteWebhookAsync(ProviderContext context, RemoteRepository repository, string externalWebhookId, CancellationToken cancellationToken)
    {
        var (client, _, credential) = await BuildAuthedAsync(context, cancellationToken).ConfigureAwait(false);

        await _resilience.ExecuteAsync(context.Instance, nameof(DeleteWebhookAsync), ResentOnceIfRefused(credential, _ =>
        {
            var projectId = int.Parse(repository.ExternalId);
            client.GetRepository(projectId).ProjectHooks.Delete(int.Parse(externalWebhookId));
            return Task.CompletedTask;
        }), cancellationToken).ConfigureAwait(false);
    }

    public bool VerifySignature(string body, IReadOnlyDictionary<string, string> headers, string secret) => _signatureVerifier.Verify(body, headers, secret);

    public NormalizedEvent? Normalize(Guid repositoryId, string body, IReadOnlyDictionary<string, string> headers) => _eventNormalizer.Normalize(repositoryId, body, headers);

    // ── Repository source (Code browser): branches, one tree level, single file ──

    public async Task<IReadOnlyList<RemoteBranch>> ListBranchesAsync(ProviderContext context, RemoteRepository repository, CancellationToken cancellationToken)
    {
        var client = await BuildClientAsync(context, cancellationToken).ConfigureAwait(false);

        return await _resilience.ExecuteAsync(context.Instance, nameof(ListBranchesAsync), _ =>
        {
            var projectId = int.Parse(repository.ExternalId);
            var branches = client.GetRepository(projectId).Branches.All.ToList();
            var mapped = branches.Select(b => ToRemoteBranch(b, repository.DefaultBranch)).ToList();
            return Task.FromResult((IReadOnlyList<RemoteBranch>)mapped);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RemoteTreeEntry>> ListTreeAsync(ProviderContext context, RemoteRepository repository, string? path, string? reference, CancellationToken cancellationToken)
    {
        var client = await BuildClientAsync(context, cancellationToken).ConfigureAwait(false);

        var gitRef = string.IsNullOrWhiteSpace(reference) ? repository.DefaultBranch : reference;
        var folder = (path ?? string.Empty).Trim('/');

        return await _resilience.ExecuteAsync(context.Instance, nameof(ListTreeAsync), _ =>
        {
            var projectId = int.Parse(repository.ExternalId);

            // Non-recursive: one level under `folder` (null ⇒ root) on `gitRef` — the browser drills in lazily.
            var options = new RepositoryGetTreeOptions
            {
                Path = string.IsNullOrEmpty(folder) ? null : folder,
                Ref = gitRef,
                Recursive = false
            };
            var tree = client.GetRepository(projectId).GetTree(options);
            var mapped = tree.Select(ToRemoteTreeEntry).ToList();
            return Task.FromResult((IReadOnlyList<RemoteTreeEntry>)mapped);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemoteFileContent> GetFileAsync(ProviderContext context, RemoteRepository repository, string path, string? reference, CancellationToken cancellationToken)
    {
        var client = await BuildClientAsync(context, cancellationToken).ConfigureAwait(false);

        var gitRef = string.IsNullOrWhiteSpace(reference) ? repository.DefaultBranch : reference;
        var filePath = path.Trim('/');

        return await _resilience.ExecuteAsync(context.Instance, nameof(GetFileAsync), _ =>
        {
            var projectId = int.Parse(repository.ExternalId);
            var file = client.GetRepository(projectId).Files.Get(filePath, gitRef);
            return Task.FromResult(FileContentDecoder.Build(filePath, ExtractFileName(filePath), DecodeContent(file), file.BlobId, file.Size));
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>GitLab's Files.Get always returns base64. Empty string ⇒ a legitimately empty file (empty bytes, not truncated).</summary>
    private static byte[] DecodeContent(FileData file) =>
        string.IsNullOrEmpty(file.Content) ? Array.Empty<byte>() : Convert.FromBase64String(file.Content);

    private static string ExtractFileName(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash >= 0 ? path[(slash + 1)..] : path;
    }

    private static RemoteBranch ToRemoteBranch(Branch branch, string defaultBranch) => new()
    {
        Name = branch.Name,
        CommitSha = branch.Commit?.Id.ToString(),
        IsDefault = string.Equals(branch.Name, defaultBranch, StringComparison.Ordinal),
        Protected = branch.Protected
    };

    private static RemoteTreeEntry ToRemoteTreeEntry(Tree entry) => new()
    {
        Name = entry.Name,
        Path = entry.Path,
        Type = RepositoryTreeEntryTypeMap.From(entry.Type.ToString()),
        // GitLab's tree listing doesn't carry per-entry size; the file fetch reports it instead.
        Size = null,
        Sha = entry.Id.ToString()
    };

    // ── Repository history (Code tab): latest commit (header bar) + per-entry last commit (file rows) ──

    // GitLab's /repository/commits supports a `path` filter and returns latest-first — exactly what the
    // header bar + per-entry columns need. We hit it via raw REST (NGitLab's ICommitClient has no request-
    // shaped GetAll overload in this version) — genuinely async, so the bounded map gets real concurrency.
    private static readonly JsonSerializerOptions _snakeCaseJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public async Task<RemoteCommitSummary?> GetLatestCommitAsync(ProviderContext context, RemoteRepository repository, string? path, string? reference, CancellationToken cancellationToken)
    {
        var (_, host, credential) = await BuildAuthedAsync(context, cancellationToken).ConfigureAwait(false);
        var gitRef = string.IsNullOrWhiteSpace(reference) ? repository.DefaultBranch : reference;
        var projectId = int.Parse(repository.ExternalId);

        return await _resilience.ExecuteAsync(context.Instance, nameof(GetLatestCommitAsync), async _ =>
            await FetchLatestCommitAsync(host, credential, projectId, gitRef, (path ?? string.Empty).Trim('/'), cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, RemoteCommitSummary>> ListPathCommitsAsync(ProviderContext context, RemoteRepository repository, IReadOnlyList<string> paths, string? reference, CancellationToken cancellationToken)
    {
        var (_, host, credential) = await BuildAuthedAsync(context, cancellationToken).ConfigureAwait(false);
        var gitRef = string.IsNullOrWhiteSpace(reference) ? repository.DefaultBranch : reference;
        var projectId = int.Parse(repository.ExternalId);

        // One commit lookup per entry, bounded (cap 8) + best-effort (a path that fails is omitted).
        return await BoundedParallelMap.RunAsync<RemoteCommitSummary>(paths, 8,
            (entryPath, ct) => FetchLatestCommitAsync(host, credential, projectId, gitRef, entryPath.Trim('/'), ct),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<RemoteCommitSummary?> FetchLatestCommitAsync(string host, GitLabCredential credential, int projectId, string gitRef, string path, CancellationToken cancellationToken)
    {
        var url = $"{host.TrimEnd('/')}/api/v4/projects/{projectId}/repository/commits?per_page=1&ref_name={Uri.EscapeDataString(gitRef)}";
        if (!string.IsNullOrEmpty(path)) url += $"&path={Uri.EscapeDataString(path)}";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        using var response = await GitLabHttp.SendAsync(request, credential, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var commit = JsonSerializer.Deserialize<List<GitLabCommitJson>>(json, _snakeCaseJson)?.FirstOrDefault();
        if (commit is null) return null;

        return new RemoteCommitSummary
        {
            Sha = commit.Id ?? string.Empty,
            ShortSha = string.IsNullOrEmpty(commit.ShortId) ? CommitSummaryText.ShortSha(commit.Id) : commit.ShortId,
            Message = CommitSummaryText.FirstLine(string.IsNullOrEmpty(commit.Title) ? commit.Message : commit.Title),
            AuthorName = commit.AuthorName,
            AuthorAvatarUrl = null,   // GitLab commits don't carry an author avatar URL
            CommittedDate = commit.CommittedDate,
            WebUrl = commit.WebUrl
        };
    }

    private sealed record GitLabCommitJson(string? Id, string? ShortId, string? Title, string? Message, string? AuthorName, DateTimeOffset? CommittedDate, string? WebUrl);

    // ── Repository insights (Code tab right rail): stats + languages ──

    public async Task<RemoteRepositoryStats> GetStatsAsync(ProviderContext context, RemoteRepository repository, CancellationToken cancellationToken)
    {
        var (client, host, credential) = await BuildAuthedAsync(context, cancellationToken).ConfigureAwait(false);
        var projectId = int.Parse(repository.ExternalId);

        return await _resilience.ExecuteAsync(context.Instance, nameof(GetStatsAsync), async _ =>
        {
            // statistics=true populates Project.Statistics (commit count + storage). One call covers
            // stars/forks too. Branch/tag/release counts come from the X-Total header, best-effort.
            var project = await client.Projects.GetByIdAsync(projectId, new SingleProjectQuery { Statistics = true }).ConfigureAwait(false);

            var branches = await CountResourceViaXTotalAsync(host, credential, $"projects/{projectId}/repository/branches", cancellationToken).ConfigureAwait(false);
            var tags = await CountResourceViaXTotalAsync(host, credential, $"projects/{projectId}/repository/tags", cancellationToken).ConfigureAwait(false);
            var releases = await CountResourceViaXTotalAsync(host, credential, $"projects/{projectId}/releases", cancellationToken).ConfigureAwait(false);

            return new RemoteRepositoryStats
            {
                Stars = project.StarCount,
                Forks = project.ForksCount,
                CommitCount = project.Statistics?.CommitCount,
                StorageBytes = project.Statistics?.StorageSize,
                BranchCount = branches,
                TagCount = tags,
                ReleaseCount = releases
            };
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemoteRelease?> GetLatestReleaseAsync(ProviderContext context, RemoteRepository repository, CancellationToken cancellationToken)
    {
        var client = await BuildClientAsync(context, cancellationToken).ConfigureAwait(false);

        return await _resilience.ExecuteAsync(context.Instance, nameof(GetLatestReleaseAsync), _ =>
        {
            var projectId = int.Parse(repository.ExternalId);

            // GitLab returns releases newest-first (released_at desc), so the first is the latest. The
            // iterator is lazy — FirstOrDefault pulls only what it needs. Null when the project has none.
            var release = client.GetReleases(projectId).All.FirstOrDefault();
            return Task.FromResult(release == null ? null : ToRemoteRelease(release, repository));
        }, cancellationToken).ConfigureAwait(false);
    }

    private static RemoteRelease ToRemoteRelease(ReleaseInfo release, RemoteRepository repository) => new()
    {
        TagName = release.TagName,
        Name = string.IsNullOrWhiteSpace(release.Name) ? null : release.Name,
        // ReleasedAt is a non-nullable DateTime on NGitLab — default means "no date reported".
        PublishedDate = release.ReleasedAt == default ? null : new DateTimeOffset(DateTime.SpecifyKind(release.ReleasedAt, DateTimeKind.Utc), TimeSpan.Zero),
        WebUrl = string.IsNullOrWhiteSpace(release.Links?.Self) ? $"{repository.WebUrl}/-/releases/{release.TagName}" : release.Links!.Self,
        IsPrerelease = false   // GitLab releases have no pre-release flag.
    };

    // ── IReleaseCatalogCapability ──

    public async Task<IReadOnlyList<RemoteRelease>> ListReleasesAsync(ProviderContext context, RemoteRepository repository, int page, int perPage, CancellationToken cancellationToken)
    {
        var client = await BuildClientAsync(context, cancellationToken).ConfigureAwait(false);

        return await _resilience.ExecuteAsync(context.Instance, nameof(ListReleasesAsync), _ =>
        {
            var projectId = int.Parse(repository.ExternalId);
            var skip = (page - 1) * perPage;
            var releases = client.GetReleases(projectId).All.Skip(skip).Take(perPage).ToList();

            // GitLab returns releases newest-first, so the first item on page 1 is the latest.
            return Task.FromResult((IReadOnlyList<RemoteRelease>)releases.Select((r, i) => ToRemoteReleaseDetail(r, repository, isLatest: page == 1 && i == 0)).ToList());
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RemoteTag>> ListTagsAsync(ProviderContext context, RemoteRepository repository, int page, int perPage, CancellationToken cancellationToken)
    {
        var client = await BuildClientAsync(context, cancellationToken).ConfigureAwait(false);

        return await _resilience.ExecuteAsync(context.Instance, nameof(ListTagsAsync), _ =>
        {
            var projectId = int.Parse(repository.ExternalId);
            var skip = (page - 1) * perPage;
            var tags = client.GetRepository(projectId).Tags.All.Skip(skip).Take(perPage).ToList();

            return Task.FromResult((IReadOnlyList<RemoteTag>)tags.Select(t => new RemoteTag
            {
                Name = t.Name,
                CommitSha = t.Commit?.Id.ToString() ?? string.Empty,
                Message = string.IsNullOrWhiteSpace(t.Message) ? null : t.Message,
                WebUrl = $"{repository.WebUrl}/-/tags/{Uri.EscapeDataString(t.Name)}"
            }).ToList());
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemoteRelease> GetReleaseAsync(ProviderContext context, RemoteRepository repository, string tag, CancellationToken cancellationToken)
    {
        var client = await BuildClientAsync(context, cancellationToken).ConfigureAwait(false);

        return await _resilience.ExecuteAsync(context.Instance, nameof(GetReleaseAsync), _ =>
        {
            var projectId = int.Parse(repository.ExternalId);
            var releases = client.GetReleases(projectId);

            var release = releases[tag];   // by-tag indexer

            // "Latest" badge: the newest release (releases come back released_at-desc) is the latest.
            var latest = releases.All.FirstOrDefault();
            var isLatest = latest != null && latest.TagName == release.TagName;

            return Task.FromResult(ToRemoteReleaseDetail(release, repository, isLatest));
        }, cancellationToken).ConfigureAwait(false);
    }

    private static RemoteRelease ToRemoteReleaseDetail(ReleaseInfo r, RemoteRepository repository, bool isLatest)
    {
        var assets = new List<RemoteReleaseAsset>();
        // Source archives (zip/tar.gz/tar.bz2/tar) GitLab generates per release.
        foreach (var s in r.Assets?.Sources ?? Array.Empty<ReleaseAssetSource>())
            assets.Add(new RemoteReleaseAsset { Name = $"Source code ({s.Format})", DownloadUrl = s.Url, SizeBytes = null });
        // Uploaded/linked assets.
        foreach (var l in r.Assets?.Links ?? Array.Empty<ReleaseLink>())
            assets.Add(new RemoteReleaseAsset { Name = l.Name, DownloadUrl = string.IsNullOrWhiteSpace(l.DirectAssetUrl) ? l.Url : l.DirectAssetUrl, SizeBytes = null });

        return new RemoteRelease
        {
            TagName = r.TagName,
            Name = string.IsNullOrWhiteSpace(r.Name) ? null : r.Name,
            Body = string.IsNullOrWhiteSpace(r.Description) ? null : r.Description,
            AuthorLogin = r.Author?.Username,
            PublishedDate = r.ReleasedAt == default ? null : new DateTimeOffset(DateTime.SpecifyKind(r.ReleasedAt, DateTimeKind.Utc), TimeSpan.Zero),
            WebUrl = string.IsNullOrWhiteSpace(r.Links?.Self) ? $"{repository.WebUrl}/-/releases/{r.TagName}" : r.Links!.Self,
            IsPrerelease = false,
            IsLatest = isLatest,
            Assets = assets
        };
    }

    public async Task<IReadOnlyList<RemoteLanguage>> GetLanguagesAsync(ProviderContext context, RemoteRepository repository, CancellationToken cancellationToken)
    {
        var (_, host, credential) = await BuildAuthedAsync(context, cancellationToken).ConfigureAwait(false);
        var projectId = int.Parse(repository.ExternalId);

        return await _resilience.ExecuteAsync(context.Instance, nameof(GetLanguagesAsync), async _ =>
        {
            // GitLab's /languages returns { "C#": 97.4, ... } — already percentages. Best-effort.
            var url = $"{host.TrimEnd('/')}/api/v4/projects/{projectId}/languages";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);

            using var response = await GitLabHttp.SendAsync(request, credential, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return (IReadOnlyList<RemoteLanguage>)Array.Empty<RemoteLanguage>();

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var percents = JsonSerializer.Deserialize<Dictionary<string, double>>(json) ?? new Dictionary<string, double>();
            return LanguageBreakdown.FromPercents(percents);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Item count for a paginated GitLab list via the X-Total header (per_page=1). Best-effort → null on any failure.</summary>
    private static async Task<int?> CountResourceViaXTotalAsync(string host, GitLabCredential credential, string path, CancellationToken cancellationToken)
    {
        try
        {
            var url = $"{host.TrimEnd('/')}/api/v4/{path}?per_page=1";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);

            using var response = await GitLabHttp.SendAsync(request, credential, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            if (response.Headers.TryGetValues("X-Total", out var values) && int.TryParse(values.FirstOrDefault(), out var total))
                return total;

            return null;
        }
        catch
        {
            return null;
        }
    }

    // ── Repository markdown render (Code tab README): GitLab's own /markdown renderer ──

    public async Task<RemoteRenderedMarkdown> RenderMarkdownAsync(ProviderContext context, RemoteRepository repository, string markdown, CancellationToken cancellationToken)
    {
        var (_, host, credential) = await BuildAuthedAsync(context, cancellationToken).ConfigureAwait(false);

        return await _resilience.ExecuteAsync(context.Instance, nameof(RenderMarkdownAsync), async _ =>
        {
            // `project` = group/repo so issue/MR/user references resolve like on the GitLab site.
            var url = $"{host.TrimEnd('/')}/api/v4/markdown";
            var body = JsonSerializer.Serialize(new { text = markdown, gfm = true, project = repository.FullPath });

            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

            using var response = await GitLabHttp.SendAsync(request, credential, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var rendered = JsonSerializer.Deserialize<GitLabMarkdownResponse>(json, _snakeCaseJson);
            return new RemoteRenderedMarkdown { Html = rendered?.Html ?? string.Empty };
        }, cancellationToken).ConfigureAwait(false);
    }

    private sealed record GitLabMarkdownResponse(string? Html);

    private async Task<GitLabClient> BuildClientAsync(ProviderContext context, CancellationToken cancellationToken)
        => (await BuildAuthedAsync(context, cancellationToken).ConfigureAwait(false)).Client;

    // Like BuildClientAsync but also surfaces the host + credential for the raw calls NGitLab doesn't wrap.
    // One auth resolve serves both (no double round-trip).
    private async Task<(GitLabClient Client, string Host, GitLabCredential Credential)> BuildAuthedAsync(ProviderContext context, CancellationToken cancellationToken)
    {
        var (host, credential) = await ResolveCredentialAsync(context, cancellationToken).ConfigureAwait(false);

        return (GitLabHttp.NewClient(host, credential), host, credential);
    }

    /// <summary>The host every call goes to (the API URL, else the base URL) and the credential to present there, in the header its type names.</summary>
    private async Task<(string Host, GitLabCredential Credential)> ResolveCredentialAsync(ProviderContext context, CancellationToken cancellationToken)
    {
        var auth = await _authResolver.ResolveAsync(context, cancellationToken).ConfigureAwait(false);
        var host = string.IsNullOrWhiteSpace(context.Instance.ApiUrl) ? context.Instance.BaseUrl : context.Instance.ApiUrl;

        return (host, new GitLabCredential(auth.Token, context.Credential.AuthType, RecoveryFor(context)));
    }

    /// <summary>
    /// How a call answered 401 asks for another token: through the resolver, which adopts the one a newer refresh stored or
    /// rotates. Only an OAuth credential has one — a personal, project or group access token is the same token whenever it is
    /// asked for, so its 401 is its answer.
    /// </summary>
    private Func<string, CancellationToken, Task<string?>>? RecoveryFor(ProviderContext context) =>
        context.Credential.AuthType != AuthType.OAuth ? null : async (rejected, cancellationToken) => (await _authResolver.InvalidateAsync(context, rejected, cancellationToken).ConfigureAwait(false))?.Token;

    private static RemoteRepository ToRemoteRepository(Project project) => new()
    {
        ExternalId = project.Id.ToString(),
        NamespacePath = project.Namespace?.FullPath ?? string.Empty,
        Name = project.Name,
        FullPath = project.PathWithNamespace,
        DefaultBranch = project.DefaultBranch ?? "main",
        Visibility = MapVisibilityFromString(project.VisibilityLevel.ToString()),
        Description = project.Description,
        WebUrl = project.WebUrl,
        CloneUrlHttps = project.HttpUrl,
        CloneUrlSsh = project.SshUrl,
        Archived = project.Archived
    };

    private static RepositoryVisibility MapVisibilityFromString(string? visibility) => visibility?.ToLowerInvariant() switch
    {
        "public" => RepositoryVisibility.Public,
        "internal" => RepositoryVisibility.Internal,
        _ => RepositoryVisibility.Private
    };

    // GitLab's filter is single-valued; Draft is orthogonal so we pass through to `opened`
    // and let ToRemotePullRequest reapply the Draft distinction. Merged uses GitLab's
    // dedicated `merged` filter so we don't have to refetch and post-filter.
    private static GitLabMergeRequestState? MapStateFilterToGitLab(PullRequestState? state) => state switch
    {
        null => null,
        PullRequestState.Open or PullRequestState.Draft => GitLabMergeRequestState.opened,
        PullRequestState.Merged => GitLabMergeRequestState.merged,
        PullRequestState.Closed => GitLabMergeRequestState.closed,
        _ => null
    };

    private static RemotePullRequest ToRemotePullRequest(MergeRequest mr, IReadOnlyDictionary<string, string?> labelColors)
    {
        // NGitLab populates Description on list responses too, so we can compute task
        // counts here without needing the detail fetch. Body itself stays absent from
        // the list payload (omitted below) to keep wire size minimal — only the small
        // int counts make it through.
        var (tasksDone, tasksTotal) = CodeSpace.Core.Services.Providers.Markdown.TaskListCounter.Count(mr.Description);
        return new RemotePullRequest
        {
            ExternalId = mr.Id.ToString(),
            Number = (int)mr.Iid,
            Title = mr.Title,
            State = ToPullRequestState(mr),
            SourceBranch = mr.SourceBranch ?? string.Empty,
            TargetBranch = mr.TargetBranch ?? string.Empty,
            AuthorLogin = mr.Author?.Username,
            AuthorAvatarUrl = mr.Author?.AvatarURL,
            CommentsCount = mr.UserNotesCount,
            CreatedDate = new DateTimeOffset(DateTime.SpecifyKind(mr.CreatedAt, DateTimeKind.Utc), TimeSpan.Zero),
            UpdatedDate = new DateTimeOffset(DateTime.SpecifyKind(mr.UpdatedAt, DateTimeKind.Utc), TimeSpan.Zero),
            MergedDate = mr.MergedAt.HasValue ? new DateTimeOffset(DateTime.SpecifyKind(mr.MergedAt.Value, DateTimeKind.Utc), TimeSpan.Zero) : null,
            ClosedDate = mr.ClosedAt.HasValue ? new DateTimeOffset(DateTime.SpecifyKind(mr.ClosedAt.Value, DateTimeKind.Utc), TimeSpan.Zero) : null,
            WebUrl = mr.WebUrl,
            Labels = ToLabelRefs(mr.Labels, labelColors),
            MilestoneTitle = mr.Milestone?.Title,
            TasksCompleted = tasksDone,
            TasksTotal = tasksTotal
        };
    }

    /// <summary>
    /// Detail variant — populates Body + assignees + reviewers + milestone. GitLab returns
    /// ChangesCount as a string ("12 files") rather than int additions/deletions, so we leave
    /// the +/- stat fields null and let the SPA degrade gracefully (no "+N -M" badge for
    /// GitLab) instead of shipping a string parser.
    /// </summary>
    private static RemotePullRequest ToRemotePullRequestDetail(MergeRequest mr, IReadOnlyDictionary<string, string?> labelColors)
    {
        var baseline = ToRemotePullRequest(mr, labelColors);
        return baseline with
        {
            HeadSha = mr.Sha,
            Body = mr.Description,
            Assignees = mr.Assignees?.Select(a => a.Username).Where(u => !string.IsNullOrEmpty(u)).ToList() ?? new List<string>(),
            RequestedReviewers = mr.Reviewers?.Select(r => r.Username).Where(u => !string.IsNullOrEmpty(u)).ToList() ?? new List<string>(),
            MilestoneTitle = mr.Milestone?.Title
        };
    }

    /// <summary>
    /// Maps GitLab's bare label-name array onto our colour-aware <see cref="LabelRef"/>
    /// shape, looking each name up in the per-project colour map. Missing entries return
    /// a colour-less LabelRef — the SPA falls back to a deterministic name-hash palette.
    /// </summary>
    private static List<LabelRef> ToLabelRefs(IEnumerable<string>? names, IReadOnlyDictionary<string, string?> labelColors)
    {
        if (names == null) return new List<LabelRef>();
        var result = new List<LabelRef>();
        foreach (var name in names)
        {
            if (string.IsNullOrEmpty(name)) continue;
            labelColors.TryGetValue(name, out var colour);
            result.Add(new LabelRef { Name = name, Color = colour });
        }
        return result;
    }

    private static RemotePullRequestCommit ToRemotePullRequestCommit(NGitLab.Models.Commit c)
    {
        var fullSha = c.Id.ToString();
        return new RemotePullRequestCommit
        {
            Sha = fullSha,
            ShortSha = string.IsNullOrEmpty(c.ShortId) ? (fullSha.Length >= 7 ? fullSha[..7] : fullSha) : c.ShortId,
            Title = c.Title ?? c.Message?.Split('\n', 2)[0] ?? string.Empty,
            // GitLab returns Title separately; Message is the full multi-line text. If Message
            // is longer than Title, the rest IS the body.
            Body = c.Message != null && c.Title != null && c.Message.Length > c.Title.Length
                ? c.Message[c.Title.Length..].TrimStart('\n').Trim()
                : null,
            AuthorLogin = null,    // GitLab Commit doesn't expose the author's GitLab login,
            AuthorAvatarUrl = null, // only the git author Name + Email. UI shows those instead.
            AuthorName = c.AuthorName,
            AuthorEmail = c.AuthorEmail,
            AuthoredDate = new DateTimeOffset(DateTime.SpecifyKind(c.AuthoredDate, DateTimeKind.Utc), TimeSpan.Zero),
            WebUrl = c.WebUrl
        };
    }

    private static RemotePullRequestFile ToRemotePullRequestFile(NGitLab.Models.Change ch)
    {
        var status = ch.NewFile ? FileChangeStatus.Added
            : ch.DeletedFile ? FileChangeStatus.Removed
            : ch.RenamedFile ? FileChangeStatus.Renamed
            : FileChangeStatus.Modified;

        // GitLab's Diff is the unified-diff body (same shape as GitHub's Patch). Counts aren't
        // surfaced per-file, so we count `+`/`-` lines from the diff text itself. Cheap and
        // matches what GitHub's API returns — for a binary file the diff is null, counts 0.
        var (additions, deletions) = CountDiffLines(ch.Diff);

        return new RemotePullRequestFile
        {
            FileName = ch.NewPath ?? ch.OldPath ?? string.Empty,
            PreviousFileName = ch.RenamedFile ? ch.OldPath : null,
            Status = status,
            Additions = additions,
            Deletions = deletions,
            Patch = string.IsNullOrEmpty(ch.Diff) ? null : ch.Diff
        };
    }

    private static (int additions, int deletions) CountDiffLines(string? diff)
    {
        if (string.IsNullOrEmpty(diff)) return (0, 0);

        var additions = 0;
        var deletions = 0;

        foreach (var line in diff.Split('\n'))
        {
            // Skip the patch headers: hunk anchors `@@` and full-line markers `+++`/`---`.
            if (line.StartsWith("@@", StringComparison.Ordinal)) continue;
            if (line.StartsWith("+++", StringComparison.Ordinal)) continue;
            if (line.StartsWith("---", StringComparison.Ordinal)) continue;

            if (line.StartsWith('+')) additions++;
            else if (line.StartsWith('-')) deletions++;
        }

        return (additions, deletions);
    }

    private static PullRequestState ToPullRequestState(MergeRequest mr)
    {
        return mr.State?.ToLowerInvariant() switch
        {
            "merged" => PullRequestState.Merged,
            "closed" => PullRequestState.Closed,
            "locked" => PullRequestState.Closed,
            "opened" when mr.Draft => PullRequestState.Draft,
            _ => PullRequestState.Open
        };
    }
}
