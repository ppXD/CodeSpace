import type { BoardDispatchSelector } from "./agentPools";
import { fetchJson } from "./request";

export type { BoardDispatchSelector };

export type BoardCardStatus = "PendingDispatch" | "InProgress" | "PendingReview" | "Done";
export type BoardCompletionPolicy = "OnDelivery" | "ExternalConfirm";
export type BoardLeaseStatus = "Active" | "Delivered" | "Released" | "Revoked" | "Expired";
export type BoardEventActorType = "User" | "Agent" | "Workflow" | "System";
export type BoardDispatchTargetMode = "Member" | "Instance" | "Builtin" | "Pool";

export interface BoardGroupSummary {
  id: string;
  teamId: string;
  slug: string;
  name: string;
  description: string | null;
  sortOrder: number;
  boardCount: number;
  pendingDispatchCount: number;
  inProgressCount: number;
  pendingReviewCount: number;
  doneCount: number;
  createdDate: string;
}

export interface BoardSummary {
  id: string;
  teamId: string;
  groupId: string;
  groupSlug: string;
  groupName: string;
  projectId?: string | null;
  projectSlug?: string | null;
  projectName?: string | null;
  slug: string;
  name: string;
  description: string | null;
  defaultCompletionPolicy: BoardCompletionPolicy;
  defaultLeaseTtlSeconds: number;
  sortOrder: number;
  cardCount: number;
  createdDate: string;
}

export interface BoardGroupDetail {
  group: BoardGroupSummary;
  boards: BoardSummary[];
}

export interface BoardCardLeaseDto {
  id: string;
  cardId: string;
  agentName: string | null;
  ownerUserId: string;
  ownerUserName: string | null;
  clientInstanceId: string;
  status: BoardLeaseStatus;
  leasedAt: string;
  heartbeatAt: string;
  expiresAt: string;
  closedAt: string | null;
  closeReason: string | null;
}

export interface BoardCardDto {
  id: string;
  teamId: string;
  boardId: string;
  cardNumber: number;
  title: string;
  descriptionMd: string;
  status: BoardCardStatus;
  completionPolicy: BoardCompletionPolicy;
  labels: string[];
  sourceType: string | null;
  sourceId: string | null;
  sourceUrl: string | null;
  splitBatchId: string | null;
  projectId?: string | null;
  projectSlug?: string | null;
  projectName?: string | null;
  repositoryId: string | null;
  repositoryFullPath: string | null;
  repositoryDefaultBranch?: string | null;
  producedBranch?: string | null;
  changedFilesCount?: number | null;
  prUrl: string | null;
  deliverySummary: string | null;
  assigneeUserId: string | null;
  assigneeUserName: string | null;
  activeLeaseId: string | null;
  activeLease: BoardCardLeaseDto | null;
  dispatchManaged?: boolean;
  currentExecutionRequestId?: string | null;
  assignmentRevision?: number;
  dispatchMode?: string | null;
  agentDefinitionId?: string | null;
  agentDefinitionName?: string | null;
  targetAgentInstanceId?: string | null;
  targetAgentInstanceName?: string | null;
  targetAgentPoolId?: string | null;
  targetAgentPoolName?: string | null;
  dispatchSelector?: BoardDispatchSelector | null;
  targetAssigneeUserId?: string | null;
  targetAssigneeUserName?: string | null;
  dispatchDeadlineAt?: string | null;
  dispatchClosedAt?: string | null;
  dispatchClosedReason?: string | null;
  dispatchHarness?: string | null;
  dispatchModel?: string | null;
  currentAgentRunId?: string | null;
  lastAgentRunId?: string | null;
  lastAgentName?: string | null;
  latestEventSequence?: number;
  deliveredAt: string | null;
  completedAt: string | null;
  archivedAt: string | null;
  createdDate: string;
  lastModifiedDate: string;
}

export interface BoardCardEventDto {
  id: string;
  cardId: string;
  sequence: number;
  eventType: string;
  actorType: BoardEventActorType;
  actorId: string | null;
  actorNameSnapshot: string | null;
  bodyMd: string | null;
  payloadJson: string;
  createdDate: string;
}

export interface BoardCardDetailDto {
  card: BoardCardDto;
  timeline: BoardCardEventDto[];
}

export interface BoardCardPage {
  items: BoardCardDto[];
  nextCursor: string | null;
  hasMore: boolean;
  latestEventSequence?: number | null;
}

export interface ListBoardCardsOptions {
  includeArchived?: boolean;
  status?: BoardCardStatus;
  label?: string;
  labels?: string[];
  labelMatch?: "all" | "any";
  q?: string;
  cursor?: string;
  limit?: number;
}

export interface CreateBoardGroupInput {
  name: string;
  description?: string | null;
  sortOrder?: number;
}

export interface UpdateBoardGroupInput {
  name?: string;
  description?: string | null;
  sortOrder?: number;
}

export interface CreateBoardInput {
  name: string;
  description?: string | null;
  projectId?: string | null;
  defaultCompletionPolicy?: BoardCompletionPolicy;
  defaultLeaseTtlSeconds?: number;
  sortOrder?: number;
}

export interface UpdateBoardInput {
  name?: string;
  description?: string | null;
  projectId?: string | null;
  defaultCompletionPolicy?: BoardCompletionPolicy;
  defaultLeaseTtlSeconds?: number;
  sortOrder?: number;
}

export interface CreateBoardCardInput {
  title: string;
  descriptionMd?: string | null;
  labels?: string[];
  completionPolicyOverride?: BoardCompletionPolicy | null;
  projectId?: string | null;
  repositoryId?: string | null;
  assigneeUserId?: string | null;
}

export interface UpdateBoardCardInput {
  title?: string;
  descriptionMd?: string | null;
  labels?: string[];
  projectId?: string | null;
  repositoryId?: string | null;
  prUrl?: string | null;
}

export interface OpenBoardCardPullRequestInput {
  sourceBranch?: string | null;
  targetBranch?: string | null;
  title?: string | null;
  body?: string | null;
  draft?: boolean | null;
}

export interface OpenBoardCardPullRequestResult {
  prUrl: string;
  number: number;
  targetBranch: string;
  sourceBranch: string;
  reused: boolean;
}

export interface ArchiveBoardCardInput {
  reason?: string | null;
}

export interface ConfirmBoardCardReviewInput {
  expectedAssignmentRevision: number;
  expectedDeliveredAt?: string | null;
  reason?: string | null;
}

export interface ConfirmBoardCardReviewResult {
  card: BoardCardDto;
  previousStatus: BoardCardStatus;
  alreadyCompleted: boolean;
}

export interface ReturnBoardCardReviewInput {
  expectedAssignmentRevision: number;
  expectedDeliveredAt?: string | null;
  reason: string;
}

export interface ReturnBoardCardReviewResult {
  card: BoardCardDto;
  previousStatus: BoardCardStatus;
  alreadyReturned: boolean;
}

export interface DispatchBoardCardInput {
  targetMode: BoardDispatchTargetMode;
  agentDefinitionId?: string | null;
  targetUserId?: string | null;
  targetAgentInstanceId?: string | null;
  targetAgentPoolId?: string | null;
  dispatchSelector?: BoardDispatchSelector | null;
  executionRequestId?: string | null;
  dispatchDeadlineAt?: string | null;
  dispatchTimeoutSeconds?: number | null;
  commitSha?: string | null;
  acceptanceCriteria?: string | null;
  harness?: string | null;
  model?: string | null;
}

export interface DispatchBoardCardResult {
  card: BoardCardDto;
  executionRequestId: string;
  assignmentRevision: number;
  dispatchMode: string;
  targetAssigneeUserId: string | null;
  targetAgentInstanceId: string | null;
  targetAgentPoolId?: string | null;
  dispatchSelector?: BoardDispatchSelector | null;
  dispatchDeadlineAt: string;
  commitSha: string | null;
  acceptanceCriteria: string | null;
  agentRunId: string | null;
}

export interface CreateAndDispatchBoardCardInput extends CreateBoardCardInput {
  dispatch: DispatchBoardCardInput;
}

export interface CreateAndDispatchBoardCardResult extends DispatchBoardCardResult {
  deduplicated?: boolean;
}

export interface CloseBoardCardDispatchInput {
  executionRequestId?: string | null;
  reason: string;
  returnToPending?: boolean;
}

export interface CloseBoardCardDispatchResult {
  card: BoardCardDto;
  executionRequestId: string;
  assignmentRevision: number;
  closedAt: string;
  closeReason: string;
}

export const boardsApi = {
  listGroups: () => fetchJson<BoardGroupSummary[]>("/api/board-groups"),

  getGroup: (idOrSlug: string) =>
    fetchJson<BoardGroupDetail>(`/api/board-groups/${encodeURIComponent(idOrSlug)}`),

  createGroup: (input: CreateBoardGroupInput) =>
    fetchJson<BoardGroupSummary>("/api/board-groups", {
      method: "POST",
      body: JSON.stringify(input),
    }),

  updateGroup: (groupId: string, input: UpdateBoardGroupInput) =>
    fetchJson<BoardGroupSummary>(`/api/board-groups/${groupId}`, {
      method: "PUT",
      body: JSON.stringify({ groupId, ...input }),
    }),

  deleteGroup: (groupId: string) =>
    fetchJson<void>(`/api/board-groups/${groupId}`, { method: "DELETE" }),

  listBoards: (groupId?: string) => {
    const qs = groupId ? `?groupId=${encodeURIComponent(groupId)}` : "";
    return fetchJson<BoardSummary[]>(`/api/boards${qs}`);
  },

  createBoard: (groupId: string, input: CreateBoardInput) =>
    fetchJson<BoardSummary>(`/api/board-groups/${groupId}/boards`, {
      method: "POST",
      body: JSON.stringify({ groupId, ...input }),
    }),

  updateBoard: (boardId: string, input: UpdateBoardInput) =>
    fetchJson<BoardSummary>(`/api/boards/${boardId}`, {
      method: "PUT",
      body: JSON.stringify({ boardId, ...input }),
    }),

  deleteBoard: (boardId: string) =>
    fetchJson<void>(`/api/boards/${boardId}`, { method: "DELETE" }),

  reorderBoards: (groupId: string, boardIds: string[], expectedBoardIds?: string[]) =>
    fetchJson<BoardSummary[]>(`/api/board-groups/${groupId}/boards/order`, {
      method: "PUT",
      body: JSON.stringify(expectedBoardIds ? { groupId, boardIds, expectedBoardIds } : { groupId, boardIds }),
    }),

  listCards: (boardId: string, opts?: ListBoardCardsOptions) => {
    const qs = buildCardListQuery(opts);
    return fetchJson<BoardCardDto[]>(`/api/boards/${boardId}/cards${qs ? `?${qs}` : ""}`);
  },

  listCardsPage: (boardId: string, opts?: ListBoardCardsOptions) => {
    const qs = buildCardListQuery(opts);
    return fetchJson<BoardCardPage>(`/api/boards/${boardId}/cards/page${qs ? `?${qs}` : ""}`);
  },

  createCard: (boardId: string, input: CreateBoardCardInput) =>
    fetchJson<BoardCardDto>(`/api/boards/${boardId}/cards`, {
      method: "POST",
      body: JSON.stringify(input),
    }),

  createAndDispatchCard: (boardId: string, input: CreateAndDispatchBoardCardInput) =>
    fetchJson<CreateAndDispatchBoardCardResult>(`/api/boards/${boardId}/cards/create-and-dispatch`, {
      method: "POST",
      body: JSON.stringify(input),
    }),

  getCardDetail: (cardId: string) =>
    fetchJson<BoardCardDetailDto>(`/api/board-cards/${encodeURIComponent(cardId)}`),

  updateCard: (cardId: string, input: UpdateBoardCardInput) =>
    fetchJson<BoardCardDto>(`/api/board-cards/${encodeURIComponent(cardId)}`, {
      method: "PUT",
      body: JSON.stringify(input),
    }),

  archiveCard: (cardId: string, input?: ArchiveBoardCardInput) =>
    fetchJson<BoardCardDto>(`/api/board-cards/${encodeURIComponent(cardId)}/archive`, {
      method: "POST",
      body: JSON.stringify(input ?? {}),
    }),

  confirmCardReview: (cardId: string, input: ConfirmBoardCardReviewInput) =>
    fetchJson<ConfirmBoardCardReviewResult>(`/api/board-cards/${encodeURIComponent(cardId)}/review/confirm`, {
      method: "POST",
      body: JSON.stringify(input),
    }),

  returnCardReview: (cardId: string, input: ReturnBoardCardReviewInput) =>
    fetchJson<ReturnBoardCardReviewResult>(`/api/board-cards/${encodeURIComponent(cardId)}/review/return`, {
      method: "POST",
      body: JSON.stringify(input),
    }),

  dispatchCard: (cardId: string, input: DispatchBoardCardInput) =>
    fetchJson<DispatchBoardCardResult>(`/api/board-cards/${encodeURIComponent(cardId)}/dispatch`, {
      method: "POST",
      body: JSON.stringify(input),
    }),

  closeCardDispatch: (cardId: string, input: CloseBoardCardDispatchInput) =>
    fetchJson<CloseBoardCardDispatchResult>(`/api/board-cards/${encodeURIComponent(cardId)}/dispatch/close`, {
      method: "POST",
      body: JSON.stringify(input),
    }),

  openCardPullRequest: (cardId: string, input?: OpenBoardCardPullRequestInput) =>
    fetchJson<OpenBoardCardPullRequestResult>(`/api/board-cards/${encodeURIComponent(cardId)}/open-pull-request`, {
      method: "POST",
      body: JSON.stringify(input ?? {}),
    }),
};

function buildCardListQuery(opts?: ListBoardCardsOptions): string {
  const params = new URLSearchParams();
  if (opts?.includeArchived) params.set("includeArchived", "true");
  if (opts?.status) params.set("status", opts.status);
  if (opts?.label) params.set("label", opts.label);
  if (opts?.labels) {
    for (const label of opts.labels) {
      if (label.trim()) params.append("labels", label);
    }
  }
  if (opts?.labelMatch) params.set("labelMatch", opts.labelMatch);
  if (opts?.q?.trim()) params.set("q", opts.q.trim());
  if (opts?.cursor) params.set("cursor", opts.cursor);
  if (opts?.limit != null) params.set("limit", String(opts.limit));
  return params.toString();
}
