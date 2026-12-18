using System.Text.Json;
using CodeSpace.Core.Services.Providers.Events;
using CodeSpace.Core.Services.Providers.GitLab;
using CodeSpace.Core.Services.Providers.GitLab.Events;
using CodeSpace.Messages.Events.Issue;
using CodeSpace.Messages.Events.PullRequest;
using CodeSpace.Messages.Events.Push;
using Shouldly;

namespace CodeSpace.UnitTests.Providers.GitLab;

[Trait("Category", "Unit")]
public class GitLabEventNormalizerTests
{
    private readonly GitLabEventNormalizer _normalizer = new(new ProviderEventSubscriptionRegistry(new IProviderEventSubscription[]
    {
        new GitLabPushEventSubscription(),
        new GitLabMergeRequestEventSubscription(),
        new GitLabIssueEventSubscription()
    }));
    private readonly Guid _repositoryId = Guid.NewGuid();

    [Fact]
    public void Normalize_returns_null_when_event_header_missing()
    {
        _normalizer.Normalize(_repositoryId, "{}", new Dictionary<string, string>()).ShouldBeNull();
    }

    [Fact]
    public void Normalize_returns_null_for_unhandled_event_type()
    {
        var headers = new Dictionary<string, string> { ["X-Gitlab-Event"] = "Wiki Page Hook" };

        _normalizer.Normalize(_repositoryId, "{}", headers).ShouldBeNull();
    }

    [Fact]
    public void Normalize_throws_on_non_json_body()
    {
        // Pins the contract WebhookIngestionService.PublishNormalizedEventAsync relies on: a
        // signed-but-unparseable body surfaces as a catchable JsonException, which the ingestion
        // boundary turns into a 200 + malformed_payload audit instead of a 500.
        var headers = new Dictionary<string, string> { ["X-Gitlab-Event"] = "Merge Request Hook" };

        Should.Throw<JsonException>(() => _normalizer.Normalize(_repositoryId, "not json at all", headers));
    }

    [Fact]
    public void Normalize_throws_on_wrong_shape_payload()
    {
        // Valid JSON but missing object_attributes the normalizer requires → KeyNotFoundException,
        // the other exception type the ingestion boundary catches.
        var headers = new Dictionary<string, string> { ["X-Gitlab-Event"] = "Merge Request Hook" };

        Should.Throw<KeyNotFoundException>(() => _normalizer.Normalize(_repositoryId, """{"object_kind":"merge_request"}""", headers));
    }

    [Fact]
    public void Normalize_throws_on_non_int32_iid()
    {
        // A GitLab `iid` too large for Int32 → GetInt32() throws FormatException, the numeric-parse
        // case WebhookIngestionService's malformed-payload catch must also handle (else it 500s).
        var headers = new Dictionary<string, string> { ["X-Gitlab-Event"] = "Merge Request Hook" };
        var body = """{"object_kind":"merge_request","user":{"id":1,"username":"u"},"object_attributes":{"id":99,"iid":99999999999,"title":"x","url":"x","source_branch":"f","target_branch":"main","action":"open"}}""";

        Should.Throw<FormatException>(() => _normalizer.Normalize(_repositoryId, body, headers));
    }

    [Fact]
    public void Normalize_push_hook_returns_PushReceivedEvent()
    {
        var headers = new Dictionary<string, string>
        {
            ["X-Gitlab-Event"] = "Push Hook",
            ["X-Gitlab-Event-UUID"] = "uuid-123"
        };
        var body = """
            {
              "object_kind": "push",
              "before": "before-sha",
              "after": "after-sha",
              "ref": "refs/heads/main",
              "user_id": 4,
              "user_name": "John Doe",
              "user_username": "jsmith",
              "commits": [
                { "id": "abc", "message": "Update", "author": { "name": "Jane", "email": "j@x" } }
              ]
            }
            """;

        var result = _normalizer.Normalize(_repositoryId, body, headers).ShouldBeOfType<PushReceivedEvent>();

        result.RepositoryId.ShouldBe(_repositoryId);
        result.ProviderEventId.ShouldBe("uuid-123");
        result.Ref.ShouldBe("refs/heads/main");
        result.BeforeSha.ShouldBe("before-sha");
        result.AfterSha.ShouldBe("after-sha");
        result.PusherExternalId.ShouldBe("4");
        result.PusherName.ShouldBe("John Doe");
        result.Commits.Count.ShouldBe(1);
    }

    [Fact]
    public void Normalize_merge_request_open_returns_PullRequestOpenedEvent()
    {
        var headers = new Dictionary<string, string> { ["X-Gitlab-Event"] = "Merge Request Hook" };
        var body = """
            {
              "object_kind": "merge_request",
              "user": { "id": 1, "username": "alice" },
              "object_attributes": {
                "id": 99,
                "iid": 5,
                "title": "MR Title",
                "description": "Description",
                "source_branch": "feature",
                "target_branch": "main",
                "action": "open",
                "url": "https://gitlab.com/acme/repo/-/merge_requests/5"
              }
            }
            """;

        var result = _normalizer.Normalize(_repositoryId, body, headers).ShouldBeOfType<PullRequestOpenedEvent>();

        result.ExternalPullRequestId.ShouldBe("99");
        result.Number.ShouldBe(5);
        result.Title.ShouldBe("MR Title");
        result.Body.ShouldBe("Description");
        result.SourceBranch.ShouldBe("feature");
        result.TargetBranch.ShouldBe("main");
        result.AuthorExternalId.ShouldBe("1");
        result.AuthorName.ShouldBe("alice");
        result.WebUrl.ShouldBe("https://gitlab.com/acme/repo/-/merge_requests/5");
    }

    [Fact]
    public void Normalize_merge_request_reopen_returns_PullRequestOpenedEvent()
    {
        // GitLab action:"reopen" re-enters the review state — mapped to the same opened event as
        // `open` (mirrors GitHub's `reopened`), where it previously fell through to null.
        var headers = new Dictionary<string, string> { ["X-Gitlab-Event"] = "Merge Request Hook" };
        var body = """
            {
              "object_kind": "merge_request",
              "user": { "id": 1, "username": "alice" },
              "object_attributes": {
                "id": 99, "iid": 5, "title": "Reopened MR",
                "source_branch": "feature", "target_branch": "main",
                "action": "reopen",
                "url": "https://gitlab.com/acme/repo/-/merge_requests/5"
              }
            }
            """;

        var result = _normalizer.Normalize(_repositoryId, body, headers).ShouldBeOfType<PullRequestOpenedEvent>();

        result.Number.ShouldBe(5);
        result.Title.ShouldBe("Reopened MR");
        result.AuthorName.ShouldBe("alice");
    }

    [Theory]
    [InlineData("\"draft\": true,", true)]               // GitLab 13.2+ draft flag
    [InlineData("\"work_in_progress\": true,", true)]    // legacy WIP flag on older self-hosted instances
    [InlineData("\"draft\": false,", false)]             // explicit non-draft
    [InlineData("", false)]                               // neither field → treated as ready
    public void Normalize_merge_request_open_reads_draft_flag(string draftFragment, bool expected)
    {
        // GitLab surfaces draft via object_attributes.draft (newer) or work_in_progress (legacy);
        // either being true → IsDraft. Surfaced as {{trigger.isDraft}} for workflow gating.
        var headers = new Dictionary<string, string> { ["X-Gitlab-Event"] = "Merge Request Hook" };
        var body = $$"""
            {
              "object_kind": "merge_request",
              "user": { "id": 1, "username": "alice" },
              "object_attributes": {
                "id": 99, "iid": 5, "title": "x", "url": "x",
                "source_branch": "f", "target_branch": "main",
                "action": "open",
                {{draftFragment}}
                "description": "d"
              }
            }
            """;

        var result = _normalizer.Normalize(_repositoryId, body, headers).ShouldBeOfType<PullRequestOpenedEvent>();

        result.IsDraft.ShouldBe(expected);
    }

    [Fact]
    public void Normalize_merge_request_update_returns_PullRequestSynchronizedEvent()
    {
        var headers = new Dictionary<string, string> { ["X-Gitlab-Event"] = "Merge Request Hook" };
        var body = """
            {
              "object_kind": "merge_request",
              "user": { "id": 1, "username": "u" },
              "object_attributes": {
                "id": 99, "iid": 5, "title": "x", "url": "x",
                "source_branch": "f", "target_branch": "main",
                "action": "update",
                "oldrev": "old-sha",
                "last_commit": { "id": "new-sha" }
              }
            }
            """;

        var result = _normalizer.Normalize(_repositoryId, body, headers).ShouldBeOfType<PullRequestSynchronizedEvent>();

        result.PreviousHeadSha.ShouldBe("old-sha");
        result.NewHeadSha.ShouldBe("new-sha");
        result.Number.ShouldBe(5);
    }

    [Theory]
    [InlineData("")]                       // oldrev key absent entirely — a metadata-only edit (label / assignee / description / milestone)
    [InlineData("\"oldrev\": null,")]      // present but explicitly null
    [InlineData("\"oldrev\": \"\",")]      // present but empty string
    public void Normalize_merge_request_update_without_code_change_returns_null(string oldrevFragment)
    {
        // GitLab fires action:"update" for ANY MR mutation but includes object_attributes.oldrev
        // ONLY when the source-branch HEAD moved (a code push). A metadata-only edit must NOT
        // produce a Synchronized event — otherwise every label/assignee/description change would
        // spuriously fire a `trigger.pr.updated` run with empty head SHAs. last_commit is present
        // in every case below to prove the gate keys on oldrev specifically, not last_commit.
        var headers = new Dictionary<string, string> { ["X-Gitlab-Event"] = "Merge Request Hook" };
        var body = $$"""
            {
              "object_kind": "merge_request",
              "user": { "id": 1, "username": "u" },
              "object_attributes": {
                "id": 99, "iid": 5, "title": "x", "url": "x",
                "source_branch": "f", "target_branch": "main",
                "action": "update",
                {{oldrevFragment}}
                "last_commit": { "id": "new-sha" }
              }
            }
            """;

        _normalizer.Normalize(_repositoryId, body, headers).ShouldBeNull();
    }

    [Fact]
    public void Normalize_merge_request_merge_returns_PullRequestMergedEvent()
    {
        var headers = new Dictionary<string, string> { ["X-Gitlab-Event"] = "Merge Request Hook" };
        var body = """
            {
              "object_kind": "merge_request",
              "user": { "id": 2, "username": "merger" },
              "object_attributes": {
                "id": 99, "iid": 5, "title": "x", "url": "https://gitlab.com/acme/repo/-/merge_requests/5",
                "source_branch": "f", "target_branch": "main",
                "action": "merge",
                "merge_commit_sha": "merge-sha"
              },
              "labels": [ { "id": 1, "title": "release" }, { "id": 2, "title": "approved" } ]
            }
            """;

        var result = _normalizer.Normalize(_repositoryId, body, headers).ShouldBeOfType<PullRequestMergedEvent>();

        result.MergedByExternalId.ShouldBe("2");
        result.MergedByName.ShouldBe("merger");
        result.MergeCommitSha.ShouldBe("merge-sha");
        result.WebUrl.ShouldBe("https://gitlab.com/acme/repo/-/merge_requests/5");
        // Merged events carry the MR's label snapshot (top-level labels[].title) so the merged
        // trigger reuses the shared repository + AND-label filter.
        result.Labels.ShouldBe(new[] { "release", "approved" });
    }

    [Fact]
    public void Normalize_merge_request_close_returns_PullRequestClosedEvent()
    {
        var headers = new Dictionary<string, string> { ["X-Gitlab-Event"] = "Merge Request Hook" };
        var body = """
            {
              "object_kind": "merge_request",
              "user": { "id": 3, "username": "closer" },
              "object_attributes": {
                "id": 99, "iid": 5, "title": "x", "url": "x",
                "source_branch": "f", "target_branch": "main",
                "action": "close"
              }
            }
            """;

        var result = _normalizer.Normalize(_repositoryId, body, headers).ShouldBeOfType<PullRequestClosedEvent>();

        result.ClosedByExternalId.ShouldBe("3");
        result.ClosedByName.ShouldBe("closer");
    }

    [Fact]
    public void Normalize_merge_request_with_unknown_action_returns_null()
    {
        var headers = new Dictionary<string, string> { ["X-Gitlab-Event"] = "Merge Request Hook" };
        var body = """
            {
              "object_kind": "merge_request",
              "user": { "id": 1, "username": "u" },
              "object_attributes": { "id": 99, "iid": 5, "action": "approval" }
            }
            """;

        _normalizer.Normalize(_repositoryId, body, headers).ShouldBeNull();
    }

    [Fact]
    public void Normalize_issue_open_returns_IssueOpenedEvent()
    {
        var headers = new Dictionary<string, string> { ["X-Gitlab-Event"] = "Issue Hook" };
        var body = """
            {
              "object_kind": "issue",
              "user": { "id": 1, "username": "reporter" },
              "object_attributes": {
                "id": 100,
                "iid": 3,
                "title": "Bug",
                "description": "Body",
                "action": "open",
                "url": "https://gitlab.com/acme/repo/-/issues/3"
              }
            }
            """;

        var result = _normalizer.Normalize(_repositoryId, body, headers).ShouldBeOfType<IssueOpenedEvent>();

        result.ExternalIssueId.ShouldBe("100");
        result.Number.ShouldBe(3);
        result.Title.ShouldBe("Bug");
        result.Body.ShouldBe("Body");
        result.AuthorName.ShouldBe("reporter");
    }

    [Fact]
    public void Normalize_issue_close_returns_IssueClosedEvent()
    {
        var headers = new Dictionary<string, string> { ["X-Gitlab-Event"] = "Issue Hook" };
        var body = """
            {
              "object_kind": "issue",
              "user": { "id": 7, "username": "closer" },
              "object_attributes": {
                "id": 100, "iid": 3, "title": "x", "url": "x",
                "action": "close"
              }
            }
            """;

        var result = _normalizer.Normalize(_repositoryId, body, headers).ShouldBeOfType<IssueClosedEvent>();

        result.ClosedByExternalId.ShouldBe("7");
        result.ClosedByName.ShouldBe("closer");
    }

    [Fact]
    public void Normalize_issue_with_null_description_returns_event_with_null_body()
    {
        var headers = new Dictionary<string, string> { ["X-Gitlab-Event"] = "Issue Hook" };
        var body = """
            {
              "object_kind": "issue",
              "user": { "id": 1, "username": "u" },
              "object_attributes": {
                "id": 100, "iid": 3, "title": "x", "url": "x",
                "description": null,
                "action": "open"
              }
            }
            """;

        var result = _normalizer.Normalize(_repositoryId, body, headers).ShouldBeOfType<IssueOpenedEvent>();

        result.Body.ShouldBeNull();
    }

    [Fact]
    public void Normalize_merge_request_open_extracts_labels()
    {
        // GitLab's "Merge Request Hook" payload places the authoritative current label set
        // at the top-level labels[] array. Each entry uses "title" (not "name" like GitHub)
        // — verify the GitLab-side extractor reads the right field.
        var headers = new Dictionary<string, string> { ["X-Gitlab-Event"] = "Merge Request Hook" };
        var body = """
            {
              "object_kind": "merge_request",
              "user": { "id": 1, "username": "alice" },
              "labels": [
                { "id": 10, "title": "bug", "color": "#f29513" },
                { "id": 11, "title": "needs-review", "color": "#5319e7" }
              ],
              "object_attributes": {
                "id": 99, "iid": 5, "title": "MR Title", "url": "x",
                "source_branch": "f", "target_branch": "main",
                "action": "open"
              }
            }
            """;

        var result = _normalizer.Normalize(_repositoryId, body, headers).ShouldBeOfType<PullRequestOpenedEvent>();

        result.Labels.ShouldBe(new[] { "bug", "needs-review" });
    }

    [Fact]
    public void Normalize_merge_request_open_returns_empty_labels_when_field_missing()
    {
        // Older webhook bodies / minimal fixtures may omit the labels[] array entirely.
        // The extractor MUST return an empty list — never throw — so the matcher's
        // empty-config path continues to fire.
        var headers = new Dictionary<string, string> { ["X-Gitlab-Event"] = "Merge Request Hook" };
        var body = """
            {
              "object_kind": "merge_request",
              "user": { "id": 1, "username": "u" },
              "object_attributes": {
                "id": 99, "iid": 5, "title": "x", "url": "x",
                "source_branch": "f", "target_branch": "main",
                "action": "open"
              }
            }
            """;

        var result = _normalizer.Normalize(_repositoryId, body, headers).ShouldBeOfType<PullRequestOpenedEvent>();

        result.Labels.ShouldBeEmpty();
    }

    [Fact]
    public void Normalize_merge_request_update_extracts_labels()
    {
        var headers = new Dictionary<string, string> { ["X-Gitlab-Event"] = "Merge Request Hook" };
        var body = """
            {
              "object_kind": "merge_request",
              "user": { "id": 1, "username": "u" },
              "labels": [ { "id": 10, "title": "wip" } ],
              "object_attributes": {
                "id": 99, "iid": 5, "title": "x", "url": "x",
                "source_branch": "f", "target_branch": "main",
                "action": "update",
                "oldrev": "old-sha",
                "last_commit": { "id": "new-sha" }
              }
            }
            """;

        var result = _normalizer.Normalize(_repositoryId, body, headers).ShouldBeOfType<PullRequestSynchronizedEvent>();

        result.Labels.ShouldBe(new[] { "wip" });
    }

    [Fact]
    public void Normalize_merge_request_labels_skips_entries_with_empty_or_null_title()
    {
        // Same defensive shape as the GitHub side — malformed entries skipped, never raised,
        // never producing empty-string labels that would silently weaken matcher filters.
        var headers = new Dictionary<string, string> { ["X-Gitlab-Event"] = "Merge Request Hook" };
        var body = """
            {
              "object_kind": "merge_request",
              "user": { "id": 1, "username": "u" },
              "labels": [
                { "id": 10, "title": "ok" },
                { "id": 11, "title": null },
                { "id": 12, "title": "" },
                { "id": 13 },
                "string-not-object"
              ],
              "object_attributes": {
                "id": 99, "iid": 5, "title": "x", "url": "x",
                "source_branch": "f", "target_branch": "main",
                "action": "open"
              }
            }
            """;

        var result = _normalizer.Normalize(_repositoryId, body, headers).ShouldBeOfType<PullRequestOpenedEvent>();

        result.Labels.ShouldBe(new[] { "ok" });
    }
}
