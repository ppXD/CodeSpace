import { useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { createPortal } from "react-dom";
import { useQueryClient, type QueryClient } from "@tanstack/react-query";

import { Ic } from "@/_imported/ai-code-space/icons";
import type {
  BoardCardDto,
  BoardCompletionPolicy,
  BoardGroupSummary,
  BoardSummary,
  DispatchBoardCardInput,
  UpdateBoardCardInput,
  UpdateBoardGroupInput,
  UpdateBoardInput,
} from "@/api/boards";
import { ApiError } from "@/api/request";
import type { TeamMemberSummary } from "@/api/teams";
import { Combo, type Option } from "@/components/common/Combo";
import { useConfirm } from "@/components/dialog";
import { useBoardMutations } from "@/hooks/use-boards";
import { useProjects } from "@/hooks/use-projects";
import { useRepositories } from "@/hooks/use-repositories";
import { TeamPermissions } from "@/hooks/use-team-management";
import { useTeamMembers } from "@/hooks/use-team-members";

import {
  DISPATCH_TIMEOUT_OPTIONS,
  resolveDispatchResultStatusLabel,
  resolveDispatchTargetLabel,
  useModalInstanceGuard,
} from "./boardDispatchUtils";
import { ExecutorFields, useExecutorPicker } from "./ExecutorPicker";

function canAssignBoardCardOwner(member: TeamMemberSummary): boolean {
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
const MAX_ACCEPTANCE_CRITERIA_LENGTH = 20_000;
const MAX_ARCHIVE_REASON_LENGTH = 2000;
const DEFAULT_DISPATCH_TIMEOUT_VALUE = "86400";

interface PendingCreateKey {
  fingerprint: string;
  executionRequestId: string;
}

const pendingCreateKeysByClient = new WeakMap<QueryClient, Map<string, PendingCreateKey>>();

function getPendingCreateMap(queryClient: QueryClient): Map<string, PendingCreateKey> {
  let map = pendingCreateKeysByClient.get(queryClient);
  if (!map) {
    map = new Map<string, PendingCreateKey>();
    pendingCreateKeysByClient.set(queryClient, map);
  }
  return map;
}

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
  const projectsQuery = useProjects();
  const confirm = useConfirm();
  const modalGuard = useModalInstanceGuard(mode === "edit" ? board?.id : `create:${groupId}`);
  const initialTtlSeconds = board?.defaultLeaseTtlSeconds ?? 1800;
  const initialTtl = initialTtlDraft(initialTtlSeconds);

  const [syncedBoard, setSyncedBoard] = useState(board);
  const [name, setName] = useState(board?.name ?? "");
  const [description, setDescription] = useState(board?.description ?? "");
  const [projectId, setProjectId] = useState(board?.projectId ?? "");
  const [policy, setPolicy] = useState<BoardCompletionPolicy>(board?.defaultCompletionPolicy ?? "ExternalConfirm");
  const [ttlUnit, setTtlUnit] = useState<LeaseTtlUnit>(initialTtl.unit);
  const [leaseValue, setLeaseValue] = useState(initialTtl.value);
  const [nameDirty, setNameDirty] = useState(false);
  const [descriptionDirty, setDescriptionDirty] = useState(false);
  const [projectDirty, setProjectDirty] = useState(false);
  const [policyDirty, setPolicyDirty] = useState(false);
  const [ttlDirty, setTtlDirty] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [confirming, setConfirming] = useState(false);

  const projectOptions = useMemo<Option[]>(() => {
    const projects = [...(projectsQuery.data ?? [])].sort((a, b) => a.name.localeCompare(b.name));
    return [
      { value: "", label: "No default project" },
      ...projects.map((p) => ({ value: p.id, label: p.name, desc: p.slug })),
    ];
  }, [projectsQuery.data]);

  // Sync live updates for untouched fields (preventing stale form snapshots from overwriting concurrent
  // teammate edits) and reset the entire draft if the edited board ID swaps without remounting.
  if (mode === "edit" && board !== syncedBoard) {
    setSyncedBoard(board);
    if (board?.id !== syncedBoard?.id) {
      const nextTtl = initialTtlDraft(board?.defaultLeaseTtlSeconds ?? 1800);
      setName(board?.name ?? "");
      setDescription(board?.description ?? "");
      setProjectId(board?.projectId ?? "");
      setPolicy(board?.defaultCompletionPolicy ?? "ExternalConfirm");
      setTtlUnit(nextTtl.unit);
      setLeaseValue(nextTtl.value);
      setNameDirty(false);
      setDescriptionDirty(false);
      setProjectDirty(false);
      setPolicyDirty(false);
      setTtlDirty(false);
      setError(null);
    } else if (board) {
      if (!nameDirty) setName(board.name);
      if (!descriptionDirty) setDescription(board.description ?? "");
      if (!projectDirty) setProjectId(board.projectId ?? "");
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
            ...(projectId ? { projectId } : {}),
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
      const nextProjectId = projectId || null;
      if (projectDirty && nextProjectId !== (board!.projectId ?? null)) patch.projectId = nextProjectId;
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
          <span className="wf-form-label">Default project</span>
          <Combo
            listboxLabel="Default project"
            value={projectId}
            options={projectOptions}
            searchable={projectOptions.length > 6}
            buttonClassName="lt3-combo-btn brd-modal-combo"
            disabled={blocked}
            onChange={(v) => { setProjectId(v); setProjectDirty(true); }}
          />
          <span className="wf-form-help">Optional project inherited by new cards when they do not specify one.</span>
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
  teamSlug,
  suggestedLabels = [],
  targetDeleted = false,
  onClose,
  onCreated,
  onViewCard,
}: {
  board: BoardSummary;
  teamSlug?: string;
  suggestedLabels?: string[];
  targetDeleted?: boolean;
  onClose: () => void;
  onCreated?: (card: BoardCardDto) => void;
  onViewCard?: (card: BoardCardDto) => void;
}) {
  const queryClient = useQueryClient();
  const { createCard, createAndDispatchCard } = useBoardMutations();
  const projectsQuery = useProjects();
  const reposQuery = useRepositories();
  const membersQuery = useTeamMembers();
  const modalGuard = useModalInstanceGuard(board.id);

  const [title, setTitle] = useState("");
  const [descriptionMd, setDescriptionMd] = useState("");
  const [labels, setLabels] = useState<string[]>([]);
  const [labelDraft, setLabelDraft] = useState("");
  const [projectId, setProjectId] = useState(board.projectId ?? "");
  const [repositoryId, setRepositoryId] = useState("");
  const [assigneeUserId, setAssigneeUserId] = useState("");
  const [policyOverride, setPolicyOverride] = useState<"" | BoardCompletionPolicy>("");
  const [timeoutValue, setTimeoutValue] = useState(DEFAULT_DISPATCH_TIMEOUT_VALUE);
  const [acceptanceCriteria, setAcceptanceCriteria] = useState("");
  const [successCard, setSuccessCard] = useState<BoardCardDto | null>(null);
  const [error, setError] = useState<string | null>(null);
  const submittingRef = useRef(false);
  const picker = useExecutorPicker({
    teamId: board.teamId,
    includeNone: true,
    initialValue: { kind: "None" },
  });

  const policyOptions = useMemo<Option[]>(() => {
    const defaultLabel = board.defaultCompletionPolicy === "OnDelivery" ? "Complete on delivery" : "External confirm";
    return [
      { value: "", label: "Inherit board default", desc: `Uses board default: ${defaultLabel}.` },
      ...COMPLETION_POLICY_OPTIONS,
    ];
  }, [board.defaultCompletionPolicy]);

  const projectOptions = useMemo<Option[]>(() => {
    const projects = [...(projectsQuery.data ?? [])].sort((a, b) => a.name.localeCompare(b.name));
    const emptyOption: Option = board.projectId
      ? {
          value: "",
          label: "Inherit board default",
          desc: board.projectName
            ? `Uses board default: ${board.projectName}.`
            : "Uses the board's default project.",
        }
      : { value: "", label: "No project" };
    return [
      emptyOption,
      ...projects.map((p) => ({ value: p.id, label: p.name, desc: p.slug })),
    ];
  }, [projectsQuery.data, board.projectId, board.projectName]);

  const repoOptions = useMemo<Option[]>(() => {
    const allRepos = reposQuery.data ?? [];
    const effectiveProjectId = projectId || board.projectId || "";
    const filtered = effectiveProjectId
      ? allRepos.filter((r) => (r.projects ?? []).some((p) => p.id === effectiveProjectId))
      : allRepos;
    const repos = [...filtered].sort((a, b) => a.fullPath.localeCompare(b.fullPath));
    return [
      { value: "", label: "No repository" },
      ...repos.map((r) => ({ value: r.id, label: r.fullPath, desc: r.defaultBranch })),
    ];
  }, [reposQuery.data, projectId, board.projectId]);

  const { memberOptions, hasIneligibleMembers } = useMemo(() => {
    const allMembers = membersQuery.data ?? [];
    const eligible = allMembers
      .filter(canAssignBoardCardOwner)
      .sort((a, b) => a.name.localeCompare(b.name));
    return {
      memberOptions: [
        { value: "", label: "No owner" },
        ...eligible.map((m) => ({ value: m.userId, label: m.name, desc: m.email })),
      ] as Option[],
      hasIneligibleMembers: allMembers.some((m) => !m.isBot && !canAssignBoardCardOwner(m)),
    };
  }, [membersQuery.data]);

  const timeoutOptions: Option[] = useMemo(
    () => DISPATCH_TIMEOUT_OPTIONS.map((o) => ({ value: o.value, label: o.label })),
    [],
  );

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
  const saving = createCard.isPending || createAndDispatchCard.isPending;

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

  function validateBaseFields(): { trimmedTitle: string; finalLabels: string[] } | null {
    const trimmedTitle = title.trim();
    if (!trimmedTitle) {
      setError("Card title is required.");
      return null;
    }
    if (trimmedTitle.length > MAX_CARD_TITLE_LEN) {
      setError(`Card title cannot exceed ${MAX_CARD_TITLE_LEN} characters.`);
      return null;
    }
    if (descriptionMd.length > MAX_CARD_DESC_LEN) {
      setError(`Card description cannot exceed ${MAX_CARD_DESC_LEN} characters.`);
      return null;
    }
    const { next: finalLabels, overflow } = mergeLabelDraft(labels, labelDraft);
    if (overflow) {
      setLabels(finalLabels);
      setLabelDraft("");
      setError(`A card cannot have more than ${MAX_LABELS_PER_CARD} labels.`);
      return null;
    }
    return { trimmedTitle, finalLabels };
  }

  async function handleCreateOnly() {
    if (blocked || saving || submittingRef.current) return;
    setError(null);
    const validated = validateBaseFields();
    if (!validated) return;

    const reqGen = modalGuard.capture();
    submittingRef.current = true;
    try {
      const created = await createCard.mutateAsync({
        boardId: board.id,
        input: {
          title: validated.trimmedTitle,
          descriptionMd: descriptionMd.trim() ? descriptionMd : null,
          labels: validated.finalLabels.length > 0 ? validated.finalLabels : undefined,
          completionPolicyOverride: policyOverride || null,
          ...(projectId ? { projectId } : {}),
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
    } finally {
      if (modalGuard.isCurrent(reqGen)) submittingRef.current = false;
    }
  }

  async function handleCreateAndDispatch() {
    if (blocked || saving || submittingRef.current) return;
    setError(null);
    const validated = validateBaseFields();
    if (!validated) return;

    const targetFields = picker.buildDispatchTarget();
    if (!targetFields) {
      setError(
        picker.kind === "Agent"
          ? "Select an available team agent before dispatching."
          : "Select a valid executor before dispatching, or use Create only.",
      );
      return;
    }

    const timeoutSeconds = Number(timeoutValue);
    if (!Number.isInteger(timeoutSeconds) || timeoutSeconds < 1 || timeoutSeconds > 604_800) {
      setError("Dispatch timeout must be between 1 and 604800 seconds.");
      return;
    }
    const trimmedAcceptance = acceptanceCriteria.trim();
    if (trimmedAcceptance.length > MAX_ACCEPTANCE_CRITERIA_LENGTH) {
      setError(
        `Acceptance criteria must be ${MAX_ACCEPTANCE_CRITERIA_LENGTH.toLocaleString()} characters or fewer.`,
      );
      return;
    }

    const createInput = {
      title: validated.trimmedTitle,
      descriptionMd: descriptionMd.trim() ? descriptionMd : null,
      labels: validated.finalLabels.length > 0 ? validated.finalLabels : undefined,
      completionPolicyOverride: policyOverride || null,
      ...(projectId ? { projectId } : {}),
      repositoryId: repositoryId || null,
      assigneeUserId: assigneeUserId || null,
    };
    const dispatchBase: DispatchBoardCardInput = {
      ...targetFields,
      dispatchTimeoutSeconds: timeoutSeconds,
      ...(trimmedAcceptance ? { acceptanceCriteria: trimmedAcceptance } : {}),
    };
    const pendingMap = getPendingCreateMap(queryClient);
    const scope = board.teamId + ":" + board.id + ":create";
    const fingerprint = JSON.stringify({ createInput, dispatchBase });
    const pending = pendingMap.get(scope);
    const executionRequestId = pending?.fingerprint === fingerprint ? pending.executionRequestId : crypto.randomUUID();
    pendingMap.set(scope, { fingerprint, executionRequestId });
    dispatchBase.executionRequestId = executionRequestId;

    const reqGen = modalGuard.capture();
    submittingRef.current = true;
    try {
      const result = await createAndDispatchCard.mutateAsync({
        boardId: board.id,
        input: { ...createInput, dispatch: dispatchBase },
      });
      if (result.executionRequestId === executionRequestId && pendingMap.get(scope)?.executionRequestId === executionRequestId) {
        pendingMap.delete(scope);
      }
      if (!modalGuard.isCurrent(reqGen)) return;
      onCreated?.(result.card);
      setSuccessCard(result.card);
    } catch (e) {
      if (!modalGuard.isCurrent(reqGen)) return;
      if (e instanceof ApiError) {
        setError(
          e.status === 409
            ? e.message || "This card cannot be dispatched in its current state. Refresh and try again."
            : e.status === 404
              ? e.message || "The selected target is no longer available."
              : e.message || "Couldn't create and dispatch card. You can retry safely.",
        );
      } else {
        setError("Something went wrong. You can retry safely with the same request ID.");
      }
    } finally {
      if (modalGuard.isCurrent(reqGen)) submittingRef.current = false;
    }
  }

  if (successCard) {
    const targetLabel = resolveDispatchTargetLabel(successCard) ?? "No dispatch";
    return (
      <ModalShell
        title="Card created"
        sub={`Card #${successCard.cardNumber} was added to "${board.name}".`}
        width={520}
        onClose={onClose}
        foot={(
          <div className="mdl-foot">
            <div />
            <div style={{ display: "flex", gap: 8 }}>
              <button type="button" className="btn" onClick={onClose}>Close</button>
              {onViewCard && (
                <button
                  type="button"
                  className="btn btn-primary"
                  onClick={() => {
                    onViewCard(successCard);
                    onClose();
                  }}
                >
                  View card
                </button>
              )}
            </div>
          </div>
        )}
      >
        <div className="brd-meta-grid" role="status">
          <div className="brd-meta-item">
            <span className="brd-meta-label">Card</span>
            <span className="brd-meta-val">Card #{successCard.cardNumber} · {successCard.title}</span>
          </div>
          <div className="brd-meta-item">
            <span className="brd-meta-label">Executor</span>
            <span className="brd-meta-val">{targetLabel}</span>
          </div>
          <div className="brd-meta-item">
            <span className="brd-meta-label">Status</span>
            <span className="brd-meta-val">{resolveDispatchResultStatusLabel(successCard)}</span>
          </div>
        </div>
        {successCard.dispatchMode && (
          <div className="brd-inline-notice" style={{ marginTop: 12 }}>
            <span>
              {successCard.dispatchMode === "Builtin"
                ? "The execution run has been queued. Open the card to follow its progress."
                : "Waiting for a claimant. The status changes to In progress once a run starts."}
            </span>
          </div>
        )}
      </ModalShell>
    );
  }

  return (
    <ModalShell
      title="New card"
      sub={`Add a card to "${board.name}" and optionally dispatch it right away.`}
      width={600}
      onClose={onClose}
      foot={(
        <div className="mdl-foot">
          <div className="brd-modal-foot-hint">
            {picker.kind === "None" ? "Only creating a card does not start execution" : "Creates the card and one dispatch request"}
          </div>
          <div style={{ display: "flex", gap: 8 }}>
            <button type="button" className="btn" onClick={onClose}>Cancel</button>
            <button
              type="button"
              className="btn"
              onClick={handleCreateOnly}
              disabled={!title.trim() || saving || blocked}
            >
              Create only
            </button>
            <button
              type="button"
              className="btn btn-primary"
              onClick={handleCreateAndDispatch}
              disabled={!title.trim() || saving || blocked || picker.kind === "None" || !picker.ready}
            >
              {saving ? "Submitting…" : "Create & dispatch"}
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
            <span className="wf-form-label">Project</span>
            <Combo
              listboxLabel="Project"
              value={projectId}
              options={projectOptions}
              searchable={projectOptions.length > 6}
              buttonClassName="lt3-combo-btn brd-modal-combo"
              disabled={blocked}
              onChange={(nextProjectId) => {
                setProjectId(nextProjectId);
                const nextEffectiveProjectId = nextProjectId || board.projectId || "";
                if (nextEffectiveProjectId && repositoryId) {
                  const match = (reposQuery.data ?? []).find((r) => r.id === repositoryId);
                  if (match && !(match.projects ?? []).some((p) => p.id === nextEffectiveProjectId)) {
                    setRepositoryId("");
                  }
                }
              }}
            />
          </div>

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
            <span className="wf-form-label">Card owner</span>
            <Combo
              listboxLabel="Card owner"
              value={assigneeUserId}
              options={memberOptions}
              searchable={memberOptions.length > 6}
              buttonClassName="lt3-combo-btn brd-modal-combo"
              disabled={blocked}
              onChange={setAssigneeUserId}
            />
            <span className="wf-form-help">
              Setting an owner alone does not start a task. Choose who executes this card to dispatch.
            </span>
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

        <div className="brd-modal-section-head">Dispatch</div>
        <ExecutorFields
          picker={picker}
          includeNone
          disabled={blocked || saving}
          clearError={() => setError(null)}
          teamSlug={teamSlug}
          repositoryId={repositoryId || null}
          labels={labels}
        />

        {picker.kind !== "None" && (
          <>
            <div className="wf-form-row">
              <span className="wf-form-label">Dispatch timeout</span>
              <Combo
                ariaLabel="Dispatch timeout"
                listboxLabel="Dispatch timeout"
                value={timeoutValue}
                options={timeoutOptions}
                buttonClassName="lt3-combo-btn brd-modal-combo"
                disabled={blocked || saving}
                onChange={(v) => {
                  setTimeoutValue(v);
                  setError(null);
                }}
              />
              <span className="wf-form-help">
                If unclaimed when the window expires, the card stays in Pending dispatch and is marked Dispatch expired for re-dispatch.
              </span>
            </div>

            <div className="wf-form-row">
              <label className="wf-form-label" htmlFor="create-dispatch-acceptance">Acceptance criteria</label>
              <textarea
                id="create-dispatch-acceptance"
                rows={3}
                maxLength={MAX_ACCEPTANCE_CRITERIA_LENGTH}
                className="wf-form-textarea brd-modal-textarea"
                value={acceptanceCriteria}
                placeholder="Optional acceptance criteria or verification checklist for the agent"
                disabled={blocked || saving}
                onChange={(e) => {
                  setAcceptanceCriteria(e.target.value);
                  setError(null);
                }}
              />
            </div>
          </>
        )}
      </div>
    </ModalShell>
  );
}

export function EditBoardCardModal({
  card,
  onClose,
  onSaved,
}: {
  card: BoardCardDto;
  onClose: () => void;
  onSaved?: (card: BoardCardDto) => void;
}) {
  const { updateCard } = useBoardMutations();
  const projectsQuery = useProjects();
  const reposQuery = useRepositories();
  const modalGuard = useModalInstanceGuard(card.teamId + ":" + card.id);

  const [title, setTitle] = useState(card.title);
  const [descriptionMd, setDescriptionMd] = useState(card.descriptionMd);
  const [labels, setLabels] = useState<string[]>(card.labels);
  const [labelDraft, setLabelDraft] = useState("");
  const [projectId, setProjectId] = useState(card.projectId ?? "");
  const [repositoryId, setRepositoryId] = useState(card.repositoryId ?? "");
  const [prUrl, setPrUrl] = useState(card.prUrl ?? "");
  const [error, setError] = useState<string | null>(null);
  const submittingRef = useRef(false);

  const projectOptions = useMemo<Option[]>(() => {
    const projects = [...(projectsQuery.data ?? [])].sort((a, b) => a.name.localeCompare(b.name));
    return [
      { value: "", label: "No project" },
      ...projects.map((p) => ({ value: p.id, label: p.name, desc: p.slug })),
    ];
  }, [projectsQuery.data]);

  const repoOptions = useMemo<Option[]>(() => {
    const allRepos = reposQuery.data ?? [];
    const filtered = projectId
      ? allRepos.filter((r) => (r.projects ?? []).some((p) => p.id === projectId))
      : allRepos;
    const repos = [...filtered].sort((a, b) => a.fullPath.localeCompare(b.fullPath));
    return [
      { value: "", label: "No repository" },
      ...repos.map((r) => ({ value: r.id, label: r.fullPath, desc: r.defaultBranch })),
    ];
  }, [reposQuery.data, projectId]);

  const blocked = Boolean(
    card.archivedAt || card.activeLeaseId || card.currentAgentRunId || card.currentExecutionRequestId,
  );
  const saving = updateCard.isPending;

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

  function removeLabel(label: string) {
    setLabels((prev) => prev.filter((item) => item !== label));
    setError(null);
  }

  async function handleSubmit() {
    if (blocked || saving || submittingRef.current) return;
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
    const trimmedPrUrl = prUrl.trim();
    if (trimmedPrUrl) {
      let valid: boolean;
      try {
        const parsed = new URL(trimmedPrUrl);
        valid = parsed.protocol === "http:" || parsed.protocol === "https:";
      } catch {
        valid = false;
      }
      if (!valid) {
        setError("PR URL must be an absolute http(s) URL.");
        return;
      }
    }

    const input: UpdateBoardCardInput = {
      title: trimmedTitle,
      descriptionMd,
      labels: finalLabels,
      ...((projectId || null) !== (card.projectId ?? null) ? { projectId: projectId || null } : {}),
      repositoryId: repositoryId || null,
      prUrl: trimmedPrUrl || null,
    };
    const reqGen = modalGuard.capture();
    submittingRef.current = true;
    try {
      const updated = await updateCard.mutateAsync({ cardId: card.id, input });
      if (!modalGuard.isCurrent(reqGen)) return;
      onSaved?.(updated);
      onClose();
    } catch (e) {
      if (!modalGuard.isCurrent(reqGen)) return;
      setError(e instanceof ApiError ? e.message : "Couldn't update card.");
    } finally {
      if (modalGuard.isCurrent(reqGen)) submittingRef.current = false;
    }
  }

  return (
    <ModalShell
      title={`Edit card #${card.cardNumber}`}
      sub="Update title, description, labels, repository or PR link. Cards with an active dispatch, run, or lease cannot be edited."
      width={560}
      closeDisabled={saving}
      onClose={onClose}
      foot={(
        <div className="mdl-foot">
          <div />
          <div style={{ display: "flex", gap: 8 }}>
            <button type="button" className="btn" disabled={saving} onClick={() => { if (!saving) onClose(); }}>
              Cancel
            </button>
            <button type="button" className="btn btn-primary" onClick={handleSubmit} disabled={!title.trim() || saving || blocked}>
              {saving ? "Saving…" : "Save changes"}
            </button>
          </div>
        </div>
      )}
    >
      {blocked && (
        <div className="cn-banner cn-banner-err" role="alert" style={{ marginBottom: 12 }}>
          <div className="cn-banner-h">Card cannot be edited</div>
          <div className="cn-banner-p">
            {card.archivedAt
              ? "Archived cards cannot be modified."
              : "Cards with an active dispatch, run, or lease cannot be modified. Close or finish the active work first."}
          </div>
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
          <label className="wf-form-label" htmlFor="edit-card-title">Title<span className="wf-form-required">*</span></label>
          <input
            id="edit-card-title"
            className="wf-form-input brd-modal-input"
            value={title}
            maxLength={MAX_CARD_TITLE_LEN}
            onChange={(e) => setTitle(e.target.value)}
            disabled={blocked || saving}
          />
        </div>
        <div className="wf-form-row">
          <label className="wf-form-label" htmlFor="edit-card-desc">Description</label>
          <textarea
            id="edit-card-desc"
            rows={4}
            className="wf-form-textarea brd-modal-textarea"
            value={descriptionMd}
            maxLength={MAX_CARD_DESC_LEN}
            onChange={(e) => setDescriptionMd(e.target.value)}
            disabled={blocked || saving}
          />
        </div>
        <div className="wf-form-row">
          <label className="wf-form-label" htmlFor="edit-card-labels">Labels</label>
          <div className="brd-label-editor" data-disabled={blocked || saving || undefined}>
            {labels.map((label) => (
              <span key={label} className="brd-label-chip">
                <span>{label}</span>
                <button
                  type="button"
                  className="brd-label-chip-x"
                  onClick={() => removeLabel(label)}
                  disabled={blocked || saving}
                  aria-label={`Remove label ${label}`}
                >
                  <Ic.X size={10} />
                </button>
              </span>
            ))}
            <input
              id="edit-card-labels"
              className="brd-label-editor-input"
              value={labelDraft}
              onChange={(e) => {
                const raw = e.target.value;
                if (raw.includes(",")) commitLabelDraft(raw);
                else setLabelDraft(raw);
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
              disabled={blocked || saving || labels.length >= MAX_LABELS_PER_CARD}
            />
          </div>
        </div>
        <div className="wf-form-row">
          <span className="wf-form-label">Project</span>
          <Combo
            listboxLabel="Project"
            value={projectId}
            options={projectOptions}
            searchable={projectOptions.length > 6}
            buttonClassName="lt3-combo-btn brd-modal-combo"
            disabled={blocked || saving}
            onChange={(nextProjectId) => {
              setProjectId(nextProjectId);
              if (nextProjectId && repositoryId) {
                const match = (reposQuery.data ?? []).find((r) => r.id === repositoryId);
                if (match && !(match.projects ?? []).some((p) => p.id === nextProjectId)) {
                  setRepositoryId("");
                }
              }
            }}
          />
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
              disabled={blocked || saving}
              onChange={setRepositoryId}
            />
            <span className="wf-form-help">
              Repository or PR changes apply to the next dispatch; earlier dispatch snapshots and timeline history stay traceable.
            </span>
          </div>
          <div className="wf-form-row">
            <label className="wf-form-label" htmlFor="edit-card-pr-url">PR URL</label>
            <input
              id="edit-card-pr-url"
              className="wf-form-input brd-modal-input"
              value={prUrl}
              maxLength={2048}
              placeholder="https://…"
              onChange={(e) => setPrUrl(e.target.value)}
              disabled={blocked || saving}
            />
          </div>
        </div>
      </div>
    </ModalShell>
  );
}

export function ArchiveBoardCardModal({
  card,
  onClose,
  onArchived,
}: {
  card: BoardCardDto;
  onClose: () => void;
  onArchived?: (card: BoardCardDto) => void;
}) {
  const { archiveCard } = useBoardMutations();
  const modalGuard = useModalInstanceGuard(card.teamId + ":" + card.id);
  const [reason, setReason] = useState("");
  const [error, setError] = useState<string | null>(null);
  const submittingRef = useRef(false);

  const activeRun = Boolean(card.currentAgentRunId);
  const activeLease = Boolean(card.activeLeaseId);
  const openDispatch = Boolean(card.currentExecutionRequestId);
  const blocked = Boolean(card.archivedAt || activeRun);
  const saving = archiveCard.isPending;

  async function handleSubmit() {
    if (blocked || saving || submittingRef.current) return;
    setError(null);
    const trimmed = reason.trim();
    if (trimmed.length > MAX_ARCHIVE_REASON_LENGTH) {
      setError(`Archive reason must be ${MAX_ARCHIVE_REASON_LENGTH.toLocaleString()} characters or fewer.`);
      return;
    }
    const reqGen = modalGuard.capture();
    submittingRef.current = true;
    try {
      const archived = await archiveCard.mutateAsync({
        cardId: card.id,
        input: { reason: trimmed || null },
      });
      if (!modalGuard.isCurrent(reqGen)) return;
      onArchived?.(archived);
      onClose();
    } catch (e) {
      if (!modalGuard.isCurrent(reqGen)) return;
      setError(e instanceof ApiError ? e.message : "Couldn't archive card.");
    } finally {
      if (modalGuard.isCurrent(reqGen)) submittingRef.current = false;
    }
  }

  return (
    <ModalShell
      title={`Archive card #${card.cardNumber}`}
      sub={card.title}
      width={500}
      closeDisabled={saving}
      onClose={onClose}
      foot={(
        <div className="mdl-foot">
          <div />
          <div style={{ display: "flex", gap: 8 }}>
            <button type="button" className="btn" disabled={saving} onClick={() => { if (!saving) onClose(); }}>
              Cancel
            </button>
            <button type="button" className="btn btn-danger" onClick={handleSubmit} disabled={saving || blocked}>
              {saving ? "Archiving…" : "Archive card"}
            </button>
          </div>
        </div>
      )}
    >
      {activeRun && (
        <div className="cn-banner cn-banner-err" role="alert" style={{ marginBottom: 12 }}>
          <div className="cn-banner-h">Card has an active agent run</div>
          <div className="cn-banner-p">
            Cancel the run and wait for it to settle before archiving this card.
          </div>
        </div>
      )}
      {error && (
        <div className="cn-banner cn-banner-err" role="alert" style={{ marginBottom: 12 }}>
          <div className="cn-banner-h">Error</div>
          <div className="cn-banner-p">{error}</div>
        </div>
      )}
      <div className="wf-form brd-modal-form">
        <div className="brd-meta-grid" style={{ marginBottom: 12 }}>
          <div className="brd-meta-item">
            <span className="brd-meta-label">Card</span>
            <span className="brd-meta-val">Card #{card.cardNumber} · {card.title}</span>
          </div>
          <div className="brd-meta-item">
            <span className="brd-meta-label">Status</span>
            <span className="brd-meta-val">{card.status}</span>
          </div>
          <div className="brd-meta-item">
            <span className="brd-meta-label">Card owner</span>
            <span className="brd-meta-val">{card.assigneeUserName ?? card.assigneeUserId ?? "—"}</span>
          </div>
          <div className="brd-meta-item">
            <span className="brd-meta-label">Executor</span>
            <span className="brd-meta-val">{resolveDispatchTargetLabel(card) ?? "—"}</span>
          </div>
        </div>
        <div className="brd-inline-notice" data-tone="warn">
          <span>
            Archiving hides this card from active board columns. Archived cards cannot be claimed or edited, and the
            full timeline is preserved.
          </span>
        </div>
        {activeLease && (
          <div className="brd-inline-notice" data-tone="warn">
            <span>The active legacy lease will be revoked immediately.</span>
          </div>
        )}
        {openDispatch && !activeRun && (
          <div className="brd-inline-notice" data-tone="warn">
            <span>The unclaimed WP5 dispatch will be closed.</span>
          </div>
        )}
        <div className="wf-form-row">
          <label className="wf-form-label" htmlFor="archive-card-reason">Reason (optional)</label>
          <input
            id="archive-card-reason"
            className="wf-form-input brd-modal-input"
            maxLength={MAX_ARCHIVE_REASON_LENGTH}
            value={reason}
            placeholder="Optional note for the archived timeline"
            onChange={(e) => setReason(e.target.value)}
            disabled={saving || blocked}
          />
        </div>
      </div>
    </ModalShell>
  );
}
