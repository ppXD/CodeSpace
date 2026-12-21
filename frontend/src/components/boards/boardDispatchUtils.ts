import { useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";

import type { BoardCardDto, DispatchBoardCardResult } from "@/api/boards";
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
    return (
      builtinAgentName(card)
      ?? nonEmpty(card.lastAgentName)
      ?? nonEmpty(card.targetAgentInstanceName)
      ?? (card.dispatchMode === "Builtin"
        ? "Builtin agent"
        : nonEmpty(card.assigneeUserName)
          ? `${card.assigneeUserName!.trim()}'s agent`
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
    const instanceName = nonEmpty(card.targetAgentInstanceName);
    if (instanceName) return instanceName;
    const assignee = nonEmpty(card.assigneeUserName);
    if (assignee) return `${assignee}'s agent`;
    if (card.dispatchMode === "Instance") return "Target instance";
    return null;
  }
  const assignee = nonEmpty(card.assigneeUserName);
  return assignee ? `${assignee}'s agent` : null;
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

export function formatDispatchMode(mode: string | null | undefined): string {
  switch (mode) {
    case "Member": return "Member";
    case "Instance": return "Instance";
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
