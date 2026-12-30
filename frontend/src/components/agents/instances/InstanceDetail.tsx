import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Activity, AlertCircle, Cloud, Cpu, FolderGit2, Gauge, Info, Laptop, Lock, Monitor, PauseCircle, Plug, Server, Sparkles, Tag, Terminal, Users, Zap } from "lucide-react";
import { agentInstancesApi, type AgentInstanceDto, type UpdateAgentInstanceSettingsInput } from "@/api/agentInstances";
import { repositoriesApi } from "@/api/repositories";
import { ApiError } from "@/api/request";
import { InstanceGrants } from "./InstanceGrants";
import { InstanceHistory } from "./InstanceHistory";
import { InstanceLoadState } from "./InstanceLoadState";
import { InstanceTrial } from "./InstanceTrial";
import { formatConcurrency, formatDispatchScope, formatInstanceStatus, formatSourceOrigin, hosts, loadFailure, systems, timeText } from "./instanceStatus";
import { useInstanceHistory } from "./useInstanceHistory";

const CONCURRENCY_OPTIONS = [1, 2, 3, 4, 5, 6, 7, 8] as const;

export function InstanceDetail({ instance, teamId, teamSlug }: { instance: AgentInstanceDto; teamId: string; teamSlug: string }) {
  const history = useInstanceHistory(teamSlug, instance.id);
  const queryClient = useQueryClient();
  const prefix = ["agent-instances", teamSlug];
  const repos = useQuery({
    queryKey: [...prefix, "repositories", teamId], queryFn: () => repositoriesApi.list(),
    enabled: instance.repositoryIds !== undefined, retry: false,
  });
  const settingsMutation = useMutation({
    mutationFn: (input: UpdateAgentInstanceSettingsInput) =>
      agentInstancesApi.updateSettings(instance.id, input),
    onSuccess: (updated) => {
      queryClient.setQueryData([...prefix, "detail", instance.id], updated);
      void queryClient.invalidateQueries({ queryKey: [...prefix, "list"] });
      void queryClient.invalidateQueries({ queryKey: ["agent-pools"] });
    },
    onError: (error) => {
      if (error instanceof ApiError && error.status === 409) {
        void queryClient.invalidateQueries({ queryKey: [...prefix, "detail", instance.id], exact: true });
      }
    },
  });
  const repositories = repos.isError ? [] : (repos.data ?? []).filter(repo => repo.teamId === teamId && repo.status === "Active");
  const HostIcon = instance.agentHostType === "cloud" ? Cloud : Laptop;
  const shortId = instance.id.slice(-6);
  const skillNames = instance.capabilitiesSummary?.skillNames ?? [];
  const mcpServerNames = instance.capabilitiesSummary?.mcpServerNames ?? [];
  const hasCapabilities = skillNames.length > 0 || mcpServerNames.length > 0;
  const canEditSettings = instance.allowedActions.includes("settings");
  const isClientHost = instance.agentHostType === "client";
  const dispatchScope = instance.dispatchScope ?? "OwnerAssignedOnly";
  const isTeamPool = dispatchScope === "TeamPool";
  const maxConcurrentRuns = instance.maxConcurrentRuns ?? 1;
  const mappedRepoCount = instance.mappedRepositoryIds?.length;

  const handleToggleDispatchScope = () => {
    if (!canEditSettings || settingsMutation.isPending) return;
    settingsMutation.mutate({
      version: instance.version,
      dispatchScope: isTeamPool ? "OwnerAssignedOnly" : "TeamPool",
    });
  };

  const handleChangeMaxConcurrent = (nextValue: number) => {
    if (!canEditSettings || isClientHost || settingsMutation.isPending || nextValue === maxConcurrentRuns) return;
    settingsMutation.mutate({
      version: instance.version,
      maxConcurrentRuns: nextValue,
    });
  };

  return <div className="ai-detail">
    <section className="ai-card ai-hero">
      <div className="ai-hero-top">
        <div className="ai-hero-id">
          <div className="ai-hero-icon" data-host={instance.agentHostType} aria-hidden="true">
            <HostIcon size={20} />
          </div>
          <div className="ai-hero-heading">
            <h2>{instance.displayName}</h2>
            <div className="ai-hero-sub">
              {instance.deviceLabel && <span>{instance.deviceLabel}</span>}
              {instance.deviceLabel && <span className="ai-sep" aria-hidden="true">·</span>}
              <code className="ai-id-chip">#{shortId}</code>
            </div>
            {instance.description && <p className="ai-hero-desc">{instance.description}</p>}
          </div>
        </div>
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

      <dl className="ai-facts-grid">
        <div className="ai-fact">
          <dt><Monitor size={12} aria-hidden="true" />Device</dt>
          <dd>{instance.deviceLabel || shortId}</dd>
        </div>
        <div className="ai-fact">
          <dt><Server size={12} aria-hidden="true" />Host type</dt>
          <dd>{hosts[instance.agentHostType]}</dd>
        </div>
        <div className="ai-fact">
          <dt><Cpu size={12} aria-hidden="true" />OS</dt>
          <dd className={!instance.os ? "ai-val-muted" : undefined}>{instance.os ? systems[instance.os] : "Not provided"}</dd>
        </div>
        <div className="ai-fact">
          <dt><Terminal size={12} aria-hidden="true" />Harness</dt>
          <dd>{instance.harness}</dd>
        </div>
        <div className="ai-fact">
          <dt><Sparkles size={12} aria-hidden="true" />Model</dt>
          <dd className={!instance.model ? "ai-val-muted" : undefined}>{instance.model || "Not specified"}</dd>
        </div>
        <div className="ai-fact">
          <dt><Zap size={12} aria-hidden="true" />Auto-accept</dt>
          <dd className={instance.autoAcceptEnabled ? "ai-val-good" : "ai-val-muted"}>
            {instance.autoAcceptEnabled ? "Enabled" : "Disabled"}
          </dd>
        </div>
        <div className="ai-fact">
          <dt><Gauge size={12} aria-hidden="true" />Concurrency</dt>
          <dd className="ai-concurrency-dd">
            <span className="ai-tnum" data-testid="instance-concurrency-watermark">
              {formatConcurrency(instance.activeRunCount, maxConcurrentRuns)}
            </span>
            {canEditSettings && !isClientHost ? (
              <select
                className="ai-concurrency-select"
                aria-label="Max concurrent runs"
                value={String(maxConcurrentRuns)}
                disabled={settingsMutation.isPending}
                onChange={(e) => handleChangeMaxConcurrent(Number(e.target.value))}
              >
                {CONCURRENCY_OPTIONS.map((value) => (
                  <option key={value} value={value}>{value}</option>
                ))}
              </select>
            ) : isClientHost ? (
              <small className="ai-field-hint">Edit this setting in the MetisWork plugin settings.</small>
            ) : null}
          </dd>
        </div>
        <div className="ai-fact">
          <dt><Users size={12} aria-hidden="true" />Dispatch scope</dt>
          <dd className="ai-scope-control">
            <span className="ai-pill-scope" data-scope={dispatchScope}>
              {formatDispatchScope(dispatchScope)}
            </span>
            {canEditSettings && (
              <button
                type="button"
                role="switch"
                aria-checked={isTeamPool}
                aria-label="Allow team pool dispatch"
                className="ai-switch"
                disabled={settingsMutation.isPending}
                onClick={handleToggleDispatchScope}
              >
                <span className="ai-switch-thumb" aria-hidden="true" />
              </button>
            )}
          </dd>
        </div>
        {instance.sourceOrigin && (
          <div className="ai-fact">
            <dt><Plug size={12} aria-hidden="true" />Source</dt>
            <dd>{formatSourceOrigin(instance.sourceOrigin)}</dd>
          </div>
        )}
        {mappedRepoCount !== undefined && (
          <div className="ai-fact">
            <dt><FolderGit2 size={12} aria-hidden="true" />Mapped repos</dt>
            <dd className="ai-tnum">{mappedRepoCount}</dd>
          </div>
        )}
        <div className="ai-fact">
          <dt><Activity size={12} aria-hidden="true" />Last heartbeat</dt>
          <dd className={!instance.lastSeenAt ? "ai-val-muted" : "ai-tnum"}>
            {instance.lastSeenAt ? timeText(instance.lastSeenAt) : "Never connected"}
          </dd>
        </div>
        {instance.requireLabelMatch && <div className="ai-fact">
          <dt><Tag size={12} aria-hidden="true" />Member dispatch</dt>
          <dd>Label match required</dd>
        </div>}
        {instance.pauseReason && <div className="ai-fact ai-fact-warn">
          <dt><PauseCircle size={12} aria-hidden="true" />Pause reason</dt>
          <dd>{instance.pauseReason === "Logout" ? "Signed out" : "Paused manually"}</dd>
        </div>}
      </dl>
      {settingsMutation.isError && (
        <div className="ai-banner ai-banner-err" role="alert">
          <AlertCircle size={14} aria-hidden="true" />
          <span>{settingsMutation.error instanceof ApiError ? settingsMutation.error.message : "Failed to update instance settings."}</span>
        </div>
      )}
    </section>

    {hasCapabilities && (
      <section className="ai-card">
        <div className="ai-card-head">
          <span className="ai-card-title"><Plug size={15} aria-hidden="true" /><h2>Capabilities</h2></span>
          <span className="ai-count-badge">{skillNames.length + mcpServerNames.length}</span>
        </div>
        <div className="ai-cap-groups">
          {skillNames.length > 0 && (
            <div className="ai-cap-group">
              <span className="ai-cap-label">Skills</span>
              <div className="ai-tag-list">
                {skillNames.map(name => <span key={name} className="ai-tag">{name}</span>)}
              </div>
            </div>
          )}
          {mcpServerNames.length > 0 && (
            <div className="ai-cap-group">
              <span className="ai-cap-label">MCP servers</span>
              <div className="ai-tag-list">
                {mcpServerNames.map(name => <span key={name} className="ai-tag">{name}</span>)}
              </div>
            </div>
          )}
        </div>
      </section>
    )}

    <div className="ai-config-grid">
      <section className="ai-card">
        <div className="ai-card-head">
          <span className="ai-card-title"><Tag size={15} aria-hidden="true" /><h2>Labels</h2></span>
          {instance.labels && instance.labels.length > 0 && <span className="ai-count-badge">{instance.labels.length}</span>}
        </div>
        {!instance.labels ? (
          <div className="ai-muted-note"><Lock size={14} aria-hidden="true" /><span>You do not have permission to view labels.</span></div>
        ) : !instance.labels.length ? (
          <p className="ai-empty-inline">No labels</p>
        ) : (
          <div className="ai-tag-list">
            {instance.labels.map(label => <span key={label} className="ai-tag">{label}</span>)}
          </div>
        )}
      </section>

      {instance.repositoryIds !== undefined && (repos.isError || repos.isPending) ? (
        <section className="ai-card">
          <div className="ai-card-head">
            <span className="ai-card-title"><FolderGit2 size={15} aria-hidden="true" /><h2>Allowed repositories</h2></span>
          </div>
          <InstanceLoadState status={repos.isError ? loadFailure(repos.error) : "loading"} onRetry={() => repos.refetch()} />
        </section>
      ) : (
        <InstanceGrants instance={instance} repositories={repositories} />
      )}
    </div>

    <div className="ai-callout">
      <Info size={14} aria-hidden="true" />
      <span>
        {isClientHost
          ? "Concurrency and device settings are managed in the MetisWork plugin. The instance owner can toggle Team pool dispatch scope on this page."
          : "Only the instance owner can change dispatch scope and concurrency settings."}
      </span>
    </div>

    {instance.lifecycleStatus === "Active" && instance.allowedActions.includes("settings") && (
      <InstanceTrial instance={instance} teamSlug={teamSlug} />
    )}
    <InstanceHistory data={history} />
  </div>;
}
