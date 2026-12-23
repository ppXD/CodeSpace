import { useQuery } from "@tanstack/react-query";
import { Activity, Cloud, Cpu, FolderGit2, Info, Laptop, Lock, Monitor, PauseCircle, Plug, Server, Sparkles, Tag, Terminal, Zap } from "lucide-react";
import type { AgentInstanceDto } from "@/api/agentInstances";
import { repositoriesApi } from "@/api/repositories";
import { InstanceGrants } from "./InstanceGrants";
import { InstanceHistory } from "./InstanceHistory";
import { InstanceLoadState } from "./InstanceLoadState";
import { InstanceTrial } from "./InstanceTrial";
import { formatInstanceStatus, hosts, loadFailure, systems, timeText } from "./instanceStatus";
import { useInstanceHistory } from "./useInstanceHistory";

export function InstanceDetail({ instance, teamId, teamSlug }: { instance: AgentInstanceDto; teamId: string; teamSlug: string }) {
  const history = useInstanceHistory(teamSlug, instance.id);
  const prefix = ["agent-instances", teamSlug];
  const repos = useQuery({
    queryKey: [...prefix, "repositories", teamId], queryFn: () => repositoriesApi.list(),
    enabled: instance.repositoryIds !== undefined, retry: false,
  });
  const repositories = repos.isError ? [] : (repos.data ?? []).filter(repo => repo.teamId === teamId && repo.status === "Active");
  const HostIcon = instance.agentHostType === "cloud" ? Cloud : Laptop;
  const shortId = instance.id.slice(-6);
  const skillNames = instance.capabilitiesSummary?.skillNames ?? [];
  const mcpServerNames = instance.capabilitiesSummary?.mcpServerNames ?? [];
  const hasCapabilities = skillNames.length > 0 || mcpServerNames.length > 0;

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
      <span>Only the device owner can change these settings in the local plugin.</span>
    </div>

    {instance.lifecycleStatus === "Active" && instance.allowedActions.includes("settings") && (
      <InstanceTrial instance={instance} teamSlug={teamSlug} />
    )}
    <InstanceHistory data={history} />
  </div>;
}
