using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using CodeSpace.Messages.Authorization;
using CodeSpace.Messages.Constants;
using MediatR;
using Shouldly;

namespace CodeSpace.UnitTests.Architecture;

/// <summary>
/// Fail-closed floor for the authorization pipeline: every MediatR request in
/// <c>CodeSpace.Messages</c> declares an <c>IRequire*</c> marker, or is named here with the reason it
/// cannot.
///
/// <para>Why pin it: the marker is what selects a request into an authorization behavior. A request
/// without one is not "authorized by default" — it is not authorized at all, and it looks exactly
/// like every other request in the diff. Today the unmarked set is a deliberate, auditable 47; this
/// test makes the 22nd a build failure rather than a discovery.</para>
///
/// <para>The two allow-lists are kept SEPARATE on purpose. Adding a sweep is routine; adding an
/// anonymous entry opens an unauthenticated surface and deserves a reviewer who knows that is what
/// they are approving.</para>
/// </summary>
[Trait("Category", "Unit")]
public class RequestAuthorizationInventoryTests
{
    /// <summary>
    /// Reached without a CodeSpace principal because the caller proves itself another way. Every entry
    /// must name that proof — "it's a public endpoint" is not one.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> AnonymousByDesign = new Dictionary<string, string>
    {
        ["SignInCommand"] = "the call that mints the JWT; proof is the password.",
        ["ReceiveWebhookCommand"] = "provider-signed inbound; proof is the HMAC verified against the per-webhook secret.",
        ["ReceiveConnectionWebhookCommand"] = "the same inbound, from a group/organization hook; proof is the HMAC verified against THAT hook's own secret, never a repository's.",
        ["ReceiveExternalTriggerCommand"] = "an anonymous external trigger delivery; proof is the per-node key, checked against the trigger row's key digest.",
        ["VerifyExternalTriggerQuery"] = "the anonymous identity check before an external trigger body is read; proof is the same per-node key, checked against the trigger row's key digest.",
        ["ResumeWorkflowCallbackCommand"] = "proof is the single-use high-entropy callback token in the URL.",
        ["WebhookExistsQuery"] = "asked before a delivery's body is read; it answers only whether the hook id names a hook, which the delivery's own 404 already tells the caller.",
        ["CompleteCredentialOAuthCommand"] = "the provider redirect carries no JWT; proof is the one-time OAuthPendingState row together with the nonce cookie only the starting browser holds. Without it nothing is consumed: the callback only hands the code to the SPA's completion page, where CompleteCredentialOAuthAsInitiatorCommand requires the signed-in starter.",
        ["AcceptInvitationCommand"] = "the invitee has no account yet; proof is the single-use invitation token in the route.",
        ["PreviewInvitationQuery"] = "same token, read-only, and it answers nothing at all unless the token checks out.",
        ["ResetPasswordCommand"] = "someone who cannot sign in is exactly who needs this; proof is the single-use reset token in the route.",
    };

    /// <summary>
    /// Recurring sweeps dispatched by Hangfire with no HTTP context. They run as the seeded system
    /// principal (which holds Admin), so a marker would be satisfied trivially and would only mislead.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> SystemSweepByDesign = new Dictionary<string, string>
    {
        ["CleanupExpiredOAuthStatesCommand"] = "sweep",
        ["ExpireStaleDecisionsCommand"] = "sweep",
        ["ReapExpiredBoardLeasesCommand"] = "sweep",
        ["ExpireStaleSupervisorDecisionsCommand"] = "sweep",
        ["ExpireStaleToolApprovalsCommand"] = "sweep",
        ["ExpireStaleToolCallsCommand"] = "sweep",
        ["FireDueScheduleTriggersCommand"] = "sweep",
        ["ProbeStaleModelAvailabilityCommand"] = "sweep",
        ["ProbeStaleStorageDestinationsCommand"] = "re-probes the destinations Active routes bind writes to and the destinations that still hold stored objects, across every team; a per-team capability would make the deployment-wide question unaskable, and it changes no row a user owns — only the observed health of a destination.",
        ["VerifyStaleArtifactLocationsCommand"] = "re-reads the least recently verified artifact placements across every team, because whether bytes still sit at a destination is a question no team can ask on its own behalf and no reader discovers until it is too late; it never touches a row a user authored, only the observed state of a placement, and it can restore as well as demote.",
        ["ProbeUnknownModelCapabilitiesCommand"] = "sweep",
        ["PurgeExpiredWebhookClaimsCommand"] = "deletes webhook-ingress claims whose window has ended, across every hook, in bounded batches; a claim belongs to a delivery, not to a user, and an expired one holds nothing off — the next claim on its key would take it over anyway.",
        ["ProjectWorkflowRunModelCallsCommand"] = "projects started and terminal workflow-run interaction evidence; it is dispatched only by the bounded system recurring job.",
        ["ProjectWorkflowRunToolCallsCommand"] = "projects governed side-effect ledger facts into the observation-only Workflow Run tool-call plane; it is dispatched only by the bounded system recurring job.",
        ["MaterializeWorkflowRunModelCallBodiesCommand"] = "materializes already-declared telemetry bodies in bounded lease/fence batches; it changes no Workflow Run outcome.",
        ["ReapAgentRunSpoolsCommand"] = "sweep",
        ["ReapAgentRunOrphansCommand"] = "settles the cleanup receipts addressed to THIS host, across every team, by tearing down or observing host-local resources agent runs left behind when they were abandoned from another worker; which kernel objects and directories a machine still holds is a question no team can ask on its own behalf, and it reclaims what a run already finished with rather than changing any run's outcome.",
        ["ReapUnreferencedArtifactsCommand"] = "collects artifacts that a producer declared for retention and that no reference site points at, in bounded lease/fence batches; it is dispatched only by the system recurring job, acts for no user, and can never reach an artifact no producer declared.",
        ["ReapExpiredDurableRecordsCommand"] = "reclaims the bytes behind durable records whose retention rule elapsed and that nothing — no column, no qualification pin — still cites, across every team in bounded batches; how long an archive is kept is a deployment-wide policy no team states on its own behalf, and it removes only what both waits and a fail-closed citation probe already cleared.",
        ["ReconcileAgentRunLogCapturesCommand"] = "reconciles exact durable AgentRun log-capture health in bounded lease/fence batches; it is dispatched only by the system recurring job and never acts for a user or changes an AgentRun outcome.",
        ["ResumeAbandonedArtifactTransfersCommand"] = "finishes artifact transfers whose worker died mid-flight, across every team, in bounded fence/lease batches; a parked transfer is unreachable to the team that started it, so this is a question no team can ask on its own behalf, and it starts nothing — it only completes or closes what a caller already began.",
        ["ReconcileRunDataManifestsCommand"] = "un-states the expectations of terminal runs whose producers declared more records than any of them accounted for, across every team, in bounded batches; whether a run's record was ever established is a question no team can ask on its own behalf, and it removes a claim rather than making one — no run can come out of it reading more complete than it went in.",
        ["DeliverAgentDispatchEventsCommand"] = "only the system outbox job retries unacknowledged board events across teams using their stored destinations.",
        ["ReconcileAgentDispatchesCommand"] = "only the system reconciler sweeps expired leases and mirrors built-in run states across teams without a user request.",
        ["ReconcileStuckAgentRunsCommand"] = "sweep",
        ["ReconcileStuckRunsCommand"] = "sweep",
        ["DistillLessonsCommand"] = "sweep",
        ["ReconcileStuckWebhookRegistrationsCommand"] = "sweep",
        ["SweepBudgetSettlementCommand"] = "sweep",
        ["SweepCompletionShadowCommand"] = "sweep",
        ["BackfillPackCloneUrlsCommand"] = "seals the clone URL of pack rows that still hold a pasted token in plaintext, across every team, in bounded batches; it changes where a pack's existing credential is kept, never which source a pack clones or what any user can reach, and a sealed row is no longer a candidate.",
        ["BackfillStorageNamespaceFingerprintsCommand"] = "puts back, across every team in bounded batches, the namespace fingerprint a storage profile revision's own configuration hashes to as written, where a physical-identity build stamped another; it changes no configuration, route or placement, nothing in this build reads the value to decide anything, and a restored revision is no longer a candidate.",
        ["RepairDisconnectedCredentialBindingsCommand"] = "moves repositories and group hooks still bound to a disconnected credential onto the credential that credential's own owner connected afterwards on the same provider instance and team, across every team, in bounded batches; it never moves a binding off a live credential or onto another person's, so it only completes a reconnect the owner already made, and a moved binding is no longer a candidate.",
        ["RetireDepartedMembersCredentialsCommand"] = "retires the personal tokens whose owner — or, for one stored without an owner, whose creator account — has no standing in the team the token was lent to (no membership there and not an instance Admin), across every team, in bounded batches; it ends access the person no longer has standing to lend, exactly as their departure does, never touches a team-service token, the token of anyone who still stands in its team, or one it cannot attribute to an account, and a retired token is no longer a candidate.",
        ["ProbeCredentialsCommand"] = "asks each credential's own provider whether the token still works, across every team, in bounded batches, and records the answer on the credential row: a validation date and a static token's real expiry, or — only on a definite 401 — the Error that says it needs reconnecting; it changes no token, binding or repository, an answer that is not an answer (a timeout, a 5xx) changes nothing, and a credential the provider accepts again heals.",
        ["ShredRetiredSecretsCommand"] = "blanks the ciphertext of secrets that are already retired — deleted variables, revoked or soft-deleted git tokens, deleted connections' client and hook secrets, revoked storage credentials' revisions, deployment-default envelopes no template names — across every team; it never touches a live secret, ends no access anyone still has, and a blanked row is no longer a candidate, so it only finishes a retirement an older build left decryptable.",
        ["BackfillRunScorecardsCommand"] = "projects the observation-only north-star row for terminal runs that terminalized before the table existed, across every team, in bounded batches; a run that already has a row is not a candidate, so it can only ever add a measurement of a settled run — it authors nothing a user owns and changes no run's outcome.",
        ["SweepStaleAgentWorkspacesCommand"] = "sweep",
        ["TierStaleModelCapabilitiesCommand"] = "sweep",
        ["WarnUnrotatedBootstrapPasswordsCommand"] = "sweep",
    };

    [Fact]
    public void Every_request_declares_an_authorization_marker_unless_allow_listed()
    {
        var offenders = RequestTypes()
            .Where(t => !HasAuthorizationMarker(t))
            .Where(t => !AnonymousByDesign.ContainsKey(t.Name) && !SystemSweepByDesign.ContainsKey(t.Name))
            .Select(t => t.FullName!)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        offenders.ShouldBeEmpty(
            "these requests reach a handler with no authorization behavior selecting them. Add the marker that fits " +
            "(IRequireTeamPermission for a team write, IRequireTeamMembership for a team read, IRequireAuthenticatedUser " +
            "for a self/catalog call) — or, if it genuinely runs without a principal, add it to AnonymousByDesign or " +
            "SystemSweepByDesign with the reason:\n  " + string.Join("\n  ", offenders));
    }

    [Fact]
    public void The_allow_lists_do_not_rot()
    {
        // A name that no longer exists, or that has since gained a marker, must be removed — otherwise the
        // list quietly grows into a place where a real gap can hide.
        foreach (var name in AnonymousByDesign.Keys.Concat(SystemSweepByDesign.Keys))
        {
            var type = RequestTypes().SingleOrDefault(t => t.Name == name);

            type.ShouldNotBeNull($"allow-listed request '{name}' no longer exists — remove it");
            HasAuthorizationMarker(type!).ShouldBeFalse($"allow-listed request '{name}' now declares an authorization marker — remove it from the allow-list");
        }
    }

    [Fact]
    public void The_two_allow_lists_do_not_overlap()
    {
        var both = AnonymousByDesign.Keys.Intersect(SystemSweepByDesign.Keys).ToList();

        both.ShouldBeEmpty("a request is either externally authenticated or a system sweep, never both:\n  " + string.Join("\n  ", both));
    }

    [Fact]
    public void Every_declared_team_permission_is_one_the_matrix_knows()
    {
        // RequiredPermission is an instance property returning a constant, so it can only be read off an
        // instance. These records have required members, so allocate uninitialized rather than construct —
        // the getter touches no state.
        var adopters = RequestTypes().Where(t => typeof(IRequireTeamPermission).IsAssignableFrom(t)).ToList();

        adopters.ShouldNotBeEmpty("no request implements IRequireTeamPermission — the checks below would pass vacuously");

        var unknown = new List<string>();

        foreach (var type in adopters)
        {
            var permission = ((IRequireTeamPermission)RuntimeHelpers.GetUninitializedObject(type)).RequiredPermission;

            if (!TeamPermissionMatrix.All.Contains(permission)) unknown.Add($"{type.Name} → '{permission}'");
        }

        unknown.ShouldBeEmpty("these requests declare a permission the matrix has no row for, so every call throws at runtime:\n  " + string.Join("\n  ", unknown));
    }

    [Fact]
    public void A_team_permission_request_is_also_team_scoped()
    {
        // IRequireTeamPermission extends IRequireTeamMembership so this holds structurally; asserted so a
        // future refactor that unhooks the two surfaces here rather than as a tenancy hole.
        foreach (var type in RequestTypes().Where(t => typeof(IRequireTeamPermission).IsAssignableFrom(t)))
            typeof(IRequireTeamMembership).IsAssignableFrom(type).ShouldBeTrue($"{type.Name} declares a team permission but is not team-scoped");
    }

    private static IEnumerable<Type> RequestTypes()
    {
        // Keyed on MediatR's root marker, NOT ICommand/IQuery: 23 requests derive from IRequest<T>
        // directly, and keying on the house wrappers would skip every one of them silently.
        var types = typeof(TeamPermissions).Assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract)
            .Where(t => typeof(IBaseRequest).IsAssignableFrom(t))
            .ToList();

        types.ShouldNotBeEmpty("the reflection scan found no requests — every check in this class would pass vacuously");

        return types;
    }

    private static bool HasAuthorizationMarker(Type type) =>
        typeof(IRequireAuthenticatedUser).IsAssignableFrom(type)
        || typeof(IRequireGlobalAdmin).IsAssignableFrom(type)
        || typeof(IRequireGlobalPermission).IsAssignableFrom(type)
        || typeof(IRequireTeamMembership).IsAssignableFrom(type)
        || typeof(IRequireRepositoryAccess).IsAssignableFrom(type)
        || typeof(IRequireCredentialAccess).IsAssignableFrom(type);
}
