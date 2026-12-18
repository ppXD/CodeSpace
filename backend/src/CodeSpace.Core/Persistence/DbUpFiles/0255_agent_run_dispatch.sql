DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'agent_run'::regclass
                   AND conname = 'ak_agent_run_team_id_agent_instance') THEN
        ALTER TABLE agent_run ADD CONSTRAINT ak_agent_run_team_id_agent_instance
            UNIQUE (team_id, id, agent_instance_id);
    END IF;
END $$;

CREATE TABLE agent_run_dispatch (
    agent_run_id UUID PRIMARY KEY,
    team_id UUID NOT NULL,
    agent_host_type VARCHAR(64) NOT NULL,
    agent_instance_id UUID,
    source_kind VARCHAR(32) NOT NULL CHECK (source_kind IN ('BoardCard', 'Trial')),
    source_id UUID NOT NULL,
    board_id UUID,
    execution_request_id UUID NOT NULL,
    retry_of_agent_run_id UUID,
    assignment_revision BIGINT,
    request_fingerprint BYTEA NOT NULL,
    dispatch_state VARCHAR(32) NOT NULL CHECK (dispatch_state IN
        ('Queued', 'Leased', 'StartGranted', 'Started', 'Uncertain', 'Settled')),
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    dispatch_deadline_at TIMESTAMPTZ NOT NULL,
    lease_generation BIGINT NOT NULL DEFAULT 0,
    lease_id UUID,
    claim_request_id UUID,
    lease_expires_at TIMESTAMPTZ,
    start_granted_at TIMESTAMPTZ,
    external_session_ref TEXT,
    cancel_requested_at TIMESTAMPTZ,
    CONSTRAINT fk_agent_run_dispatch_run FOREIGN KEY (team_id, agent_run_id) REFERENCES agent_run(team_id, id),
    CONSTRAINT fk_agent_run_dispatch_run_instance FOREIGN KEY (team_id, agent_run_id, agent_instance_id)
        REFERENCES agent_run(team_id, id, agent_instance_id),
    CONSTRAINT fk_agent_run_dispatch_retry FOREIGN KEY (team_id, retry_of_agent_run_id) REFERENCES agent_run(team_id, id),
    CHECK ((agent_host_type = 'builtin') = (agent_instance_id IS NULL)),
    CHECK (source_kind <> 'BoardCard' OR (board_id IS NOT NULL AND assignment_revision IS NOT NULL AND assignment_revision > 0))
);

CREATE UNIQUE INDEX ux_agent_run_dispatch_source_request
    ON agent_run_dispatch (team_id, source_kind, source_id, execution_request_id);
CREATE UNIQUE INDEX ux_agent_run_dispatch_active_board_card ON agent_run_dispatch (team_id, source_id)
    WHERE source_kind = 'BoardCard' AND dispatch_state <> 'Settled';
CREATE UNIQUE INDEX ux_agent_run_dispatch_active_instance_slot ON agent_run_dispatch (team_id, agent_instance_id)
    WHERE agent_instance_id IS NOT NULL AND lease_generation > 0
      AND dispatch_state IN ('Leased', 'StartGranted', 'Started', 'Uncertain');
CREATE UNIQUE INDEX ux_agent_run_dispatch_claim_request ON agent_run_dispatch (team_id, agent_instance_id, claim_request_id)
    WHERE agent_instance_id IS NOT NULL AND claim_request_id IS NOT NULL;
CREATE INDEX ix_agent_run_dispatch_lease_expiry ON agent_run_dispatch (lease_expires_at)
    WHERE dispatch_state IN ('Leased', 'StartGranted', 'Started') AND lease_expires_at IS NOT NULL;
CREATE INDEX ix_agent_run_dispatch_deadline ON agent_run_dispatch (dispatch_deadline_at) WHERE dispatch_state = 'Queued';

CREATE TABLE agent_run_dispatch_event (
    agent_run_id UUID NOT NULL REFERENCES agent_run_dispatch(agent_run_id),
    event_seq BIGINT NOT NULL,
    event_kind VARCHAR(32) NOT NULL CHECK (event_kind IN ('Claimed', 'StartGranted', 'RunStarted',
        'ProgressReported', 'MarkedUncertain', 'ReleasedBeforeStart', 'Delivered', 'Failed', 'Cancelled', 'ForceReleased')),
    report_id UUID,
    payload_jsonb JSONB NOT NULL DEFAULT '{}',
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    delivered_at TIMESTAMPTZ,
    PRIMARY KEY (agent_run_id, event_seq)
);

CREATE UNIQUE INDEX ux_agent_run_dispatch_event_report ON agent_run_dispatch_event (agent_run_id, report_id)
    WHERE report_id IS NOT NULL;
CREATE UNIQUE INDEX ux_agent_run_dispatch_event_terminal ON agent_run_dispatch_event (agent_run_id)
    WHERE event_kind IN ('Delivered', 'Failed', 'Cancelled', 'ReleasedBeforeStart', 'ForceReleased');
CREATE INDEX ix_agent_run_dispatch_event_undelivered ON agent_run_dispatch_event (created_at, agent_run_id, event_seq)
    WHERE delivered_at IS NULL;
