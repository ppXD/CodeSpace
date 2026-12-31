-- 0270_agent_concurrency_and_pools.sql
-- Phase 2: per-instance concurrency limit (replacing single-slot unique index)
-- and team AgentPool tables, dispatch mode 'Pool', selector column, and trigger updates.

-- 1. Drop single-slot unique index and replace with a non-unique partial lookup index.
DROP INDEX IF EXISTS ux_agent_run_dispatch_active_instance_slot;

CREATE INDEX IF NOT EXISTS ix_agent_run_dispatch_active_instance
    ON agent_run_dispatch (team_id, agent_instance_id)
    WHERE agent_instance_id IS NOT NULL
      AND lease_generation > 0
      AND dispatch_state IN ('Leased', 'StartGranted', 'Started', 'Uncertain');

-- 2. Extend agent_instance with concurrency limit, dispatch scope, and source origin.
ALTER TABLE agent_instance
    ADD COLUMN IF NOT EXISTS max_concurrent_runs INT NOT NULL DEFAULT 1,
    ADD COLUMN IF NOT EXISTS dispatch_scope VARCHAR(32) NOT NULL DEFAULT 'OwnerAssignedOnly',
    ADD COLUMN IF NOT EXISTS source_origin VARCHAR(32) NOT NULL DEFAULT 'manual';

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conrelid = 'agent_instance'::regclass
          AND conname = 'ck_agent_instance_max_concurrent_runs'
    ) THEN
        ALTER TABLE agent_instance ADD CONSTRAINT ck_agent_instance_max_concurrent_runs
            CHECK (max_concurrent_runs >= 1 AND max_concurrent_runs <= 8);
    END IF;

    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conrelid = 'agent_instance'::regclass
          AND conname = 'ck_agent_instance_dispatch_scope'
    ) THEN
        ALTER TABLE agent_instance ADD CONSTRAINT ck_agent_instance_dispatch_scope
            CHECK (dispatch_scope IN ('OwnerAssignedOnly', 'TeamPool'));
    END IF;

    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conrelid = 'agent_instance'::regclass
          AND conname = 'ck_agent_instance_source_origin'
    ) THEN
        ALTER TABLE agent_instance ADD CONSTRAINT ck_agent_instance_source_origin
            CHECK (source_origin IN ('manual', 'metis_bot', 'cloud'));
    END IF;
END $$;

UPDATE agent_instance
SET source_origin = 'cloud'
WHERE agent_host_type = 'cloud'
  AND source_origin = 'manual';

-- 3. Create agent_pool and agent_pool_member tables.
CREATE TABLE IF NOT EXISTS agent_pool (
    id UUID PRIMARY KEY,
    team_id UUID NOT NULL REFERENCES team(id) ON DELETE RESTRICT,
    name VARCHAR(128) NOT NULL CHECK (btrim(name) <> ''),
    slug VARCHAR(128) NOT NULL CHECK (slug ~ '^[a-z0-9][a-z0-9-]{0,63}$'),
    description VARCHAR(500) NULL CHECK (description IS NULL OR btrim(description) <> ''),
    routing_strategy VARCHAR(32) NOT NULL DEFAULT 'least_busy'
        CHECK (routing_strategy IN ('least_busy')),
    default_selector_jsonb JSONB NOT NULL DEFAULT '{}'::jsonb,
    version BIGINT NOT NULL DEFAULT 1,
    created_date TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    created_by UUID NOT NULL,
    last_modified_date TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    last_modified_by UUID NOT NULL,
    deleted_date TIMESTAMPTZ NULL,
    CONSTRAINT ak_agent_pool_team_id UNIQUE (team_id, id)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_pool_team_slug
    ON agent_pool (team_id, slug)
    WHERE deleted_date IS NULL;

CREATE INDEX IF NOT EXISTS ix_agent_pool_team_active
    ON agent_pool (team_id)
    WHERE deleted_date IS NULL;

CREATE TABLE IF NOT EXISTS agent_pool_member (
    team_id UUID NOT NULL,
    pool_id UUID NOT NULL,
    agent_instance_id UUID NOT NULL,
    weight INT NOT NULL DEFAULT 100 CHECK (weight >= 1 AND weight <= 1000),
    added_by UUID NOT NULL,
    created_date TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (pool_id, agent_instance_id),
    FOREIGN KEY (team_id, pool_id) REFERENCES agent_pool(team_id, id) ON DELETE CASCADE,
    FOREIGN KEY (team_id, agent_instance_id) REFERENCES agent_instance(team_id, id) ON DELETE CASCADE
);

CREATE INDEX IF NOT EXISTS ix_agent_pool_member_instance
    ON agent_pool_member (team_id, agent_instance_id);

-- 4. Extend agent_dispatch_board_assignment to support Pool mode and dispatch selector.
ALTER TABLE agent_dispatch_board_assignment
    ADD COLUMN IF NOT EXISTS target_agent_pool_id UUID NULL,
    ADD COLUMN IF NOT EXISTS dispatch_selector_jsonb JSONB NULL;

DO $$
DECLARE
    constraint_row RECORD;
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conrelid = 'agent_dispatch_board_assignment'::regclass
          AND conname = 'fk_agent_dispatch_board_pool'
    ) THEN
        ALTER TABLE agent_dispatch_board_assignment
            ADD CONSTRAINT fk_agent_dispatch_board_pool
            FOREIGN KEY (team_id, target_agent_pool_id)
            REFERENCES agent_pool(team_id, id)
            ON DELETE RESTRICT;
    END IF;

    -- Remove legacy inline CHECK constraint on dispatch_mode (auto-named by PostgreSQL in 0266).
    FOR constraint_row IN
        SELECT conname
        FROM pg_constraint
        WHERE conrelid = 'agent_dispatch_board_assignment'::regclass
          AND contype = 'c'
          AND conname NOT IN ('ck_agent_dispatch_board_mode', 'ck_agent_dispatch_board_target')
          AND pg_get_constraintdef(oid) LIKE '%dispatch_mode%'
          AND pg_get_constraintdef(oid) LIKE '%Member%'
    LOOP
        EXECUTE format(
            'ALTER TABLE agent_dispatch_board_assignment DROP CONSTRAINT %I',
            constraint_row.conname);
    END LOOP;

    ALTER TABLE agent_dispatch_board_assignment
        DROP CONSTRAINT IF EXISTS ck_agent_dispatch_board_mode;
    ALTER TABLE agent_dispatch_board_assignment
        ADD CONSTRAINT ck_agent_dispatch_board_mode
        CHECK (dispatch_mode IN ('Member', 'Instance', 'Builtin', 'Pool'));

    ALTER TABLE agent_dispatch_board_assignment
        DROP CONSTRAINT IF EXISTS ck_agent_dispatch_board_target;
    ALTER TABLE agent_dispatch_board_assignment
        ADD CONSTRAINT ck_agent_dispatch_board_target
        CHECK (
            (dispatch_mode = 'Member'
                AND target_agent_instance_id IS NULL
                AND target_agent_pool_id IS NULL
                AND target_assignee_user_id IS NOT NULL)
            OR (dispatch_mode = 'Instance'
                AND target_agent_instance_id IS NOT NULL
                AND target_agent_pool_id IS NULL)
            OR (dispatch_mode = 'Builtin'
                AND target_agent_instance_id IS NULL
                AND target_agent_pool_id IS NULL
                AND target_assignee_user_id IS NULL)
            OR (dispatch_mode = 'Pool'
                AND target_agent_pool_id IS NOT NULL
                AND target_assignee_user_id IS NULL
                AND target_agent_instance_id IS NULL)
        );
END $$;

CREATE INDEX IF NOT EXISTS ix_agent_dispatch_board_assignment_pool
    ON agent_dispatch_board_assignment (team_id, target_agent_pool_id)
    WHERE closed_at IS NULL
      AND current_agent_run_id IS NULL
      AND target_agent_pool_id IS NOT NULL;

-- 5. Update wp5_install_board_dispatch() before checking board_card so late board
-- deployment via ensure_board_dispatch.sql installs the identical Pool-aware schema
-- and triggers, then invoke it immediately for databases where board_card exists.
CREATE OR REPLACE FUNCTION wp5_install_board_dispatch()
RETURNS void AS $wp5$
BEGIN
    IF to_regclass('board_card') IS NULL THEN
        RETURN;
    END IF;

    ALTER TABLE board_card
        ADD COLUMN IF NOT EXISTS dispatch_managed BOOLEAN NOT NULL DEFAULT FALSE,
        ADD COLUMN IF NOT EXISTS current_execution_request_id UUID,
        ADD COLUMN IF NOT EXISTS assignment_revision BIGINT NOT NULL DEFAULT 0,
        ADD COLUMN IF NOT EXISTS dispatch_mode VARCHAR(32),
        ADD COLUMN IF NOT EXISTS target_assignee_user_id UUID,
        ADD COLUMN IF NOT EXISTS target_agent_instance_id UUID,
        ADD COLUMN IF NOT EXISTS target_agent_pool_id UUID NULL,
        ADD COLUMN IF NOT EXISTS dispatch_selector_jsonb JSONB NULL,
        ADD COLUMN IF NOT EXISTS dispatch_deadline_at TIMESTAMPTZ,
        ADD COLUMN IF NOT EXISTS dispatch_commit_sha VARCHAR(128),
        ADD COLUMN IF NOT EXISTS dispatch_acceptance_criteria TEXT,
        ADD COLUMN IF NOT EXISTS current_agent_run_id UUID,
        ADD COLUMN IF NOT EXISTS dispatch_closed_at TIMESTAMPTZ,
        ADD COLUMN IF NOT EXISTS dispatch_closed_reason VARCHAR(64);

    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'board_card'::regclass
                   AND conname = 'ck_board_card_dispatch_revision') THEN
        ALTER TABLE board_card ADD CONSTRAINT ck_board_card_dispatch_revision
            CHECK (assignment_revision >= 0);
    END IF;

    ALTER TABLE board_card DROP CONSTRAINT IF EXISTS ck_board_card_dispatch_mode;
    ALTER TABLE board_card ADD CONSTRAINT ck_board_card_dispatch_mode
        CHECK (dispatch_mode IS NULL OR dispatch_mode IN ('Member', 'Instance', 'Builtin', 'Pool'));

    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'board_card'::regclass
                   AND conname = 'ck_board_card_dispatch_lease_exclusive') THEN
        ALTER TABLE board_card ADD CONSTRAINT ck_board_card_dispatch_lease_exclusive
            CHECK (
                active_lease_id IS NULL
                OR (
                    NOT dispatch_managed
                    AND current_execution_request_id IS NULL
                    AND current_agent_run_id IS NULL
                )
            );
    END IF;

    CREATE UNIQUE INDEX IF NOT EXISTS ux_board_card_current_dispatch_request
        ON board_card (current_execution_request_id)
        WHERE current_execution_request_id IS NOT NULL;

    CREATE OR REPLACE FUNCTION board_card_dispatch_guard()
    RETURNS trigger AS $$
    BEGIN
        IF NEW.active_lease_id IS NOT NULL
           AND (NEW.dispatch_managed
                OR NEW.current_execution_request_id IS NOT NULL
                OR NEW.current_agent_run_id IS NOT NULL) THEN
            RAISE EXCEPTION '看板卡片不能同时持有旧租约与 WP5 派工' USING ERRCODE = '23514';
        END IF;

        IF NEW.dispatch_mode IS DISTINCT FROM 'Pool'
           AND NEW.target_agent_pool_id IS NOT NULL THEN
            RAISE EXCEPTION '非 Pool 模式禁止设置 target_agent_pool_id' USING ERRCODE = '23514';
        END IF;

        IF NEW.current_execution_request_id IS NOT NULL THEN
            IF NOT NEW.dispatch_managed
               OR NEW.assignment_revision <= 0
               OR NEW.dispatch_mode IS NULL
               OR NEW.dispatch_deadline_at IS NULL
               OR NEW.dispatch_mode NOT IN ('Member', 'Instance', 'Builtin', 'Pool')
               OR (NEW.dispatch_mode = 'Member'
                   AND (NEW.target_assignee_user_id IS NULL
                        OR NEW.target_agent_instance_id IS NOT NULL
                        OR NEW.target_agent_pool_id IS NOT NULL))
               OR (NEW.dispatch_mode = 'Instance'
                   AND (NEW.target_agent_instance_id IS NULL
                        OR NEW.target_agent_pool_id IS NOT NULL))
               OR (NEW.dispatch_mode = 'Builtin'
                   AND (NEW.target_assignee_user_id IS NOT NULL
                        OR NEW.target_agent_instance_id IS NOT NULL
                        OR NEW.target_agent_pool_id IS NOT NULL))
               OR (NEW.dispatch_mode = 'Pool'
                   AND (NEW.target_agent_pool_id IS NULL
                        OR NEW.target_assignee_user_id IS NOT NULL
                        OR NEW.target_agent_instance_id IS NOT NULL)) THEN
                RAISE EXCEPTION '看板 WP5 分派字段不完整' USING ERRCODE = '23514';
            END IF;

            INSERT INTO agent_dispatch_request (
                execution_request_id, team_id, source_kind, source_id, board_id, request_fingerprint
            )
            VALUES (
                NEW.current_execution_request_id, NEW.team_id, 'BoardCard', NEW.id, NEW.board_id,
                NULL
            )
            ON CONFLICT (execution_request_id) DO NOTHING;

            IF NOT EXISTS (
                SELECT 1 FROM agent_dispatch_request
                WHERE execution_request_id = NEW.current_execution_request_id
                  AND team_id = NEW.team_id
                  AND source_kind = 'BoardCard'
                  AND source_id = NEW.id
                  AND board_id = NEW.board_id
            ) THEN
                RAISE EXCEPTION '看板请求号 % 已绑定其他来源', NEW.current_execution_request_id
                    USING ERRCODE = '23505';
            END IF;
        END IF;
        RETURN NEW;
    END;
    $$ LANGUAGE plpgsql;

    CREATE OR REPLACE FUNCTION board_card_dispatch_sync()
    RETURNS trigger AS $$
    BEGIN
        IF TG_OP = 'UPDATE'
           AND OLD.current_execution_request_id IS NOT NULL
           AND OLD.current_execution_request_id IS DISTINCT FROM NEW.current_execution_request_id THEN
            UPDATE agent_dispatch_board_assignment
            SET closed_at = COALESCE(NEW.dispatch_closed_at, NOW()),
                close_reason = COALESCE(NEW.dispatch_closed_reason, 'Replaced'),
                updated_at = NOW()
            WHERE execution_request_id = OLD.current_execution_request_id
              AND closed_at IS NULL;
        END IF;

        IF NEW.current_execution_request_id IS NOT NULL
           AND (TG_OP = 'INSERT'
                OR OLD.current_execution_request_id IS DISTINCT FROM NEW.current_execution_request_id) THEN
            INSERT INTO agent_dispatch_board_assignment (
                execution_request_id, team_id, board_id, card_id, assignment_revision, dispatch_mode,
                target_assignee_user_id, target_agent_instance_id, target_agent_pool_id,
                dispatch_selector_jsonb, dispatch_deadline_at, commit_sha, acceptance_criteria,
                current_agent_run_id, created_at, updated_at
            )
            VALUES (
                NEW.current_execution_request_id, NEW.team_id, NEW.board_id, NEW.id,
                NEW.assignment_revision, NEW.dispatch_mode, NEW.target_assignee_user_id,
                NEW.target_agent_instance_id, NEW.target_agent_pool_id,
                NEW.dispatch_selector_jsonb, NEW.dispatch_deadline_at, NEW.dispatch_commit_sha,
                NEW.dispatch_acceptance_criteria, NEW.current_agent_run_id, NOW(), NOW()
            )
            ON CONFLICT (execution_request_id) DO NOTHING;
        END IF;
        RETURN NEW;
    END;
    $$ LANGUAGE plpgsql;

    DROP TRIGGER IF EXISTS trg_board_card_dispatch_guard ON board_card;
    CREATE TRIGGER trg_board_card_dispatch_guard
        BEFORE INSERT OR UPDATE ON board_card
        FOR EACH ROW EXECUTE FUNCTION board_card_dispatch_guard();

    DROP TRIGGER IF EXISTS trg_board_card_dispatch_sync ON board_card;
    CREATE TRIGGER trg_board_card_dispatch_sync
        AFTER INSERT OR UPDATE ON board_card
        FOR EACH ROW EXECUTE FUNCTION board_card_dispatch_sync();
    RETURN;
END;
$wp5$ LANGUAGE plpgsql;

SELECT wp5_install_board_dispatch();
