import { useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { createPortal } from "react-dom";

import { Ic } from "@/_imported/ai-code-space/icons";
import type {
  BoardCardDto,
  BoardCompletionPolicy,
  BoardGroupSummary,
  BoardSummary,
  UpdateBoardGroupInput,
  UpdateBoardInput,
} from "@/api/boards";
import { ApiError } from "@/api/request";
import type { TeamMemberSummary } from "@/api/teams";
import { Combo, type Option } from "@/components/common/Combo";
import { useConfirm } from "@/components/dialog";
import { useBoardMutations } from "@/hooks/use-boards";
import { useRepositories } from "@/hooks/use-repositories";
import { TeamPermissions } from "@/hooks/use-team-management";
import { useTeamMembers } from "@/hooks/use-team-members";

function useModalInstanceGuard(targetIdentity?: string) {
  const generationRef = useRef(0);
  const mountedRef = useRef(true);

  useEffect(() => {
    mountedRef.current = true;
    generationRef.current += 1;
    return () => {
      mountedRef.current = false;
      generationRef.current += 1;
    };
  }, [targetIdentity]);

  return {
    capture: () => generationRef.current,
    isCurrent: (captured: number) => mountedRef.current && generationRef.current === captured,
  };
}

function canClaimBoardCards(member: TeamMemberSummary): boolean {
  if (member.isBot) return false;
  if (member.effectivePermissions != null) {
    return member.effectivePermissions.includes(TeamPermissions.BoardsWrite);
  }
  return member.role !== null && member.role !== "Viewer";
}

const MAX_LABELS_PER_CARD = 32;
const MAX_LABEL_RUNES = 64;
const MAX_CARD_TITLE_LEN = 256;
const MAX_CARD_DESC_LEN = 64_000;

function normalizeCardLabel(raw: string): string {
  const trimmed = raw.trim().toLowerCase();
  if (!trimmed) return "";
  const runes = Array.from(trimmed);
  return runes.length > MAX_LABEL_RUNES ? runes.slice(0, MAX_LABEL_RUNES).join("") : trimmed;
}

function mergeLabelDraft(existing: string[], draft: string): { next: string[]; overflow: boolean } {
  if (!draft.trim()) return { next: existing, overflow: false };
  const merged = [...existing];
  const seen = new Set(existing);
  let overflow = false;
  for (const part of draft.split(",")) {
    const normalized = normalizeCardLabel(part);
    if (!normalized || seen.has(normalized)) continue;
    if (merged.length >= MAX_LABELS_PER_CARD) {
      overflow = true;
      break;
    }
    seen.add(normalized);
    merged.push(normalized);
  }
  return { next: merged, overflow };
}

const COMPLETION_POLICY_OPTIONS: Option[] = [
  { value: "ExternalConfirm", label: "External confirm", desc: "Agent delivery moves card to Pending review; completed via workflow confirmation." },
  { value: "OnDelivery", label: "Complete on delivery", desc: "Agent delivery completes the card immediately." },
];

const LEASE_TTL_UNIT_OPTIONS: Option[] = [
  { value: "minutes", label: "minutes" },
  { value: "seconds", label: "seconds" },
];

export function ModalShell({
  title,
  sub,
  width = 520,
  onClose,
  foot,
  escapeDisabled,
  closeDisabled,
  children,
}: {
  title: string;
  sub?: string;
  width?: number;
  onClose: () => void;
  foot: ReactNode;
  escapeDisabled?: boolean;
  closeDisabled?: boolean;
  children: ReactNode;
}) {
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape" && !e.isComposing && e.keyCode !== 229 && !escapeDisabled && !closeDisabled) onClose();
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onClose, escapeDisabled, closeDisabled]);

  return createPortal(
    <>
      <div className="mdl-mask" onClick={() => { if (!closeDisabled) onClose(); }} />
      <div className="mdl" role="dialog" aria-modal="true" aria-label={title} style={{ width, maxWidth: "94vw" }}>
        <div className="mdl-head">
          <div className="mdl-title-wrap">
            <div className="mdl-title">{title}</div>
            {sub && <div className="mdl-sub">{sub}</div>}
          </div>
          <button
            type="button"
            className="mdl-x"
            disabled={closeDisabled}
            onClick={() => { if (!closeDisabled) onClose(); }}
            title="Close"
            aria-label="Close"
          >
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
  const modalGuard = useModalInstanceGuard(mode === "edit" ? group?.id : "create");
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
    const reqGen = modalGuard.capture();
    try {
      if (mode === "create") {
        const saved = await createGroup.mutateAsync({ name: name.trim(), description: description.trim() || null });
        if (!modalGuard.isCurrent(reqGen)) return;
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
      if (!modalGuard.isCurrent(reqGen)) return;
      onSaved?.(saved);
      onClose();
    } catch (e) {
      if (modalGuard.isCurrent(reqGen)) {
        setError(e instanceof ApiError ? e.message : "Couldn't save board group.");
      }
    }
  }

  async function handleDelete() {
    if (!group || targetDeleted) return;
    const reqGen = modalGuard.capture();
    setConfirming(true);
    const ok = await confirm({
      title: `Delete group "${group.name}"?`,
      message: "All boards under this group will be soft-deleted, active agent leases will be revoked immediately, and live cards will be archived.",
      confirmLabel: "Delete",
      destructive: true,
    });
    if (!modalGuard.isCurrent(reqGen)) return;
    setConfirming(false);
    if (!ok) return;

    try {
      await deleteGroup.mutateAsync(group.id);
      if (!modalGuard.isCurrent(reqGen)) return;
      onDeleted?.();
      onClose();
    } catch (e) {
      if (modalGuard.isCurrent(reqGen)) {
        setError(e instanceof ApiError ? e.message : "Couldn't delete board group.");
      }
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
  const modalGuard = useModalInstanceGuard(mode === "edit" ? board?.id : `create:${groupId}`);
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

    const reqGen = modalGuard.capture();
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
        if (!modalGuard.isCurrent(reqGen)) return;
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
      if (!modalGuard.isCurrent(reqGen)) return;
      onSaved?.(saved);
      onClose();
    } catch (e) {
      if (modalGuard.isCurrent(reqGen)) {
        setError(e instanceof ApiError ? e.message : "Couldn't save board.");
      }
    }
  }

  async function handleDelete() {
    if (!board || targetDeleted) return;
    const reqGen = modalGuard.capture();
    setConfirming(true);
    const ok = await confirm({
      title: `Delete board "${board.name}"?`,
      message: "This board will be soft-deleted, active agent leases will be revoked immediately, and live cards will be archived.",
      confirmLabel: "Delete",
      destructive: true,
    });
    if (!modalGuard.isCurrent(reqGen)) return;
    setConfirming(false);
    if (!ok) return;

    try {
      await deleteBoard.mutateAsync(board.id);
      if (!modalGuard.isCurrent(reqGen)) return;
      onDeleted?.();
      onClose();
    } catch (e) {
      if (modalGuard.isCurrent(reqGen)) {
        setError(e instanceof ApiError ? e.message : "Couldn't delete board.");
      }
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

export function CreateBoardCardModal({
  board,
  suggestedLabels = [],
  targetDeleted = false,
  onClose,
  onCreated,
}: {
  board: BoardSummary;
  suggestedLabels?: string[];
  targetDeleted?: boolean;
  onClose: () => void;
  onCreated?: (card: BoardCardDto) => void;
}) {
  const { createCard } = useBoardMutations();
  const reposQuery = useRepositories();
  const membersQuery = useTeamMembers();
  const modalGuard = useModalInstanceGuard(board.id);

  const [title, setTitle] = useState("");
  const [descriptionMd, setDescriptionMd] = useState("");
  const [labels, setLabels] = useState<string[]>([]);
  const [labelDraft, setLabelDraft] = useState("");
  const [repositoryId, setRepositoryId] = useState("");
  const [assigneeUserId, setAssigneeUserId] = useState("");
  const [policyOverride, setPolicyOverride] = useState<"" | BoardCompletionPolicy>("");
  const [error, setError] = useState<string | null>(null);

  const policyOptions = useMemo<Option[]>(() => {
    const defaultLabel = board.defaultCompletionPolicy === "OnDelivery" ? "Complete on delivery" : "External confirm";
    return [
      { value: "", label: "Inherit board default", desc: `Uses board default: ${defaultLabel}.` },
      ...COMPLETION_POLICY_OPTIONS,
    ];
  }, [board.defaultCompletionPolicy]);

  const repoOptions = useMemo<Option[]>(() => {
    const repos = [...(reposQuery.data ?? [])].sort((a, b) => a.fullPath.localeCompare(b.fullPath));
    return [
      { value: "", label: "No repository" },
      ...repos.map((r) => ({ value: r.id, label: r.fullPath, desc: r.defaultBranch })),
    ];
  }, [reposQuery.data]);

  const { memberOptions, hasIneligibleMembers } = useMemo(() => {
    const allMembers = membersQuery.data ?? [];
    const eligible = allMembers
      .filter(canClaimBoardCards)
      .sort((a, b) => a.name.localeCompare(b.name));
    return {
      memberOptions: [
        { value: "", label: "Unassigned" },
        ...eligible.map((m) => ({ value: m.userId, label: m.name, desc: m.email })),
      ] as Option[],
      hasIneligibleMembers: allMembers.some((m) => !m.isBot && !canClaimBoardCards(m)),
    };
  }, [membersQuery.data]);

  const availableSuggestions = useMemo(() => {
    const selected = new Set(labels);
    const seen = new Set<string>();
    const out: string[] = [];
    for (const raw of suggestedLabels) {
      const normalized = normalizeCardLabel(raw);
      if (!normalized || selected.has(normalized) || seen.has(normalized)) continue;
      seen.add(normalized);
      out.push(normalized);
      if (out.length >= 8) break;
    }
    return out;
  }, [suggestedLabels, labels]);

  const blocked = targetDeleted;
  const saving = createCard.isPending;

  function commitLabelDraft(raw = labelDraft) {
    const { next, overflow } = mergeLabelDraft(labels, raw);
    setLabels(next);
    setLabelDraft("");
    if (overflow) {
      setError(`A card cannot have more than ${MAX_LABELS_PER_CARD} labels.`);
    } else {
      setError(null);
    }
  }

  function addSuggestedLabel(label: string) {
    const normalized = normalizeCardLabel(label);
    if (!normalized || labels.includes(normalized)) return;
    if (labels.length >= MAX_LABELS_PER_CARD) {
      setError(`A card cannot have more than ${MAX_LABELS_PER_CARD} labels.`);
      return;
    }
    setLabels((prev) => [...prev, normalized]);
    setError(null);
  }

  function removeLabel(label: string) {
    setLabels((prev) => prev.filter((item) => item !== label));
    setError(null);
  }

  async function handleSubmit() {
    if (blocked || saving) return;
    setError(null);

    const trimmedTitle = title.trim();
    if (!trimmedTitle) {
      setError("Card title is required.");
      return;
    }
    if (trimmedTitle.length > MAX_CARD_TITLE_LEN) {
      setError(`Card title cannot exceed ${MAX_CARD_TITLE_LEN} characters.`);
      return;
    }
    if (descriptionMd.length > MAX_CARD_DESC_LEN) {
      setError(`Card description cannot exceed ${MAX_CARD_DESC_LEN} characters.`);
      return;
    }

    const { next: finalLabels, overflow } = mergeLabelDraft(labels, labelDraft);
    if (overflow) {
      setLabels(finalLabels);
      setLabelDraft("");
      setError(`A card cannot have more than ${MAX_LABELS_PER_CARD} labels.`);
      return;
    }

    const reqGen = modalGuard.capture();
    try {
      const created = await createCard.mutateAsync({
        boardId: board.id,
        input: {
          title: trimmedTitle,
          descriptionMd: descriptionMd.trim() ? descriptionMd : null,
          labels: finalLabels.length > 0 ? finalLabels : undefined,
          completionPolicyOverride: policyOverride || null,
          repositoryId: repositoryId || null,
          assigneeUserId: assigneeUserId || null,
        },
      });
      if (!modalGuard.isCurrent(reqGen)) return;
      onCreated?.(created);
      onClose();
    } catch (e) {
      if (modalGuard.isCurrent(reqGen)) {
        setError(e instanceof ApiError ? e.message : "Couldn't create card.");
      }
    }
  }

  return (
    <ModalShell
      title="New card"
      sub={`Add a card to "${board.name}" in Pending dispatch.`}
      width={560}
      onClose={onClose}
      foot={(
        <div className="mdl-foot">
          <div />
          <div style={{ display: "flex", gap: 8 }}>
            <button type="button" className="btn" onClick={onClose}>Cancel</button>
            <button
              type="button"
              className="btn btn-primary"
              onClick={handleSubmit}
              disabled={!title.trim() || saving || blocked}
            >
              {saving ? "Creating…" : "Create card"}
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
          <label className="wf-form-label" htmlFor="bc-title">Title<span className="wf-form-required">*</span></label>
          <input
            id="bc-title"
            className="wf-form-input brd-modal-input"
            value={title}
            maxLength={MAX_CARD_TITLE_LEN}
            onChange={(e) => setTitle(e.target.value)}
            placeholder="e.g. Fix token refresh race condition"
            autoFocus
            disabled={blocked}
          />
        </div>

        <div className="wf-form-row">
          <label className="wf-form-label" htmlFor="bc-desc">Description</label>
          <textarea
            id="bc-desc"
            rows={4}
            className="wf-form-textarea brd-modal-textarea"
            value={descriptionMd}
            maxLength={MAX_CARD_DESC_LEN}
            onChange={(e) => setDescriptionMd(e.target.value)}
            placeholder="Optional context, acceptance criteria, or links (Markdown supported)"
            disabled={blocked}
          />
        </div>

        <div className="wf-form-row">
          <label className="wf-form-label" htmlFor="bc-labels">Labels</label>
          <div className="brd-label-editor" data-disabled={blocked || undefined}>
            {labels.map((label) => (
              <span key={label} className="brd-label-chip">
                <span>{label}</span>
                <button
                  type="button"
                  className="brd-label-chip-x"
                  onClick={() => removeLabel(label)}
                  disabled={blocked}
                  aria-label={`Remove label ${label}`}
                >
                  <Ic.X size={10} />
                </button>
              </span>
            ))}
            <input
              id="bc-labels"
              className="brd-label-editor-input"
              value={labelDraft}
              onChange={(e) => {
                const raw = e.target.value;
                if (raw.includes(",")) {
                  commitLabelDraft(raw);
                } else {
                  setLabelDraft(raw);
                }
              }}
              onKeyDown={(e) => {
                if (e.nativeEvent.isComposing) return;
                if (e.key === "Enter" || e.key === ",") {
                  e.preventDefault();
                  commitLabelDraft();
                } else if (e.key === "Backspace" && !labelDraft && labels.length > 0) {
                  setLabels((prev) => prev.slice(0, -1));
                  setError(null);
                }
              }}
              onBlur={() => {
                if (labelDraft.trim()) commitLabelDraft();
              }}
              placeholder={labels.length === 0 ? "Type a label and press Enter…" : "Add label…"}
              disabled={blocked || labels.length >= MAX_LABELS_PER_CARD}
            />
          </div>
          {availableSuggestions.length > 0 && (
            <div className="brd-label-suggestions">
              {availableSuggestions.map((label) => (
                <button
                  key={label}
                  type="button"
                  className="brd-label-suggest"
                  onClick={() => addSuggestedLabel(label)}
                  disabled={blocked || labels.length >= MAX_LABELS_PER_CARD}
                >
                  + {label}
                </button>
              ))}
            </div>
          )}
        </div>

        <div className="brd-card-modal-grid">
          <div className="wf-form-row">
            <span className="wf-form-label">Repository</span>
            <Combo
              listboxLabel="Repository"
              value={repositoryId}
              options={repoOptions}
              searchable={repoOptions.length > 6}
              buttonClassName="lt3-combo-btn brd-modal-combo"
              disabled={blocked}
              onChange={setRepositoryId}
            />
          </div>

          <div className="wf-form-row">
            <span className="wf-form-label">Assignee</span>
            <Combo
              listboxLabel="Assignee"
              value={assigneeUserId}
              options={memberOptions}
              searchable={memberOptions.length > 6}
              buttonClassName="lt3-combo-btn brd-modal-combo"
              disabled={blocked}
              onChange={setAssigneeUserId}
            />
            {hasIneligibleMembers && (
              <span className="wf-form-help">Only members with board write access can be assigned.</span>
            )}
          </div>
        </div>

        <div className="wf-form-row">
          <span className="wf-form-label">Completion policy</span>
          <Combo
            listboxLabel="Completion policy"
            value={policyOverride}
            options={policyOptions}
            buttonClassName="lt3-combo-btn brd-modal-combo"
            disabled={blocked}
            onChange={(v) => setPolicyOverride(v as "" | BoardCompletionPolicy)}
          />
          <span className="wf-form-help">{policyOptions.find((o) => o.value === policyOverride)?.desc}</span>
        </div>
      </div>
    </ModalShell>
  );
}
