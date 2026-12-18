import { useMutation, useQueryClient } from "@tanstack/react-query";
import { AlertCircle, CheckCircle2, Info, Play, Terminal } from "lucide-react";
import { useEffect, useEffectEvent, useRef, useState, type FormEvent } from "react";
import { agentInstancesApi as api, type AgentInstanceDto } from "@/api/agentInstances";
import { ApiError } from "@/api/request";

const HISTORY_POLL_MS = 3000;
const HISTORY_POLL_WINDOW_MS = 15_000;

export function InstanceTrial({ instance, teamSlug }: { instance: AgentInstanceDto; teamSlug: string }) {
  const [prompt, setPrompt] = useState("");
  const requestIdRef = useRef<string | null>(null);
  const client = useQueryClient();
  const trial = useMutation({
    mutationFn: ({ text, requestId }: { text: string; requestId: string }) =>
      api.submitTrial(instance.id, { ...(text ? { prompt: text } : {}), requestId }),
    onSuccess: () => { requestIdRef.current = null; },
    onError: error => {
      // 超时等结果未明的失败仍需复用原请求号，避免重复派发。
      if (error instanceof ApiError && error.code === "agent_instance_trial_request_expired") {
        requestIdRef.current = null;
      }
    },
  });
  const result = trial.data;
  const blocked = [instance.connectionStatus !== "Online" && "the device to be online", !instance.autoAcceptEnabled && "auto-accept to be enabled"].filter(Boolean);
  const canSubmit = blocked.length === 0 && !trial.isPending;
  const refreshHistory = useEffectEvent(() => {
    void client.invalidateQueries({ queryKey: ["agent-instances", teamSlug, "history", instance.id], exact: true });
  });

  useEffect(() => {
    requestIdRef.current = null;
  }, [instance.id]);

  // 试运行记录在设备认领后才出现，提交后短时间内主动刷新历史，让结果无需手动刷新即可看到。
  useEffect(() => {
    if (!result) return;
    refreshHistory();
    const timer = setInterval(() => refreshHistory(), HISTORY_POLL_MS);
    const stop = setTimeout(() => clearInterval(timer), HISTORY_POLL_WINDOW_MS);
    return () => { clearInterval(timer); clearTimeout(stop); };
  }, [result]);

  const handleSubmit = (event: FormEvent) => {
    event.preventDefault();
    if (!canSubmit) return;
    const requestId = requestIdRef.current ?? (requestIdRef.current = crypto.randomUUID());
    trial.mutate({ text: prompt.trim(), requestId });
  };

  return <section className="ai-card ai-trial">
    <div className="ai-card-head">
      <span className="ai-card-title"><Terminal size={15} aria-hidden="true" /><h2>Run trial</h2></span>
    </div>
    <p className="ai-card-desc">Send a test prompt to this device without a repository. Leave the prompt empty to run the default connectivity check.</p>
    <form className="ai-trial-form" onSubmit={handleSubmit}>
      <input
        className="ai-input"
        aria-label="Trial prompt"
        placeholder="Optional test prompt"
        maxLength={2000}
        value={prompt}
        disabled={blocked.length > 0 || trial.isPending}
        onChange={event => {
          setPrompt(event.target.value);
          requestIdRef.current = null;
        }}
      />
      <button type="submit" className="btn btn-primary" disabled={!canSubmit}>
        <Play size={14} aria-hidden="true" />{trial.isPending ? "Starting…" : "Run trial"}
      </button>
    </form>
    {blocked.length > 0 && <div className="ai-banner ai-banner-warn">
      <Info size={14} aria-hidden="true" />
      <span>Trial runs require {blocked.join(" and ")}.</span>
    </div>}
    {trial.isError && <div className="ai-banner ai-banner-err" role="alert">
      <AlertCircle size={14} aria-hidden="true" />
      <span>Trial failed: {trial.error.message}</span>
    </div>}
    {result && <div className="ai-banner ai-banner-good" role="status">
      <CheckCircle2 size={14} aria-hidden="true" />
      <span>Trial {result.executionRequestId.slice(0, 8)} dispatched to device. Waiting for device claim — run history refreshes for the next 15 seconds.</span>
    </div>}
  </section>;
}
