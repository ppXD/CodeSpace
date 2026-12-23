/* eslint-disable react-refresh/only-export-components -- the executor picker hook, value helpers, and fields are co-located and only consumed by the board dispatch/create-card modals. */
import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { useMemo, useState } from "react";

import { agentInstancesApi, type AgentInstanceDto } from "@/api/agentInstances";
import type { BoardCardDto, DispatchBoardCardInput } from "@/api/boards";
import { ApiError } from "@/api/request";
import { formatInstanceStatus } from "@/components/agents/instances/instanceStatus";
import { Combo, type Option } from "@/components/common/Combo";
import { AgentPicker } from "@/components/workflows/selectors/AgentSelector";
import { useAgentDefinitions } from "@/hooks/use-agents";
import { useTeamMembers } from "@/hooks/use-team-members";

import { isEligibleBoardDispatchMember } from "./boardDispatchUtils";

const MAX_INSTANCE_PAGES = 5;

export type ExecutorKind = "None" | "Member" | "Instance" | "Agent" | "Custom";

export interface ExecutorValue {
  kind: ExecutorKind;
  targetUserId: string;
  targetAgentInstanceId: string;
  agentDefinitionId: string;
  harness: string;
  model: string;
}

export type DispatchTargetFields = Pick<
  DispatchBoardCardInput,
  "targetMode" | "targetUserId" | "targetAgentInstanceId" | "agentDefinitionId" | "harness" | "model"
>;

export const EMPTY_EXECUTOR_VALUE: ExecutorValue = {
  kind: "Member",
  targetUserId: "",
  targetAgentInstanceId: "",
  agentDefinitionId: "",
  harness: "",
  model: "",
};

export function executorKindFromCard(card: BoardCardDto): Exclude<ExecutorKind, "None"> {
  if (card.dispatchMode === "Member") return "Member";
  if (card.dispatchMode === "Instance") return "Instance";
  if (card.dispatchMode === "Builtin") return card.agentDefinitionId ? "Agent" : "Custom";
  return "Member";
}

export function executorValueFromCard(card: BoardCardDto): ExecutorValue {
  const kind = executorKindFromCard(card);
  return {
    kind,
    targetUserId: card.targetAssigneeUserId ?? card.assigneeUserId ?? "",
    targetAgentInstanceId: card.targetAgentInstanceId ?? "",
    agentDefinitionId: card.agentDefinitionId ?? "",
    // Only a Custom executor (Builtin with no Agent definition) carries operator-typed harness/model.
    // Prefill the last dispatched values so re-dispatch never silently falls back to the default harness.
    harness: kind === "Custom" ? card.dispatchHarness ?? "" : "",
    model: kind === "Custom" ? card.dispatchModel ?? "" : "",
  };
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

export function useExecutorPicker(args: {
  teamId: string;
  initialValue?: Partial<ExecutorValue>;
  includeNone?: boolean;
}) {
  const includeNone = args.includeNone ?? false;
  const initialKind: ExecutorKind = args.initialValue?.kind ?? (includeNone ? "None" : "Member");
  const [kind, setKindState] = useState<ExecutorKind>(initialKind);
  const [targetUserId, setTargetUserId] = useState(() => args.initialValue?.targetUserId ?? "");
  const [targetAgentInstanceId, setTargetAgentInstanceId] = useState(() => args.initialValue?.targetAgentInstanceId ?? "");
  const [agentDefinitionId, setAgentDefinitionId] = useState(() => args.initialValue?.agentDefinitionId ?? "");
  const [harness, setHarness] = useState(() => args.initialValue?.harness ?? "");
  const [model, setModel] = useState(() => args.initialValue?.model ?? "");

  function setKind(next: ExecutorKind) {
    if (next === "None" && !includeNone) return;
    // Keep per-kind drafts across switches; buildDispatchTarget only emits the active kind's fields.
    setKindState(next);
  }

  const membersQuery = useTeamMembers();
  const instancesQuery = useInfiniteQuery({
    queryKey: ["agent-instances", args.teamId, "dispatch-picker"],
    initialPageParam: undefined as string | undefined,
    queryFn: ({ pageParam, signal }) => fetchActiveInstancesBatch(pageParam, signal),
    getNextPageParam: (lastPage) => lastPage.nextCursor ?? undefined,
    enabled: kind === "Instance",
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
    kind === "Instance"
    && instancesLoaded
    && targetAgentInstanceId
    && !targetInLoadedList
    && hasMoreInstances
    && canLookupInstance,
  );

  const prefilledInstanceQuery = useQuery({
    queryKey: ["agent-instance", args.teamId, "dispatch-target", targetAgentInstanceId],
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

  const agentsQuery = useAgentDefinitions({ teamId: args.teamId, enabled: kind === "Agent" });
  const agents = agentsQuery.data ?? [];
  const agentsLoaded = agentsQuery.isSuccess && agentsQuery.fetchStatus === "idle";
  const agentsLoading = kind === "Agent" && (agentsQuery.fetchStatus !== "idle" || agentsQuery.isPending);
  const verifiedAgent = Boolean(agentDefinitionId) && agentsLoaded
    && agents.some((agent) => agent.id === agentDefinitionId);
  const staleAgentTarget = Boolean(agentsLoaded && agentDefinitionId && !verifiedAgent);

  const ready = kind === "None"
    ? true
    : kind === "Member"
      ? membersLoaded && Boolean(effectiveTargetUserId)
      : kind === "Instance"
        ? instancesLoaded && !verifyingPrefilledInstance && Boolean(effectiveTargetInstanceId)
        : kind === "Agent"
          ? agentsLoaded && verifiedAgent
          : true;

  function buildDispatchTarget(): DispatchTargetFields | null {
    if (kind === "None") return null;
    if (kind === "Member") {
      return effectiveTargetUserId ? { targetMode: "Member", targetUserId: effectiveTargetUserId } : null;
    }
    if (kind === "Instance") {
      return effectiveTargetInstanceId ? { targetMode: "Instance", targetAgentInstanceId: effectiveTargetInstanceId } : null;
    }
    if (kind === "Agent") {
      return verifiedAgent ? { targetMode: "Builtin", agentDefinitionId } : null;
    }
    const fields: DispatchTargetFields = { targetMode: "Builtin" };
    if (harness.trim()) fields.harness = harness.trim();
    if (model.trim()) fields.model = model.trim();
    return fields;
  }

  return {
    kind, setKind,
    targetUserId, setTargetUserId,
    targetAgentInstanceId, setTargetAgentInstanceId,
    agentDefinitionId, setAgentDefinitionId,
    harness, setHarness,
    model, setModel,
    membersQuery, memberOptions, hasIneligibleMembers, membersLoaded,
    staleMemberTarget, effectiveTargetUserId,
    instancesQuery, instanceOptions, allActiveInstances, hasMoreInstances,
    instancesLoaded, hasInstancesLoadError, isRefreshingInstances,
    needsPrefilledInstanceLookup, verifyingPrefilledInstance,
    prefilledInstanceConfirmedStale, prefilledLookupTransientError,
    prefilledInstanceQuery, staleInstanceTarget, effectiveTargetInstanceId,
    selectedInstance,
    agentsQuery, agents, agentsLoading, agentsLoaded, verifiedAgent, staleAgentTarget,
    ready, buildDispatchTarget,
  };
}

export type ExecutorPickerController = ReturnType<typeof useExecutorPicker>;

function agentsHrefFor(teamSlug?: string): string | null {
  if (teamSlug) return `/teams/${encodeURIComponent(teamSlug)}/agents`;
  if (typeof window !== "undefined") {
    const match = window.location.pathname.match(/^\/teams\/([^/]+)/);
    if (match?.[1]) return `/teams/${match[1]}/agents`;
  }
  return null;
}

export function ExecutorFields({
  picker,
  includeNone = false,
  disabled = false,
  clearError,
  teamSlug,
  repositoryId,
  labels = [],
}: {
  picker: ExecutorPickerController;
  includeNone?: boolean;
  disabled?: boolean;
  clearError?: () => void;
  teamSlug?: string;
  repositoryId?: string | null;
  labels?: string[];
}) {
  const options: ReadonlyArray<{ value: ExecutorKind; label: string; desc: string }> = [
    ...(includeNone ? [{ value: "None" as const, label: "No dispatch", desc: "Create the card without starting execution." }] : []),
    { value: "Member", label: "Team member", desc: "Any eligible agent owned by this team member" },
    { value: "Instance", label: "Agent instance", desc: "A specific connected agent instance" },
    { value: "Agent", label: "Agent", desc: "Run a saved team Agent with its prompt, model, skills and tools" },
    { value: "Custom", label: "Custom execution", desc: "CodeSpace managed built-in executor with a custom harness or model" },
  ];
  const {
    kind,
    membersQuery, memberOptions, hasIneligibleMembers, membersLoaded,
    staleMemberTarget, effectiveTargetUserId,
    instancesQuery, instanceOptions, hasMoreInstances,
    instancesLoaded, hasInstancesLoadError,
    verifyingPrefilledInstance, prefilledLookupTransientError,
    prefilledInstanceQuery, staleInstanceTarget, effectiveTargetInstanceId,
    selectedInstance,
    agentsQuery, agents, agentsLoading, agentsLoaded, staleAgentTarget,
  } = picker;

  const selectedInstanceMissingRepo = Boolean(
    selectedInstance && repositoryId && selectedInstance.repositoryIds !== undefined
      && !selectedInstance.repositoryIds.includes(repositoryId),
  );
  const selectedInstanceMissingLabels = useMemo(() => {
    if (!selectedInstance || labels.length === 0 || selectedInstance.labels === undefined) {
      return [];
    }
    const labelSet = new Set(selectedInstance.labels.map((l) => l.trim().toLowerCase()));
    return labels.filter((l) => !labelSet.has(l.trim().toLowerCase()));
  }, [selectedInstance, labels]);
  const agentsHref = agentsHrefFor(teamSlug);

  return (
    <>
      <div className="wf-form-row">
        <span className="wf-form-label" id="executor-kind-label">Who executes this card?</span>
        <div className="brd-seg-group" role="radiogroup" aria-labelledby="executor-kind-label">
          {options.map((option) => {
            const active = kind === option.value;
            return (
              <button
                key={option.value}
                type="button"
                role="radio"
                aria-checked={active}
                className="brd-seg-btn"
                data-active={active || undefined}
                disabled={disabled}
                onClick={() => {
                  if (option.value !== kind) {
                    picker.setKind(option.value);
                    clearError?.();
                  }
                }}
              >
                {option.label}
              </button>
            );
          })}
        </div>
        <span className="wf-form-help">{options.find((o) => o.value === kind)?.desc}</span>
      </div>

      {kind === "Member" && (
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
            disabled={disabled || membersQuery.isLoading}
            onChange={(v) => {
              picker.setTargetUserId(v);
              clearError?.();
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
              <button type="button" className="brd-inline-link" onClick={() => void membersQuery.refetch()}>
                Retry
              </button>
            </div>
          )}
          {membersLoaded && memberOptions.length === 0 && (
            <span className="wf-form-help">No eligible team members found in this team.</span>
          )}
          {hasIneligibleMembers && (
            <span className="wf-form-help">
              Only active Owner, Admin, or Member accounts can receive dispatches.
            </span>
          )}
        </div>
      )}

      {kind === "Instance" && (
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
            disabled={disabled || instancesQuery.isLoading}
            onChange={(v) => {
              picker.setTargetAgentInstanceId(v);
              clearError?.();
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
              <button type="button" className="brd-inline-link" onClick={() => void prefilledInstanceQuery.refetch()}>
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
              <button type="button" className="brd-inline-link" onClick={() => void instancesQuery.refetch()}>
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
              <button type="button" className="brd-inline-link" onClick={() => void instancesQuery.fetchNextPage()}>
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
                disabled={disabled || instancesQuery.isFetchingNextPage}
                onClick={() => void instancesQuery.fetchNextPage()}
              >
                {instancesQuery.isFetchingNextPage ? "Loading more…" : "Load more instances"}
              </button>
            </div>
          )}
          {instancesLoaded && !hasMoreInstances && instanceOptions.length === 0 && (
            <span className="wf-form-help">
              No active agent instances available. Bind a device in MetisWork or choose Team member / Agent instead.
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

      {kind === "Agent" && (
        <fieldset
          className="wf-form-row"
          disabled={disabled}
          onKeyDown={(event) => {
            if (event.key === "Escape" && event.currentTarget.querySelector('[role="listbox"]')) {
              event.stopPropagation();
            }
          }}
        >
          <legend className="wf-form-label">Team agent<span className="wf-form-required">*</span></legend>
          {agentsLoading ? (
            <span className="wf-form-help" role="status">Loading team agents…</span>
          ) : agentsQuery.isError ? (
            <div className="brd-inline-notice" data-tone="err" role="alert">
              <span>Couldn’t load team agents.</span>
              <button type="button" className="brd-inline-link" onClick={() => void agentsQuery.refetch()}>
                Retry
              </button>
            </div>
          ) : agentsLoaded && agents.length === 0 ? (
            <div className="brd-inline-notice" data-tone="warn">
              <span>No team agents available yet. Create one in the Agents page, or use Custom execution.</span>
              {agentsHref && (
                <a className="brd-inline-link" href={agentsHref}>
                  New agent
                </a>
              )}
            </div>
          ) : (
            <>
              <AgentPicker
                agents={agents}
                value={picker.agentDefinitionId}
                loading={agentsLoading}
                onChange={(next) => {
                  picker.setAgentDefinitionId(next);
                  clearError?.();
                }}
              />
              {staleAgentTarget && (
                <div className="brd-inline-notice" data-tone="warn" role="alert">
                  This agent is no longer available. Pick another agent or use Custom execution.
                </div>
              )}
              <span className="wf-form-help">Uses the agent’s prompt, model, skills and tools.</span>
            </>
          )}
        </fieldset>
      )}

      {kind === "Custom" && (
        <div className="brd-two-col-row">
          <div className="wf-form-row">
            <label className="wf-form-label" htmlFor="dispatch-harness">Harness</label>
            <input
              id="dispatch-harness"
              className="wf-form-input brd-modal-input"
              value={picker.harness}
              placeholder="codex-cli (default)"
              disabled={disabled}
              onChange={(event) => {
                picker.setHarness(event.target.value);
                clearError?.();
              }}
            />
          </div>
          <div className="wf-form-row">
            <label className="wf-form-label" htmlFor="dispatch-model">Model</label>
            <input
              id="dispatch-model"
              className="wf-form-input brd-modal-input"
              value={picker.model}
              placeholder="Harness default"
              disabled={disabled}
              onChange={(event) => {
                picker.setModel(event.target.value);
                clearError?.();
              }}
            />
          </div>
        </div>
      )}
    </>
  );
}
