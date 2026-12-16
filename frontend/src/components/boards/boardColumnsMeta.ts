import type { BoardCardStatus } from "@/api/boards";

export const BOARD_COLUMNS: ReadonlyArray<{
  status: BoardCardStatus;
  title: string;
}> = [
  { status: "PendingDispatch", title: "Pending dispatch" },
  { status: "InProgress", title: "In progress" },
  { status: "PendingReview", title: "Pending review" },
  { status: "Done", title: "Done" },
];

export function statusLabel(status: BoardCardStatus): string {
  return BOARD_COLUMNS.find((c) => c.status === status)?.title ?? status;
}
