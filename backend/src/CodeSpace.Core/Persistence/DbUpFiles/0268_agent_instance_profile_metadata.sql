-- Multi-agent profile metadata for external AgentInstance records.
-- Allows client instances to provide a custom display name, description,
-- device grouping key, Member dispatch label-match constraint, and
-- non-sensitive capability summary (skillNames / mcpServerNames).

ALTER TABLE agent_instance DROP CONSTRAINT IF EXISTS ck_agent_instance_client_identity;
ALTER TABLE agent_instance ADD CONSTRAINT ck_agent_instance_client_identity CHECK (
    agent_host_type <> 'client' OR (
        owner_user_id IS NOT NULL
        AND os IS NOT NULL
        AND host_app_id IS NOT NULL
        AND host_app_name IS NOT NULL
        AND (display_name IS NULL OR btrim(display_name) <> '')
    )
);

ALTER TABLE agent_instance ADD COLUMN IF NOT EXISTS description VARCHAR(500);
ALTER TABLE agent_instance ADD COLUMN IF NOT EXISTS host_device_key VARCHAR(128);
ALTER TABLE agent_instance ADD COLUMN IF NOT EXISTS require_label_match BOOLEAN NOT NULL DEFAULT FALSE;
ALTER TABLE agent_instance ADD COLUMN IF NOT EXISTS profile_summary_jsonb JSONB NOT NULL DEFAULT '{}'::jsonb;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conrelid = 'agent_instance'::regclass
          AND conname = 'ck_agent_instance_description'
    ) THEN
        ALTER TABLE agent_instance ADD CONSTRAINT ck_agent_instance_description
            CHECK (description IS NULL OR btrim(description) <> '');
    END IF;

    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conrelid = 'agent_instance'::regclass
          AND conname = 'ck_agent_instance_host_device_key'
    ) THEN
        ALTER TABLE agent_instance ADD CONSTRAINT ck_agent_instance_host_device_key
            CHECK (host_device_key IS NULL OR btrim(host_device_key) <> '');
    END IF;
END $$;

CREATE INDEX IF NOT EXISTS ix_agent_instance_team_device
    ON agent_instance (team_id, host_device_key)
    WHERE host_device_key IS NOT NULL;
