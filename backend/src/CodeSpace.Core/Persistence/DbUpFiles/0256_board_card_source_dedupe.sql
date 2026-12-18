-- 0256_board_card_source_dedupe.sql
--
-- board.create_card is idempotent per external source: BoardService returns the existing card(s) when a card with the
-- same (board, source_type, source_id, label set) already exists, so a retried node, a rerun or a re-delivered webhook
-- does not create duplicates. That check is read-then-insert, so two concurrent creates for the same source could both
-- pass it; this partial unique index is the backstop -- the loser hits 23505 and BoardService returns the winner's
-- cards instead.
--
-- Keyed per label set so a split-by-label create (one card per label, same source) is still allowed. Soft-deleted
-- cards are excluded so a deleted card can be recreated. The AI Board has not shipped before this script, so there is
-- no pre-existing duplicate data to reconcile.

CREATE UNIQUE INDEX IF NOT EXISTS ux_board_card_source_labels
    ON board_card (team_id, board_id, COALESCE(source_type, ''), source_id, labels_jsonb)
    WHERE source_id IS NOT NULL AND deleted_date IS NULL;
