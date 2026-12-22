import { AgentPicker } from "@/components/workflows/selectors/AgentSelector";

import type { useBuiltinDispatch } from "./use-builtin-dispatch";

interface IBuiltinDispatchFieldsProps {
  builtin: ReturnType<typeof useBuiltinDispatch>;
  disabled: boolean;
  clearError: () => void;
}

export function BuiltinDispatchFields({ builtin, disabled, clearError }: IBuiltinDispatchFieldsProps) {
  const { source, agents, agentDefinitionId, verified } = builtin;

  return (
    <>
      <div className="wf-form-row">
        <span className="wf-form-label" id="builtin-source">Builtin configuration</span>
        <div
          className="brd-seg-group"
          role="radiogroup"
          aria-labelledby="builtin-source"
          style={{ gridTemplateColumns: "repeat(2, minmax(0, 1fr))" }}
        >
          {(["Custom", "Team agent"] as const).map((option) => (
            <button
              key={option}
              type="button"
              role="radio"
              aria-checked={source === option}
              className="brd-seg-btn"
              data-active={source === option || undefined}
              disabled={disabled}
              onClick={() => { builtin.setSource(option); clearError(); }}
            >
              {option}
            </button>
          ))}
        </div>
      </div>

      {source === "Custom" ? (
        <div className="brd-two-col-row">
          <div className="wf-form-row">
            <label className="wf-form-label" htmlFor="dispatch-harness">Harness</label>
            <input
              id="dispatch-harness"
              className="wf-form-input brd-modal-input"
              value={builtin.harness}
              placeholder="codex-cli (default)"
              disabled={disabled}
              onChange={(event) => { builtin.setHarness(event.target.value); clearError(); }}
            />
          </div>
          <div className="wf-form-row">
            <label className="wf-form-label" htmlFor="dispatch-model">Model</label>
            <input
              id="dispatch-model"
              className="wf-form-input brd-modal-input"
              value={builtin.model}
              placeholder="Harness default"
              disabled={disabled}
              onChange={(event) => { builtin.setModel(event.target.value); clearError(); }}
            />
          </div>
        </div>
      ) : (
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
          {agents.fetchStatus !== "idle" || agents.isPending ? (
            <span className="wf-form-help" role="status">Loading team agents…</span>
          ) : agents.isError ? (
            <div className="brd-inline-notice" data-tone="warn" role="alert">
              <span>Couldn’t load team agents. Retry or switch to Custom.</span>
              <button type="button" className="btn" onClick={() => void agents.refetch()}>Retry</button>
            </div>
          ) : agents.data.length === 0 ? (
            <span className="wf-form-help">No team agents available. Switch to Custom to dispatch.</span>
          ) : (
            <>
              <AgentPicker
                agents={agents.data}
                value={agentDefinitionId}
                onChange={(next) => { builtin.setAgentDefinitionId(next); clearError(); }}
              />
              {agentDefinitionId && !verified && (
                <div className="brd-inline-notice" data-tone="warn" role="alert">
                  This agent is no longer available. Pick another agent or switch to Custom.
                </div>
              )}
              <span className="wf-form-help">Uses the agent’s prompt, model, skills and tools.</span>
            </>
          )}
        </fieldset>
      )}
    </>
  );
}
