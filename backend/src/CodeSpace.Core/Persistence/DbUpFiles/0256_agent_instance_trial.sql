CREATE TABLE agent_instance_trial (
    execution_request_id UUID PRIMARY KEY,
    team_id UUID NOT NULL,
    agent_instance_id UUID NOT NULL,
    prompt VARCHAR(2000) NOT NULL,
    push_count INTEGER NOT NULL DEFAULT 1 CHECK (push_count >= 0),
    created_at TIMESTAMPTZ NOT NULL,
    expires_at TIMESTAMPTZ NOT NULL CHECK (expires_at > created_at),
    FOREIGN KEY (team_id, agent_instance_id) REFERENCES agent_instance(team_id, id)
);

CREATE INDEX ix_agent_instance_trial_reconnect
    ON agent_instance_trial (team_id, agent_instance_id, created_at, execution_request_id);
CREATE INDEX ix_agent_run_dispatch_trial_request
    ON agent_run_dispatch (execution_request_id) WHERE source_kind = 'Trial';
