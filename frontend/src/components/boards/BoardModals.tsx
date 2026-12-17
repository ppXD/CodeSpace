import { useEffect, useState, type ReactNode } from "react";
import { createPortal } from "react-dom";

import { Ic } from "@/_imported/ai-code-space/icons";
import type {
  BoardCompletionPolicy,
  BoardGroupSummary,
  BoardSummary,
  UpdateBoardGroupInput,
  UpdateBoardInput,
} from "@/api/boards";
import { ApiError } from "@/api/request";
import { Combo, type Option } from "@/components/common/Combo";
import { useConfirm } from "@/components/dialog";
import { useBoardMutations } from "@/hooks/use-boards";

const COMPLETION_POLICY_OPTIONS: Option[] = [
  { value: "ExternalConfirm", label: "External confirm", desc: "Agent delivery moves card to Pending review; completed via workflow confirmation." },
  { value: "OnDelivery", label: "Complete on delivery", desc: "Agent delivery completes the card immediately." },
];

const LEASE_TTL_UNIT_OPTIONS: Option[] = [
  { value: "minutes", label: "minutes" },
  { value: "seconds", label: "seconds" },
];

function ModalShell({
  title,
  sub,
  onClose,
  foot,
  escapeDisabled,
  children,
}: {
  title: string;
  sub?: string;
  onClose: () => void;
  foot: ReactNode;
  escapeDisabled?: boolean;
  children: ReactNode;
}) {
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape" && !escapeDisabled) onClose();
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onClose, escapeDisabled]);

  return createPortal(
    <>
      <div className="mdl-mask" onClick={onClose} />
      <div className="mdl" role="dialog" aria-modal="true" aria-label={title} style={{ width: 520, maxWidth: "94vw" }}>
        <div className="mdl-head">
          <div className="mdl-title-wrap">
            <div className="mdl-title">{title}</div>
            {sub && <div className="mdl-sub">{sub}</div>}
          </div>
          <button type="button" className="mdl-x" onClick={onClose} title="Close" aria-label="Close">
            <Ic.X size={14} />
          </button>
        </div>
        <div className="mdl-body">{children}</div>
        {foot}
      </div>
    </>,
    document.body,
  );
}

export function BoardGroupModal({
  mode,
  group,
  targetDeleted = false,
  onClose,
  onSaved,
  onDeleted,
}: {
  mode: "create" | "edit";
  group?: BoardGroupSummary;
  targetDeleted?: boolean;
  onClose: () => void;
  onSaved?: (saved: BoardGroupSummary) => void;
  onDeleted?: () => void;
}) {
  const { createGroup, updateGroup, deleteGroup } = useBoardMutations();
  const confirm = useConfirm();
  const [syncedGroup, setSyncedGroup] = useState(group);
  const [name, setName] = useState(group?.name ?? "");
  const [description, setDescription] = useState(group?.description ?? "");
  const [nameDirty, setNameDirty] = useState(false);
  const [descriptionDirty, setDescriptionDirty] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [confirming, setConfirming] = useState(false);

  // Sync live updates for untouched fields, and reset the entire draft if the edited group ID changes.
  if (mode === "edit" && group !== syncedGroup) {
    setSyncedGroup(group);
    if (group?.id !== syncedGroup?.id) {
      setName(group?.name ?? "");
      setDescription(group?.description ?? "");
      setNameDirty(false);
      setDescriptionDirty(false);
      setError(null);
    } else if (group) {
      if (!nameDirty) setName(group.name);
      if (!descriptionDirty) setDescription(group.description ?? "");
    }
  }

  const saving = createGroup.isPending || updateGroup.isPending;
  const blocked = mode === "edit" && (targetDeleted || !group);

  async function handleSubmit() {
    if (blocked) return;
    setError(null);
    try {
      if (mode === "create") {
        const saved = await createGroup.mutateAsync({ name: name.trim(), description: description.trim() || null });
        onSaved?.(saved);
        onClose();
        return;
      }

      const patch: UpdateBoardGroupInput = {};
      if (nameDirty && name.trim() !== group!.name) patch.name = name.trim();
      const nextDesc = description.trim() || null;
      if (descriptionDirty && nextDesc !== (group!.description ?? null)) patch.description = nextDesc;

      if (Object.keys(patch).length === 0) {
        onClose();
        return;
      }

      const saved = await updateGroup.mutateAsync({ groupId: group!.id, input: patch });
      onSaved?.(saved);
      onClose();
    } catch (e) {
      setError(e instanceof ApiError ? e.message : "Couldn't save board group.");
    }
  }

  async function handleDelete() {
    if (!group || targetDeleted) return;
    setConfirming(true);
    const ok = await confirm({
      title: `Delete group "${group.name}"?`,
      message: "All boards under this group will be soft-deleted, active agent leases will be revoked immediately, and live cards will be archived.",
      confirmLabel: "Delete",
      destructive: true,
    });
    setConfirming(false);
    if (!ok) return;

    try {
      await deleteGroup.mutateAsync(group.id);
      onDeleted?.();
      onClose();
    } catch (e) {
      setError(e instanceof ApiError ? e.message : "Couldn't delete board group.");
    }
  }

  return (
    <ModalShell
      title={mode === "create" ? "New board group" : "Group settings"}
      sub="Groups organize AI boards independently of Projects."
      onClose={onClose}
      escapeDisabled={confirming}
      foot={(
        <div className="mdl-foot">
          <div>
            {mode === "edit" && (
              <button type="button" className="btn btn-danger" onClick={handleDelete} disabled={deleteGroup.isPending || blocked}>
                <Ic.Trash size={14} /> Delete group
              </button>
            )}
          </div>
          <div style={{ display: "flex", gap: 8 }}>
            <button type="button" className="btn" onClick={onClose}>Cancel</button>
            <button type="button" className="btn btn-primary" onClick={handleSubmit} disabled={!name.trim() || saving || blocked}>
              {saving ? "Saving…" : mode === "create" ? "Create group" : "Save"}
            </button>
          </div>
        </div>
      )}
    >
      {blocked && (
        <div className="cn-banner cn-banner-err" role="alert" style={{ marginBottom: 12 }}>
          <div className="cn-banner-h">Board group unavailable</div>
          <div className="cn-banner-p">This board group no longer exists (it may have been deleted). Close this dialog to continue.</div>
        </div>
      )}
      {error && (
        <div className="cn-banner cn-banner-err" role="alert" style={{ marginBottom: 12 }}>
          <div className="cn-banner-h">Error</div>
          <div className="cn-banner-p">{error}</div>
        </div>
      )}
      <div className="wf-form brd-modal-form">
        <div className="wf-form-row">
          <label className="wf-form-label" htmlFor="bg-name">Group name<span className="wf-form-required">*</span></label>
          <input id="bg-name" className="wf-form-input brd-modal-input" value={name} onChange={(e) => { setName(e.target.value); setNameDirty(true); }} placeholder="e.g. Frontend, Backend, QA" autoFocus disabled={blocked} />
        </div>
        <div className="wf-form-row">
          <label className="wf-form-label" htmlFor="bg-desc">Description</label>
          <textarea id="bg-desc" rows={2} className="wf-form-textarea brd-modal-textarea" value={description} onChange={(e) => { setDescription(e.target.value); setDescriptionDirty(true); }} placeholder="Optional description for this group" disabled={blocked} />
        </div>
      </div>
    </ModalShell>
  );
}

type LeaseTtlUnit = "minutes" | "seconds";

function initialTtlDraft(ttlSeconds: number): { unit: LeaseTtlUnit; value: string } {
  if (ttlSeconds % 60 === 0) {
    return { unit: "minutes", value: String(ttlSeconds / 60) };
  }
  return { unit: "seconds", value: String(ttlSeconds) };
}

export function BoardModal({
  mode,
  groupId,
  board,
  targetDeleted = false,
  onClose,
  onSaved,
  onDeleted,
}: {
  mode: "create" | "edit";
  groupId: string;
  board?: BoardSummary;
  targetDeleted?: boolean;
  onClose: () => void;
  onSaved?: (saved: BoardSummary) => void;
  onDeleted?: () => void;
}) {
  const { createBoard, updateBoard, deleteBoard } = useBoardMutations();
  const confirm = useConfirm();
  const initialTtlSeconds = board?.defaultLeaseTtlSeconds ?? 1800;
  const initialTtl = initialTtlDraft(initialTtlSeconds);

  const [syncedBoard, setSyncedBoard] = useState(board);
  const [name, setName] = useState(board?.name ?? "");
  const [description, setDescription] = useState(board?.description ?? "");
  const [policy, setPolicy] = useState<BoardCompletionPolicy>(board?.defaultCompletionPolicy ?? "ExternalConfirm");
  const [ttlUnit, setTtlUnit] = useState<LeaseTtlUnit>(initialTtl.unit);
  const [leaseValue, setLeaseValue] = useState(initialTtl.value);
  const [nameDirty, setNameDirty] = useState(false);
  const [descriptionDirty, setDescriptionDirty] = useState(false);
  const [policyDirty, setPolicyDirty] = useState(false);
  const [ttlDirty, setTtlDirty] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [confirming, setConfirming] = useState(false);

  // Sync live updates for untouched fields (preventing stale form snapshots from overwriting concurrent
  // teammate edits) and reset the entire draft if the edited board ID swaps without remounting.
  if (mode === "edit" && board !== syncedBoard) {
    setSyncedBoard(board);
    if (board?.id !== syncedBoard?.id) {
      const nextTtl = initialTtlDraft(board?.defaultLeaseTtlSeconds ?? 1800);
      setName(board?.name ?? "");
      setDescription(board?.description ?? "");
      setPolicy(board?.defaultCompletionPolicy ?? "ExternalConfirm");
      setTtlUnit(nextTtl.unit);
      setLeaseValue(nextTtl.value);
      setNameDirty(false);
      setDescriptionDirty(false);
      setPolicyDirty(false);
      setTtlDirty(false);
      setError(null);
    } else if (board) {
      if (!nameDirty) setName(board.name);
      if (!descriptionDirty) setDescription(board.description ?? "");
      if (!policyDirty) setPolicy(board.defaultCompletionPolicy);
      if (!ttlDirty) {
        const nextTtl = initialTtlDraft(board.defaultLeaseTtlSeconds);
        setTtlUnit(nextTtl.unit);
        setLeaseValue(nextTtl.value);
      }
    }
  }

  const saving = createBoard.isPending || updateBoard.isPending;
  const blocked = mode === "edit" && (targetDeleted || !board);

  function handleUnitChange(nextUnit: LeaseTtlUnit) {
    if (nextUnit === ttlUnit) return;
    const trimmed = leaseValue.trim();
    const numeric = Number(trimmed);
    if (trimmed && Number.isFinite(numeric) && numeric > 0) {
      if (nextUnit === "seconds") {
        setLeaseValue(String(Math.round(numeric * 60)));
      } else {
        setLeaseValue(String(numeric / 60));
      }
    }
    setTtlUnit(nextUnit);
    setTtlDirty(true);
  }

  async function handleSubmit() {
    if (blocked) return;
    setError(null);

    let ttlSeconds: number;
    if (mode === "edit" && !ttlDirty) {
      ttlSeconds = initialTtlSeconds;
    } else {
      const trimmed = leaseValue.trim();
      const parsed = Number(trimmed);
      if (ttlUnit === "minutes") {
        if (!trimmed || !/^-?\d+$/.test(trimmed) || !Number.isInteger(parsed) || parsed < 1 || parsed > 1440) {
          setError("Default lease timeout must be a whole number between 1 and 1440 minutes.");
          return;
        }
        ttlSeconds = parsed * 60;
      } else {
        if (!trimmed || !/^-?\d+$/.test(trimmed) || !Number.isInteger(parsed) || parsed < 60 || parsed > 86400) {
          setError("Default lease timeout must be a whole number between 60 and 86400 seconds.");
          return;
        }
        ttlSeconds = parsed;
      }
    }

    try {
      if (mode === "create") {
        const saved = await createBoard.mutateAsync({
          groupId,
          input: {
            name: name.trim(),
            description: description.trim() || null,
            defaultCompletionPolicy: policy,
            defaultLeaseTtlSeconds: ttlSeconds,
          },
        });
        onSaved?.(saved);
        onClose();
        return;
      }

      // Send only fields the user actually modified so concurrent changes to other settings
      // (e.g. a teammate switching defaultCompletionPolicy to OnDelivery) are preserved.
      const patch: UpdateBoardInput = {};
      if (nameDirty && name.trim() !== board!.name) patch.name = name.trim();
      const nextDesc = description.trim() || null;
      if (descriptionDirty && nextDesc !== (board!.description ?? null)) patch.description = nextDesc;
      if (policyDirty && policy !== board!.defaultCompletionPolicy) patch.defaultCompletionPolicy = policy;
      if (ttlDirty && ttlSeconds !== initialTtlSeconds) patch.defaultLeaseTtlSeconds = ttlSeconds;

      if (Object.keys(patch).length === 0) {
        onClose();
        return;
      }

      const saved = await updateBoard.mutateAsync({
        boardId: board!.id,
        input: patch,
      });
      onSaved?.(saved);
      onClose();
    } catch (e) {
      setError(e instanceof ApiError ? e.message : "Couldn't save board.");
    }
  }

  async function handleDelete() {
    if (!board || targetDeleted) return;
    setConfirming(true);
    const ok = await confirm({
      title: `Delete board "${board.name}"?`,
      message: "This board will be soft-deleted, active agent leases will be revoked immediately, and live cards will be archived.",
      confirmLabel: "Delete",
      destructive: true,
    });
    setConfirming(false);
    if (!ok) return;

    try {
      await deleteBoard.mutateAsync(board.id);
      onDeleted?.();
      onClose();
    } catch (e) {
      setError(e instanceof ApiError ? e.message : "Couldn't delete board.");
    }
  }

  return (
    <ModalShell
      title={mode === "create" ? "New board" : "Board settings"}
      sub="Default completion policy controls whether agent delivery completes cards directly or sends them to Pending review."
      onClose={onClose}
      escapeDisabled={confirming}
      foot={(
        <div className="mdl-foot">
          <div>
            {mode === "edit" && (
              <button type="button" className="btn btn-danger" onClick={handleDelete} disabled={deleteBoard.isPending || blocked}>
                <Ic.Trash size={14} /> Delete board
              </button>
            )}
          </div>
          <div style={{ display: "flex", gap: 8 }}>
            <button type="button" className="btn" onClick={onClose}>Cancel</button>
            <button type="button" className="btn btn-primary" onClick={handleSubmit} disabled={!name.trim() || saving || blocked}>
              {saving ? "Saving…" : mode === "create" ? "Create board" : "Save"}
            </button>
          </div>
        </div>
      )}
    >
      {blocked && (
        <div className="cn-banner cn-banner-err" role="alert" style={{ marginBottom: 12 }}>
          <div className="cn-banner-h">Board unavailable</div>
          <div className="cn-banner-p">This board no longer exists (it may have been deleted). Close this dialog to continue.</div>
        </div>
      )}
      {error && (
        <div className="cn-banner cn-banner-err" role="alert" style={{ marginBottom: 12 }}>
          <div className="cn-banner-h">Error</div>
          <div className="cn-banner-p">{error}</div>
        </div>
      )}
      <div className="wf-form brd-modal-form">
        <div className="wf-form-row">
          <label className="wf-form-label" htmlFor="b-name">Board name<span className="wf-form-required">*</span></label>
          <input id="b-name" className="wf-form-input brd-modal-input" value={name} onChange={(e) => { setName(e.target.value); setNameDirty(true); }} placeholder="e.g. Feature backlog, Bug triage, Sprint 12" autoFocus disabled={blocked} />
        </div>
        <div className="wf-form-row">
          <label className="wf-form-label" htmlFor="b-desc">Description</label>
          <textarea id="b-desc" rows={2} className="wf-form-textarea brd-modal-textarea" value={description} onChange={(e) => { setDescription(e.target.value); setDescriptionDirty(true); }} placeholder="Optional board description" disabled={blocked} />
        </div>
        <div className="wf-form-row">
          <span className="wf-form-label">Default completion policy</span>
          <Combo
            listboxLabel="Default completion policy"
            value={policy}
            options={COMPLETION_POLICY_OPTIONS}
            buttonClassName="lt3-combo-btn brd-modal-combo"
            disabled={blocked}
            onChange={(v) => { setPolicy(v as BoardCompletionPolicy); setPolicyDirty(true); }}
          />
          <span className="wf-form-help">{COMPLETION_POLICY_OPTIONS.find((o) => o.value === policy)?.desc}</span>
        </div>
        <div className="wf-form-row">
          <label className="wf-form-label" htmlFor="b-ttl">Default lease timeout ({ttlUnit})</label>
          <div className="brd-ttl-row">
            <input
              id="b-ttl"
              type="number"
              inputMode="numeric"
              min={ttlUnit === "minutes" ? 1 : 60}
              max={ttlUnit === "minutes" ? 1440 : 86400}
              className="wf-form-input brd-modal-input brd-num-input"
              style={{ flex: 1 }}
              value={leaseValue}
              onChange={(e) => {
                setLeaseValue(e.target.value);
                setTtlDirty(true);
              }}
              disabled={blocked}
            />
            <Combo
              ariaLabel="Lease timeout unit"
              value={ttlUnit}
              options={LEASE_TTL_UNIT_OPTIONS}
              buttonClassName="lt3-combo-btn brd-modal-combo brd-ttl-unit-combo"
              popoverMinWidth={128}
              disabled={blocked}
              onChange={(v) => handleUnitChange(v as LeaseTtlUnit)}
            />
          </div>
          <span className="wf-form-help">Cards whose agent lease expires without heartbeat automatically return to Pending dispatch (60–86400 seconds).</span>
        </div>
      </div>
    </ModalShell>
  );
}
