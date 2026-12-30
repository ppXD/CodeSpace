import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { AlertCircle, CheckCircle2, Info } from "lucide-react";
import { useEffect, useMemo, useRef, useState } from "react";
import { createPortal } from "react-dom";

import { Ic } from "@/_imported/ai-code-space/icons";
import { agentInstancesApi, type AgentInstanceDispatchScope, type AgentInstanceDto } from "@/api/agentInstances";
import { agentPoolsApi, type AgentPoolDetailDto, type AgentPoolMemberDto } from "@/api/agentPools";
import { ApiError } from "@/api/request";
import {
  formatConcurrency,
  formatDispatchScope,
  formatIneligibleReason,
  formatInstanceStatus,
  hosts,
} from "@/components/agents/instances/instanceStatus";
import { useModalInstanceGuard } from "@/components/boards/boardDispatchUtils";

const MAX_INSTANCE_PAGES = 20;

async function fetchAllTeamInstances(signal?: AbortSignal): Promise<{ items: AgentInstanceDto[]; truncated: boolean }> {
  const items: AgentInstanceDto[] = [];
  const seen = new Set<string>();
  let cursor: string | undefined;

  for (let pageIndex = 0; pageIndex < MAX_INSTANCE_PAGES; pageIndex++) {
    const page = await agentInstancesApi.listInstances(cursor ? { cursor } : {}, signal);
    for (const item of page.items) {
      if (item.lifecycleStatus === "Revoked" || seen.has(item.id)) continue;
      seen.add(item.id);
      items.push(item);
    }
    cursor = page.nextCursor ?? undefined;
    if (!cursor) {
      return { items, truncated: false };
    }
  }
  return { items, truncated: Boolean(cursor) };
}

export interface PoolMembersDrawerProps {
  poolId: string;
  teamSlug: string;
  canWrite: boolean;
  onClose: () => void;
  onSaved?: (pool: AgentPoolDetailDto) => void;
}

export function PoolMembersDrawer({
  poolId,
  teamSlug,
  canWrite,
  onClose,
  onSaved,
}: PoolMembersDrawerProps) {
  const queryClient = useQueryClient();
  const drawerGuard = useModalInstanceGuard(poolId);
  const [selectedIds, setSelectedIds] = useState<Set<string>>(() => new Set());
  const [selectionSeededFor, setSelectionSeededFor] = useState<string | null>(null);
  const [saveError, setSaveError] = useState<string | null>(null);
  const [saveConflict, setSaveConflict] = useState(false);
  const [refreshing, setRefreshing] = useState(false);
  const [scopeErrors, setScopeErrors] = useState<Record<string, string>>({});
  const [pendingScopeIds, setPendingScopeIds] = useState<ReadonlySet<string>>(() => new Set());
  const savingRef = useRef(false);

  const poolQueryKey = ["agent-pools", teamSlug, "detail", poolId] as const;
  const candidatesQueryKey = ["agent-instances", teamSlug, "pool-candidates"] as const;

  const poolQuery = useQuery({
    queryKey: poolQueryKey,
    queryFn: ({ signal }) => agentPoolsApi.get(poolId, signal),
    staleTime: 0,
    refetchOnMount: "always",
    retry: false,
  });

  const instancesQuery = useQuery({
    queryKey: candidatesQueryKey,
    queryFn: ({ signal }) => fetchAllTeamInstances(signal),
    staleTime: 0,
    refetchOnMount: "always",
    retry: false,
  });

  const pool = poolQuery.data;
  if (pool && selectionSeededFor !== pool.id) {
    setSelectionSeededFor(pool.id);
    setSelectedIds(
      new Set(
        pool.members
          .filter((member) => member.lifecycleStatus !== "Revoked")
          .map((member) => member.agentInstanceId),
      ),
    );
  }

  const memberById = useMemo(() => {
    const map = new Map<string, AgentPoolMemberDto>();
    for (const member of pool?.members ?? []) {
      map.set(member.agentInstanceId, member);
    }
    return map;
  }, [pool]);

  const revokedMembers = useMemo(
    () => (pool?.members ?? []).filter((member) => member.lifecycleStatus === "Revoked"),
    [pool],
  );

  const saveMutation = useMutation({
    mutationFn: (payload: { version: number; agentInstanceIds: string[] }) =>
      agentPoolsApi.replaceMembers(poolId, payload),
    onSuccess: (updated) => {
      queryClient.setQueryData(poolQueryKey, updated);
      void queryClient.invalidateQueries({ queryKey: ["agent-pools", teamSlug] });
      onSaved?.(updated);
      onClose();
    },
    onError: (err) => {
      const isConflict = err instanceof ApiError && err.status === 409;
      setSaveConflict(isConflict);
      setSaveError(err instanceof ApiError ? err.message : "Couldn't save pool members.");
    },
  });

  const scopeMutation = useMutation({
    mutationFn: (payload: { instance: AgentInstanceDto; nextScope: AgentInstanceDispatchScope }) =>
      agentInstancesApi.updateSettings(payload.instance.id, {
        version: payload.instance.version,
        dispatchScope: payload.nextScope,
      }),
    onMutate: ({ instance }) => {
      setScopeErrors((prev) => {
        if (!(instance.id in prev)) return prev;
        const next = { ...prev };
        delete next[instance.id];
        return next;
      });
      setPendingScopeIds((prev) => {
        const next = new Set(prev);
        next.add(instance.id);
        return next;
      });
    },
    onSuccess: (updated) => {
      queryClient.setQueryData<{ items: AgentInstanceDto[]; truncated: boolean }>(
        candidatesQueryKey,
        (prev) => {
          if (!prev) return prev;
          return {
            ...prev,
            items: prev.items.map((item) => (item.id === updated.id ? updated : item)),
          };
        },
      );
      queryClient.setQueryData(["agent-instances", teamSlug, "detail", updated.id], updated);
      void queryClient.invalidateQueries({ queryKey: ["agent-instances", teamSlug, "list"] });
      void queryClient.invalidateQueries({ queryKey: ["agent-pools", teamSlug] });
    },
    onError: (err, { instance }) => {
      setScopeErrors((prev) => ({
        ...prev,
        [instance.id]: err instanceof ApiError ? err.message : "Couldn't update dispatch scope.",
      }));
      if (err instanceof ApiError && err.status === 409) {
        void instancesQuery.refetch();
      }
    },
    onSettled: (_data, _err, { instance }) => {
      setPendingScopeIds((prev) => {
        if (!prev.has(instance.id)) return prev;
        const next = new Set(prev);
        next.delete(instance.id);
        return next;
      });
    },
  });

  const saving = saveMutation.isPending;

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape" && !e.isComposing && e.keyCode !== 229 && !saving) onClose();
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onClose, saving]);

  const candidates = instancesQuery.data?.items ?? [];
  const loadError = poolQuery.error ?? instancesQuery.error;
  const isLoading = poolQuery.isPending || instancesQuery.isPending;

  const toggleMember = (instanceId: string) => {
    if (!canWrite || saving) return;
    setSaveError(null);
    setSaveConflict(false);
    setSelectedIds((prev) => {
      const next = new Set(prev);
      if (next.has(instanceId)) next.delete(instanceId);
      else next.add(instanceId);
      return next;
    });
  };

  const handleToggleScope = (instance: AgentInstanceDto) => {
    if (pendingScopeIds.has(instance.id) || !instance.allowedActions.includes("settings")) return;
    const currentScope = instance.dispatchScope ?? "OwnerAssignedOnly";
    const nextScope: AgentInstanceDispatchScope = currentScope === "TeamPool" ? "OwnerAssignedOnly" : "TeamPool";
    scopeMutation.mutate({ instance, nextScope });
  };

  const handleSave = async () => {
    if (!pool || !canWrite || saving || savingRef.current) return;
    setSaveError(null);
    setSaveConflict(false);
    savingRef.current = true;
    try {
      await saveMutation.mutateAsync({
        version: pool.version,
        agentInstanceIds: Array.from(selectedIds),
      });
    } catch {
      // Handled by mutation onError
    } finally {
      savingRef.current = false;
    }
  };

  const handleRefresh = async () => {
    const reqGen = drawerGuard.capture();
    setSaveError(null);
    setSaveConflict(false);
    setRefreshing(true);
    try {
      const [refreshedPool] = await Promise.all([
        poolQuery.refetch(),
        instancesQuery.refetch(),
      ]);
      if (!drawerGuard.isCurrent(reqGen)) return;
      if (refreshedPool.isSuccess && refreshedPool.data) {
        setSelectionSeededFor(refreshedPool.data.id);
        setSelectedIds(
          new Set(
            refreshedPool.data.members
              .filter((member) => member.lifecycleStatus !== "Revoked")
              .map((member) => member.agentInstanceId),
          ),
        );
      }
    } finally {
      if (drawerGuard.isCurrent(reqGen)) {
        setRefreshing(false);
      }
    }
  };

  return createPortal(
    <div className="acs-root ai-instances">
      <div className="brd-drawer-mask" onClick={() => { if (!saving) onClose(); }} />
      <aside className="brd-drawer ai-pool-drawer" role="dialog" aria-modal="true" aria-label="Manage pool members">
        <div className="brd-drawer-head">
          <div className="brd-drawer-head-row">
            <div style={{ display: "flex", alignItems: "center", gap: 8, flexWrap: "wrap" }}>
              <span style={{ fontSize: 15, fontWeight: 600, color: "var(--ink)" }}>
                {pool ? `Members · ${pool.name}` : "Pool members"}
              </span>
              {pool && <code className="ai-id-chip">{pool.slug}</code>}
            </div>
            <button
              type="button"
              className="mdl-x"
              disabled={saving}
              onClick={() => { if (!saving) onClose(); }}
              aria-label="Close"
            >
              <Ic.X size={14} />
            </button>
          </div>
          {pool && (
            <div className="ai-pool-metrics">
              <span className="ai-pill-meta ai-tnum">{pool.memberCount} members</span>
              <span className="ai-pill-meta ai-tnum">{pool.effectiveMemberCount} effective</span>
              <span className="ai-pill-scope ai-tnum" data-eligible={pool.onlineAutoMemberCount > 0 ? "true" : undefined}>
                {pool.onlineAutoMemberCount} online auto
              </span>
            </div>
          )}
        </div>

        <div className="brd-drawer-body">
          {!canWrite && (
            <div className="ai-callout">
              <Info size={14} aria-hidden="true" />
              <span>You have read-only access to pool membership.</span>
            </div>
          )}

          {saveError && (
            <div className="ai-banner ai-banner-err" role="alert" style={{ marginTop: 0 }}>
              <AlertCircle size={14} aria-hidden="true" />
              <div style={{ display: "flex", flexDirection: "column", gap: 6 }}>
                <span>{saveError}</span>
                {saveConflict && (
                  <button
                    type="button"
                    className="btn"
                    disabled={refreshing}
                    style={{ alignSelf: "flex-start" }}
                    onClick={() => void handleRefresh()}
                  >
                    {refreshing ? "Refreshing…" : "Refresh pool"}
                  </button>
                )}
              </div>
            </div>
          )}

          {isLoading && <div style={{ color: "var(--muted)" }}>Loading instances…</div>}

          {loadError && !isLoading && (
            <div className="ai-banner ai-banner-err" role="alert" style={{ marginTop: 0 }}>
              <AlertCircle size={14} aria-hidden="true" />
              <div style={{ display: "flex", flexDirection: "column", gap: 6 }}>
                <span>{loadError instanceof ApiError ? loadError.message : "Couldn't load pool members."}</span>
                <button
                  type="button"
                  className="btn"
                  disabled={refreshing}
                  style={{ alignSelf: "flex-start" }}
                  onClick={() => void handleRefresh()}
                >
                  {refreshing ? "Refreshing…" : "Retry"}
                </button>
              </div>
            </div>
          )}

          {instancesQuery.data?.truncated && (
            <div className="ai-banner ai-banner-warn" style={{ marginTop: 0 }}>
              <Info size={14} aria-hidden="true" />
              <span>Showing the first {candidates.length} non-revoked team instances.</span>
            </div>
          )}

          {revokedMembers.length > 0 && (
            <div className="ai-banner ai-banner-warn" style={{ marginTop: 0 }}>
              <Info size={14} aria-hidden="true" />
              <span>
                {revokedMembers.length} revoked {revokedMembers.length === 1 ? "instance is" : "instances are"} still attached ({revokedMembers.map((m) => m.displayName).join(", ")}). Saving removes revoked members automatically.
              </span>
            </div>
          )}

          {!isLoading && !loadError && candidates.length === 0 && (
            <p className="ai-empty-inline">No non-revoked agent instances in this team yet.</p>
          )}

          {!isLoading && !loadError && candidates.length > 0 && (
            <div className="ai-pool-member-list">
              {candidates.map((instance) => {
                const checked = selectedIds.has(instance.id);
                const member = memberById.get(instance.id);
                const scope = instance.dispatchScope ?? "OwnerAssignedOnly";
                const isTeamPool = scope === "TeamPool";
                const canToggleScope = instance.allowedActions.includes("settings");
                const togglingScope = pendingScopeIds.has(instance.id);
                const scopeError = scopeErrors[instance.id];

                return (
                  <div
                    key={instance.id}
                    className="ai-pool-member-row"
                    data-selected={checked ? "true" : undefined}
                  >
                    <div className="ai-pool-member-head">
                      <label className="ai-pool-member-check">
                        <input
                          type="checkbox"
                          checked={checked}
                          disabled={!canWrite || saving}
                          onChange={() => toggleMember(instance.id)}
                          aria-label={`Include ${instance.displayName} in pool`}
                        />
                        <div className="ai-pool-member-info">
                          <span className="ai-pool-member-name">
                            <span>{instance.displayName}</span>
                            {instance.deviceLabel && (
                              <code className="ai-id-chip">{instance.deviceLabel}</code>
                            )}
                          </span>
                          <div className="ai-instance-meta">
                            <span className="ai-pill-meta">{hosts[instance.agentHostType]}</span>
                            <span className="ai-pill-meta">{instance.harness}</span>
                            <span className="ai-pill-meta ai-tnum">
                              {formatConcurrency(
                                member?.activeRunCount ?? instance.activeRunCount,
                                member?.maxConcurrentRuns ?? instance.maxConcurrentRuns,
                              )} runs
                            </span>
                            {member && (
                              member.effectiveInPool ? (
                                <span className="ai-pill-scope" data-eligible={member.autoDispatchEligible ? "true" : undefined}>
                                  {member.autoDispatchEligible ? "Auto-dispatch ready" : "Effective"}
                                </span>
                              ) : (
                                <span className="ai-pill-scope" data-warn="true">
                                  {formatIneligibleReason(member.ineligibleReason)}
                                </span>
                              )
                            )}
                          </div>
                        </div>
                      </label>
                      <span
                        className="ai-status-pill"
                        data-connection={instance.connectionStatus}
                        data-lifecycle={instance.lifecycleStatus}
                        data-acceptance={instance.acceptanceStatus}
                      >
                        <span className="ai-dot" aria-hidden="true" />
                        {formatInstanceStatus(instance)}
                      </span>
                    </div>

                    <div className="ai-pool-member-scope-row">
                      <div className="ai-scope-control">
                        <span className="ai-pill-scope" data-scope={scope}>
                          {formatDispatchScope(scope)}
                        </span>
                        {canToggleScope ? (
                          <button
                            type="button"
                            role="switch"
                            aria-checked={isTeamPool}
                            aria-label={`Toggle Team pool scope for ${instance.displayName}`}
                            className="ai-switch"
                            disabled={togglingScope}
                            onClick={() => handleToggleScope(instance)}
                          >
                            <span className="ai-switch-thumb" aria-hidden="true" />
                          </button>
                        ) : !isTeamPool ? (
                          <span className="ai-field-hint">
                            Instance owner must enable Team pool before this instance is eligible.
                          </span>
                        ) : (
                          <span className="ai-field-hint" style={{ display: "inline-flex", alignItems: "center", gap: 4 }}>
                            <CheckCircle2 size={12} aria-hidden="true" />
                            Enabled by owner
                          </span>
                        )}
                      </div>
                      {togglingScope && <span className="ai-field-hint">Updating scope…</span>}
                    </div>

                    {scopeError && (
                      <div className="ai-banner ai-banner-err" role="alert" style={{ marginTop: 0 }}>
                        <AlertCircle size={13} aria-hidden="true" />
                        <span>{scopeError}</span>
                      </div>
                    )}
                  </div>
                );
              })}
            </div>
          )}
        </div>

        <div className="ai-pool-drawer-foot">
          <span className="ai-field-hint ai-tnum">
            {selectedIds.size} {selectedIds.size === 1 ? "instance" : "instances"} selected
          </span>
          <div style={{ display: "flex", gap: 8 }}>
            <button
              type="button"
              className="btn"
              disabled={saving}
              onClick={() => { if (!saving) onClose(); }}
            >
              Cancel
            </button>
            {canWrite && (
              <button
                type="button"
                className="btn btn-primary"
                disabled={saving || refreshing || isLoading || Boolean(loadError) || !pool}
                onClick={() => void handleSave()}
              >
                {saving ? "Saving…" : "Save members"}
              </button>
            )}
          </div>
        </div>
      </aside>
    </div>,
    document.body,
  );
}
