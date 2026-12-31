import { useMutation } from "@tanstack/react-query";
import { useRef, useState } from "react";

import {
  AGENT_POOL_ROUTING_STRATEGIES,
  SELECTOR_MAX_HARNESS_LENGTH,
  agentPoolsApi,
  parseSelectorTokens,
  validateSelectorTokens,
  type AgentPoolDetailDto,
  type AgentPoolSummaryDto,
} from "@/api/agentPools";
import { ApiError } from "@/api/request";
import { ModalShell } from "@/components/boards/BoardModals";
import { useModalInstanceGuard } from "@/components/boards/boardDispatchUtils";

const MAX_POOL_NAME_LENGTH = 128;
const MAX_POOL_DESCRIPTION_LENGTH = 500;
const POOL_SLUG_PATTERN = /^[a-z0-9][a-z0-9-]{0,63}$/;

function slugifyPoolName(raw: string): string {
  return raw
    .trim()
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, "-")
    .replace(/^-+|-+$/g, "")
    .slice(0, 64);
}

export interface PoolModalProps {
  mode: "create" | "edit";
  pool?: AgentPoolSummaryDto;
  onClose: () => void;
  onSaved?: (saved: AgentPoolDetailDto) => void;
}

export function PoolModal(props: PoolModalProps) {
  const key = props.mode === "edit" ? `edit:${props.pool?.id ?? ""}` : "create";
  return <PoolForm key={key} {...props} />;
}

function PoolForm({ mode, pool, onClose, onSaved }: PoolModalProps) {
  const isEdit = mode === "edit";
  const modalGuard = useModalInstanceGuard(isEdit ? pool?.id : "create");

  const [name, setName] = useState(pool?.name ?? "");
  const [slug, setSlug] = useState(pool?.slug ?? "");
  const [slugEdited, setSlugEdited] = useState(isEdit);
  const [description, setDescription] = useState(pool?.description ?? "");
  const [requiredLabels, setRequiredLabels] = useState(
    (pool?.defaultSelector?.requiredLabels ?? []).join(", "),
  );
  const [preferredHarness, setPreferredHarness] = useState(
    pool?.defaultSelector?.preferredHarness ?? "",
  );
  const [requiredCapabilities, setRequiredCapabilities] = useState(
    (pool?.defaultSelector?.requiredCapabilities ?? []).join(", "),
  );
  const [error, setError] = useState<string | null>(null);
  const submittingRef = useRef(false);

  const saveMutation = useMutation({
    mutationFn: async (payload: {
      name: string;
      slug: string;
      description: string;
      labels: string[];
      harness: string;
      capabilities: string[];
    }) => {
      const selector = {
        strategy: AGENT_POOL_ROUTING_STRATEGIES.LEAST_BUSY,
        requiredLabels: payload.labels,
        preferredHarness: payload.harness,
        requiredCapabilities: payload.capabilities,
      };
      if (isEdit) {
        if (!pool) throw new Error("Missing pool to update.");
        return agentPoolsApi.update(pool.id, {
          version: pool.version,
          name: payload.name,
          description: payload.description,
          routingStrategy: AGENT_POOL_ROUTING_STRATEGIES.LEAST_BUSY,
          defaultSelector: selector,
        });
      }
      return agentPoolsApi.create({
        name: payload.name,
        slug: payload.slug,
        ...(payload.description ? { description: payload.description } : {}),
        routingStrategy: AGENT_POOL_ROUTING_STRATEGIES.LEAST_BUSY,
        defaultSelector: selector,
      });
    },
  });

  const saving = saveMutation.isPending;

  async function handleSubmit() {
    if (saving || submittingRef.current) return;
    setError(null);

    const trimmedName = name.trim();
    if (!trimmedName) {
      setError("Pool name is required.");
      return;
    }
    if (trimmedName.length > MAX_POOL_NAME_LENGTH) {
      setError(`Pool name must be ${MAX_POOL_NAME_LENGTH} characters or fewer.`);
      return;
    }

    const trimmedSlug = slug.trim();
    if (!isEdit) {
      if (!trimmedSlug) {
        setError("Pool slug is required.");
        return;
      }
      if (!POOL_SLUG_PATTERN.test(trimmedSlug)) {
        setError("Slug must start with a lowercase letter or digit and contain only lowercase letters, digits, and hyphens (max 64 chars).");
        return;
      }
    }

    const trimmedDescription = description.trim();
    if (trimmedDescription.length > MAX_POOL_DESCRIPTION_LENGTH) {
      setError(`Description must be ${MAX_POOL_DESCRIPTION_LENGTH} characters or fewer.`);
      return;
    }

    const labels = parseSelectorTokens(requiredLabels);
    const labelsError = validateSelectorTokens(labels, "Required labels");
    if (labelsError) {
      setError(labelsError);
      return;
    }

    const trimmedHarness = preferredHarness.trim();
    if (trimmedHarness.length > SELECTOR_MAX_HARNESS_LENGTH) {
      setError(`Preferred harness must be ${SELECTOR_MAX_HARNESS_LENGTH} characters or fewer.`);
      return;
    }

    const capabilities = parseSelectorTokens(requiredCapabilities);
    const capabilitiesError = validateSelectorTokens(capabilities, "Required capabilities");
    if (capabilitiesError) {
      setError(capabilitiesError);
      return;
    }

    const reqGen = modalGuard.capture();
    submittingRef.current = true;
    try {
      const saved = await saveMutation.mutateAsync({
        name: trimmedName,
        slug: trimmedSlug,
        description: trimmedDescription,
        labels,
        harness: trimmedHarness,
        capabilities,
      });
      if (!modalGuard.isCurrent(reqGen)) return;
      onSaved?.(saved);
      onClose();
    } catch (err) {
      if (!modalGuard.isCurrent(reqGen)) return;
      setError(err instanceof ApiError ? err.message : "Couldn't save agent pool. Please try again.");
    } finally {
      submittingRef.current = false;
    }
  }

  return (
    <ModalShell
      title={isEdit ? `Edit pool · ${pool?.name ?? ""}` : "Create agent pool"}
      sub={
        isEdit
          ? "Update pool details and default routing constraints."
          : "Group Team pool instances behind a single dispatch target."
      }
      width={540}
      closeDisabled={saving}
      onClose={onClose}
      foot={(
        <div className="mdl-foot">
          <div className="brd-modal-foot-hint">Routing strategy: Least busy</div>
          <div style={{ display: "flex", gap: 8 }}>
            <button
              type="button"
              className="btn"
              disabled={saving}
              onClick={() => { if (!saving) onClose(); }}
            >
              Cancel
            </button>
            <button
              type="button"
              className="btn btn-primary"
              disabled={saving}
              onClick={() => void handleSubmit()}
            >
              {saving ? "Saving…" : isEdit ? "Save changes" : "Create pool"}
            </button>
          </div>
        </div>
      )}
    >
      {error && (
        <div className="cn-banner cn-banner-err" role="alert" style={{ marginBottom: 12 }}>
          <div className="cn-banner-h">Couldn't save pool</div>
          <div className="cn-banner-p">{error}</div>
        </div>
      )}

      <div className="wf-form brd-modal-form">
        <div className="wf-form-row">
          <label className="wf-form-label" htmlFor="pool-name">
            Pool name<span className="wf-form-required">*</span>
          </label>
          <input
            id="pool-name"
            className="wf-form-input brd-modal-input"
            maxLength={MAX_POOL_NAME_LENGTH}
            value={name}
            placeholder="e.g. Frontend Pool"
            autoFocus
            disabled={saving}
            onChange={(e) => {
              const nextName = e.target.value;
              setName(nextName);
              if (!isEdit && !slugEdited) {
                setSlug(slugifyPoolName(nextName));
              }
              setError(null);
            }}
          />
        </div>

        <div className="wf-form-row">
          <label className="wf-form-label" htmlFor="pool-slug">
            Slug<span className="wf-form-required">*</span>
          </label>
          <input
            id="pool-slug"
            className="wf-form-input brd-modal-input"
            maxLength={64}
            value={slug}
            placeholder="e.g. frontend-pool"
            readOnly={isEdit}
            disabled={saving}
            onChange={(e) => {
              if (isEdit) return;
              setSlugEdited(true);
              setSlug(e.target.value.toLowerCase());
              setError(null);
            }}
          />
          <span className="wf-form-help">
            {isEdit
              ? "Slug cannot be changed after creation."
              : "Lowercase letters, digits, and hyphens only."}
          </span>
        </div>

        <div className="wf-form-row">
          <label className="wf-form-label" htmlFor="pool-description">Description</label>
          <textarea
            id="pool-description"
            rows={2}
            maxLength={MAX_POOL_DESCRIPTION_LENGTH}
            className="wf-form-textarea brd-modal-textarea"
            value={description}
            placeholder="Optional description of what work this pool handles"
            disabled={saving}
            onChange={(e) => {
              setDescription(e.target.value);
              setError(null);
            }}
          />
        </div>

        <div className="wf-form-row">
          <label className="wf-form-label" htmlFor="pool-required-labels">Default required labels</label>
          <input
            id="pool-required-labels"
            className="wf-form-input brd-modal-input"
            value={requiredLabels}
            placeholder="Comma-separated, e.g. react, typescript"
            disabled={saving}
            onChange={(e) => {
              setRequiredLabels(e.target.value);
              setError(null);
            }}
          />
          <span className="wf-form-help">
            Only instances carrying all listed labels match (up to 20). Normalized to lowercase.
          </span>
        </div>

        <div className="wf-form-row">
          <label className="wf-form-label" htmlFor="pool-preferred-harness">Default preferred harness</label>
          <input
            id="pool-preferred-harness"
            className="wf-form-input brd-modal-input"
            maxLength={SELECTOR_MAX_HARNESS_LENGTH}
            value={preferredHarness}
            placeholder="Optional, e.g. codex-cli or claude-code"
            disabled={saving}
            onChange={(e) => {
              setPreferredHarness(e.target.value);
              setError(null);
            }}
          />
        </div>

        <div className="wf-form-row">
          <label className="wf-form-label" htmlFor="pool-required-capabilities">Default required capabilities</label>
          <input
            id="pool-required-capabilities"
            className="wf-form-input brd-modal-input"
            value={requiredCapabilities}
            placeholder="Comma-separated skill or MCP server names"
            disabled={saving}
            onChange={(e) => {
              setRequiredCapabilities(e.target.value);
              setError(null);
            }}
          />
          <span className="wf-form-help">
            Capability filtering only matches explicitly declared skills and MCP servers. Default inherit profiles will not match unless skills or MCP servers are explicitly declared.
          </span>
        </div>
      </div>
    </ModalShell>
  );
}
