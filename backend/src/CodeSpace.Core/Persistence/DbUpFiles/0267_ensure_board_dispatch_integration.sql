-- 0267_ensure_board_dispatch_integration.sql
-- 集成补装与互斥加固：
-- 1) 兼容「仅执行端（已记账 0266 但当时 board_card 尚不存在）→ 后续合入 AI 看板」升级路径；
-- 2) 统一 wp5_install_board_dispatch() / board_card_dispatch_guard() 定义，使五条升级路径最终 schema、约束、索引、函数与触发器完全一致；
-- 3) 在数据库层增加旧租约 (active_lease_id) 与 WP5 托管派工 (dispatch_managed / current_execution_request_id / current_agent_run_id) 的强互斥约束。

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
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'board_card'::regclass
                   AND conname = 'ck_board_card_dispatch_mode') THEN
        ALTER TABLE board_card ADD CONSTRAINT ck_board_card_dispatch_mode
            CHECK (dispatch_mode IS NULL OR dispatch_mode IN ('Member', 'Instance', 'Builtin'));
    END IF;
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

        IF NEW.current_execution_request_id IS NOT NULL THEN
            IF NOT NEW.dispatch_managed
               OR NEW.assignment_revision <= 0
               OR NEW.dispatch_mode IS NULL
               OR NEW.dispatch_deadline_at IS NULL
               OR NEW.dispatch_mode NOT IN ('Member', 'Instance', 'Builtin')
               OR (NEW.dispatch_mode = 'Member'
                   AND (NEW.target_assignee_user_id IS NULL OR NEW.target_agent_instance_id IS NOT NULL))
               OR (NEW.dispatch_mode = 'Instance' AND NEW.target_agent_instance_id IS NULL)
               OR (NEW.dispatch_mode = 'Builtin'
                   AND (NEW.target_assignee_user_id IS NOT NULL OR NEW.target_agent_instance_id IS NOT NULL)) THEN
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
                target_assignee_user_id, target_agent_instance_id, dispatch_deadline_at,
                commit_sha, acceptance_criteria, current_agent_run_id, created_at, updated_at
            )
            VALUES (
                NEW.current_execution_request_id, NEW.team_id, NEW.board_id, NEW.id,
                NEW.assignment_revision, NEW.dispatch_mode, NEW.target_assignee_user_id,
                NEW.target_agent_instance_id, NEW.dispatch_deadline_at, NEW.dispatch_commit_sha,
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
