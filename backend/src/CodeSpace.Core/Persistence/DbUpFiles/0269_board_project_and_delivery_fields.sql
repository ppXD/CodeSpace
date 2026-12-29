-- 0269_board_project_and_delivery_fields.sql
-- Add optional project association on boards/cards and first-class delivery fields
-- (produced_branch, changed_files_count) on board_card.
-- All new columns are nullable to stay backward-compatible with existing data.

ALTER TABLE board ADD COLUMN IF NOT EXISTS project_id UUID NULL REFERENCES project(id);

ALTER TABLE board_card ADD COLUMN IF NOT EXISTS project_id UUID NULL REFERENCES project(id);
ALTER TABLE board_card ADD COLUMN IF NOT EXISTS produced_branch VARCHAR(512) NULL;
ALTER TABLE board_card ADD COLUMN IF NOT EXISTS changed_files_count INT NULL;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conrelid = 'board_card'::regclass
          AND conname = 'ck_board_card_changed_files_count'
    ) THEN
        ALTER TABLE board_card ADD CONSTRAINT ck_board_card_changed_files_count
            CHECK (changed_files_count IS NULL OR changed_files_count >= 0);
    END IF;
END $$;

CREATE INDEX IF NOT EXISTS idx_board_project
    ON board (team_id, project_id)
    WHERE project_id IS NOT NULL AND deleted_date IS NULL;

CREATE INDEX IF NOT EXISTS idx_board_card_project
    ON board_card (team_id, project_id)
    WHERE project_id IS NOT NULL AND deleted_date IS NULL;
