-- 0259_board_hardening.sql
-- 1) Tighten board_card_lease.agent_name to NOT NULL after 0257 backfilled historical rows.
-- 2) Replace ux_board_card_source_labels B-tree key on raw labels_jsonb with fixed-width
--    md5(labels_jsonb::text) (PostgreSQL IMMUTABLE) so cards with many/Unicode labels never
--    exceed PostgreSQL's 2704-byte B-tree index entry limit (SQLSTATE 54000) while preserving
--    canonical set-equality deduplication.

UPDATE board_card_lease
SET agent_name = client_instance_id
WHERE agent_name IS NULL OR btrim(agent_name) = '';

ALTER TABLE board_card_lease
    ALTER COLUMN agent_name SET NOT NULL;

DROP INDEX IF EXISTS ux_board_card_source_labels;

CREATE UNIQUE INDEX ux_board_card_source_labels
    ON board_card (
        team_id,
        board_id,
        COALESCE(source_type, ''),
        source_id,
        md5(labels_jsonb::text)
    )
    WHERE source_id IS NOT NULL AND deleted_date IS NULL;
