import { useQuery } from "@tanstack/react-query";
import { useEffect, useMemo, useRef, useState } from "react";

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
  isEligibleBoardDispatchMember,
  useModalInstanceGuard,
} from "./boardDispatchUtils";
import { ModalShell } from "./BoardModals";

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

async function listActiveInstancesBounded(signal?: AbortSignal): Promise<AgentInstanceDto[]> {
  const byId = new Map<string, AgentInstanceDto>();
  let cursor: string | undefined;

  for (let pageIndex = 0; pageIndex < MAX_INSTANCE_PAGES; pageIndex++) {
    const page = await agentInstancesApi.listInstances(cursor ? { cursor } : {}, signal);
    for (const item of page.items) {
      if (item.lifecycleStatus !== "Revoked") {
        byId.set(item.id, item);
      }
    }
    if (!page.nextCursor) break;
    cursor = page.nextCursor;
  }

  return Array.from(byId.values());
}

function buildDispatchFingerprint(params: {
  cardId: string;
  targetMode: BoardDispatchTargetMode;
  targetUserId: string;
  targetAgentInstanceId: string;
  timeoutSeconds: number;
  commitSha: string;
  acceptanceCriteria: string;
  harness: string;
  model: string;
}): string {
  return JSON.stringify({
    cardId: params.cardId,
    targetMode: params.targetMode,
    targetUserId: params.targetMode === "Member" ? params.targetUserId : null,
    targetAgentInstanceId: params.targetMode === "Instance" ? params.targetAgentInstanceId : null,
    timeoutSeconds: params.timeoutSeconds,
    commitSha: params.commitSha.trim().toLowerCase() || null,
    acceptanceCriteria: params.acceptanceCriteria.trim() || null,
    harness: params.targetMode === "Builtin" ? (params.harness.trim() || null) : null,
    model: params.targetMode === "Builtin" ? (params.model.trim() || null) : null,
  });
}

export function DispatchCardModal({
  card,
  isRedispatch = false,
  onClose,
  onDispatched,
}: {
  card: BoardCardDto;
  isRedispatch?: boolean;
  onClose: () => void;
  onDispatched?: (result: DispatchBoardCardResult) => void;
}) {
  const { dispatchCard } = useBoardMutations();
  const modalGuard = useModalInstanceGuard(card.id);

  const [scopeCardId, setScopeCardId] = useState(card.id);
  const [targetMode, setTargetMode] = useState<BoardDispatchTargetMode>(() => initialTargetMode(card));
  const [targetUserId, setTargetUserId] = useState(() => card.assigneeUserId ?? "");
  const [targetAgentInstanceId, setTargetAgentInstanceId] = useState(() => card.targetAgentInstanceId ?? "");
  const [timeoutValue, setTimeoutValue] = useState(DEFAULT_TIMEOUT_VALUE);
  const [harness, setHarness] = useState("");
  const [model, setModel] = useState("");
  const [acceptanceCriteria, setAcceptanceCriteria] = useState("");
  const [commitSha, setCommitSha] = useState("");
  const [error, setError] = useState<{ title: string; message: string } | null>(null);

  // Stable idempotency key: reused across retries of identical inputs, cleared whenever any input changes.
  const idempotencyRef = useRef<{ fingerprint: string; executionRequestId: string } | null>(null);
  const submittingRef = useRef(false);

  if (scopeCardId !== card.id) {
    setScopeCardId(card.id);
    setTargetMode(initialTargetMode(card));
    setTargetUserId(card.assigneeUserId ?? "");
    setTargetAgentInstanceId(card.targetAgentInstanceId ?? "");
    setTimeoutValue(DEFAULT_TIMEOUT_VALUE);
    setHarness("");
    setModel("");
    setAcceptanceCriteria("");
    setCommitSha("");
    setError(null);
  }

  useEffect(() => {
    idempotencyRef.current = null;
  }, [card.id]);

  const membersQuery = useTeamMembers();
  const instancesQuery = useQuery({
    queryKey: ["agent-instances", card.teamId, "dispatch-picker"],
    queryFn: ({ signal }) => listActiveInstancesBounded(signal),
    enabled: targetMode === "Instance",
    staleTime: 15_000,
    refetchOnMount: "always",
    retry: false,
  });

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
      (instancesQuery.data ?? []).map((inst) => ({
        value: inst.id,
        label: inst.displayName,
        desc: [formatInstanceStatus(inst), inst.harness, inst.deviceLabel].filter(Boolean).join(" · "),
      })),
    [instancesQuery.data],
  );

  const membersLoaded = !membersQuery.isLoading && !membersQuery.isError && membersQuery.data != null;
  const instancesLoaded = !instancesQuery.isLoading && !instancesQuery.isError && instancesQuery.data != null;

  const staleMemberTarget = Boolean(
    membersLoaded && targetUserId && !memberOptions.some((o) => o.value === targetUserId),
  );
  const staleInstanceTarget = Boolean(
    instancesLoaded && targetAgentInstanceId && !instanceOptions.some((o) => o.value === targetAgentInstanceId),
  );

  const effectiveTargetUserId = staleMemberTarget ? "" : targetUserId;
  const effectiveTargetInstanceId = staleInstanceTarget ? "" : targetAgentInstanceId;

  const selectedInstance = useMemo(
    () => (instancesQuery.data ?? []).find((inst) => inst.id === effectiveTargetInstanceId) ?? null,
    [instancesQuery.data, effectiveTargetInstanceId],
  );

  const timeoutOptions: Option[] = useMemo(
    () => DISPATCH_TIMEOUT_OPTIONS.map((o) => ({ value: o.value, label: o.label })),
    [],
  );

  const cardBlocked = Boolean(card.archivedAt || card.status !== "PendingDispatch" || card.activeLeaseId);
  const submitting = dispatchCard.isPending;

  const invalidateIdempotencyKey = () => {
    idempotencyRef.current = null;
    setError(null);
  };

  const canSubmit =
    !cardBlocked
    && !submitting
    && (targetMode === "Builtin"
      || (targetMode === "Member" && membersLoaded && Boolean(effectiveTargetUserId))
      || (targetMode === "Instance" && instancesLoaded && Boolean(effectiveTargetInstanceId)));

  async function handleSubmit() {
    if (cardBlocked || submitting || submittingRef.current) return;
    setError(null);

    if (targetMode === "Member" && !effectiveTargetUserId) {
      setError({ title: "Target required", message: "Select a team member before dispatching." });
      return;
    }
    if (targetMode === "Instance" && !effectiveTargetInstanceId) {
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

    const fingerprint = buildDispatchFingerprint({
      cardId: card.id,
      targetMode,
      targetUserId: effectiveTargetUserId,
      targetAgentInstanceId: effectiveTargetInstanceId,
      timeoutSeconds,
      commitSha: trimmedCommitSha,
      acceptanceCriteria: trimmedAcceptance,
      harness,
      model,
    });

    const executionRequestId =
      idempotencyRef.current && idempotencyRef.current.fingerprint === fingerprint
        ? idempotencyRef.current.executionRequestId
        : crypto.randomUUID();
    idempotencyRef.current = { fingerprint, executionRequestId };

    const input: DispatchBoardCardInput = {
      targetMode,
      executionRequestId,
      dispatchTimeoutSeconds: timeoutSeconds,
      ...(targetMode === "Member" ? { targetUserId: effectiveTargetUserId } : {}),
      ...(targetMode === "Instance" ? { targetAgentInstanceId: effectiveTargetInstanceId } : {}),
      ...(trimmedCommitSha ? { commitSha: trimmedCommitSha.toLowerCase() } : {}),
      ...(trimmedAcceptance ? { acceptanceCriteria: trimmedAcceptance } : {}),
      ...(targetMode === "Builtin" && harness.trim() ? { harness: harness.trim() } : {}),
      ...(targetMode === "Builtin" && model.trim() ? { model: model.trim() } : {}),
    };

    const reqGen = modalGuard.capture();
    submittingRef.current = true;
    try {
      const result = await dispatchCard.mutateAsync({ cardId: card.id, input });
      if (!modalGuard.isCurrent(reqGen)) return;
      idempotencyRef.current = null;
      onDispatched?.(result);
      onClose();
    } catch (err) {
      if (!modalGuard.isCurrent(reqGen)) return;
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
      onClose={onClose}
      foot={(
        <div className="mdl-foot">
          <div className="brd-modal-foot-hint">
            {isRedispatch ? "Replaces the expired dispatch revision" : "Idempotent request key generated on submit"}
          </div>
          <div style={{ display: "flex", gap: 8 }}>
            <button type="button" className="btn" onClick={onClose}>Cancel</button>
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
      {cardBlocked && (
        <div className="cn-banner cn-banner-err" role="alert" style={{ marginBottom: 12 }}>
          <div className="cn-banner-h">Card unavailable for dispatch</div>
          <div className="cn-banner-p">
            {card.archivedAt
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
                      invalidateIdempotencyKey();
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
                invalidateIdempotencyKey();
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
                Only active members with board write access can receive dispatches.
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
                invalidateIdempotencyKey();
              }}
            />
            {staleInstanceTarget && (
              <div className="brd-inline-notice" data-tone="warn">
                <span>The previous target instance is no longer active. Select an active instance.</span>
              </div>
            )}
            {instancesQuery.isError && (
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
            {!instancesQuery.isLoading && !instancesQuery.isError && instanceOptions.length === 0 && (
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
          </div>
        )}

        {/* Builtin Harness & Model */}
        {targetMode === "Builtin" && (
          <div className="brd-two-col-row">
            <div className="wf-form-row">
              <label className="wf-form-label" htmlFor="dispatch-harness">Harness</label>
              <input
                id="dispatch-harness"
                className="wf-form-input brd-modal-input"
                value={harness}
                placeholder="codex-cli (default)"
                disabled={cardBlocked || submitting}
                onChange={(e) => {
                  setHarness(e.target.value);
                  invalidateIdempotencyKey();
                }}
              />
            </div>
            <div className="wf-form-row">
              <label className="wf-form-label" htmlFor="dispatch-model">Model</label>
              <input
                id="dispatch-model"
                className="wf-form-input brd-modal-input"
                value={model}
                placeholder="Harness default"
                disabled={cardBlocked || submitting}
                onChange={(e) => {
                  setModel(e.target.value);
                  invalidateIdempotencyKey();
                }}
              />
            </div>
          </div>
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
              invalidateIdempotencyKey();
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
              invalidateIdempotencyKey();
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
              invalidateIdempotencyKey();
            }}
          />
        </div>
      </div>
    </ModalShell>
  );
}

export function CloseCardDispatchModal({
  card,
  onClose,
  onClosed,
}: {
  card: BoardCardDto;
  onClose: () => void;
  onClosed?: (result: CloseBoardCardDispatchResult) => void;
}) {
  const { closeCardDispatch } = useBoardMutations();
  const modalGuard = useModalInstanceGuard(card.id);

  const [scopeCardId, setScopeCardId] = useState(card.id);
  const [initialRequestId, setInitialRequestId] = useState(card.currentExecutionRequestId ?? null);
  const [reason, setReason] = useState("");
  const [returnToPending, setReturnToPending] = useState(true);
  const [error, setError] = useState<{ title: string; message: string } | null>(null);
  const submittingRef = useRef(false);

  if (scopeCardId !== card.id) {
    setScopeCardId(card.id);
    setInitialRequestId(card.currentExecutionRequestId ?? null);
    setReason("");
    setReturnToPending(true);
    setError(null);
  }

  const closing = closeCardDispatch.isPending;
  const closedInBackground = Boolean(initialRequestId && !card.currentExecutionRequestId);
  const cardBlocked = Boolean(card.archivedAt || card.status === "Done");
  const trimmedReason = reason.trim();

  async function handleSubmit() {
    if (cardBlocked || closing || submittingRef.current) return;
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
    try {
      const result = await closeCardDispatch.mutateAsync({
        cardId: card.id,
        input: {
          executionRequestId: card.currentExecutionRequestId ?? undefined,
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
      submittingRef.current = false;
    }
  }

  return (
    <ModalShell
      title={`Close dispatch #${card.cardNumber}`}
      sub="Closes the active WP5 dispatch assignment and records a DispatchClosed event on the timeline."
      width={480}
      onClose={onClose}
      foot={(
        <div className="mdl-foot">
          <div />
          <div style={{ display: "flex", gap: 8 }}>
            <button type="button" className="btn" onClick={onClose}>Cancel</button>
            <button
              type="button"
              className="btn btn-danger"
              onClick={handleSubmit}
              disabled={!trimmedReason || closing || cardBlocked}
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

      {closedInBackground && !cardBlocked && (
        <div className="brd-inline-notice" data-tone="warn" role="status" style={{ marginBottom: 12 }}>
          <span>This dispatch appears to have already closed in the background.</span>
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
            disabled={cardBlocked || closing}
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
              disabled={cardBlocked || closing}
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
