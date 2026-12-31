import { useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";

import type { BoardCardDto, BoardCardEventDto, DispatchBoardCardResult } from "@/api/boards";
import type { TeamMemberSummary } from "@/api/teams";
import { TeamPermissions } from "@/hooks/use-team-management";

export const DISPATCH_EXPIRY_POLL_MS = 30_000;
const MIN_EXPIRY_TICK_MS = 250;

export const DISPATCH_TIMEOUT_OPTIONS: ReadonlyArray<{ value: string; label: string; seconds: number }> = [
  { value: "3600", label: "1 hour", seconds: 3600 },
  { value: "21600", label: "6 hours", seconds: 21600 },
  { value: "86400", label: "24 hours (default)", seconds: 86400 },
  { value: "259200", label: "72 hours", seconds: 259200 },
  { value: "604800", label: "7 days", seconds: 604800 },
];

function nonEmpty(value: string | null | undefined): string | null {
  const trimmed = value?.trim();
  return trimmed ? trimmed : null;
}

/**
 * True when a card has an open (unclosed) WP5 dispatch context for display/expiry purposes.
 * An explicitly `null` `currentExecutionRequestId` indicates a closed dispatch (e.g. after CloseAsync
 * returned the card to PendingDispatch while keeping historical `dispatchDeadlineAt`).
 */
export function hasOpenWp5Dispatch(
  card: Pick<BoardCardDto, "dispatchManaged" | "currentExecutionRequestId">,
): boolean {
  return (
    card.dispatchManaged === true
    && card.currentExecutionRequestId !== null
    && card.currentExecutionRequestId !== ""
  );
}

/**
 * True when the server currently holds an active WP5 execution request ID on this card,
 * meaning `POST /dispatch/close` has a live assignment to close.
 */
export function hasActiveExecutionRequest(
  card: Pick<BoardCardDto, "dispatchManaged" | "currentExecutionRequestId">,
): boolean {
  return card.dispatchManaged === true && Boolean(nonEmpty(card.currentExecutionRequestId));
}

/**
 * True when a WP5-managed PendingDispatch card has passed its `dispatchDeadlineAt` timestamp.
 */
export function isCardDispatchExpired(
  card: Pick<BoardCardDto, "status" | "dispatchManaged" | "dispatchDeadlineAt" | "currentExecutionRequestId">,
  nowMs: number = Date.now(),
): boolean {
  if (card.status !== "PendingDispatch" || !hasOpenWp5Dispatch(card) || !card.dispatchDeadlineAt) {
    return false;
  }
  const deadlineMs = Date.parse(card.dispatchDeadlineAt);
  return Number.isFinite(deadlineMs) && deadlineMs <= nowMs;
}

/**
 * Returns the earliest future `dispatchDeadlineAt` epoch ms among pending WP5-managed cards,
 * or `null` when no unexpired pending WP5 card exists.
 */
export function findSoonestPendingDispatchDeadlineMs(
  cards: ReadonlyArray<Pick<BoardCardDto, "status" | "dispatchManaged" | "dispatchDeadlineAt" | "currentExecutionRequestId">>,
  nowMs: number,
): number | null {
  let soonest: number | null = null;
  for (const card of cards) {
    if (card.status !== "PendingDispatch" || !hasOpenWp5Dispatch(card) || !card.dispatchDeadlineAt) {
      continue;
    }
    const deadlineMs = Date.parse(card.dispatchDeadlineAt);
    if (!Number.isFinite(deadlineMs) || deadlineMs <= nowMs) continue;
    if (soonest === null || deadlineMs < soonest) {
      soonest = deadlineMs;
    }
  }
  return soonest;
}

/**
 * Lightweight live clock for automatic "Dispatch expired" transitions without page reload.
 * Schedules a single timer (capped at 30s) ONLY while at least one unexpired WP5 PendingDispatch
 * card is visible, and cleans up completely once all pending dispatches are expired or gone.
 */
export function useDispatchExpirationNow(
  cards: ReadonlyArray<Pick<BoardCardDto, "status" | "dispatchManaged" | "dispatchDeadlineAt" | "currentExecutionRequestId">>,
): number {
  const [nowMs, setNowMs] = useState(() => Date.now());
  const soonestDeadlineMs = useMemo(
    () => findSoonestPendingDispatchDeadlineMs(cards, nowMs),
    [cards, nowMs],
  );

  useEffect(() => {
    if (soonestDeadlineMs === null) return;
    const remaining = soonestDeadlineMs - Date.now();
    const delay = remaining <= 0
      ? 0
      : Math.min(DISPATCH_EXPIRY_POLL_MS, Math.max(MIN_EXPIRY_TICK_MS, remaining));
    const timer = window.setTimeout(() => {
      const nextNow = Date.now();
      setNowMs((prev) => (nextNow > prev ? nextNow : prev + 1));
    }, delay);
    return () => window.clearTimeout(timer);
  }, [soonestDeadlineMs, nowMs]);

  return nowMs;
}

/**
 * Resolves the currently active agent name for an InProgress card — covering both legacy leases
 * and WP5 dispatch-managed executions.
 */
export function resolveActiveAgentName(card: BoardCardDto): string | null {
  if (card.activeLease) {
    return nonEmpty(card.activeLease.agentName) ?? nonEmpty(card.activeLease.clientInstanceId);
  }
  if (card.status === "InProgress" && card.dispatchManaged === true) {
    const member = nonEmpty(card.targetAssigneeUserName) ?? nonEmpty(card.assigneeUserName);
    return (
      builtinAgentName(card)
      ?? nonEmpty(card.lastAgentName)
      ?? nonEmpty(card.targetAgentInstanceName)
      ?? (card.dispatchMode === "Pool"
        ? nonEmpty(card.targetAgentPoolName) ?? "Pool agent"
        : card.dispatchMode === "Builtin"
          ? "Builtin agent"
          : member
            ? `${member.trim()}'s agent`
            : "Dispatched agent")
    );
  }
  return null;
}

/**
 * Resolves target attribution shown on PendingDispatch cards (muted robot avatar).
 */
export function resolveQueuedTargetLabel(card: BoardCardDto): string | null {
  if (card.status !== "PendingDispatch") return null;
  if (card.dispatchManaged === true) {
    if (!hasOpenWp5Dispatch(card)) return null;
    if (card.dispatchMode === "Builtin") return builtinAgentName(card) ?? "Builtin agent";
    if (card.dispatchMode === "Pool") return nonEmpty(card.targetAgentPoolName) ?? "Agent pool";
    const instanceName = nonEmpty(card.targetAgentInstanceName);
    if (instanceName) return instanceName;
    const member = nonEmpty(card.targetAssigneeUserName) ?? nonEmpty(card.assigneeUserName);
    if (member) return `${member}'s agent`;
    if (card.dispatchMode === "Instance") return "Target instance";
    if (card.dispatchMode === "Member") return "Team member";
    return null;
  }
  const assignee = nonEmpty(card.assigneeUserName);
  return assignee ? `${assignee}'s agent` : null;
}

/**
 * Human-readable executor target for a WP5-managed card, independent of whether it is still pending,
 * running, or already delivered (used by the create-and-dispatch confirmation screen and detail banner).
 */
export function resolveDispatchTargetLabel(card: BoardCardDto): string | null {
  if (card.dispatchMode === "Builtin") {
    return builtinAgentName(card) ?? "Builtin agent";
  }
  if (card.dispatchMode === "Instance") {
    return nonEmpty(card.targetAgentInstanceName) ?? nonEmpty(card.targetAgentInstanceId) ?? "Agent instance";
  }
  if (card.dispatchMode === "Pool") {
    return nonEmpty(card.targetAgentPoolName) ?? nonEmpty(card.targetAgentPoolId) ?? "Agent pool";
  }
  if (card.dispatchMode === "Member") {
    return nonEmpty(card.targetAssigneeUserName) ?? nonEmpty(card.assigneeUserName) ?? "Team member";
  }
  return null;
}

/**
 * Status wording for dispatch results: a dispatched Member/Instance card explicitly waits for a claimant
 * until run status arrives, while an InProgress card is executing.
 */
export function resolveDispatchResultStatusLabel(
  card: Pick<BoardCardDto, "status" | "dispatchManaged" | "dispatchMode">,
): string {
  if (card.status === "PendingDispatch") {
    if (card.dispatchManaged) {
      return card.dispatchMode === "Builtin" ? "Queued" : "Awaiting claim";
    }
    return "Pending dispatch";
  }
  if (card.status === "InProgress") return "In progress";
  if (card.status === "PendingReview") return "Pending review";
  return "Done";
}

/**
 * Resolves historical agent attribution on PendingReview / Done cards.
 */
export function resolveHistoricalAgentName(card: BoardCardDto): string | null {
  return builtinAgentName(card) ?? nonEmpty(card.lastAgentName) ?? nonEmpty(card.targetAgentInstanceName);
}

function builtinAgentName(card: BoardCardDto): string | null {
  return card.dispatchMode === "Builtin" ? nonEmpty(card.agentDefinitionName) : null;
}

type DispatchOutcomeTimelineEvent = Pick<
  BoardCardEventDto,
  "eventType" | "payloadJson" | "bodyMd" | "sequence" | "createdDate"
>;

export type PendingDispatchState =
  | "pending"
  | "expired"
  | "closed"
  | "returned_review"
  | "returned_blocked"
  | "returned_needs_input"
  | "returned_failed";

export interface PendingDispatchResolution {
  state: PendingDispatchState;
  label: string;
  reason: string | null;
  nextStep: string;
}

const FAILED_DISPATCH_CLOSE_REASONS = new Set([
  "failed",
  "cancelled",
  "forcereleased",
  "releasedbeforestart",
]);

function parsePayloadObject(payloadJson: string | null | undefined): Record<string, unknown> {
  if (!payloadJson) return {};
  try {
    const parsed: unknown = JSON.parse(payloadJson);
    return parsed && typeof parsed === "object" && !Array.isArray(parsed)
      ? (parsed as Record<string, unknown>)
      : {};
  } catch {
    return {};
  }
}

function payloadText(payload: Record<string, unknown>, key: string): string | null {
  const value = payload[key];
  return typeof value === "string" && value.trim() ? value.trim() : null;
}

export function parseCardEventPayload(payloadJson: string | null | undefined): Record<string, unknown> {
  return parsePayloadObject(payloadJson);
}

/**
 * Describes the current PendingDispatch state for a WP5-managed card: awaiting claim, expired,
 * explicitly closed, returned after review, or returned by an agent outcome (blocked / needs_input / failure).
 * Returns null for cards that are not WP5-managed pending dispatches.
 */
export function resolvePendingDispatchResolution(
  card: Pick<BoardCardDto, "status" | "dispatchManaged" | "dispatchDeadlineAt" | "currentExecutionRequestId" | "dispatchClosedReason">,
  timeline: ReadonlyArray<DispatchOutcomeTimelineEvent>,
  nowMs: number = Date.now(),
): PendingDispatchResolution | null {
  if (card.status !== "PendingDispatch" || card.dispatchManaged !== true) return null;

  if (isCardDispatchExpired(card, nowMs)) {
    return {
      state: "expired",
      label: "Dispatch expired — re-dispatch required",
      reason: "Dispatch deadline expired without a claim.",
      nextStep: "Re-dispatch with a new window, or close this dispatch.",
    };
  }

  if (hasOpenWp5Dispatch({ dispatchManaged: card.dispatchManaged, currentExecutionRequestId: card.currentExecutionRequestId })) {
    return {
      state: "pending",
      label: "WP5 dispatch · Awaiting claim",
      reason: null,
      nextStep: "Waiting for a matching agent instance or team member to claim this dispatch.",
    };
  }

  const ordered = [...timeline].sort((a, b) => {
    if (a.sequence !== b.sequence) return a.sequence - b.sequence;
    return a.createdDate.localeCompare(b.createdDate);
  });
  const latest = [...ordered].reverse().find((ev) => {
    const isClosingEvent = ev.eventType === "ReviewReturned"
      || ev.eventType === "DispatchClosed"
      || ev.eventType === "DispatchExpired"
      || ev.eventType === "Failed"
      || ev.eventType === "Cancelled"
      || ev.eventType === "ForceReleased"
      || ev.eventType === "ReleasedBeforeStart";
    if (!isClosingEvent) return false;
    const payload = parsePayloadObject(ev.payloadJson);
    return payload.historyOnly !== true;
  });

  if (latest) {
    const payload = parsePayloadObject(latest.payloadJson);
    const reason = payloadText(payload, "reason")
      ?? (latest.bodyMd?.trim() ? latest.bodyMd.trim() : null);
    const outcome = payloadText(payload, "outcome")?.toLowerCase() ?? null;

    if (latest.eventType === "ReviewReturned") {
      return {
        state: "returned_review",
        label: "WP5 dispatch · Returned for re-dispatch",
        reason: reason ?? "The delivery was returned to Pending dispatch.",
        nextStep: "Update the card if needed, then dispatch explicitly to start a new revision.",
      };
    }
    if (latest.eventType === "DispatchExpired" || payloadText(payload, "reason")?.toLowerCase() === "expired") {
      return {
        state: "expired",
        label: "Dispatch expired — re-dispatch required",
        reason: reason ?? "Dispatch deadline expired without a claim.",
        nextStep: "Re-dispatch with a new window, or close this dispatch.",
      };
    }
    if (outcome === "blocked") {
      return {
        state: "returned_blocked",
        label: "WP5 dispatch · Returned (blocked)",
        reason: reason ?? "The agent reported a blocker.",
        nextStep: "Review the blocker, update the card, and dispatch again.",
      };
    }
    if (outcome === "needs_input") {
      return {
        state: "returned_needs_input",
        label: "WP5 dispatch · Returned (needs input)",
        reason: reason ?? "The agent requested more input.",
        nextStep: "Provide the missing input, then dispatch again.",
      };
    }
    if (latest.eventType === "DispatchClosed") {
      return {
        state: "closed",
        label: "WP5 dispatch · Closed",
        reason: reason ?? "Dispatch was closed.",
        nextStep: "Dispatch explicitly to start a new attempt.",
      };
    }
    return {
      state: "returned_failed",
      label: "WP5 dispatch · Returned after failure",
      reason: reason ?? "The execution ended without delivery.",
      nextStep: "Review the failure, update the card, and dispatch again.",
    };
  }

  const closedReason = nonEmpty(card.dispatchClosedReason);
  if (closedReason?.toLowerCase() === "expired") {
    return {
      state: "expired",
      label: "Dispatch expired — re-dispatch required",
      reason: "Dispatch deadline expired without a claim.",
      nextStep: "Re-dispatch with a new window, or close this dispatch.",
    };
  }
  if (closedReason?.toLowerCase() === "blocked") {
    return {
      state: "returned_blocked",
      label: "WP5 dispatch · Returned (blocked)",
      reason: "The agent reported a blocker.",
      nextStep: "Review the blocker, update the card, and dispatch again.",
    };
  }
  if (closedReason?.toLowerCase() === "needs_input") {
    return {
      state: "returned_needs_input",
      label: "WP5 dispatch · Returned (needs input)",
      reason: "The agent requested more input.",
      nextStep: "Provide the missing input, then dispatch again.",
    };
  }
  // Board lists load no timeline, so a review return must be recognizable from the card row alone.
  if (closedReason?.toLowerCase() === "reviewreturned") {
    return {
      state: "returned_review",
      label: "WP5 dispatch · Returned for re-dispatch",
      reason: "The delivery was returned to Pending dispatch.",
      nextStep: "Update the card if needed, then dispatch explicitly to start a new revision.",
    };
  }
  // The execution-event sink records the closing event kind verbatim, so a released run leaves
  // one of these reasons on the card row even though the timeline is not loaded by board lists.
  if (FAILED_DISPATCH_CLOSE_REASONS.has(closedReason?.toLowerCase() ?? "")) {
    return {
      state: "returned_failed",
      label: "WP5 dispatch · Returned after failure",
      reason: closedReason ?? "The execution ended without delivery.",
      nextStep: "Review the failure, update the card, and dispatch again.",
    };
  }
  return {
    state: "closed",
    label: "WP5 dispatch · Closed",
    reason: closedReason ?? "Dispatch was closed.",
    nextStep: "Dispatch explicitly to start a new attempt.",
  };
}

export function formatDispatchMode(mode: string | null | undefined): string {
  switch (mode) {
    case "Member": return "Member";
    case "Instance": return "Instance";
    case "Pool": return "Pool";
    case "Builtin": return "Builtin";
    default: return mode ? mode : "Unknown";
  }
}

export function formatBoardTimestamp(iso: string): string {
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return iso;
  return d.toLocaleString(undefined, { month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit" });
}

const WP5_WRITER_ROLES = new Set(["owner", "admin", "member"]);

/**
 * Matches server WP5 claim & instance-auth eligibility (`AgentInstancePorts.Writers` and
 * `BoardDispatchLifecycleService.IsWriterMemberAsync`): excludes bots, Viewers (including global
 * Admins whose team role is Viewer, since current WP5 claim/auth checks require a writer team
 * role), and deactivated accounts (`effectivePermissions: []`).
 */
export function isEligibleBoardDispatchMember(member: TeamMemberSummary): boolean {
  if (member.isBot) return false;
  if (!member.role || !WP5_WRITER_ROLES.has(member.role.toLowerCase())) return false;
  if (member.effectivePermissions != null) {
    return member.effectivePermissions.includes(TeamPermissions.BoardsWrite);
  }
  return true;
}

/**
 * Guards async modal mutations against firing stale callbacks (`onClose`, `onDispatched`, `setError`)
 * after the modal unmounts or switches to a different target entity ID.
 */
export function useModalInstanceGuard(targetIdentity?: string) {
  const generationRef = useRef(0);
  const mountedRef = useRef(true);

  useEffect(() => {
    mountedRef.current = true;
    generationRef.current += 1;
    return () => {
      mountedRef.current = false;
      generationRef.current += 1;
    };
  }, [targetIdentity]);

  return {
    capture: () => generationRef.current,
    isCurrent: (captured: number) => mountedRef.current && generationRef.current === captured,
  };
}

export function useDispatchAssignment(card: BoardCardDto) {
  const revision = card.assignmentRevision ?? 0;
  const assignment = [revision, card.currentExecutionRequestId].join(":");
  const [initial] = useState({ assignment, revision });
  const [pendingId, setPendingId] = useState<string | null>(null);
  const changed = assignment !== initial.assignment;
  const cleared = card.dispatchManaged === true && card.currentExecutionRequestId === null
    && Number.isSafeInteger(revision) && revision > initial.revision;
  const expectedId = card.currentExecutionRequestId === pendingId || cleared ? pendingId : null;
  const awaitingConfirmation = expectedId !== null;
  const guard = useModalInstanceGuard(awaitingConfirmation ? initial.assignment : assignment);
  const latest = useRef({ changed, cleared, revision, expectedId });

  useLayoutEffect(() => {
    latest.current = { changed, cleared, revision, expectedId };
  }, [changed, cleared, revision, expectedId]);

  function acceptsResult(generation: number, result: DispatchBoardCardResult) {
    if (!guard.isCurrent(generation)) return false;
    const current = latest.current;
    if (!current.changed) return true;
    return current.expectedId !== null && result.executionRequestId === current.expectedId
      && (!current.cleared || result.assignmentRevision === current.revision);
  }

  return { assignment, changed, pendingId, setPendingId, awaitingConfirmation, guard, acceptsResult };
}
