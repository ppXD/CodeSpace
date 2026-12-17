import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";

import type { BoardGroupSummary, BoardSummary } from "@/api/boards";

const {
  createBoardMutate,
  updateBoardMutate,
  deleteBoardMutate,
  updateGroupMutate,
  deleteGroupMutate,
  confirmMock,
} = vi.hoisted(() => ({
  createBoardMutate: vi.fn(),
  updateBoardMutate: vi.fn(),
  deleteBoardMutate: vi.fn(),
  updateGroupMutate: vi.fn(),
  deleteGroupMutate: vi.fn(),
  confirmMock: vi.fn(),
}));

vi.mock("@/hooks/use-boards", () => ({
  useBoardMutations: () => ({
    createGroup: { mutateAsync: vi.fn(), isPending: false },
    updateGroup: { mutateAsync: updateGroupMutate, isPending: false },
    deleteGroup: { mutateAsync: deleteGroupMutate, isPending: false },
    createBoard: { mutateAsync: createBoardMutate, isPending: false },
    updateBoard: { mutateAsync: updateBoardMutate, isPending: false },
    deleteBoard: { mutateAsync: deleteBoardMutate, isPending: false },
  }),
}));

vi.mock("@/components/dialog", () => ({
  useConfirm: () => confirmMock,
}));

import { BoardGroupModal, BoardModal } from "./BoardModals";

const sampleBoard: BoardSummary = {
  id: "board-1",
  teamId: "team-1",
  groupId: "group-1",
  groupSlug: "eng",
  groupName: "Engineering",
  slug: "backend",
  name: "Backend",
  description: null,
  defaultCompletionPolicy: "ExternalConfirm",
  defaultLeaseTtlSeconds: 1800,
  sortOrder: 0,
  cardCount: 2,
  createdDate: "2026-12-14T00:00:00Z",
};

const sampleGroup: BoardGroupSummary = {
  id: "group-1",
  teamId: "team-1",
  slug: "eng",
  name: "Engineering",
  description: null,
  sortOrder: 0,
  boardCount: 1,
  pendingDispatchCount: 1,
  inProgressCount: 0,
  pendingReviewCount: 0,
  doneCount: 0,
  createdDate: "2026-12-14T00:00:00Z",
};

describe("BoardModals — validation and accurate copy", () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  it("blocks invalid lease timeout inputs with an inline error instead of silently defaulting", async () => {
    render(<BoardModal mode="create" groupId="group-1" onClose={vi.fn()} />);

    fireEvent.change(screen.getByLabelText(/Board name/i), { target: { value: "QA" } });

    for (const invalid of ["", "0", "-5", "1441", "12.5"]) {
      fireEvent.change(screen.getByLabelText(/Default lease timeout/i), { target: { value: invalid } });
      fireEvent.click(screen.getByRole("button", { name: "Create board" }));
      expect(await screen.findByText(/whole number between 1 and 1440 minutes/i)).toBeTruthy();
      expect(createBoardMutate).not.toHaveBeenCalled();
    }
  });

  it("submits exact ttlSeconds for valid integer lease minutes", async () => {
    const onClose = vi.fn();
    createBoardMutate.mockResolvedValue({ ...sampleBoard, defaultLeaseTtlSeconds: 2700 });

    render(<BoardModal mode="create" groupId="group-1" onClose={onClose} />);
    fireEvent.change(screen.getByLabelText(/Board name/i), { target: { value: "QA" } });
    fireEvent.change(screen.getByLabelText(/Default lease timeout/i), { target: { value: "45" } });
    fireEvent.click(screen.getByRole("button", { name: "Create board" }));

    await waitFor(() => {
      expect(createBoardMutate).toHaveBeenCalledWith({
        groupId: "group-1",
        input: {
          name: "QA",
          description: null,
          defaultCompletionPolicy: "ExternalConfirm",
          defaultLeaseTtlSeconds: 2700,
        },
      });
    });
    expect(onClose).toHaveBeenCalled();
  });

  it("uses accurate ExternalConfirm copy (no manual confirmation claim) and warns about lease revocation on delete", async () => {
    confirmMock.mockResolvedValue(false);

    const { unmount } = render(<BoardModal mode="edit" groupId="group-1" board={sampleBoard} onClose={vi.fn()} />);
    expect(screen.getByText(/completed via workflow confirmation/i)).toBeTruthy();
    expect(screen.queryByText(/manual confirmation/i)).toBeNull();

    fireEvent.click(screen.getByRole("button", { name: /Delete board/i }));
    await waitFor(() => {
      expect(confirmMock).toHaveBeenCalledWith(expect.objectContaining({
        message: expect.stringMatching(/active agent leases will be revoked immediately/i),
      }));
    });
    unmount();

    confirmMock.mockClear();
    render(<BoardGroupModal mode="edit" group={sampleGroup} onClose={vi.fn()} />);
    fireEvent.click(screen.getByRole("button", { name: /Delete group/i }));
    await waitFor(() => {
      expect(confirmMock).toHaveBeenCalledWith(expect.objectContaining({
        message: expect.stringMatching(/active agent leases will be revoked immediately/i),
      }));
    });
  });

  it("preserves exact second-precision TTL and omits untouched fields when editing only name across boundary values", async () => {
    for (const ttl of [60, 61, 89, 90, 119, 86400]) {
      vi.clearAllMocks();
      const onClose = vi.fn();
      const board: BoardSummary = { ...sampleBoard, defaultLeaseTtlSeconds: ttl };
      updateBoardMutate.mockResolvedValue({ ...board, name: `Renamed ${ttl}` });

      const { unmount } = render(<BoardModal mode="edit" groupId="group-1" board={board} onClose={onClose} />);
      fireEvent.change(screen.getByLabelText(/Board name/i), { target: { value: `Renamed ${ttl}` } });
      fireEvent.click(screen.getByRole("button", { name: "Save" }));

      await waitFor(() => {
        expect(updateBoardMutate).toHaveBeenCalledWith({
          boardId: "board-1",
          input: {
            name: `Renamed ${ttl}`,
          },
        });
      });
      expect(onClose).toHaveBeenCalled();
      unmount();
    }
  });

  it("sends only modified fields (omitting stale policy/description) and distinguishes explicit description clear", async () => {
    const onClose = vi.fn();
    const board: BoardSummary = {
      ...sampleBoard,
      name: "Backend",
      description: "Existing description",
      defaultCompletionPolicy: "ExternalConfirm",
    };
    updateBoardMutate.mockResolvedValue({ ...board, name: "Backend v2" });

    // 1. User opens modal, teammates switch policy to OnDelivery while modal is open, user only renames ->
    //    untouched policy syncs visually and submit sends ONLY { name }, never reverting policy or description!
    const { rerender, unmount } = render(<BoardModal mode="edit" groupId="group-1" board={board} onClose={onClose} />);
    fireEvent.change(screen.getByLabelText(/Board name/i), { target: { value: "Backend v2" } });
    rerender(<BoardModal mode="edit" groupId="group-1" board={{ ...board, defaultCompletionPolicy: "OnDelivery" }} onClose={onClose} />);
    expect(screen.getByText(/completes the card immediately/i)).toBeTruthy();

    fireEvent.click(screen.getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(updateBoardMutate).toHaveBeenCalledWith({
        boardId: "board-1",
        input: { name: "Backend v2" },
      });
    });
    expect("defaultCompletionPolicy" in updateBoardMutate.mock.calls[0][0].input).toBe(false);
    expect("description" in updateBoardMutate.mock.calls[0][0].input).toBe(false);
    unmount();

    // 2. Explicitly clearing description sends { description: null } while omitting untouched name/policy.
    vi.clearAllMocks();
    updateBoardMutate.mockResolvedValue({ ...board, description: null });
    render(<BoardModal mode="edit" groupId="group-1" board={board} onClose={onClose} />);
    fireEvent.change(screen.getByLabelText(/Description/i), { target: { value: "   " } });
    fireEvent.click(screen.getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(updateBoardMutate).toHaveBeenCalledWith({
        boardId: "board-1",
        input: { description: null },
      });
    });
    expect("name" in updateBoardMutate.mock.calls[0][0].input).toBe(false);
  });

  it("allows editing TTL directly in seconds and validates 60..86400 second bounds", async () => {
    const onClose = vi.fn();
    const board90: BoardSummary = { ...sampleBoard, defaultLeaseTtlSeconds: 90 };
    updateBoardMutate.mockResolvedValue({ ...board90, defaultLeaseTtlSeconds: 75 });

    render(<BoardModal mode="edit" groupId="group-1" board={board90} onClose={onClose} />);
    const ttlInput = screen.getByLabelText(/Default lease timeout/i) as HTMLInputElement;
    const unitTrigger = screen.getByRole("button", { name: /Lease timeout unit/i });
    expect(unitTrigger).toHaveTextContent("seconds");
    expect(ttlInput.value).toBe("90");

    for (const invalid of ["", "59", "0", "-5", "86401", "90.5"]) {
      fireEvent.change(ttlInput, { target: { value: invalid } });
      fireEvent.click(screen.getByRole("button", { name: "Save" }));
      expect(await screen.findByText(/whole number between 60 and 86400 seconds/i)).toBeTruthy();
      expect(updateBoardMutate).not.toHaveBeenCalled();
    }

    fireEvent.change(ttlInput, { target: { value: "75" } });
    fireEvent.click(screen.getByRole("button", { name: "Save" }));

    await waitFor(() => {
      expect(updateBoardMutate).toHaveBeenCalledWith({
        boardId: "board-1",
        input: expect.objectContaining({ defaultLeaseTtlSeconds: 75 }),
      });
    });
    expect(onClose).toHaveBeenCalled();
  });

  it("switches from minutes to seconds cleanly without rounding", async () => {
    const onClose = vi.fn();
    createBoardMutate.mockResolvedValue({ ...sampleBoard, defaultLeaseTtlSeconds: 95 });

    render(<BoardModal mode="create" groupId="group-1" onClose={onClose} />);
    fireEvent.change(screen.getByLabelText(/Board name/i), { target: { value: "Fast" } });
    fireEvent.click(screen.getByRole("button", { name: /Lease timeout unit/i }));
    fireEvent.click(screen.getByRole("option", { name: "seconds" }));
    expect((screen.getByLabelText(/Default lease timeout/i) as HTMLInputElement).value).toBe("1800");

    fireEvent.change(screen.getByLabelText(/Default lease timeout/i), { target: { value: "95" } });
    fireEvent.click(screen.getByRole("button", { name: "Create board" }));

    await waitFor(() => {
      expect(createBoardMutate).toHaveBeenCalledWith({
        groupId: "group-1",
        input: expect.objectContaining({ defaultLeaseTtlSeconds: 95 }),
      });
    });
  });

  it("blocks submit when targetDeleted is set and resets draft if board id changes without remount", async () => {
    const boardA: BoardSummary = { ...sampleBoard, id: "board-a", name: "Board A", defaultLeaseTtlSeconds: 90 };
    const boardB: BoardSummary = { ...sampleBoard, id: "board-b", name: "Board B", defaultLeaseTtlSeconds: 300 };

    const { rerender } = render(<BoardModal mode="edit" groupId="group-1" board={boardA} onClose={vi.fn()} />);
    fireEvent.change(screen.getByLabelText(/Board name/i), { target: { value: "Edited A" } });

    // Target deleted: shows alert and disables Save/Delete and completion policy Combo.
    rerender(<BoardModal mode="edit" groupId="group-1" board={boardA} targetDeleted onClose={vi.fn()} />);
    expect(screen.getByText(/This board no longer exists/i)).toBeTruthy();
    expect((screen.getByRole("button", { name: "Save" }) as HTMLButtonElement).disabled).toBe(true);
    expect((screen.getByRole("button", { name: /Delete board/i }) as HTMLButtonElement).disabled).toBe(true);
    expect((screen.getByRole("button", { name: /External confirm/i }) as HTMLButtonElement).disabled).toBe(true);

    // Even if a caller swaps board prop to boardB without a key, draft resets to boardB instead of leaking A's draft.
    rerender(<BoardModal mode="edit" groupId="group-1" board={boardB} onClose={vi.fn()} />);
    expect((screen.getByLabelText(/Board name/i) as HTMLInputElement).value).toBe("Board B");
    expect(screen.getByRole("button", { name: /Lease timeout unit/i })).toHaveTextContent("minutes");
    expect((screen.getByLabelText(/Default lease timeout/i) as HTMLInputElement).value).toBe("5");
  });

  it("uses custom warm Combo for lease unit (no native select) and Escape closes only the dropdown", () => {
    const onClose = vi.fn();
    render(<BoardModal mode="create" groupId="group-1" onClose={onClose} />);

    expect(document.querySelector("select")).toBeNull();
    const unitTrigger = screen.getByRole("button", { name: /Lease timeout unit/i });
    fireEvent.click(unitTrigger);
    expect(screen.getByRole("listbox", { name: /Lease timeout unit/i })).toBeInTheDocument();

    fireEvent.keyDown(window, { key: "Escape" });
    expect(screen.queryByRole("listbox", { name: /Lease timeout unit/i })).toBeNull();
    expect(document.activeElement).toBe(unitTrigger);
    expect(onClose).not.toHaveBeenCalled();

    fireEvent.keyDown(window, { key: "Escape" });
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it("blocks BoardGroupModal submit when targetDeleted is set, syncs untouched fields, and submits partial patches", async () => {
    const groupA: BoardGroupSummary = { ...sampleGroup, id: "group-a", name: "Group A", description: "Initial group desc" };
    const groupB: BoardGroupSummary = { ...sampleGroup, id: "group-b", name: "Group B" };

    const { rerender, unmount } = render(<BoardGroupModal mode="edit" group={groupA} onClose={vi.fn()} />);
    fireEvent.change(screen.getByLabelText(/Group name/i), { target: { value: "Edited Group A" } });

    // Live update to untouched description syncs while edited name stays intact, and submit sends only { name }.
    rerender(<BoardGroupModal mode="edit" group={{ ...groupA, description: "Updated by teammate" }} onClose={vi.fn()} />);
    expect((screen.getByLabelText(/Description/i) as HTMLInputElement).value).toBe("Updated by teammate");

    updateGroupMutate.mockResolvedValue({ ...groupA, name: "Edited Group A", description: "Updated by teammate" });
    fireEvent.click(screen.getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(updateGroupMutate).toHaveBeenCalledWith({
        groupId: "group-a",
        input: { name: "Edited Group A" },
      });
    });
    expect("description" in updateGroupMutate.mock.calls[0][0].input).toBe(false);

    rerender(<BoardGroupModal mode="edit" group={groupA} targetDeleted onClose={vi.fn()} />);
    expect(screen.getByText(/This board group no longer exists/i)).toBeTruthy();
    expect((screen.getByRole("button", { name: "Save" }) as HTMLButtonElement).disabled).toBe(true);

    rerender(<BoardGroupModal mode="edit" group={groupB} onClose={vi.fn()} />);
    expect((screen.getByLabelText(/Group name/i) as HTMLInputElement).value).toBe("Group B");
    unmount();
  });
});
