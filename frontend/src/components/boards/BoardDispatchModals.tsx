import { type QueryClient, useQueryClient } from "@tanstack/react-query";
import { useMemo, useRef, useState } from "react";

import type {
  BoardCardDto,
  CloseBoardCardDispatchResult,
  ConfirmBoardCardReviewResult,
  DispatchBoardCardInput,
  DispatchBoardCardResult,
  ReturnBoardCardReviewResult,
} from "@/api/boards";
import { ApiError } from "@/api/request";
import { Combo, type Option } from "@/components/common/Combo";
import { useBoardMutations } from "@/hooks/use-boards";

import {
  DISPATCH_TIMEOUT_OPTIONS,
  hasActiveExecutionRequest,
  useDispatchAssignment,
  useModalInstanceGuard,
} from "./boardDispatchUtils";
import { ModalShell } from "./BoardModals";
import {
  ExecutorFields,
  executorValueFromCard,
  useExecutorPicker,
} from "./ExecutorPicker";

const MAX_ACCEPTANCE_CRITERIA_LENGTH = 20_000;
const MAX_CLOSE_REASON_LENGTH = 64;
const COMMIT_SHA_REGEX = /^[0-9a-f]{7,64}$/i;

const DEFAULT_TIMEOUT_VALUE = "86400";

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

interface IDispatchCardModalProps {
  card: BoardCardDto;
  isRedispatch?: boolean;
  teamSlug?: string;
  onClose: () => void;
  onDispatched?: (result: DispatchBoardCardResult) => void;
}

export function DispatchCardModal(props: IDispatchCardModalProps) {
  return <DispatchForm key={props.card.teamId + ":" + props.card.id} {...props} />;
}

function DispatchForm({ card, isRedispatch = false, teamSlug, onClose, onDispatched }: IDispatchCardModalProps) {
  const queryClient = useQueryClient();
  const { dispatchCard } = useBoardMutations();
  const dispatch = useDispatchAssignment(card);
  const picker = useExecutorPicker({ teamId: card.teamId, initialValue: executorValueFromCard(card) });

  const [timeoutValue, setTimeoutValue] = useState(DEFAULT_TIMEOUT_VALUE);
  const [acceptanceCriteria, setAcceptanceCriteria] = useState("");
  const [commitSha, setCommitSha] = useState("");
  const [error, setError] = useState<{ title: string; message: string } | null>(null);

  const submittingRef = useRef(false);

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

  const canSubmit = !cardBlocked && !submitting && picker.ready;

  async function handleSubmit() {
    if (cardBlocked || submitting || submittingRef.current) return;
    setError(null);

    const targetFields = picker.buildDispatchTarget();
    if (!targetFields) {
      if (picker.kind === "Member") {
        setError({ title: "Target required", message: "Select a team member before dispatching." });
      } else if (picker.kind === "Instance") {
        setError({ title: "Target required", message: "Select an agent instance before dispatching." });
      } else if (picker.kind === "Pool") {
        setError({ title: "Target required", message: "Select an agent pool before dispatching." });
      } else if (picker.kind === "Agent") {
        setError({ title: "Target required", message: "Select an available team agent before dispatching." });
      } else {
        setError({ title: "Target required", message: "Select an executor before dispatching." });
      }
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
      ...targetFields,
      dispatchTimeoutSeconds: timeoutSeconds,
      ...(trimmedCommitSha ? { commitSha: trimmedCommitSha.toLowerCase() } : {}),
      ...(trimmedAcceptance ? { acceptanceCriteria: trimmedAcceptance } : {}),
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
    ? "Start a fresh WP5 dispatch revision for this card."
    : "Assign this card through WP5 execution dispatch to a team member, agent instance, or agent.";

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
            {isRedispatch ? "Starts a new dispatch revision for this card" : "Idempotent request key generated on submit"}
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
        <ExecutorFields
          picker={picker}
          disabled={cardBlocked || submitting}
          clearError={clearError}
          teamSlug={teamSlug}
          repositoryId={card.repositoryId}
          labels={card.labels}
        />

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

const MAX_REVIEW_REASON_LENGTH = 2000;

export function ConfirmCardReviewModal({
  card,
  onClose,
  onConfirmed,
}: {
  card: BoardCardDto;
  onClose: () => void;
  onConfirmed?: (result: ConfirmBoardCardReviewResult) => void;
}) {
  const { confirmCardReview } = useBoardMutations();
  const modalGuard = useModalInstanceGuard(card.teamId + ":" + card.id);
  const [error, setError] = useState<{ title: string; message: string } | null>(null);
  const [submittingLocal, setSubmittingLocal] = useState(false);
  const submittingRef = useRef(false);
  const [initialRevision] = useState(() => card.assignmentRevision ?? 0);
  const [initialDeliveredAt] = useState(() => card.deliveredAt ?? null);

  const submitting = confirmCardReview.isPending || submittingLocal;
  const responseChanged = (card.assignmentRevision ?? 0) !== initialRevision
    || (card.deliveredAt ?? null) !== initialDeliveredAt;
  const cardBlocked = Boolean(card.archivedAt || card.status !== "PendingReview" || responseChanged);
  const submitBlocked = cardBlocked || submitting;

  async function handleSubmit() {
    if (submitBlocked || submittingRef.current) return;
    setError(null);
    const reqGen = modalGuard.capture();
    submittingRef.current = true;
    setSubmittingLocal(true);
    try {
      const result = await confirmCardReview.mutateAsync({
        cardId: card.id,
        input: {
          expectedAssignmentRevision: initialRevision,
          expectedDeliveredAt: initialDeliveredAt,
        },
      });
      if (!modalGuard.isCurrent(reqGen)) return;
      onConfirmed?.(result);
      onClose();
    } catch (err) {
      if (!modalGuard.isCurrent(reqGen)) return;
      if (err instanceof ApiError) {
        setError({
          title: err.status === 409 ? "Delivery changed" : "Couldn't confirm card",
          message: err.message || "Refresh the card and review the current delivery.",
        });
      } else {
        setError({ title: "Couldn't confirm card", message: "Something went wrong. Please try again." });
      }
    } finally {
      if (modalGuard.isCurrent(reqGen)) {
        submittingRef.current = false;
        setSubmittingLocal(false);
      }
    }
  }

  return (
    <ModalShell
      title={`Confirm completion #${card.cardNumber}`}
      sub="Moves this delivered card to Done and wakes any workflow waiting for completion."
      width={480}
      closeDisabled={submitting}
      onClose={onClose}
      foot={(
        <div className="mdl-foot">
          <div />
          <div style={{ display: "flex", gap: 8 }}>
            <button type="button" className="btn" disabled={submitting} onClick={() => { if (!submitting) onClose(); }}>
              Cancel
            </button>
            <button type="button" className="btn btn-primary" onClick={handleSubmit} disabled={submitBlocked}>
              {submitting ? "Confirming…" : "Confirm done"}
            </button>
          </div>
        </div>
      )}
    >
      {cardBlocked && !submitting && (
        <div className="cn-banner cn-banner-err" role="alert" style={{ marginBottom: 12 }}>
          <div className="cn-banner-h">Card delivery changed</div>
          <div className="cn-banner-p">
            {responseChanged
              ? "A newer delivery replaced the one you opened this dialog for. Close and review the latest delivery."
              : card.archivedAt
                ? "Archived cards cannot be confirmed."
                : "Only deliveries in Pending review can be confirmed."}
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
          <span className="wf-form-label">Card</span>
          <span className="brd-meta-val">{card.title}</span>
        </div>
        <div className="wf-form-row">
          <span className="wf-form-label">Delivery summary</span>
          <div className="brd-section-card">
            {card.deliverySummary?.trim() ? card.deliverySummary : "No delivery summary provided."}
          </div>
        </div>
      </div>
    </ModalShell>
  );
}

export function ReturnCardReviewModal({
  card,
  onClose,
  onReturned,
}: {
  card: BoardCardDto;
  onClose: () => void;
  onReturned?: (result: ReturnBoardCardReviewResult) => void;
}) {
  const { returnCardReview } = useBoardMutations();
  const modalGuard = useModalInstanceGuard(card.teamId + ":" + card.id);
  const [reason, setReason] = useState("");
  const [error, setError] = useState<{ title: string; message: string } | null>(null);
  const [submittingLocal, setSubmittingLocal] = useState(false);
  const submittingRef = useRef(false);
  const [initialRevision] = useState(() => card.assignmentRevision ?? 0);
  const [initialDeliveredAt] = useState(() => card.deliveredAt ?? null);

  const submitting = returnCardReview.isPending || submittingLocal;
  const responseChanged = (card.assignmentRevision ?? 0) !== initialRevision
    || (card.deliveredAt ?? null) !== initialDeliveredAt;
  const cardBlocked = Boolean(card.archivedAt || card.status !== "PendingReview" || responseChanged);
  const trimmedReason = reason.trim();
  const submitBlocked = cardBlocked || submitting || !trimmedReason;

  async function handleSubmit() {
    if (submitBlocked || submittingRef.current) return;
    setError(null);
    if (!trimmedReason) {
      setError({ title: "Reason required", message: "Enter a reason for returning this delivery." });
      return;
    }
    if (trimmedReason.length > MAX_REVIEW_REASON_LENGTH) {
      setError({
        title: "Reason too long",
        message: `Return reason must be ${MAX_REVIEW_REASON_LENGTH.toLocaleString()} characters or fewer.`,
      });
      return;
    }
    const reqGen = modalGuard.capture();
    submittingRef.current = true;
    setSubmittingLocal(true);
    try {
      const result = await returnCardReview.mutateAsync({
        cardId: card.id,
        input: {
          expectedAssignmentRevision: initialRevision,
          expectedDeliveredAt: initialDeliveredAt,
          reason: trimmedReason,
        },
      });
      if (!modalGuard.isCurrent(reqGen)) return;
      onReturned?.(result);
      onClose();
    } catch (err) {
      if (!modalGuard.isCurrent(reqGen)) return;
      if (err instanceof ApiError) {
        setError({
          title: err.status === 409 ? "Delivery changed" : "Couldn't return delivery",
          message: err.message || "Refresh the card and review the current delivery.",
        });
      } else {
        setError({ title: "Couldn't return delivery", message: "Something went wrong. Please try again." });
      }
    } finally {
      if (modalGuard.isCurrent(reqGen)) {
        submittingRef.current = false;
        setSubmittingLocal(false);
      }
    }
  }

  return (
    <ModalShell
      title={`Return to Pending dispatch #${card.cardNumber}`}
      sub="Keeps the delivery history and reason on the timeline, clears the current delivery summary and PR link, and requires an explicit re-dispatch."
      width={480}
      closeDisabled={submitting}
      onClose={onClose}
      foot={(
        <div className="mdl-foot">
          <div />
          <div style={{ display: "flex", gap: 8 }}>
            <button type="button" className="btn" disabled={submitting} onClick={() => { if (!submitting) onClose(); }}>
              Cancel
            </button>
            <button type="button" className="btn btn-danger" onClick={handleSubmit} disabled={submitBlocked}>
              {submitting ? "Returning…" : "Return to Pending dispatch"}
            </button>
          </div>
        </div>
      )}
    >
      {cardBlocked && !submitting && (
        <div className="cn-banner cn-banner-err" role="alert" style={{ marginBottom: 12 }}>
          <div className="cn-banner-h">Card delivery changed</div>
          <div className="cn-banner-p">
            {responseChanged
              ? "A newer delivery replaced the one you opened this dialog for. Close and review the latest delivery."
              : card.archivedAt
                ? "Archived cards cannot be returned."
                : "Only deliveries in Pending review can be returned."}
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
          <label className="wf-form-label" htmlFor="review-return-reason">
            Return reason<span className="wf-form-required">*</span>
          </label>
          <textarea
            id="review-return-reason"
            rows={3}
            maxLength={MAX_REVIEW_REASON_LENGTH}
            className="wf-form-textarea brd-modal-textarea"
            value={reason}
            placeholder="Explain what needs rework so the next attempt has clear context"
            autoFocus
            disabled={cardBlocked || submitting}
            onChange={(e) => {
              setReason(e.target.value);
              setError(null);
            }}
          />
          <span className="wf-form-help">
            Required (up to {MAX_REVIEW_REASON_LENGTH.toLocaleString()} characters).
          </span>
        </div>
      </div>
    </ModalShell>
  );
}
