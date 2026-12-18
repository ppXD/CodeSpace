ALTER TABLE agent_run
    ADD COLUMN IF NOT EXISTS agent_host_type VARCHAR(64) NOT NULL DEFAULT 'builtin',
    ADD COLUMN IF NOT EXISTS agent_instance_id UUID NULL;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'ck_agent_run_agent_host_type'
          AND conrelid = 'agent_run'::regclass
    ) THEN
        ALTER TABLE agent_run
            ADD CONSTRAINT ck_agent_run_agent_host_type
            CHECK (agent_host_type ~ '^[a-z0-9][a-z0-9._-]{0,63}$');
    END IF;
END $$;

COMMENT ON COLUMN agent_run.agent_host_type IS
    'AgentHostType: builtin (CodeSpace built-in executor), client, cloud. '
    'Selects the dispatch path; unrelated to the sandbox backend in task_jsonb.runnerKind.';

COMMENT ON COLUMN agent_run.agent_instance_id IS
    'Target agent_instance.id for client/cloud runs; NULL for builtin runs.';
