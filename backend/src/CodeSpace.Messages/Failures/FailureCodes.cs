using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace CodeSpace.Messages.Failures;

/// <summary>
/// Every machine-readable failure code this API emits.
///
/// <para>These were 22 string literals typed into the exception filter at the point of mapping, with
/// no constant, no link to the exception they described, and no shared definition with the client
/// that branches on them. A code is a wire contract — the SPA routes a user to the password-rotation
/// form on one of these strings — so it belongs in one declared place where a rename is visible as
/// what it is: a breaking change.</para>
///
/// <para>Values are pinned by a unit test. Add one here before using it; the classifier asserts that
/// no failure ships a code this file does not declare.</para>
/// </summary>
public static class FailureCodes
{
    public const string AgentRunOwnershipLost = "agent-run-ownership-lost";
    public const string AgentRunEnded = "agent-run-ended";
    public const string AgentInstanceVersionConflict = "agent_instance_version_conflict";
    public const string AgentInstanceStateConflict = "agent_instance_state_conflict";
    public const string AgentInstanceTrialRequestExpired = "agent_instance_trial_request_expired";
    public const string AgentRunLaunchAcknowledgementLost = "agent-run-launch-acknowledgement-lost";
    public const string AgentAuthorityDenied = "agent.authority_denied";
    // ── Identity and access ────────────────────────────────────────────────────────
    public const string Unauthorized = "unauthorized";
    public const string InvalidCredentials = "invalid_credentials";
    /// <summary>A display name names more than one live account, so sign-in cannot tell which person is asking. Remedy: sign in with the account's email instead; retrying the same name cannot help while the collision exists.</summary>
    public const string SignInNameAmbiguous = "sign_in_name_ambiguous";
    public const string Forbidden = "forbidden";
    public const string PasswordRotationRequired = "password_rotation_required";
    public const string ActorIdentityRequired = "actor_identity_required";
    public const string ActorRepoPermissionDenied = "actor_repo_permission_denied";

    // ── Request shape and state ────────────────────────────────────────────────────
    public const string InvalidRequest = "invalid_request";
    public const string NotFound = "not_found";
    public const string DuplicateResource = "duplicate_resource";
    public const string StorageCredentialInvalid = "storage_credential_invalid";
    public const string StorageCredentialConflict = "storage_credential_conflict";
    public const string StorageProfileInvalid = "storage_profile_invalid";
    public const string StorageProfileConflict = "storage_profile_conflict";
    public const string StorageRouteInvalid = "storage_route_invalid";
    public const string StorageRouteConflict = "storage_route_conflict";
    public const string StorageDefaultInvalid = "storage_default_invalid";
    public const string StorageDefaultConflict = "storage_default_conflict";
    public const string ArtifactContentUnavailable = "artifact_content_unavailable";
    public const string ArtifactStorageDestinationUnavailable = "artifact_storage_destination_unavailable";

    // ── Provider / OAuth ───────────────────────────────────────────────────────────
    public const string OAuthCallbackInvalid = "oauth_callback_invalid";
    public const string OAuthExchangeFailed = "oauth_exchange_failed";
    public const string OAuthInsufficientScope = "oauth_insufficient_scope";
    public const string ProviderUnauthorized = "provider_unauthorized";
    public const string ProviderError = "provider_error";
    public const string RateLimited = "rate_limited";

    /// <summary>Something tried to authenticate through a credential that was disconnected — revoked, its token material destroyed. Remedy: reconnect the provider (bound repositories follow their owner's reconnect) or re-link to an active credential; a retry as-is reads the same dead row.</summary>
    public const string CredentialDisconnected = "credential_disconnected";

    /// <summary>A credential's grant or token was refused by its provider and cannot be used again as it is — an OAuth refresh answered <c>invalid_grant</c>, a static token the provider rejects or has expired. Remedy: reconnect the provider (or add the token again); a retry as-is is refused the same way, so nothing bound through the credential authenticates until then.</summary>
    public const string CredentialNeedsReconnect = "credential_needs_reconnect";

    /// <summary>A credential was asked to take a new authorization in place after it was retired — its person left the team, or its connection was removed — and a retired row stays retired. Remedy: connect again, which creates a new credential; a retry as-is reads the same retired row.</summary>
    public const string CredentialRetired = "credential_retired";

    /// <summary>A credential was asked to take an authorization that belongs to a different provider account than the one it was connected as. Re-authorizing means the same account signing in again; another account is a new connection. Remedy: sign in as the account the credential is for, or connect the other account separately.</summary>
    public const string CredentialAccountMismatch = "credential_account_mismatch";

    /// <summary>The remote refused the git credential a push carried even after it was resolved again immediately before the push (or the credential was disconnected while the run worked), so the agent's branch was not published. Remedy: reconnect the provider, or re-link the repository to an active credential, then re-run — a retry as-is is refused the same way.</summary>
    public const string GitCredentialRejected = "git_credential_rejected";

    /// <summary>An update moved a model credential's endpoint (scheme, host or port) without entering its key again. Remedy: send the key with the new endpoint; a stored key never follows a repoint on its own.</summary>
    public const string ModelEndpointKeyRequired = "model_endpoint_key_required";

    /// <summary>An edit moved a git provider connection's endpoint (the scheme, host or port of its API or base URL) while credentials are still connected through it. Remedy: disconnect them first (members reconnect against the new host), or add the new host as its own provider; a connected token never follows a repoint.</summary>
    public const string ProviderEndpointCredentialsBound = "provider_endpoint_credentials_bound";

    /// <summary>A git provider's base URL answered a redirect to another origin (a different scheme, host or port). A credential is only ever sent to the origin it was connected for, so the redirect is not followed. Remedy: edit the provider's base URL to the address the host answers on (the error names it), or remove the redirect on the host; a retry as-is reads the same redirect.</summary>
    public const string ProviderBaseUrlRedirects = "provider_base_url_redirects";

    /// <summary>An edit upgraded a connected git provider's address from http to https and nothing answered HTTP at the new address (a port that does not speak TLS, a certificate this server does not trust, a host that is down). Remedy: make the new address serve HTTPS this server can reach and trust, then save again; the stored address is unchanged.</summary>
    public const string ProviderEndpointUnreachable = "provider_endpoint_unreachable";

    /// <summary>An edit moved a git provider connection's endpoint without entering its stored OAuth client secret again. Remedy: send the secret (normally the new host's OAuth app's) with the new endpoint.</summary>
    public const string ProviderEndpointSecretRequired = "provider_endpoint_secret_required";

    // ── Workflows and runs ─────────────────────────────────────────────────────────
    public const string WorkflowDefinitionInvalid = "workflow_definition_invalid";
    public const string ExternalTriggerIdempotencyConflict = "external_trigger_idempotency_conflict";
    public const string ExternalTriggerCompletionRefused = "external_trigger_completion_refused";
    public const string ExternalTriggerBodyTooLarge = "external_trigger_body_too_large";
    public const string TaskRouteConfirmationRequired = "task_route_confirmation_required";
    public const string TaskRouteSnapshotMismatch = "task_route_snapshot_mismatch";

    /// <summary>The resolved route cannot honour a launch control the operator set (an acceptance check a plan-map route cannot grade, a persona the allowed pool excludes, …), so the launch stopped before any session or run. The details name each control and why. Remedy: drop the control or choose a route that consumes it — a retry of the same input is refused again.</summary>
    public const string TaskLaunchControlRefused = "task_launch_control_refused";

    /// <summary>An agent run bound to an operator's allowed model pool found nothing in that pool it can run on — every pooled model is disabled, or its credential is no longer active — so it was refused rather than run on a model outside the pool. Deterministic: a respawn meets the same pool. Remedy: re-enable a pooled model or its credential, or relaunch with a pool that has one.</summary>
    public const string AgentModelPoolUnresolvable = "agent_model_pool_unresolvable";
    public const string WorkspaceUnresolvable = "workspace_unresolvable";

    /// <summary>An agent's tool call could not be shown to a human as it would run — the pull request it names could not be read, its head or base is not the one the call names, or its arguments are too long to show whole — so it was answered instead of put to a reviewer. Remedy: read the pull request again, or shorten the arguments, then re-issue the call.</summary>
    public const string ToolCallNotPreviewable = "tool_call_not_previewable";

    /// <summary>A pull request moved from what a write was pinned to — its head is another commit, or it targets another branch — so the write was not sent. Remedy: read what changed, then ask again.</summary>
    public const string PullRequestMoved = "pull_request_moved";
    public const string RerunAlreadyInProgress = "rerun_already_in_progress";
    public const string RerunTargetInvalid = "rerun_target_invalid";
    public const string RerunBlockedUnsupportedNode = "rerun_blocked_unsupported_node";
    public const string RerunUpstreamNotReusable = "rerun_upstream_not_reusable";
    public const string PackImportFailed = "pack_import_failed";

    /// <summary>A workflow's outbound HTTP call was refused at connect time because its host resolves only to loopback, private, link-local, metadata or other non-public addresses. Remedy: point the call at a public destination, or have an operator commit the host or CIDR to <c>OutboundHttp:AllowedInternalDestinations</c> — a retry cannot help.</summary>
    public const string OutboundDestinationRefused = "outbound_destination_refused";

    /// <summary>A settled cell's outputs were redacted for persistence and their encrypted recovery payload is not readable, so the originals exist nowhere. Remedy: re-run the workflow from that node — a resume can only ever offer the redaction placeholder.</summary>
    public const string WorkflowOutputsUnrecoverable = "workflow_outputs_unrecoverable";

    /// <summary>A callback wait's row keeps only its token's digest — no ciphertext, no token — so its URL cannot be shown again. The URL already handed out still resumes the run. Remedy: use that URL, or re-issue the wait with a body to resume the run by hand.</summary>
    public const string CallbackUrlUnrecoverable = "callback_url_unrecoverable";

    // ── Invitations ────────────────────────────────────────────────────────────────
    public const string InvitationNotUsable = "invitation_not_usable";
    public const string InvitationEmailMismatch = "invitation_email_mismatch";
    public const string InvitationRequiresSignIn = "invitation_requires_sign_in";
    public const string InvitationRoleExceedsGranter = "invitation_role_exceeds_granter";

    /// <summary>The invitation grants a role above the caller's, or at it and someone else sent it, so regenerating or revoking it is out of the caller's reach. Remedy: ask a member who outranks it, or whoever sent it.</summary>
    public const string InvitationOutranksActor = "invitation_outranks_actor";
    public const string PersonalTeamNotInvitable = "personal_team_not_invitable";

    /// <summary>An invitation was addressed to something without '@'. Addresses and display names are both sign-in identifiers and are kept apart by that one character, so an '@'-less address could take over somebody's display-name sign-in. Remedy: invite a full email address.</summary>
    public const string InvitationAddressNotAnEmail = "invitation_address_not_an_email";

    /// <summary>
    /// The provider refused because the account's PLAN does not include the feature, not because the
    /// credential lacks a scope. Distinct from a permission failure because re-issuing the token cannot
    /// help — GitLab group webhooks are Premium, and a Free instance answers the same 403 a
    /// wrongly-scoped token would.
    /// </summary>
    public const string ProviderPlanRequired = "provider_plan_required";
    public const string InvitationAlreadyPending = "invitation_already_pending";
    public const string AlreadyTeamMember = "already_team_member";

    // ── Membership ─────────────────────────────────────────────────────────────────
    public const string LastOwner = "last_owner";
    public const string RoleOutranksActor = "role_outranks_actor";
    public const string AccountDeactivated = "account_deactivated";
    public const string PasswordResetNotUsable = "password_reset_not_usable";

    // ── Accounts ───────────────────────────────────────────────────────────────────

    /// <summary>A display name containing '@' was refused: names are sign-in identifiers, and one shaped like an address could stand in for somebody's address. Remedy: choose a name without '@'.</summary>
    public const string DisplayNameLooksLikeEmail = "display_name_looks_like_email";

    /// <summary>A display name was refused because a live account already signs in with it, as its name or its address. Remedy: choose a different name.</summary>
    public const string DisplayNameTaken = "display_name_taken";

    // ── Chat ───────────────────────────────────────────────────────────────────────

    /// <summary>A conversation was asked to hold a user who is not a member of its team — another team's user and an id naming nobody answer alike. Remedy: pick someone from this team's roster.</summary>
    public const string ConversationParticipantNotInTeam = "conversation_participant_not_in_team";

    /// <summary>The masked answer for anything unclassified. Never carries a message from the exception.</summary>
    public const string Internal = "internal_error";

    /// <summary>W-hard: the run's cost cap is spent — the budget ledger refused the next model call. Remedy: a bigger cap or a narrower goal, never a retry.</summary>
    public const string RunBudgetExhausted = "run_budget_exhausted";

    /// <summary>D1: the run declares a cost cap but the model it would spend on has no price, so the cap is unenforceable. Remedy: price the model in the model manager, or remove the cap — a retry of the identical call can never succeed.</summary>
    public const string ModelPriceRequired = "model_price_required";

    /// <summary>P15: a model call reached the budget guard with no launch scope wired — a programming defect, never an operator-facing failure. Remedy: thread the plane's budget ledger + cap, or mark it explicitly Unbudgeted with a reason.</summary>
    public const string UnscopedModelCall = "unscoped_model_call";

    /// <summary>A harness capture stream skipped ordinals, so the records between them can never be folded. Remedy: recover or record the gap — a reduction that advanced over it would store a partial prefix as a whole one.</summary>
    public const string HarnessReductionGap = "harness_reduction_gap";

    /// <summary>A captured native record does not hold together — its payload binding, digest, redaction claim or projection attribution contradicts itself — so it cannot be reduced. Remedy: fix the producer; the record is retained either way.</summary>
    public const string HarnessRecordUnreadable = "harness_record_unreadable";

    /// <summary>A command observation is incomplete for a full-output consumer. Recover the observation without replaying the command's side effects.</summary>
    public const string SandboxOutputIncomplete = "sandbox_output_incomplete";
    public const string NativeLaunchUnavailable = "native_launch_unavailable";

    /// <summary>The invocation itself is unexecutable: one of its argv/environment strings is past the kernel's per-string ceiling, so <c>execve</c> would refuse it with E2BIG. Distinct from <see cref="NativeLaunchUnavailable"/>, which is about the SLOT and can be retried elsewhere — every host refuses these same bytes, so a retry is N identical refusals. Remedy: shorten the text, or hand it to the agent as a file.</summary>
    public const string SandboxArgumentTooLong = "sandbox_argument_too_long";

    /// <summary>A Codex run that loads no repository instructions (an output reviewer) was refused before it started, because a skill folder of its checkout holds more directories than the Codex CLI reads under one root. Past that limit which skills the CLI loads depends on the order it reads them in, so the harness cannot switch every one off. Every attempt over the same checkout is refused alike. Remedy: none on this run; an output review falls back to the model critic, which loads no skill.</summary>
    public const string CodexSkillScanTruncated = "codex_skill_scan_truncated";

    /// <summary>This host cannot reserve a filtered-egress run's own /30 subnet, so the run is refused rather than handed one nothing reserved. Remedy: make the reservation directory under the agent-run spool root writable by the worker — a retry on the same host cannot help.</summary>
    public const string SandboxEgressReservationUnavailable = "sandbox_egress_reservation_unavailable";

    /// <summary>A run whose model is brokered and whose network is its own — off, or narrowed to an allowlist — was refused before it spent anything, because this host would confine it but has no way to carry it to that broker: the <c>codespace-mcp</c> helper that relays the CLI's broker address is missing or cannot run the relay (a build from before it, a self-contained publish), or the broker could not open the run's socket. Launching it anyway would leave its agent unable to reach any model. The wire name predates the relay and is kept, because the supervisor and stored results key on it. Remedy: install this release's helper where the worker looks for it (next to the worker's assembly, or <c>CODESPACE_MCP_PROXY_PATH</c>), or fix what stopped the socket from binding (the spool directory's permissions, a path past the socket-length cap) — a retry lands on another worker, which may have both.</summary>
    public const string SandboxSealedEgressUnavailable = "sandbox_sealed_egress_unavailable";

    /// <summary>A run's model credential could not be brokered on a deployment that requires confinement, so the run is refused rather than handed the tenant's long-lived provider key. Remedy: make the worker able to bind a broker listener, use a harness that honours a base-URL override, or store an upstream endpoint on the credential — a retry on the same host cannot help.</summary>
    public const string ModelCredentialBrokerUnavailable = "model_credential_broker_unavailable";

    /// <summary>The worker holding this run's brokered model-credential lease went away, so the detached agent's model access ended with it and its attempt can make no further model call. Remedy: a retry, which starts a fresh attempt on a live worker — nothing about the run's own inputs is wrong, and nothing on the provider's side is down.</summary>
    public const string ModelCredentialLeaseLost = "model_credential_lease_lost";

    /// <summary>
    /// The failures that say a provider CONNECTION needs a person's attention — a credential disconnected, refused by its
    /// provider, or an address that redirects — and that a person can repair without anyone touching the run: reconnect, replace
    /// the token, re-link the repository, correct the provider's address. These are the ones a run's record writes down as a
    /// <see cref="PersistedFailure"/> and the run detail answers with a remedy; every other code stays the sentence it was.
    /// Pinned member-by-member by a unit test: a member added here is a new kind of card on the run page.
    /// </summary>
    public static readonly IReadOnlySet<string> ProviderConnection = new HashSet<string>(StringComparer.Ordinal)
    {
        CredentialDisconnected,
        CredentialNeedsReconnect,
        ProviderUnauthorized,
        GitCredentialRejected,
        ProviderBaseUrlRedirects,
        OAuthExchangeFailed,
    };

    /// <summary>
    /// The codes that, worn as an agent attempt's <c>AgentRunResult.ExitReason</c>, say the attempt died on OUR
    /// INFRASTRUCTURE — the worker went away, the broker could not bind, the host could not seal a network-off run to
    /// its broker — rather than on anything the agent did or
    /// the model answered. A post-hoc grader that meets one of these is grading an attempt whose check never ran and
    /// never could have, so no further agent pass can change its verdict.
    ///
    /// <para>Deliberately a SET of exit reasons, not of failure codes in general: <see cref="All"/> declares every
    /// code this API can emit, and most of them (an invalid request, a missing rubric, a spent budget) are genuine
    /// answers about the work. Membership here is the narrower claim that the run never got to be about the work at
    /// all. Pinned member-by-member by a unit test — adding or removing one changes what a post-hoc grade can be.</para>
    ///
    /// <para><b>Membership settles the CLASSIFICATION, never the REMEDY</b>, and the members already differ on
    /// the second. <see cref="ModelCredentialLeaseLost"/> is a worker that went away mid-run: the identical attempt
    /// on a live worker simply succeeds, so its repair is a retry and nothing else. <see cref="ModelCredentialBrokerUnavailable"/>
    /// is a worker that could not broker at all on a deployment mandating confinement — a retry helps only if it
    /// lands somewhere that CAN broker, and if the deployment itself is misconfigured no number of attempts will
    /// (its own remedy line above says as much); <see cref="SandboxSealedEgressUnavailable"/> is the same kind of
    /// deployment answer about the network. All are equally "not about the work", which is all this set
    /// claims; what to DO about each is the prompt renderer's question, and
    /// <c>LlmSupervisorDecider.EndedByDeploymentSteer</c> answers it per exit reason rather than per class.</para>
    ///
    /// <para>The gateway FORMAT fault (<c>AgentRetryCauses.GatewayFormatFault</c>) belongs to this family and is
    /// deliberately ABSENT: it is recognised by matching the harness's error TEXT, not by any exit reason, and it
    /// joins if it ever earns one — matching prose here would make this set's answer depend on wording, which is the
    /// thing it exists to replace.</para>
    /// </summary>
    public static readonly IReadOnlySet<string> InfraExitReasons = new HashSet<string>(StringComparer.Ordinal)
    {
        ModelCredentialLeaseLost,
        ModelCredentialBrokerUnavailable,
        SandboxSealedEgressUnavailable,
    };

    /// <summary>
    /// Every code declared above, computed by reflection so it can never drift from the constants themselves. For a
    /// caller that must treat ANY coded exit as this codebase's own diagnosis of what went wrong — never a downstream
    /// heuristic's guess — membership here is the check: see <c>RealModelRunClassifier.IsGatewayInfra</c>, which
    /// reserves every code in this set as "our fault, not an infra skip" even when the failure's own message happens
    /// to contain gateway-looking vocabulary.
    /// </summary>
    public static readonly IReadOnlySet<string> All = typeof(FailureCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(f => f.IsLiteral && f.FieldType == typeof(string))
        .Select(f => (string)f.GetRawConstantValue()!)
        .ToHashSet(StringComparer.Ordinal);
}
