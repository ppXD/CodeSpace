import { type QueryClient, useInfiniteQuery, useQuery, useQueryClient } from "@tanstack/react-query";
import { useMemo, useRef, useState } from "react";

import { agentInstancesApi, type AgentInstanceDto } from "@/api/agentInstances";
import type {
  BoardCardDto,
  BoardDispatchTargetMode,
  CloseBoardCardDispatchResult,
  DispatchBoardCardInput,
  DispatchBoardCardResult,
} from "@/api/boards";
import { ApiError } from "@/api/request";
import { formatInstanceStatus } from "@/components/agents/instances/instanceStatus";
import { Combo, type Option } from "@/components/common/Combo";
import { useBoardMutations } from "@/hooks/use-boards";
import { useTeamMembers } from "@/hooks/use-team-members";

import {
  DISPATCH_TIMEOUT_OPTIONS,
  hasActiveExecutionRequest,
  isEligibleBoardDispatchMember,
  useDispatchAssignment,
  useModalInstanceGuard,
} from "./boardDispatchUtils";
import { ModalShell } from "./BoardModals";
import { BuiltinDispatchFields } from "./BuiltinDispatchFields";
import { useBuiltinDispatch } from "./use-builtin-dispatch";

const MAX_INSTANCE_PAGES = 5;
const MAX_ACCEPTANCE_CRITERIA_LENGTH = 20_000;
const MAX_CLOSE_REASON_LENGTH = 64;
const COMMIT_SHA_REGEX = /^[0-9a-f]{7,64}$/i;

const DEFAULT_TIMEOUT_VALUE = "86400";

const TARGET_MODES: ReadonlyArray<{ value: BoardDispatchTargetMode; label: string; desc: string }> = [
  { value: "Member", label: "Member", desc: "Any eligible agent owned by this team member" },
  { value: "Instance", label: "Instance", desc: "A specific connected agent instance" },
  { value: "Builtin", label: "Builtin", desc: "CodeSpace managed built-in executor" },
];

function initialTargetMode(card: BoardCardDto): BoardDispatchTargetMode {
  if (card.dispatchMode === "Member" || card.dispatchMode === "Instance" || card.dispatchMode === "Builtin") {
    return card.dispatchMode;
  }
  return "Member";
}

interface PendingDispatchKey {
  fingerprint: string;
  executionRequestId: string;
}

const pendingDispatchKeysByClient = new WeakMap<QueryClient, Map<string, PendingDispatchKey>>();

function getPendingDispatchMap(queryClient: QueryClient): Map<string, PendingDispatchKey> {
  let map = pendingDispatchKeysByClient.get(queryClient);
  if (!map) {
    map = new Map<string, PendingDispatchKey>();
    pendingDispatchKeysByClient.set(queryClient, map);
  }
  return map;
}

async function fetchActiveInstancesBatch(
  startCursor: string | undefined,
  signal?: AbortSignal,
): Promise<{ items: AgentInstanceDto[]; nextCursor: string | null }> {
  const items: AgentInstanceDto[] = [];
  let cursor = startCursor;

  for (let pageIndex = 0; pageIndex < MAX_INSTANCE_PAGES; pageIndex++) {
    const page = await agentInstancesApi.listInstances(cursor ? { cursor } : {}, signal);
    for (const item of page.items) {
      if (item.lifecycleStatus !== "Revoked") {
        items.push(item);
      }
    }
    cursor = page.nextCursor ?? undefined;
    if (!cursor) break;
  }

  return { items, nextCursor: cursor ?? null };
}

interface IDispatchCardModalProps {
  card: BoardCardDto;
  isRedispatch?: boolean;
  onClose: () => void;
  onDispatched?: (result: DispatchBoardCardResult) => void;
}

export function DispatchCardModal(props: IDispatchCardModalProps) {
  return <DispatchForm key={props.card.teamId + ":" + props.card.id} {...props} />;
}

function DispatchForm({ card, isRedispatch = false, onClose, onDispatched }: IDispatchCardModalProps) {
  const queryClient = useQueryClient();
  const { dispatchCard } = useBoardMutations();
  const dispatch = useDispatchAssignment(card);

  const [targetMode, setTargetMode] = useState<BoardDispatchTargetMode>(() => initialTargetMode(card));
  const [targetUserId, setTargetUserId] = useState(() => card.assigneeUserId ?? "");
  const [targetAgentInstanceId, setTargetAgentInstanceId] = useState(() => card.targetAgentInstanceId ?? "");
  const [timeoutValue, setTimeoutValue] = useState(DEFAULT_TIMEOUT_VALUE);
  const builtin = useBuiltinDispatch(card, targetMode === "Builtin");
  const [acceptanceCriteria, setAcceptanceCriteria] = useState("");
  const [commitSha, setCommitSha] = useState("");
  const [error, setError] = useState<{ title: string; message: string } | null>(null);

  const submittingRef = useRef(false);

  const membersQuery = useTeamMembers();
  const instancesQuery = useInfiniteQuery({
    queryKey: ["agent-instances", card.teamId, "dispatch-picker"],
    initialPageParam: undefined as string | undefined,
    queryFn: ({ pageParam, signal }) => fetchActiveInstancesBatch(pageParam, signal),
    getNextPageParam: (lastPage) => lastPage.nextCursor ?? undefined,
    enabled: targetMode === "Instance",
    staleTime: 15_000,
    refetchOnMount: "always",
    retry: false,
  });

  const loadedActiveInstances = useMemo(() => {
    const byId = new Map<string, AgentInstanceDto>();
    for (const page of instancesQuery.data?.pages ?? []) {
      for (const item of page.items) {
        if (item.lifecycleStatus !== "Revoked") {
          byId.set(item.id, item);
        }
      }
    }
    return Array.from(byId.values());
  }, [instancesQuery.data]);

  const membersLoaded = !membersQuery.isLoading && !membersQuery.isError && membersQuery.data != null;
  const isRefreshingInstances = instancesQuery.isFetching && !instancesQuery.isFetchingNextPage;
  const hasInstancesLoadError = instancesQuery.isError && !instancesQuery.isFetchNextPageError;
  const instancesLoaded = !isRefreshingInstances && !hasInstancesLoadError && instancesQuery.data != null;
  const hasMoreInstances = Boolean(instancesQuery.hasNextPage);
  const targetInLoadedList = Boolean(
    targetAgentInstanceId && loadedActiveInstances.some((inst) => inst.id === targetAgentInstanceId),
  );
  const canLookupInstance = typeof agentInstancesApi.getInstance === "function";
  const needsPrefilledInstanceLookup = Boolean(
    targetMode === "Instance"
    && instancesLoaded
    && targetAgentInstanceId
    && !targetInLoadedList
    && hasMoreInstances
    && canLookupInstance,
  );

  const prefilledInstanceQuery = useQuery({
    queryKey: ["agent-instance", card.teamId, "dispatch-target", targetAgentInstanceId],
    queryFn: ({ signal }) => agentInstancesApi.getInstance(targetAgentInstanceId, signal),
    enabled: needsPrefilledInstanceLookup,
    staleTime: 0,
    refetchOnMount: "always",
    refetchOnWindowFocus: false,
    retry: false,
  });

  const verifiedPrefilledInstance =
    needsPrefilledInstanceLookup
    && prefilledInstanceQuery.isSuccess
    && !prefilledInstanceQuery.isFetching
    && prefilledInstanceQuery.data.lifecycleStatus !== "Revoked"
      ? prefilledInstanceQuery.data
      : null;

  const allActiveInstances = useMemo(() => {
    if (verifiedPrefilledInstance && !loadedActiveInstances.some((inst) => inst.id === verifiedPrefilledInstance.id)) {
      return [verifiedPrefilledInstance, ...loadedActiveInstances];
    }
    return loadedActiveInstances;
  }, [loadedActiveInstances, verifiedPrefilledInstance]);

  const { memberOptions, hasIneligibleMembers } = useMemo(() => {
    const allMembers = membersQuery.data ?? [];
    const eligible = allMembers
      .filter(isEligibleBoardDispatchMember)
      .sort((a, b) => a.name.localeCompare(b.name));
    return {
      memberOptions: eligible.map((m) => ({
        value: m.userId,
        label: m.name,
        desc: m.email,
      })) as Option[],
      hasIneligibleMembers: allMembers.some((m) => !m.isBot && !isEligibleBoardDispatchMember(m)),
    };
  }, [membersQuery.data]);

  const instanceOptions: Option[] = useMemo(
    () =>
      allActiveInstances.map((inst) => {
        const capParts: string[] = [];
        const skills = inst.capabilitiesSummary?.skillNames ?? [];
        const mcps = inst.capabilitiesSummary?.mcpServerNames ?? [];
        if (skills.length > 0) capParts.push(`${skills.length} ${skills.length === 1 ? "skill" : "skills"}`);
        if (mcps.length > 0) capParts.push(`${mcps.length} MCP`);
        const labelText = (inst.labels ?? []).map((label) => `#${label}`).join(" ");
        return {
          value: inst.id,
          label: inst.displayName,
          desc: [
            formatInstanceStatus(inst),
            inst.harness,
            inst.deviceLabel,
            labelText || null,
            capParts.join(", ") || null,
            inst.description || null,
          ].filter(Boolean).join(" · "),
        };
      }),
    [allActiveInstances],
  );

  const targetInstanceConfirmedActive = Boolean(
    targetAgentInstanceId && allActiveInstances.some((inst) => inst.id === targetAgentInstanceId),
  );
  const prefilledInstanceConfirmedStale = Boolean(
    needsPrefilledInstanceLookup
    && !prefilledInstanceQuery.isFetching
    && ((prefilledInstanceQuery.isSuccess && prefilledInstanceQuery.data.lifecycleStatus === "Revoked")
      || (prefilledInstanceQuery.isError
        && prefilledInstanceQuery.error instanceof ApiError
        && prefilledInstanceQuery.error.status === 404)),
  );
  const verifyingPrefilledInstance = Boolean(needsPrefilledInstanceLookup && prefilledInstanceQuery.isFetching);
  const prefilledLookupTransientError = Boolean(
    needsPrefilledInstanceLookup
    && !prefilledInstanceQuery.isFetching
    && prefilledInstanceQuery.isError
    && !prefilledInstanceConfirmedStale,
  );

  const staleMemberTarget = Boolean(
    membersLoaded && targetUserId && !memberOptions.some((o) => o.value === targetUserId),
  );
  const staleInstanceTarget = Boolean(
    instancesLoaded
    && targetAgentInstanceId
    && !targetInstanceConfirmedActive
    && (!hasMoreInstances || prefilledInstanceConfirmedStale),
  );

  const effectiveTargetUserId = staleMemberTarget ? "" : targetUserId;
  const effectiveTargetInstanceId = targetInstanceConfirmedActive ? targetAgentInstanceId : "";

  const selectedInstance = useMemo(
    () => allActiveInstances.find((inst) => inst.id === effectiveTargetInstanceId) ?? null,
    [allActiveInstances, effectiveTargetInstanceId],
  );
  const selectedInstanceMissingRepo = Boolean(
    selectedInstance
    && card.repositoryId
    && selectedInstance.repositoryIds !== undefined
    && !selectedInstance.repositoryIds.includes(card.repositoryId),
  );
  const selectedInstanceMissingLabels = useMemo(() => {
    if (!selectedInstance || card.labels.length === 0 || selectedInstance.labels === undefined) {
      return [];
    }
    const labelSet = new Set(selectedInstance.labels.map((l) => l.trim().toLowerCase()));
    return card.labels.filter((l) => !labelSet.has(l.trim().toLowerCase()));
  }, [selectedInstance, card.labels]);

  const timeoutOptions: Option[] = useMemo(
    () => DISPATCH_TIMEOUT_OPTIONS.map((o) => ({ value: o.value, label: o.label })),
    [],
  );

  const staleDispatch = dispatch.changed || (hasActiveExecutionRequest(card) && !isRedispatch);
  const cardBlocked = Boolean(staleDispatch || card.archivedAt || card.status !== "PendingDispatch" || card.activeLeaseId);
  const submitting = dispatchCard.isPending || dispatch.pendingId !== null;

  const clearError = () => {
    setError(null);
  };

  const canSubmit =
    !cardBlocked
    && !submitting
    && ((targetMode === "Builtin" && builtin.input !== null)
      || (targetMode === "Member" && membersLoaded && Boolean(effectiveTargetUserId))
      || (targetMode === "Instance" && instancesLoaded && !verifyingPrefilledInstance && Boolean(effectiveTargetInstanceId)));

  async function handleSubmit() {
    if (cardBlocked || submitting || submittingRef.current || !builtin.input) return;
    setError(null);

    if (targetMode === "Member" && !effectiveTargetUserId) {
      setError({ title: "Target required", message: "Select a team member before dispatching." });
      return;
    }
    if (targetMode === "Instance" && (!instancesLoaded || verifyingPrefilledInstance || !effectiveTargetInstanceId)) {
      setError({ title: "Target required", message: "Select an agent instance before dispatching." });
      return;
    }

    const trimmedCommitSha = commitSha.trim();
    if (trimmedCommitSha && !COMMIT_SHA_REGEX.test(trimmedCommitSha)) {
      setError({
        title: "Invalid commit SHA",
        message: "Commit SHA must be 7 to 64 hexadecimal characters (0–9, a–f).",
      });
      return;
    }

    const trimmedAcceptance = acceptanceCriteria.trim();
    if (trimmedAcceptance.length > MAX_ACCEPTANCE_CRITERIA_LENGTH) {
      setError({
        title: "Acceptance criteria too long",
        message: `Acceptance criteria must be ${MAX_ACCEPTANCE_CRITERIA_LENGTH.toLocaleString()} characters or fewer.`,
      });
      return;
    }

    const timeoutSeconds = Number(timeoutValue);
    if (!Number.isInteger(timeoutSeconds) || timeoutSeconds < 1 || timeoutSeconds > 604_800) {
      setError({
        title: "Invalid timeout",
        message: "Dispatch timeout must be between 1 and 604800 seconds.",
      });
      return;
    }

    const input: DispatchBoardCardInput = {
      targetMode,
      dispatchTimeoutSeconds: timeoutSeconds,
      ...(targetMode === "Member" ? { targetUserId: effectiveTargetUserId } : {}),
      ...(targetMode === "Instance" ? { targetAgentInstanceId: effectiveTargetInstanceId } : {}),
      ...(trimmedCommitSha ? { commitSha: trimmedCommitSha.toLowerCase() } : {}),
      ...(trimmedAcceptance ? { acceptanceCriteria: trimmedAcceptance } : {}),
      ...builtin.input,
    };
    const pendingMap = getPendingDispatchMap(queryClient);
    const scope = card.teamId + ":" + card.id;
    const fingerprint = JSON.stringify({ assignment: dispatch.assignment, input });
    const pending = pendingMap.get(scope);
    const executionRequestId = pending?.fingerprint === fingerprint ? pending.executionRequestId : crypto.randomUUID();
    pendingMap.set(scope, { fingerprint, executionRequestId });
    input.executionRequestId = executionRequestId;

    const reqGen = dispatch.guard.capture();
    submittingRef.current = true;
    dispatch.setPendingId(executionRequestId);
    try {
      const result = await dispatchCard.mutateAsync({ cardId: card.id, input });
      if (result.executionRequestId === executionRequestId && pendingMap.get(scope)?.executionRequestId === executionRequestId) {
        pendingMap.delete(scope);
      }
      if (!dispatch.acceptsResult(reqGen, result)) return;
      onDispatched?.(result);
      onClose();
    } catch (err) {
      if (!dispatch.guard.isCurrent(reqGen)) return;
      if (err instanceof ApiError) {
        if (err.status === 409) {
          setError({
            title: "Dispatch conflict",
            message: err.message || "This card cannot be dispatched in its current state. Refresh and try again.",
          });
        } else if (err.status === 404) {
          setError({
            title: "Target or card not found",
            message: err.message || "The card or selected target is no longer available.",
          });
        } else {
          setError({
            title: "Couldn't dispatch card",
            message: err.message || "Dispatch request failed. You can retry safely.",
          });
        }
      } else {
        setError({
          title: "Couldn't dispatch card",
          message: "Something went wrong. You can retry safely with the same request ID.",
        });
      }
    } finally {
      submittingRef.current = false;
      dispatch.setPendingId(null);
    }
  }

  const title = isRedispatch ? `Re-dispatch #${card.cardNumber}` : `Dispatch #${card.cardNumber}`;
  const sub = isRedispatch
    ? "Start a fresh WP5 dispatch revision for this expired card."
    : "Assign this card through WP5 execution dispatch to a team member, agent instance, or built-in executor.";

  return (
    <ModalShell
      title={title}
      sub={sub}
      width={540}
      closeDisabled={submitting}
      onClose={onClose}
      foot={(
        <div className="mdl-foot">
          <div className="brd-modal-foot-hint">
            {isRedispatch ? "Replaces the expired dispatch revision" : "Idempotent request key generated on submit"}
          </div>
          <div style={{ display: "flex", gap: 8 }}>
            <button
              type="button"
              className="btn"
              disabled={submitting}
              onClick={() => { if (!submitting) onClose(); }}
            >
              Cancel
            </button>
            <button
              type="button"
              className="btn btn-primary"
              onClick={handleSubmit}
              disabled={!canSubmit}
            >
              {submitting ? "Dispatching…" : isRedispatch ? "Re-dispatch" : "Dispatch"}
            </button>
          </div>
        </div>
      )}
    >
      {cardBlocked && !dispatch.awaitingConfirmation && (
        <div className="cn-banner cn-banner-err" role="alert" style={{ marginBottom: 12 }}>
          <div className="cn-banner-h">Card unavailable for dispatch</div>
          <div className="cn-banner-p">
            {staleDispatch
              ? "Dispatch changed. Close this dialog and check the latest assignment before dispatching."
              : card.archivedAt
                ? "Archived cards cannot be dispatched."
                : card.activeLeaseId
                  ? "Cards holding an active local lease cannot be dispatched."
                  : "Only cards in Pending dispatch can be dispatched."}
          </div>
        </div>
      )}

      {error && (
        <div className="cn-banner cn-banner-err" role="alert" style={{ marginBottom: 12 }}>
          <div className="cn-banner-h">{error.title}</div>
          <div className="cn-banner-p">{error.message}</div>
        </div>
      )}

      <div className="wf-form brd-modal-form">
        {/* Target Mode Switcher */}
        <div className="wf-form-row">
          <span className="wf-form-label" id="dispatch-mode-label">Target mode</span>
          <div className="brd-seg-group" role="radiogroup" aria-labelledby="dispatch-mode-label">
            {TARGET_MODES.map((m) => {
              const active = targetMode === m.value;
              return (
                <button
                  key={m.value}
                  type="button"
                  role="radio"
                  aria-checked={active}
                  className="brd-seg-btn"
                  data-active={active || undefined}
                  disabled={cardBlocked || submitting}
                  onClick={() => {
                    if (m.value !== targetMode) {
                      setTargetMode(m.value);
                      clearError();
                    }
                  }}
                >
                  {m.label}
                </button>
              );
            })}
          </div>
          <span className="wf-form-help">
            {TARGET_MODES.find((m) => m.value === targetMode)?.desc}
          </span>
        </div>

        {/* Member Picker */}
        {targetMode === "Member" && (
          <div className="wf-form-row">
            <span className="wf-form-label">
              Target member<span className="wf-form-required">*</span>
            </span>
            <Combo
              searchable
              ariaLabel="Target member"
              listboxLabel="Target member"
              value={effectiveTargetUserId}
              options={memberOptions}
              placeholder={membersQuery.isLoading ? "Loading team members…" : "Select a team member"}
              buttonClassName="lt3-combo-btn brd-modal-combo"
              disabled={cardBlocked || submitting || membersQuery.isLoading}
              onChange={(v) => {
                setTargetUserId(v);
                clearError();
              }}
            />
            {staleMemberTarget && (
              <div className="brd-inline-notice" data-tone="warn">
                <span>The previous assignee is no longer an eligible team member. Select a member.</span>
              </div>
            )}
            {membersQuery.isError && (
              <div className="brd-inline-notice" data-tone="err" role="alert">
                <span>
                  {membersQuery.error instanceof ApiError
                    ? membersQuery.error.message
                    : "Couldn't load team members."}
                </span>
                <button
                  type="button"
                  className="brd-inline-link"
                  onClick={() => void membersQuery.refetch()}
                >
                  Retry
                </button>
              </div>
            )}
            {!membersQuery.isLoading && !membersQuery.isError && memberOptions.length === 0 && (
              <span className="wf-form-help">No eligible team members found in this team.</span>
            )}
            {hasIneligibleMembers && (
              <span className="wf-form-help">
                Only active Owner, Admin, or Member accounts can receive dispatches.
              </span>
            )}
          </div>
        )}

        {/* Instance Picker */}
        {targetMode === "Instance" && (
          <div className="wf-form-row">
            <span className="wf-form-label">
              Target agent instance<span className="wf-form-required">*</span>
            </span>
            <Combo
              searchable
              ariaLabel="Target agent instance"
              listboxLabel="Target agent instance"
              value={effectiveTargetInstanceId}
              options={instanceOptions}
              placeholder={instancesQuery.isLoading ? "Loading agent instances…" : "Select an agent instance"}
              buttonClassName="lt3-combo-btn brd-modal-combo"
              disabled={cardBlocked || submitting || instancesQuery.isLoading}
              onChange={(v) => {
                setTargetAgentInstanceId(v);
                clearError();
              }}
            />
            {verifyingPrefilledInstance && (
              <span className="wf-form-help">Verifying previously selected agent instance…</span>
            )}
            {staleInstanceTarget && (
              <div className="brd-inline-notice" data-tone="warn">
                <span>The previous target instance is no longer active. Select an active instance.</span>
              </div>
            )}
            {prefilledLookupTransientError && (
              <div className="brd-inline-notice" data-tone="err" role="alert">
                <span>
                  {prefilledInstanceQuery.error instanceof ApiError
                    ? prefilledInstanceQuery.error.message
                    : "Couldn't verify the previously selected agent instance."}
                </span>
                <button
                  type="button"
                  className="brd-inline-link"
                  onClick={() => void prefilledInstanceQuery.refetch()}
                >
                  Retry
                </button>
              </div>
            )}
            {hasInstancesLoadError && (
              <div className="brd-inline-notice" data-tone="err" role="alert">
                <span>
                  {instancesQuery.error instanceof ApiError
                    ? instancesQuery.error.message
                    : "Couldn't load agent instances."}
                </span>
                <button
                  type="button"
                  className="brd-inline-link"
                  onClick={() => void instancesQuery.refetch()}
                >
                  Retry
                </button>
              </div>
            )}
            {instancesQuery.isFetchNextPageError && (
              <div className="brd-inline-notice" data-tone="err" role="alert">
                <span>
                  {instancesQuery.error instanceof ApiError
                    ? instancesQuery.error.message
                    : "Couldn't load more agent instances."}
                </span>
                <button
                  type="button"
                  className="brd-inline-link"
                  onClick={() => void instancesQuery.fetchNextPage()}
                >
                  Retry
                </button>
              </div>
            )}
            {instancesLoaded && hasMoreInstances && !instancesQuery.isFetchNextPageError && (
              <div className="brd-inline-notice">
                <span>
                  {instanceOptions.length === 0
                    ? "No active agent instances in the loaded pages yet."
                    : "More agent instances are available."}
                </span>
                <button
                  type="button"
                  className="brd-inline-link"
                  disabled={submitting || instancesQuery.isFetchingNextPage}
                  onClick={() => void instancesQuery.fetchNextPage()}
                >
                  {instancesQuery.isFetchingNextPage ? "Loading more…" : "Load more instances"}
                </button>
              </div>
            )}
            {instancesLoaded && !hasMoreInstances && instanceOptions.length === 0 && (
              <span className="wf-form-help">
                No active agent instances available. Bind a device in MetisWork or switch to Member / Builtin mode.
              </span>
            )}
            {selectedInstance && (selectedInstance.connectionStatus !== "Online" || selectedInstance.lifecycleStatus === "Paused") && (
              <div className="brd-inline-notice" data-tone="warn">
                <span>
                  {selectedInstance.lifecycleStatus === "Paused"
                    ? `${selectedInstance.displayName} is currently paused and cannot claim tasks until resumed.`
                    : `${selectedInstance.displayName} is currently ${selectedInstance.connectionStatus === "NeverConnected" ? "not connected yet" : "offline"}; it can claim this card once online before the deadline.`}
                </span>
              </div>
            )}
            {selectedInstance && selectedInstanceMissingRepo && (
              <div className="brd-inline-notice" data-tone="warn">
                <span>
                  {`${selectedInstance.displayName} is not granted access to this card's repository yet. Grant repository access before it can claim the task.`}
                </span>
              </div>
            )}
            {selectedInstance && selectedInstanceMissingLabels.length > 0 && (
              <div className="brd-inline-notice" data-tone="warn">
                <span>
                  {`${selectedInstance.displayName} is missing required card label${selectedInstanceMissingLabels.length === 1 ? "" : "s"}: ${selectedInstanceMissingLabels.join(", ")}.`}
                </span>
              </div>
            )}
          </div>
        )}

        {targetMode === "Builtin" && (
          <BuiltinDispatchFields builtin={builtin} disabled={cardBlocked || submitting} clearError={clearError} />
        )}

        {/* Dispatch Timeout Preset */}
        <div className="wf-form-row">
          <span className="wf-form-label">Dispatch timeout</span>
          <Combo
            ariaLabel="Dispatch timeout"
            listboxLabel="Dispatch timeout"
            value={timeoutValue}
            options={timeoutOptions}
            buttonClassName="lt3-combo-btn brd-modal-combo"
            disabled={cardBlocked || submitting}
            onChange={(v) => {
              setTimeoutValue(v);
              clearError();
            }}
          />
          <span className="wf-form-help">
            If unclaimed when the window expires, the card stays in Pending dispatch and is marked Dispatch expired for re-dispatch.
          </span>
        </div>

        {/* Acceptance Criteria */}
        <div className="wf-form-row">
          <label className="wf-form-label" htmlFor="dispatch-acceptance">Acceptance criteria</label>
          <textarea
            id="dispatch-acceptance"
            rows={3}
            maxLength={MAX_ACCEPTANCE_CRITERIA_LENGTH}
            className="wf-form-textarea brd-modal-textarea"
            value={acceptanceCriteria}
            placeholder="Optional acceptance criteria or verification checklist for the agent"
            disabled={cardBlocked || submitting}
            onChange={(e) => {
              setAcceptanceCriteria(e.target.value);
              clearError();
            }}
          />
        </div>

        {/* Commit SHA */}
        <div className="wf-form-row">
          <label className="wf-form-label" htmlFor="dispatch-commit-sha">Commit SHA</label>
          <input
            id="dispatch-commit-sha"
            maxLength={64}
            className="wf-form-input brd-modal-input"
            value={commitSha}
            placeholder="Optional 7–64 hex commit SHA"
            disabled={cardBlocked || submitting}
            onChange={(e) => {
              setCommitSha(e.target.value);
              clearError();
            }}
          />
        </div>
      </div>
    </ModalShell>
  );
}

export function CloseCardDispatchModal(props: {
  card: BoardCardDto;
  onClose: () => void;
  onClosed?: (result: CloseBoardCardDispatchResult) => void;
}) {
  return <CloseDispatchForm key={props.card.teamId + ":" + props.card.id} {...props} />;
}

function CloseDispatchForm({
  card,
  onClose,
  onClosed,
}: {
  card: BoardCardDto;
  onClose: () => void;
  onClosed?: (result: CloseBoardCardDispatchResult) => void;
}) {
  const { closeCardDispatch } = useBoardMutations();
  const modalGuard = useModalInstanceGuard(card.teamId + ":" + card.id);

  const [initialRequestId] = useState(() => card.currentExecutionRequestId?.trim() || null);
  const [reason, setReason] = useState("");
  const [returnToPending, setReturnToPending] = useState(true);
  const [error, setError] = useState<{ title: string; message: string } | null>(null);
  const [closingLocal, setClosingLocal] = useState(false);
  const submittingRef = useRef(false);

  const closing = closeCardDispatch.isPending || closingLocal;
  const liveRequestId = card.currentExecutionRequestId?.trim() || null;
  const missingInitialRequest = !initialRequestId;
  const requestChanged = Boolean(initialRequestId && liveRequestId && liveRequestId !== initialRequestId);
  const closedInBackground = Boolean(initialRequestId && !liveRequestId);
  const requestMismatch = missingInitialRequest || requestChanged || closedInBackground;
  const cardBlocked = Boolean(card.archivedAt || card.status === "Done");
  const submitBlocked = cardBlocked || requestMismatch;
  const trimmedReason = reason.trim();

  async function handleSubmit() {
    if (submitBlocked || closing || submittingRef.current || !initialRequestId) return;
    setError(null);

    if (!trimmedReason) {
      setError({ title: "Reason required", message: "Enter a short reason for closing this dispatch." });
      return;
    }
    if (trimmedReason.length > MAX_CLOSE_REASON_LENGTH) {
      setError({
        title: "Reason too long",
        message: `Close reason must be ${MAX_CLOSE_REASON_LENGTH} characters or fewer.`,
      });
      return;
    }

    const reqGen = modalGuard.capture();
    submittingRef.current = true;
    setClosingLocal(true);
    try {
      const result = await closeCardDispatch.mutateAsync({
        cardId: card.id,
        input: {
          executionRequestId: initialRequestId,
          reason: trimmedReason,
          returnToPending,
        },
      });
      if (!modalGuard.isCurrent(reqGen)) return;
      onClosed?.(result);
      onClose();
    } catch (err) {
      if (!modalGuard.isCurrent(reqGen)) return;
      if (err instanceof ApiError) {
        setError({
          title: err.status === 409 ? "Cannot close dispatch" : "Couldn't close dispatch",
          message: err.message || "Failed to close dispatch. Refresh the card and try again.",
        });
      } else {
        setError({
          title: "Couldn't close dispatch",
          message: "Something went wrong. Please try again.",
        });
      }
    } finally {
      if (modalGuard.isCurrent(reqGen)) {
        submittingRef.current = false;
        setClosingLocal(false);
      }
    }
  }

  return (
    <ModalShell
      title={`Close dispatch #${card.cardNumber}`}
      sub="Closes the active WP5 dispatch assignment and records a DispatchClosed event on the timeline."
      width={480}
      closeDisabled={closing}
      onClose={onClose}
      foot={(
        <div className="mdl-foot">
          <div />
          <div style={{ display: "flex", gap: 8 }}>
            <button
              type="button"
              className="btn"
              disabled={closing}
              onClick={() => { if (!closing) onClose(); }}
            >
              Cancel
            </button>
            <button
              type="button"
              className="btn btn-danger"
              onClick={handleSubmit}
              disabled={!trimmedReason || closing || submitBlocked}
            >
              {closing ? "Closing…" : "Close dispatch"}
            </button>
          </div>
        </div>
      )}
    >
      {cardBlocked && (
        <div className="cn-banner cn-banner-err" role="alert" style={{ marginBottom: 12 }}>
          <div className="cn-banner-h">Card unavailable</div>
          <div className="cn-banner-p">Archived or completed cards cannot modify dispatch state.</div>
        </div>
      )}

      {requestMismatch && !cardBlocked && !closing && (
        <div className="cn-banner cn-banner-err" role="alert" style={{ marginBottom: 12 }}>
          <div className="cn-banner-h">
            {requestChanged
              ? "Dispatch changed"
              : closedInBackground
                ? "Dispatch already closed"
                : "No active dispatch"}
          </div>
          <div className="cn-banner-p">
            {requestChanged
              ? "A newer dispatch replaced the request you opened this dialog for. Close this dialog and re-confirm on the latest dispatch."
              : closedInBackground
                ? "This dispatch has already closed in the background. Close this dialog and re-confirm if another dispatch is active."
                : "No active dispatch request is attached to this card. Close this dialog and refresh."}
          </div>
        </div>
      )}

      {error && (
        <div className="cn-banner cn-banner-err" role="alert" style={{ marginBottom: 12 }}>
          <div className="cn-banner-h">{error.title}</div>
          <div className="cn-banner-p">{error.message}</div>
        </div>
      )}

      <div className="wf-form brd-modal-form">
        <div className="wf-form-row">
          <label className="wf-form-label" htmlFor="close-dispatch-reason">
            Close reason<span className="wf-form-required">*</span>
          </label>
          <input
            id="close-dispatch-reason"
            maxLength={MAX_CLOSE_REASON_LENGTH}
            className="wf-form-input brd-modal-input"
            value={reason}
            placeholder="e.g. Reassigning to another agent"
            autoFocus
            disabled={submitBlocked || closing}
            onChange={(e) => {
              setReason(e.target.value);
              setError(null);
            }}
            onKeyDown={(e) => {
              if (e.key === "Enter" && !e.nativeEvent.isComposing && e.keyCode !== 229) {
                e.preventDefault();
                void handleSubmit();
              }
            }}
          />
          <span className="wf-form-help">
            Required (up to {MAX_CLOSE_REASON_LENGTH} characters).
          </span>
        </div>

        <div className="wf-form-row">
          <label className="brd-checkbox-row" htmlFor="close-dispatch-return">
            <input
              id="close-dispatch-return"
              type="checkbox"
              checked={returnToPending}
              disabled={submitBlocked || closing}
              onChange={(e) => {
                setReturnToPending(e.target.checked);
                setError(null);
              }}
            />
            <span className="brd-checkbox-copy">
              <span className="brd-checkbox-label">Return card to Pending dispatch</span>
              <span className="wf-form-help">
                {returnToPending
                  ? "Moves the card back to Pending dispatch and clears previous delivery fields so it can be re-dispatched."
                  : "Closes the dispatch assignment while keeping the card in its current column."}
              </span>
            </span>
          </label>
        </div>

        {card.currentAgentRunId && (
          <div className="brd-inline-notice" data-tone="warn">
            <span>
              An agent run is linked to this dispatch. If it is still running, it must reach a terminal state before closing.
            </span>
          </div>
        )}
      </div>
    </ModalShell>
  );
}
