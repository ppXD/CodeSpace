-- 全局执行请求身份与看板分派投影。
-- 请求号跨 Trial 和 BoardCard 共用；看板投影只引用 B 本地运行表，不依赖 A 的 board_* 表。

CREATE TABLE agent_dispatch_request (
    execution_request_id UUID PRIMARY KEY,
    team_id UUID NOT NULL REFERENCES team(id),
    source_kind VARCHAR(32) NOT NULL CHECK (source_kind IN ('BoardCard', 'Trial')),
    source_id UUID NOT NULL,
    board_id UUID,
    request_fingerprint BYTEA NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT ck_agent_dispatch_request_board
        CHECK (source_kind <> 'BoardCard' OR board_id IS NOT NULL),
    CONSTRAINT ck_agent_dispatch_request_trial
        CHECK (source_kind <> 'Trial' OR board_id IS NULL)
);

CREATE INDEX ix_agent_dispatch_request_source
    ON agent_dispatch_request (team_id, source_kind, source_id, created_at DESC);

ALTER TABLE agent_instance_trial
    ADD COLUMN IF NOT EXISTS request_fingerprint BYTEA;

-- 历史 Trial 待领记录回填为全局请求身份；同号已有其他来源时停止升级，避免静默覆盖。
INSERT INTO agent_dispatch_request (execution_request_id, team_id, source_kind, source_id, created_at)
SELECT execution_request_id, team_id, 'Trial', execution_request_id, created_at
FROM agent_instance_trial
ON CONFLICT (execution_request_id) DO NOTHING;

DO $$
DECLARE
    conflict_count BIGINT;
BEGIN
    SELECT count(*) INTO conflict_count
    FROM agent_instance_trial trial
    JOIN agent_dispatch_request request ON request.execution_request_id = trial.execution_request_id
    WHERE request.team_id <> trial.team_id
       OR request.source_kind <> 'Trial'
       OR request.source_id <> trial.execution_request_id;
    IF conflict_count > 0 THEN
        RAISE EXCEPTION '0266: trial_request_conflicts=%', conflict_count USING ERRCODE = '23505';
    END IF;
END $$;

-- 历史 B 派发同样补登来源；同一请求号已有其他来源时中止升级。
INSERT INTO agent_dispatch_request (execution_request_id, team_id, source_kind, source_id, board_id, created_at)
SELECT DISTINCT ON (execution_request_id)
    execution_request_id, team_id, source_kind, source_id, board_id, created_at
FROM agent_run_dispatch
ORDER BY execution_request_id, created_at, agent_run_id
ON CONFLICT (execution_request_id) DO NOTHING;

DO $$
DECLARE
    conflict_count BIGINT;
BEGIN
    SELECT count(*) INTO conflict_count
    FROM agent_run_dispatch dispatch
    JOIN agent_dispatch_request request ON request.execution_request_id = dispatch.execution_request_id
    WHERE request.team_id <> dispatch.team_id
       OR request.source_kind <> dispatch.source_kind
       OR request.source_id <> dispatch.source_id
       OR request.board_id IS DISTINCT FROM dispatch.board_id;
    IF conflict_count > 0 THEN
        RAISE EXCEPTION '0266: dispatch_request_conflicts=%', conflict_count USING ERRCODE = '23505';
    END IF;
END $$;

-- 看板历史请求按请求号保留完整版本链。
CREATE TABLE agent_dispatch_board_assignment (
    execution_request_id UUID PRIMARY KEY REFERENCES agent_dispatch_request(execution_request_id),
    team_id UUID NOT NULL REFERENCES team(id),
    board_id UUID NOT NULL,
    card_id UUID NOT NULL,
    assignment_revision BIGINT NOT NULL CHECK (assignment_revision > 0),
    dispatch_mode VARCHAR(32) NOT NULL CHECK (dispatch_mode IN ('Member', 'Instance', 'Builtin')),
    target_assignee_user_id UUID REFERENCES app_user(id),
    target_agent_instance_id UUID REFERENCES agent_instance(id),
    dispatch_deadline_at TIMESTAMPTZ NOT NULL,
    commit_sha VARCHAR(128),
    acceptance_criteria TEXT,
    current_agent_run_id UUID REFERENCES agent_run(id),
    closed_at TIMESTAMPTZ,
    close_reason VARCHAR(64),
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    FOREIGN KEY (team_id, current_agent_run_id) REFERENCES agent_run(team_id, id),
    FOREIGN KEY (team_id, target_agent_instance_id) REFERENCES agent_instance(team_id, id),
    CONSTRAINT ak_agent_dispatch_board_revision UNIQUE (team_id, card_id, assignment_revision),
    CONSTRAINT ck_agent_dispatch_board_target CHECK (
        (dispatch_mode = 'Member' AND target_agent_instance_id IS NULL AND target_assignee_user_id IS NOT NULL)
        OR (dispatch_mode = 'Instance' AND target_agent_instance_id IS NOT NULL)
        OR (dispatch_mode = 'Builtin' AND target_agent_instance_id IS NULL AND target_assignee_user_id IS NULL)
    ),
    CONSTRAINT ck_agent_dispatch_board_closed CHECK ((closed_at IS NULL) = (close_reason IS NULL))
);

CREATE UNIQUE INDEX ux_agent_dispatch_board_active_card
    ON agent_dispatch_board_assignment (team_id, card_id)
    WHERE closed_at IS NULL;
CREATE INDEX ix_agent_dispatch_board_pending
    ON agent_dispatch_board_assignment (team_id, dispatch_deadline_at, created_at, card_id)
    WHERE closed_at IS NULL AND current_agent_run_id IS NULL;
CREATE INDEX ix_agent_dispatch_board_instance
    ON agent_dispatch_board_assignment (team_id, target_agent_instance_id, dispatch_deadline_at, card_id)
    WHERE closed_at IS NULL AND target_agent_instance_id IS NOT NULL;

INSERT INTO agent_dispatch_board_assignment (
    execution_request_id, team_id, board_id, card_id, assignment_revision, dispatch_mode,
    target_assignee_user_id, target_agent_instance_id, dispatch_deadline_at, current_agent_run_id,
    closed_at, close_reason, created_at, updated_at
)
SELECT
    dispatch.execution_request_id,
    dispatch.team_id,
    dispatch.board_id,
    dispatch.source_id,
    COALESCE(dispatch.assignment_revision, 1),
    CASE
        WHEN dispatch.agent_host_type = 'builtin' THEN 'Builtin'
        WHEN dispatch.agent_instance_id IS NULL THEN 'Member'
        ELSE 'Instance'
    END,
    CASE WHEN dispatch.agent_host_type = 'builtin' THEN NULL
         ELSE (SELECT instance.owner_user_id FROM agent_instance instance WHERE instance.id = dispatch.agent_instance_id) END,
    dispatch.agent_instance_id,
    dispatch.dispatch_deadline_at,
    CASE WHEN dispatch.dispatch_state <> 'Settled' THEN dispatch.agent_run_id ELSE NULL END,
    CASE WHEN dispatch.dispatch_state = 'Settled' THEN COALESCE(terminal.created_at, dispatch.created_at) ELSE NULL END,
    CASE WHEN dispatch.dispatch_state = 'Settled' THEN COALESCE(terminal.event_kind, 'Settled') ELSE NULL END,
    dispatch.created_at,
    dispatch.created_at
FROM agent_run_dispatch dispatch
LEFT JOIN LATERAL (
    SELECT event.event_kind, event.created_at
    FROM agent_run_dispatch_event event
    WHERE event.agent_run_id = dispatch.agent_run_id
      AND event.event_kind IN ('Delivered', 'Failed', 'Cancelled', 'ReleasedBeforeStart', 'ForceReleased')
    ORDER BY event.event_seq DESC
    LIMIT 1
) terminal ON TRUE
WHERE dispatch.source_kind = 'BoardCard' AND dispatch.board_id IS NOT NULL
ON CONFLICT (execution_request_id) DO NOTHING;

-- 数据库写入检查：请求号全局唯一、来源一致、同源参数与分派版本一致。
CREATE OR REPLACE FUNCTION agent_dispatch_request_guard()
RETURNS trigger AS $$
DECLARE
    registered agent_dispatch_request%ROWTYPE;
BEGIN
    SELECT * INTO registered
    FROM agent_dispatch_request
    WHERE execution_request_id = NEW.execution_request_id
    FOR SHARE;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'agent_dispatch_request 缺少请求号：%', NEW.execution_request_id
            USING ERRCODE = '23503';
    END IF;
    IF registered.team_id <> NEW.team_id
       OR registered.source_kind <> NEW.source_kind
       OR registered.source_id <> NEW.source_id
       OR registered.board_id IS DISTINCT FROM NEW.board_id THEN
        RAISE EXCEPTION '执行请求号 % 已绑定其他来源', NEW.execution_request_id
            USING ERRCODE = '23505';
    END IF;
    IF NEW.source_kind = 'BoardCard'
       AND (NEW.board_id IS NULL OR NEW.assignment_revision IS NULL OR NEW.assignment_revision <= 0) THEN
        RAISE EXCEPTION '看板派发缺少版本或看板' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END;
$$ LANGUAGE plpgsql;

CREATE TRIGGER trg_agent_run_dispatch_request_guard
    BEFORE INSERT OR UPDATE OF execution_request_id, source_kind, source_id, board_id, assignment_revision ON agent_run_dispatch
    FOR EACH ROW EXECUTE FUNCTION agent_dispatch_request_guard();

CREATE OR REPLACE FUNCTION agent_dispatch_board_assignment_guard()
RETURNS trigger AS $$
DECLARE
    registered agent_dispatch_request%ROWTYPE;
BEGIN
    SELECT * INTO registered
    FROM agent_dispatch_request
    WHERE execution_request_id = NEW.execution_request_id
    FOR SHARE;
    IF NOT FOUND THEN
        RAISE EXCEPTION '看板分派缺少请求号：%', NEW.execution_request_id USING ERRCODE = '23503';
    END IF;
    IF registered.team_id <> NEW.team_id
       OR registered.source_kind <> 'BoardCard'
       OR registered.source_id <> NEW.card_id
       OR registered.board_id IS DISTINCT FROM NEW.board_id THEN
        RAISE EXCEPTION '看板分派请求号 % 来源不一致', NEW.execution_request_id USING ERRCODE = '23505';
    END IF;
    IF NEW.assignment_revision <= 0 THEN
        RAISE EXCEPTION '看板分派版本必须为正数' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END;
$$ LANGUAGE plpgsql;

CREATE TRIGGER trg_agent_dispatch_board_assignment_guard
    BEFORE INSERT OR UPDATE OF team_id, board_id, card_id, execution_request_id, assignment_revision
    ON agent_dispatch_board_assignment
    FOR EACH ROW EXECUTE FUNCTION agent_dispatch_board_assignment_guard();

CREATE OR REPLACE FUNCTION agent_instance_trial_request_guard()
RETURNS trigger AS $$
DECLARE
    registered agent_dispatch_request%ROWTYPE;
BEGIN
    IF TG_OP = 'INSERT' THEN
        INSERT INTO agent_dispatch_request (
            execution_request_id, team_id, source_kind, source_id, request_fingerprint
        )
        VALUES (
            NEW.execution_request_id, NEW.team_id, 'Trial', NEW.execution_request_id,
            COALESCE(NEW.request_fingerprint, ''::bytea)
        )
        ON CONFLICT (execution_request_id) DO NOTHING;
        SELECT * INTO registered
        FROM agent_dispatch_request
        WHERE execution_request_id = NEW.execution_request_id;
        IF NOT FOUND
           OR registered.team_id <> NEW.team_id
           OR registered.source_kind <> 'Trial'
           OR registered.source_id <> NEW.execution_request_id THEN
            RAISE EXCEPTION 'Trial 请求号 % 已绑定其他来源', NEW.execution_request_id USING ERRCODE = '23505';
        END IF;
        IF registered.request_fingerprint IS NOT NULL
           AND length(registered.request_fingerprint) > 0
           AND NEW.request_fingerprint IS NOT NULL
           AND length(NEW.request_fingerprint) > 0
           AND registered.request_fingerprint <> NEW.request_fingerprint THEN
            RAISE EXCEPTION 'Trial 请求号 % 的重试参数不一致', NEW.execution_request_id USING ERRCODE = '23505';
        END IF;
        NEW.request_fingerprint := COALESCE(NEW.request_fingerprint, ''::bytea);
        RETURN NEW;
    END IF;

    IF NEW.execution_request_id <> OLD.execution_request_id
       OR NEW.team_id <> OLD.team_id
       OR NEW.agent_instance_id <> OLD.agent_instance_id THEN
        RAISE EXCEPTION 'Trial 请求身份不可修改' USING ERRCODE = '23514';
    END IF;
    NEW.request_fingerprint := COALESCE(NEW.request_fingerprint, OLD.request_fingerprint, ''::bytea);
    RETURN NEW;
END;
$$ LANGUAGE plpgsql;

CREATE TRIGGER trg_agent_instance_trial_request_guard
    BEFORE INSERT OR UPDATE ON agent_instance_trial
    FOR EACH ROW EXECUTE FUNCTION agent_instance_trial_request_guard();

-- 看板表只在 A 组存在时扩展；纯 B 库保持能力不可用，不复制看板模型或迁移。
-- 安装例程保留在库内，供 A 组迟到部署时由 A 独有迁移再次调用，避免生产库永久漏装。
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

    CREATE UNIQUE INDEX IF NOT EXISTS ux_board_card_current_dispatch_request
        ON board_card (current_execution_request_id)
        WHERE current_execution_request_id IS NOT NULL;

    CREATE OR REPLACE FUNCTION board_card_dispatch_guard()
    RETURNS trigger AS $$
    BEGIN
        IF NEW.current_execution_request_id IS NOT NULL THEN
            IF NEW.assignment_revision <= 0
               OR NEW.dispatch_mode IS NULL
               OR NEW.dispatch_deadline_at IS NULL
               OR NEW.dispatch_mode NOT IN ('Member', 'Instance', 'Builtin')
               OR (NEW.dispatch_mode = 'Member' AND NEW.target_assignee_user_id IS NULL)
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
