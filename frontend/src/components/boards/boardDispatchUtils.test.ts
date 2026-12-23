import { describe, expect, it } from "vitest";

import type { BoardCardDto } from "@/api/boards";
import type { TeamMemberSummary } from "@/api/teams";
import { TeamPermissions } from "@/hooks/use-team-management";

import {
  findSoonestPendingDispatchDeadlineMs,
  isCardDispatchExpired,
  isEligibleBoardDispatchMember,
  resolveActiveAgentName,
  resolveDispatchResultStatusLabel,
  resolveDispatchTargetLabel,
  resolveHistoricalAgentName,
  resolvePendingDispatchResolution,
  resolveQueuedTargetLabel,
} from "./boardDispatchUtils";

function makeCard(overrides: Partial<BoardCardDto> = {}): BoardCardDto {
  return {
    id: "card-1",
    teamId: "team-1",
    boardId: "board-1",
    cardNumber: 1,
    title: "Sample",
    descriptionMd: "",
    status: "PendingDispatch",
    completionPolicy: "ExternalConfirm",
    labels: [],
    sourceType: null,
    sourceId: null,
    sourceUrl: null,
    splitBatchId: null,
    repositoryId: null,
    repositoryFullPath: null,
    prUrl: null,
    deliverySummary: null,
    assigneeUserId: null,
    assigneeUserName: null,
    activeLeaseId: null,
    activeLease: null,
    deliveredAt: null,
    completedAt: null,
    archivedAt: null,
    createdDate: "2026-12-18T00:00:00Z",
    lastModifiedDate: "2026-12-18T00:00:00Z",
    ...overrides,
  };
}

describe("boardDispatchUtils", () => {
  it("evaluates isCardDispatchExpired strictly for open WP5 PendingDispatch cards", () => {
    const now = Date.parse("2026-12-18T12:00:00Z");

    expect(
      isCardDispatchExpired(
        makeCard({
          status: "PendingDispatch",
          dispatchManaged: true,
          currentExecutionRequestId: "req-1",
          dispatchDeadlineAt: "2026-12-18T12:00:00Z",
        }),
        now,
      ),
    ).toBe(true);

    expect(
      isCardDispatchExpired(
        makeCard({
          status: "PendingDispatch",
          dispatchManaged: true,
          currentExecutionRequestId: "req-1",
          dispatchDeadlineAt: "2026-12-18T12:00:01Z",
        }),
        now,
      ),
    ).toBe(false);

    // Explicitly closed dispatch (currentExecutionRequestId: null) is NOT expired.
    expect(
      isCardDispatchExpired(
        makeCard({
          status: "PendingDispatch",
          dispatchManaged: true,
          currentExecutionRequestId: null,
          dispatchDeadlineAt: "2026-12-18T11:00:00Z",
        }),
        now,
      ),
    ).toBe(false);

    // Non-WP5 or non-PendingDispatch cards are never dispatch-expired.
    expect(
      isCardDispatchExpired(
        makeCard({
          status: "PendingDispatch",
          dispatchManaged: false,
          dispatchDeadlineAt: "2026-12-18T11:00:00Z",
        }),
        now,
      ),
    ).toBe(false);

    expect(
      isCardDispatchExpired(
        makeCard({
          status: "InProgress",
          dispatchManaged: true,
          currentExecutionRequestId: "req-1",
          dispatchDeadlineAt: "2026-12-18T11:00:00Z",
        }),
        now,
      ),
    ).toBe(false);
  });

  it("finds the soonest future deadline only across unexpired WP5 PendingDispatch cards", () => {
    const now = Date.parse("2026-12-18T12:00:00Z");
    const soonest = findSoonestPendingDispatchDeadlineMs(
      [
        makeCard({
          id: "expired",
          dispatchManaged: true,
          currentExecutionRequestId: "r0",
          dispatchDeadlineAt: "2026-12-18T11:59:00Z",
        }),
        makeCard({
          id: "closed",
          dispatchManaged: true,
          currentExecutionRequestId: null,
          dispatchDeadlineAt: "2026-12-18T12:00:05Z",
        }),
        makeCard({
          id: "later",
          dispatchManaged: true,
          currentExecutionRequestId: "r2",
          dispatchDeadlineAt: "2026-12-18T12:10:00Z",
        }),
        makeCard({
          id: "sooner",
          dispatchManaged: true,
          currentExecutionRequestId: "r1",
          dispatchDeadlineAt: "2026-12-18T12:02:00Z",
        }),
      ],
      now,
    );
    expect(soonest).toBe(Date.parse("2026-12-18T12:02:00Z"));
  });

  it("resolves WP5 active, queued, and historical agent labels cleanly", () => {
    expect(
      resolveActiveAgentName(
        makeCard({
          status: "InProgress",
          dispatchManaged: true,
          lastAgentName: "Codex Local",
          targetAgentInstanceName: "Mac Mini",
        }),
      ),
    ).toBe("Codex Local");

    expect(
      resolveActiveAgentName(
        makeCard({
          status: "InProgress",
          dispatchManaged: true,
          targetAgentInstanceName: "Mac Mini",
        }),
      ),
    ).toBe("Mac Mini");

    expect(
      resolveActiveAgentName(
        makeCard({
          status: "InProgress",
          dispatchManaged: true,
          dispatchMode: "Builtin",
        }),
      ),
    ).toBe("Builtin agent");

    expect(
      resolveActiveAgentName(
        makeCard({
          status: "InProgress",
          dispatchManaged: true,
          dispatchMode: "Member",
          assigneeUserName: "Alice",
        }),
      ),
    ).toBe("Alice's agent");

    expect(
      resolveActiveAgentName(
        makeCard({
          status: "InProgress",
          dispatchManaged: true,
        }),
      ),
    ).toBe("Dispatched agent");

    expect(
      resolveQueuedTargetLabel(
        makeCard({
          status: "PendingDispatch",
          dispatchManaged: true,
          currentExecutionRequestId: "req-1",
          dispatchMode: "Instance",
          targetAgentInstanceName: "Alice Mac",
        }),
      ),
    ).toBe("Alice Mac");

    expect(
      resolveQueuedTargetLabel(
        makeCard({
          status: "PendingDispatch",
          dispatchManaged: true,
          currentExecutionRequestId: "req-1",
          dispatchMode: "Builtin",
        }),
      ),
    ).toBe("Builtin agent");

    // Closed/failed WP5 card with retained assigneeUserName must NOT fall back to legacy "Queued for …" copy.
    expect(
      resolveQueuedTargetLabel(
        makeCard({
          status: "PendingDispatch",
          dispatchManaged: true,
          currentExecutionRequestId: null,
          assigneeUserName: "Alice",
        }),
      ),
    ).toBeNull();

    // Non-WP5 legacy card continues falling back to assigneeUserName.
    expect(
      resolveQueuedTargetLabel(
        makeCard({
          status: "PendingDispatch",
          dispatchManaged: false,
          currentExecutionRequestId: null,
          assigneeUserName: "Alice",
        }),
      ),
    ).toBe("Alice's agent");

    expect(
      resolveHistoricalAgentName(
        makeCard({
          status: "PendingReview",
          lastAgentName: null,
          targetAgentInstanceName: "Studio Runner",
        }),
      ),
    ).toBe("Studio Runner");
  });

  it("evaluates isEligibleBoardDispatchMember strictly against WP5 writer team roles and active account permissions", () => {
    const baseMember: TeamMemberSummary = {
      userId: "u-1",
      name: "Alice",
      email: "alice@example.com",
      avatarUrl: null,
      isBot: false,
      role: "Member",
      joinedAt: "2026-01-01T00:00:00Z",
    };

    // Active writer roles (Member / Admin / Owner) with boards.write permission.
    expect(isEligibleBoardDispatchMember({
      ...baseMember,
      role: "Member",
      effectivePermissions: [TeamPermissions.BoardsWrite],
    })).toBe(true);
    expect(isEligibleBoardDispatchMember({
      ...baseMember,
      role: "Admin",
      effectivePermissions: [TeamPermissions.BoardsWrite],
    })).toBe(true);
    expect(isEligibleBoardDispatchMember({
      ...baseMember,
      role: "Owner",
      effectivePermissions: [TeamPermissions.BoardsWrite],
    })).toBe(true);

    // Global-Admin-elevated Viewer whose effectivePermissions includes boards.write MUST be excluded
    // because current WP5 instance auth & claim checks require a team writer role (Owner/Admin/Member).
    expect(isEligibleBoardDispatchMember({
      ...baseMember,
      role: "Viewer",
      effectivePermissions: [TeamPermissions.BoardsWrite],
    })).toBe(false);

    // Regular Viewer without boards.write.
    expect(isEligibleBoardDispatchMember({
      ...baseMember,
      role: "Viewer",
      effectivePermissions: [TeamPermissions.RunsControl],
    })).toBe(false);

    // Deactivated Member (server returns empty effectivePermissions array).
    expect(isEligibleBoardDispatchMember({
      ...baseMember,
      role: "Member",
      effectivePermissions: [],
    })).toBe(false);

    // Bot user is never eligible even if permissions were populated.
    expect(isEligibleBoardDispatchMember({
      ...baseMember,
      isBot: true,
      effectivePermissions: [TeamPermissions.BoardsWrite],
    })).toBe(false);

    // Legacy payload omitting effectivePermissions falls back to writer team role check.
    expect(isEligibleBoardDispatchMember({ ...baseMember, role: "Admin" })).toBe(true);
    expect(isEligibleBoardDispatchMember({ ...baseMember, role: "Viewer" })).toBe(false);
    expect(isEligibleBoardDispatchMember({ ...baseMember, role: null })).toBe(false);
  });

  it("distinguishes pending, expired, closed, review-returned, blocked and needs_input dispatch states with reasons and next steps", () => {
    const base = makeCard({
      status: "PendingDispatch",
      dispatchManaged: true,
      currentExecutionRequestId: "req-1",
      dispatchDeadlineAt: "2099-01-01T00:00:00Z",
    });
    expect(resolvePendingDispatchResolution(base, [], Date.parse("2026-01-01T00:00:00Z"))?.state).toBe("pending");

    const expired = resolvePendingDispatchResolution(
      { ...base, dispatchDeadlineAt: "2026-01-01T00:00:00Z" },
      [],
      Date.parse("2026-01-02T00:00:00Z"),
    );
    expect(expired).toMatchObject({
      state: "expired",
      label: "Dispatch expired — re-dispatch required",
      reason: "Dispatch deadline expired without a claim.",
    });
    expect(expired?.nextStep).toMatch(/Re-dispatch/i);

    const closedCard = { ...base, currentExecutionRequestId: null, dispatchClosedReason: "Cancelled by user" };
    const event = (eventType: string, payload: Record<string, unknown>, bodyMd: string | null = null) => ({
      eventType,
      payloadJson: JSON.stringify(payload),
      bodyMd,
      sequence: 1,
      createdDate: "2026-01-01T00:00:00Z",
    });
    expect(resolvePendingDispatchResolution(closedCard, [event("DispatchClosed", { reason: "Operator closed" })]))
      .toMatchObject({ state: "closed", label: "WP5 dispatch · Closed", reason: "Operator closed" });
    expect(resolvePendingDispatchResolution(closedCard, [event("ReviewReturned", { reason: "Fix tests" }, "Fix tests")]))
      .toMatchObject({ state: "returned_review", label: "WP5 dispatch · Returned for re-dispatch", reason: "Fix tests" });
    expect(resolvePendingDispatchResolution(closedCard, [event("Failed", { outcome: "blocked", reason: "Waiting on API key" })]))
      .toMatchObject({ state: "returned_blocked", label: "WP5 dispatch · Returned (blocked)", reason: "Waiting on API key" });
    expect(resolvePendingDispatchResolution(closedCard, [event("Failed", { outcome: "needs_input", reason: "Clarify scope" })]))
      .toMatchObject({ state: "returned_needs_input", label: "WP5 dispatch · Returned (needs input)", reason: "Clarify scope" });
    expect(resolvePendingDispatchResolution({ ...closedCard, dispatchClosedReason: "Expired" }, []))
      .toMatchObject({ state: "expired", label: "Dispatch expired — re-dispatch required" });

    // Board lists carry no timeline: the close reason alone must identify a review return and a failed run.
    expect(resolvePendingDispatchResolution({ ...closedCard, dispatchClosedReason: "ReviewReturned" }, []))
      .toMatchObject({ state: "returned_review", label: "WP5 dispatch · Returned for re-dispatch" });
    expect(resolvePendingDispatchResolution({ ...closedCard, dispatchClosedReason: "Failed" }, []))
      .toMatchObject({ state: "returned_failed", label: "WP5 dispatch · Returned after failure" });
  });

  it("resolves target labels independently from the card owner and maps direct-dispatch status wording", () => {
    expect(resolveDispatchTargetLabel(makeCard({
      dispatchMode: "Member",
      assigneeUserName: "Alice",
      targetAssigneeUserName: "Bob",
    }))).toBe("Bob");
    expect(resolveDispatchTargetLabel(makeCard({
      dispatchMode: "Member",
      assigneeUserName: "Alice",
      targetAssigneeUserName: null,
    }))).toBe("Alice");
    expect(resolveDispatchTargetLabel(makeCard({
      dispatchMode: "Instance",
      targetAgentInstanceName: "Studio Mac",
    }))).toBe("Studio Mac");
    expect(resolveDispatchTargetLabel(makeCard({
      dispatchMode: "Builtin",
      agentDefinitionName: "API Reviewer",
    }))).toBe("API Reviewer");

    expect(resolveDispatchResultStatusLabel(makeCard({
      status: "PendingDispatch", dispatchManaged: true, dispatchMode: "Member",
    }))).toBe("Awaiting claim");
    expect(resolveDispatchResultStatusLabel(makeCard({
      status: "PendingDispatch", dispatchManaged: true, dispatchMode: "Instance",
    }))).toBe("Awaiting claim");
    expect(resolveDispatchResultStatusLabel(makeCard({
      status: "PendingDispatch", dispatchManaged: true, dispatchMode: "Builtin",
    }))).toBe("Queued");
    expect(resolveDispatchResultStatusLabel(makeCard({
      status: "InProgress", dispatchManaged: true, dispatchMode: "Member",
    }))).toBe("In progress");
  });
});
