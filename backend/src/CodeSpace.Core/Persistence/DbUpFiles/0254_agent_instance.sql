-- WP2：内置执行端不登记实例；个人设备只对未撤销绑定去重。
CREATE TABLE IF NOT EXISTS agent_instance (
    id UUID PRIMARY KEY,
    team_id UUID NOT NULL REFERENCES team(id),
    owner_user_id UUID REFERENCES app_user(id),
    display_name VARCHAR(128),
    agent_host_type VARCHAR(64) NOT NULL CHECK (agent_host_type IN ('client', 'cloud')),
    os VARCHAR(32) CHECK (os IN ('linux', 'macos', 'windows')),
    harness VARCHAR(64) NOT NULL,
    model VARCHAR(128),
    driver_key TEXT NOT NULL,
    host_app_id TEXT,
    host_app_name VARCHAR(128),
    binding_key TEXT NOT NULL,
    lifecycle_status TEXT NOT NULL DEFAULT 'Active' CHECK (lifecycle_status IN ('Active', 'Paused', 'Revoked')),
    pause_reason TEXT CHECK (pause_reason IN ('Manual', 'Logout')),
    auto_accept_enabled BOOLEAN NOT NULL DEFAULT FALSE,
    driver_config_jsonb JSONB NOT NULL DEFAULT '{}',
    version BIGINT NOT NULL DEFAULT 1,
    created_date TIMESTAMPTZ NOT NULL DEFAULT now(),
    last_modified_date TIMESTAMPTZ NOT NULL DEFAULT now(),
    created_by UUID NOT NULL,
    last_modified_by UUID NOT NULL,
    CONSTRAINT ak_agent_instance_team_id UNIQUE (team_id, id),
    CONSTRAINT ck_agent_instance_client_identity CHECK (
        agent_host_type <> 'client' OR (owner_user_id IS NOT NULL AND os IS NOT NULL
            AND host_app_id IS NOT NULL AND host_app_name IS NOT NULL AND display_name IS NULL)),
    CONSTRAINT ck_agent_instance_pause_reason CHECK ((lifecycle_status = 'Paused') = (pause_reason IS NOT NULL))
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_instance_client_binding
    ON agent_instance (team_id, owner_user_id, host_app_id, binding_key)
    WHERE agent_host_type = 'client' AND lifecycle_status <> 'Revoked';
CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_instance_cloud_target
    ON agent_instance (team_id, driver_key, binding_key) WHERE agent_host_type = 'cloud';
CREATE INDEX IF NOT EXISTS ix_agent_instance_team_created
    ON agent_instance (team_id, created_date DESC, id);

CREATE TABLE IF NOT EXISTS agent_instance_presence (
    agent_instance_id UUID PRIMARY KEY,
    team_id UUID NOT NULL,
    last_seen_at TIMESTAMPTZ NOT NULL,
    protocol_version INTEGER NOT NULL DEFAULT 1,
    client_version TEXT,
    device_label VARCHAR(128),
    reported_capabilities_jsonb JSONB NOT NULL DEFAULT '{}',
    FOREIGN KEY (team_id, agent_instance_id) REFERENCES agent_instance(team_id, id)
);

CREATE TABLE IF NOT EXISTS agent_instance_label (
    team_id UUID NOT NULL,
    agent_instance_id UUID NOT NULL,
    label_key TEXT NOT NULL,
    PRIMARY KEY (team_id, agent_instance_id, label_key),
    FOREIGN KEY (team_id, agent_instance_id) REFERENCES agent_instance(team_id, id)
);
CREATE INDEX IF NOT EXISTS ix_agent_instance_label_candidates
    ON agent_instance_label (team_id, label_key, agent_instance_id);

CREATE TABLE IF NOT EXISTS agent_instance_credential (
    id UUID PRIMARY KEY,
    team_id UUID NOT NULL,
    agent_instance_id UUID NOT NULL,
    token_digest BYTEA NOT NULL UNIQUE,
    issued_at TIMESTAMPTZ NOT NULL,
    expires_at TIMESTAMPTZ NOT NULL,
    revoked_at TIMESTAMPTZ,
    FOREIGN KEY (team_id, agent_instance_id) REFERENCES agent_instance(team_id, id),
    CHECK (expires_at > issued_at)
);
CREATE INDEX IF NOT EXISTS ix_agent_instance_credential_instance
    ON agent_instance_credential (team_id, agent_instance_id);

-- 单列仓库主键不能阻止跨团队授权，复合外键的两端共享同一 team_id。
CREATE UNIQUE INDEX IF NOT EXISTS ux_repository_team_id_id ON repository (team_id, id);
CREATE TABLE IF NOT EXISTS agent_instance_repository_grant (
    team_id UUID NOT NULL,
    agent_instance_id UUID NOT NULL,
    repository_id UUID NOT NULL,
    granted_by_user_id UUID NOT NULL REFERENCES app_user(id),
    granted_at TIMESTAMPTZ NOT NULL DEFAULT now(),
    revoked_at TIMESTAMPTZ,
    PRIMARY KEY (agent_instance_id, repository_id),
    FOREIGN KEY (team_id, agent_instance_id) REFERENCES agent_instance(team_id, id),
    FOREIGN KEY (team_id, repository_id) REFERENCES repository(team_id, id)
);

ALTER TABLE agent_run ADD COLUMN IF NOT EXISTS agent_instance_snapshot_jsonb JSONB;

DO $$
DECLARE
    invalid_runs BIGINT;
BEGIN
    -- 存量外部运行不能由当前配置反推历史快照。由 DbUp 回滚并交给运维核实。
    SELECT count(*) INTO invalid_runs
    FROM agent_run r
    LEFT JOIN agent_instance i ON i.team_id = r.team_id AND i.id = r.agent_instance_id
    WHERE (r.agent_host_type = 'builtin') <> (r.agent_instance_id IS NULL)
       OR (r.agent_instance_id IS NULL) <> (r.agent_instance_snapshot_jsonb IS NULL)
       OR (r.agent_instance_id IS NOT NULL AND i.id IS NULL);
    IF invalid_runs > 0 THEN
        RAISE EXCEPTION '0254: invalid_agent_runs=%', invalid_runs USING ERRCODE = '23514';
    END IF;

    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'agent_run'::regclass
                   AND conname = 'fk_agent_run_agent_instance') THEN
        ALTER TABLE agent_run ADD CONSTRAINT fk_agent_run_agent_instance
            FOREIGN KEY (team_id, agent_instance_id) REFERENCES agent_instance(team_id, id);
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'agent_run'::regclass
                   AND conname = 'ck_agent_run_agent_instance') THEN
        ALTER TABLE agent_run ADD CONSTRAINT ck_agent_run_agent_instance CHECK (
            (agent_host_type = 'builtin') = (agent_instance_id IS NULL)
            AND (agent_instance_id IS NULL) = (agent_instance_snapshot_jsonb IS NULL));
    END IF;
    -- 0255 可能先于本脚本部署；不得重建派发表已引用的唯一键。
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'agent_run'::regclass
                   AND conname = 'ak_agent_run_team_id_agent_instance') THEN
        ALTER TABLE agent_run ADD CONSTRAINT ak_agent_run_team_id_agent_instance
            UNIQUE (team_id, id, agent_instance_id);
    END IF;
END $$;

CREATE INDEX IF NOT EXISTS ix_agent_run_instance_history
    ON agent_run (team_id, agent_instance_id, created_date DESC, id)
    WHERE agent_instance_id IS NOT NULL;
