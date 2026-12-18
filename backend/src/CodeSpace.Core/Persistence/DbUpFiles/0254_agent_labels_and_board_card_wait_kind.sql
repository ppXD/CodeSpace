-- 0254_agent_labels_and_board_card_wait_kind.sql
-- 1) Adds capability labels to agent_definition for AI Board dispatch matching (card.labels ⊆ agent.labels).
-- 2) Widens workflow_run_wait.wait_kind CHECK constraint to admit 'BoardCard' (board.wait_card node)
--    and adds a partial index on pending BoardCard waits keyed by token (card_id).

ALTER TABLE agent_definition
    ADD COLUMN IF NOT EXISTS labels_jsonb JSONB NOT NULL DEFAULT '[]'::jsonb;

ALTER TABLE workflow_run_wait DROP CONSTRAINT IF EXISTS workflow_run_wait_wait_kind_check;

ALTER TABLE workflow_run_wait
    ADD CONSTRAINT workflow_run_wait_wait_kind_check
    CHECK (wait_kind IN (
        'Timer',
        'Approval',
        'Callback',
        'Subworkflow',
        'Action',
        'AgentRun',
        'SupervisorDecision',
        'SupervisorAgentWaits',
        'Decision',
        'SupervisorInfraPark',
        'BoardCard'
    ));

CREATE INDEX IF NOT EXISTS idx_workflow_run_wait_board_card
    ON workflow_run_wait (token)
    WHERE status = 'Pending' AND wait_kind = 'BoardCard';
