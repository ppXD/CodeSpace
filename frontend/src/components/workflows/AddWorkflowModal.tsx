import { useQuery } from "@tanstack/react-query";
import { useEffect, useId, useMemo, useState } from "react";
import { createPortal } from "react-dom";

import { Ic } from "@/_imported/ai-code-space/icons";
import { agentInstancesApi } from "@/api/agentInstances";
import type {
  CreateWorkflowFromTemplateInput,
  CreateWorkflowFromTemplateResult,
  WorkflowTemplateDto,
} from "@/api/workflows";
import { AgentSelector } from "@/components/workflows/selectors/AgentSelector";
import { GroupBoardSelector } from "@/components/workflows/selectors/GroupBoardSelector";
import { SearchSelect, type SearchOption } from "@/components/workflows/selectors/SearchSelect";
import { UserSelector } from "@/components/workflows/selectors/UserSelector";
import { useProjects } from "@/hooks/use-projects";
import { useRepositories } from "@/hooks/use-repositories";

type TemplateSourceMode = "manual" | "external";
type TemplateDispatchMode = "" | "Member" | "Instance" | "Builtin";

const DEFAULT_EXTERNAL_SAMPLE_JSON = JSON.stringify(
  {
    title: "Add SMS verification countdown on login page",
    description: "Disable the button for 60s and display remaining seconds after click.",
    sourceId: "req-2026-0001",
    sourceUrl: "https://tracker.example.com/issues/1",
  },
  null,
  2,
);

interface AddWorkflowModalProps {
  templates: WorkflowTemplateDto[];
  templatesLoading?: boolean;
  templatesError?: string | null;
  pending: boolean;
  error?: string | null;
  onBlank: () => void;
  onTask: (task: string) => void;
  onTemplate: (
    input: CreateWorkflowFromTemplateInput,
  ) => void | Promise<CreateWorkflowFromTemplateResult | void>;
  onClearError?: () => void;
  onOpenWorkflow?: (result: CreateWorkflowFromTemplateResult) => void;
  onClose: () => void;
}

type Step = "choose" | "describe" | "templates" | "configure" | "created";

const HEAD: Record<Step, { title: string; sub: string }> = {
  choose: { title: "Add workflow", sub: "Describe what it should do, start blank, or pick a template." },
  describe: { title: "Describe a task", sub: "Say what this workflow should do, in plain language." },
  templates: { title: "Choose a template", sub: "Each is a ready-to-run starting point you can edit." },
  configure: { title: "Configure template", sub: "Choose the trigger source, target board, and optional execution defaults." },
  created: { title: "Workflow created", sub: "Copy the sample request payload below to trigger this workflow via External API." },
};

function templateRequiresConfiguration(template: WorkflowTemplateDto): boolean {
  if (template.sourceModes.length > 0) return true;
  const schema = template.configSchema;
  const required = Array.isArray(schema?.required) ? schema.required : [];
  if (required.length > 0) return true;
  const properties = schema?.properties;
  return Boolean(properties && typeof properties === "object" && Object.keys(properties as Record<string, unknown>).length > 0);
}

function templateRequiresBoard(template: WorkflowTemplateDto | null): boolean {
  if (!template) return false;
  const required = template.configSchema?.required;
  return Array.isArray(required) && required.includes("boardId");
}

/**
 * "Add workflow" dialog supporting Describe a task, Blank, or backend-managed Templates.
 * Templates declaring configSchema fields or sourceModes advance into a lightweight setup step.
 */
export function AddWorkflowModal({
  templates,
  templatesLoading = false,
  templatesError = null,
  pending,
  error = null,
  onBlank,
  onTask,
  onTemplate,
  onClearError,
  onOpenWorkflow,
  onClose,
}: AddWorkflowModalProps) {
  const [step, setStep] = useState<Step>("choose");
  const [task, setTask] = useState("");
  const [selectedTemplate, setSelectedTemplate] = useState<WorkflowTemplateDto | null>(null);
  const [name, setName] = useState("");
  const [sourceMode, setSourceMode] = useState<TemplateSourceMode>("manual");
  const [boardId, setBoardId] = useState("");
  const [projectId, setProjectId] = useState("");
  const [repositoryId, setRepositoryId] = useState("");
  const [dispatchMode, setDispatchMode] = useState<TemplateDispatchMode>("");
  const [assigneeUserId, setAssigneeUserId] = useState("");
  const [targetAgentInstanceId, setTargetAgentInstanceId] = useState("");
  const [agentDefinitionId, setAgentDefinitionId] = useState("");
  const [bindSourceUrl, setBindSourceUrl] = useState(false);
  const [enableOnCreate, setEnableOnCreate] = useState(false);
  const [localError, setLocalError] = useState<string | null>(null);
  const [createdResult, setCreatedResult] = useState<CreateWorkflowFromTemplateResult | null>(null);

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => { if (e.key === "Escape") onClose(); };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onClose]);

  const handlePickTemplate = async (template: WorkflowTemplateDto) => {
    setLocalError(null);
    onClearError?.();
    if (!templateRequiresConfiguration(template)) {
      try {
        await onTemplate({ templateId: template.id });
      } catch (e) {
        setLocalError(e instanceof Error ? e.message : "Couldn't create workflow from template.");
      }
      return;
    }
    const defaultSource: TemplateSourceMode = template.sourceModes.includes("manual")
      ? "manual"
      : template.sourceModes.includes("external")
        ? "external"
        : "manual";
    setSelectedTemplate(template);
    setName("");
    setSourceMode(defaultSource);
    setBoardId("");
    setProjectId("");
    setRepositoryId("");
    setDispatchMode("");
    setAssigneeUserId("");
    setTargetAgentInstanceId("");
    setAgentDefinitionId("");
    setBindSourceUrl(false);
    setEnableOnCreate(template.defaultEnabled);
    setStep("configure");
  };

  const handleBack = () => {
    setLocalError(null);
    onClearError?.();
    if (step === "configure") {
      setStep("templates");
      return;
    }
    setStep("choose");
  };

  const handleSubmitTemplate = async () => {
    if (!selectedTemplate || pending) return;
    setLocalError(null);
    onClearError?.();

    const input: CreateWorkflowFromTemplateInput = {
      templateId: selectedTemplate.id,
      ...(name.trim() ? { name: name.trim() } : {}),
      ...(selectedTemplate.sourceModes.length > 0 ? { sourceMode } : {}),
      ...(boardId ? { boardId } : {}),
      ...(projectId ? { projectId } : {}),
      ...(repositoryId ? { repositoryId } : {}),
      ...(dispatchMode ? { dispatchMode } : {}),
      ...(dispatchMode === "Member" && assigneeUserId ? { assigneeUserId } : {}),
      ...(dispatchMode === "Instance" && targetAgentInstanceId ? { targetAgentInstanceId } : {}),
      ...(dispatchMode === "Builtin" && agentDefinitionId ? { agentDefinitionId } : {}),
      bindSourceUrl,
      enableOnCreate,
    };

    try {
      const result = await onTemplate(input);
      if (result && result.externalTriggerSamplePayload != null) {
        setCreatedResult(result);
        setStep("created");
      }
    } catch (e) {
      setLocalError(e instanceof Error ? e.message : "Couldn't create workflow from template.");
    }
  };

  const canCreateTask = !pending && task.trim() !== "";
  const boardMissing = templateRequiresBoard(selectedTemplate) && !boardId;
  const dispatchTargetMissing =
    (dispatchMode === "Member" && !assigneeUserId)
    || (dispatchMode === "Instance" && !targetAgentInstanceId)
    || (dispatchMode === "Builtin" && !agentDefinitionId);
  const canSubmitTemplate = !pending && !boardMissing && !dispatchTargetMissing;

  const displayError = localError ?? error;
  const samplePayloadText = createdResult?.externalTriggerSamplePayload != null
    ? JSON.stringify(createdResult.externalTriggerSamplePayload, null, 2)
    : DEFAULT_EXTERNAL_SAMPLE_JSON;

  return createPortal(
    <>
      <div className="mdl-mask" onClick={onClose} />
      <div className="mdl" role="dialog" aria-modal="true" style={step === "configure" ? { width: 580, maxWidth: "94vw" } : undefined}>
        <div className="mdl-head">
          {step !== "choose" && step !== "created" && (
            <button type="button" className="mdl-back" onClick={handleBack} title="Back"><Ic.ChevronLeft size={16} /></button>
          )}
          <div className="mdl-title-wrap">
            <div className="mdl-title">{HEAD[step].title}</div>
            <div className="mdl-sub">
              {step === "configure" && selectedTemplate ? selectedTemplate.name : HEAD[step].sub}
            </div>
          </div>
          <button type="button" className="mdl-x" onClick={onClose} title="Close"><Ic.X size={14} /></button>
        </div>

        <div className="mdl-body">
          {displayError && (
            <div className="cn-banner cn-banner-err" role="alert" style={{ marginBottom: 12 }}>
              <div className="cn-banner-h">Error</div>
              <div className="cn-banner-p">{displayError}</div>
            </div>
          )}

          {step === "choose" && (
            <div className="wf-add-choices">
              <button type="button" className="wf-add-choice" disabled={pending} onClick={() => setStep("describe")}>
                <span className="wf-add-choice-ic"><Ic.Bot size={20} /></span>
                <span className="wf-add-choice-name">Describe a task</span>
                <span className="wf-add-choice-desc">Say what you want in plain language.</span>
                <span className="wf-add-choice-arrow"><Ic.ChevronRight size={16} /></span>
              </button>
              <button type="button" className="wf-add-choice" disabled={pending} onClick={onBlank}>
                <span className="wf-add-choice-ic"><Ic.Plus size={20} /></span>
                <span className="wf-add-choice-name">Blank</span>
                <span className="wf-add-choice-desc">An empty canvas — drag in the steps you want.</span>
              </button>
              <button type="button" className="wf-add-choice" disabled={pending} onClick={() => setStep("templates")}>
                <span className="wf-add-choice-ic"><Ic.Sparkles size={20} /></span>
                <span className="wf-add-choice-name">Template</span>
                <span className="wf-add-choice-desc">Start from a ready-made workflow.</span>
                <span className="wf-add-choice-arrow"><Ic.ChevronRight size={16} /></span>
              </button>
            </div>
          )}

          {step === "describe" && (
            <div className="wf-form">
              <div className="wf-form-row">
                <span className="wf-form-label">What should this workflow do?</span>
                <textarea
                  className="wf-form-textarea"
                  value={task}
                  onChange={(e) => setTask(e.target.value)}
                  placeholder="e.g. Review every PR for security issues and post a summary to the team channel."
                  rows={4}
                  autoFocus
                />
                <span className="wf-form-help">We&apos;ll name it from this — you can rename and build out the steps in the editor.</span>
              </div>
            </div>
          )}

          {step === "templates" && (
            <div className="wf-tpl-cards">
              {templatesLoading && (
                <div className="wf-form-help">Loading templates…</div>
              )}
              {templatesError && (
                <div className="cn-banner cn-banner-err" role="alert">
                  <div className="cn-banner-h">Couldn&apos;t load templates</div>
                  <div className="cn-banner-p">{templatesError}</div>
                </div>
              )}
              {!templatesLoading && !templatesError && templates.length === 0 && (
                <div className="wf-form-help">No templates available.</div>
              )}
              {!templatesLoading && !templatesError && templates.map((t) => (
                <button key={t.id} type="button" className="wf-tpl-card" disabled={pending} onClick={() => void handlePickTemplate(t)}>
                  <span className="wf-tpl-card-name">{t.name}</span>
                  <span className="wf-tpl-card-desc">{t.description}</span>
                </button>
              ))}
            </div>
          )}

          {step === "configure" && selectedTemplate && (
            <TemplateConfigForm
              template={selectedTemplate}
              name={name}
              onNameChange={setName}
              sourceMode={sourceMode}
              onSourceModeChange={setSourceMode}
              boardId={boardId}
              onBoardChange={setBoardId}
              projectId={projectId}
              onProjectChange={(next) => {
                setProjectId(next);
                setRepositoryId("");
              }}
              repositoryId={repositoryId}
              onRepositoryChange={setRepositoryId}
              dispatchMode={dispatchMode}
              onDispatchModeChange={setDispatchMode}
              assigneeUserId={assigneeUserId}
              onAssigneeChange={setAssigneeUserId}
              targetAgentInstanceId={targetAgentInstanceId}
              onInstanceChange={setTargetAgentInstanceId}
              agentDefinitionId={agentDefinitionId}
              onAgentDefinitionChange={setAgentDefinitionId}
              bindSourceUrl={bindSourceUrl}
              onBindSourceUrlChange={setBindSourceUrl}
              enableOnCreate={enableOnCreate}
              onEnableOnCreateChange={setEnableOnCreate}
            />
          )}

          {step === "created" && createdResult && (
            <div className="wf-form">
              <div className="wf-form-row">
                <span className="wf-form-label">{createdResult.name}</span>
                <span className="wf-form-help">
                  Open this workflow&apos;s External API trigger panel to copy the trigger URL (<code>/api/workflows/external-triggers</code>) and key.
                </span>
              </div>
              <div className="wf-form-row">
                <span className="wf-form-label">Sample payload</span>
                <pre
                  data-testid="external-created-sample-json"
                  style={{
                    margin: 0,
                    padding: 10,
                    borderRadius: 8,
                    border: "1px solid var(--border)",
                    background: "var(--panel)",
                    fontSize: 12,
                    overflowX: "auto",
                  }}
                >
                  {samplePayloadText}
                </pre>
              </div>
            </div>
          )}
        </div>

        {step === "describe" && (
          <div className="mdl-foot">
            <button type="button" className="btn" onClick={onClose}>Cancel</button>
            <button type="button" className="btn btn-primary" disabled={!canCreateTask} onClick={() => onTask(task)}>
              {pending ? "Creating…" : "Create workflow"}
            </button>
          </div>
        )}

        {step === "configure" && (
          <div className="mdl-foot">
            <button type="button" className="btn" onClick={onClose}>Cancel</button>
            <button type="button" className="btn btn-primary" disabled={!canSubmitTemplate} onClick={() => void handleSubmitTemplate()}>
              {pending ? "Creating…" : "Create workflow"}
            </button>
          </div>
        )}

        {step === "created" && createdResult && (
          <div className="mdl-foot">
            <button type="button" className="btn" onClick={onClose}>Close</button>
            <button
              type="button"
              className="btn btn-primary"
              onClick={() => {
                onOpenWorkflow?.(createdResult);
                onClose();
              }}
            >
              Open workflow
            </button>
          </div>
        )}
      </div>
    </>,
    document.body,
  );
}

interface TemplateConfigFormProps {
  template: WorkflowTemplateDto;
  name: string;
  onNameChange: (next: string) => void;
  sourceMode: TemplateSourceMode;
  onSourceModeChange: (next: TemplateSourceMode) => void;
  boardId: string;
  onBoardChange: (next: string) => void;
  projectId: string;
  onProjectChange: (next: string) => void;
  repositoryId: string;
  onRepositoryChange: (next: string) => void;
  dispatchMode: TemplateDispatchMode;
  onDispatchModeChange: (next: TemplateDispatchMode) => void;
  assigneeUserId: string;
  onAssigneeChange: (next: string) => void;
  targetAgentInstanceId: string;
  onInstanceChange: (next: string) => void;
  agentDefinitionId: string;
  onAgentDefinitionChange: (next: string) => void;
  bindSourceUrl: boolean;
  onBindSourceUrlChange: (next: boolean) => void;
  enableOnCreate: boolean;
  onEnableOnCreateChange: (next: boolean) => void;
}

function TemplateConfigForm({
  template,
  name,
  onNameChange,
  sourceMode,
  onSourceModeChange,
  boardId,
  onBoardChange,
  projectId,
  onProjectChange,
  repositoryId,
  onRepositoryChange,
  dispatchMode,
  onDispatchModeChange,
  assigneeUserId,
  onAssigneeChange,
  targetAgentInstanceId,
  onInstanceChange,
  agentDefinitionId,
  onAgentDefinitionChange,
  bindSourceUrl,
  onBindSourceUrlChange,
  enableOnCreate,
  onEnableOnCreateChange,
}: TemplateConfigFormProps) {
  const nameId = useId();
  const projectInputId = useId();
  const repoInputId = useId();
  const instanceInputId = useId();
  const agentInputId = useId();

  const projects = useProjects();
  const repositories = useRepositories();
  const instances = useQuery({
    queryKey: ["agent-instances", "workflow-template-picker"],
    queryFn: () => agentInstancesApi.listInstances(),
    enabled: dispatchMode === "Instance",
  });

  const projectOptions: SearchOption[] = useMemo(
    () => (projects.data ?? []).map((p) => ({ id: p.id, label: p.name, meta: p.slug })),
    [projects.data],
  );

  const visibleRepos = useMemo(() => {
    const all = repositories.data ?? [];
    return projectId ? all.filter((r) => (r.projects ?? []).some((p) => p.id === projectId)) : all;
  }, [repositories.data, projectId]);

  const repoOptions: SearchOption[] = useMemo(
    () => visibleRepos.map((r) => ({ id: r.id, label: r.fullPath, meta: r.defaultBranch })),
    [visibleRepos],
  );

  const instanceOptions: SearchOption[] = useMemo(
    () =>
      (instances.data?.items ?? [])
        .filter((i) => i.lifecycleStatus !== "Revoked")
        .map((i) => ({ id: i.id, label: i.displayName, meta: i.deviceLabel ?? undefined })),
    [instances.data],
  );

  return (
    <div className="wf-form">
      <div className="wf-form-row">
        <label className="wf-form-label" htmlFor={nameId}>Workflow name (optional)</label>
        <input
          id={nameId}
          className="wf-form-input"
          value={name}
          onChange={(e) => onNameChange(e.target.value)}
          placeholder={template.name}
        />
      </div>

      {template.sourceModes.length > 0 && (
        <div className="wf-form-row">
          <span className="wf-form-label">Source mode</span>
          <div style={{ display: "flex", gap: 8 }}>
            {template.sourceModes.includes("manual") && (
              <button
                type="button"
                className={sourceMode === "manual" ? "btn btn-primary" : "btn"}
                onClick={() => onSourceModeChange("manual")}
              >
                Manual
              </button>
            )}
            {template.sourceModes.includes("external") && (
              <button
                type="button"
                className={sourceMode === "external" ? "btn btn-primary" : "btn"}
                onClick={() => onSourceModeChange("external")}
              >
                External API (Webhook)
              </button>
            )}
          </div>
          {sourceMode === "external" && (
            <>
              <span className="wf-form-help">
                POST this JSON envelope to the workflow&apos;s external trigger endpoint. <code>sourceId</code> deduplicates cards.
              </span>
              <pre
                data-testid="external-sample-json"
                style={{
                  margin: 0,
                  padding: 10,
                  borderRadius: 8,
                  border: "1px solid var(--border)",
                  background: "var(--panel)",
                  fontSize: 12,
                  overflowX: "auto",
                }}
              >
                {DEFAULT_EXTERNAL_SAMPLE_JSON}
              </pre>
            </>
          )}
        </div>
      )}

      <div className="wf-form-row">
        <span className="wf-form-label">Target board{templateRequiresBoard(template) ? <span className="wf-form-required">*</span> : null}</span>
        <GroupBoardSelector value={boardId} onChange={onBoardChange} />
      </div>

      <div className="wf-repo-pick">
        <div className="wf-repo-pick-field">
          <label className="wf-repo-pick-label" htmlFor={projectInputId}>Project</label>
          <SearchSelect
            inputId={projectInputId}
            options={projectOptions}
            value={projectId ? [projectId] : []}
            onChange={(ids) => onProjectChange(ids[0] ?? "")}
            loading={projects.isLoading}
            placeholder="All projects (optional)"
          />
        </div>

        <div className="wf-repo-pick-field">
          <label className="wf-repo-pick-label" htmlFor={repoInputId}>Repository</label>
          <SearchSelect
            inputId={repoInputId}
            options={repoOptions}
            value={repositoryId ? [repositoryId] : []}
            onChange={(ids) => onRepositoryChange(ids[0] ?? "")}
            loading={repositories.isLoading}
            placeholder="Pick a repository (optional)…"
          />
        </div>
      </div>

      <div className="wf-form-row">
        <span className="wf-form-label">Dispatch mode (optional)</span>
        <div style={{ display: "flex", gap: 6, flexWrap: "wrap" }}>
          {(["", "Member", "Instance", "Builtin"] as const).map((mode) => (
            <button
              key={mode || "none"}
              type="button"
              className={dispatchMode === mode ? "btn btn-primary" : "btn"}
              onClick={() => onDispatchModeChange(mode)}
            >
              {mode === "" ? "None" : mode}
            </button>
          ))}
        </div>

        {dispatchMode === "Member" && (
          <div style={{ marginTop: 6 }}>
            <UserSelector value={assigneeUserId} onChange={onAssigneeChange} />
          </div>
        )}

        {dispatchMode === "Instance" && (
          <div style={{ marginTop: 6 }}>
            <label className="wf-repo-pick-label" htmlFor={instanceInputId}>Agent instance</label>
            <SearchSelect
              inputId={instanceInputId}
              options={instanceOptions}
              value={targetAgentInstanceId ? [targetAgentInstanceId] : []}
              onChange={(ids) => onInstanceChange(ids[0] ?? "")}
              loading={instances.isLoading}
              placeholder="Pick an agent instance…"
            />
          </div>
        )}

        {dispatchMode === "Builtin" && (
          <div style={{ marginTop: 6 }}>
            <label className="wf-repo-pick-label" htmlFor={agentInputId}>Built-in agent</label>
            <AgentSelector
              inputId={agentInputId}
              value={agentDefinitionId}
              onChange={onAgentDefinitionChange}
            />
          </div>
        )}
      </div>

      <div style={{ display: "flex", gap: 16, flexWrap: "wrap" }}>
        <label style={{ display: "flex", alignItems: "center", gap: 6, fontSize: 12 }}>
          <input type="checkbox" checked={bindSourceUrl} onChange={(e) => onBindSourceUrlChange(e.target.checked)} />
          Bind source URL
        </label>
        <label style={{ display: "flex", alignItems: "center", gap: 6, fontSize: 12 }}>
          <input type="checkbox" checked={enableOnCreate} onChange={(e) => onEnableOnCreateChange(e.target.checked)} />
          Enable on create
        </label>
      </div>
    </div>
  );
}
