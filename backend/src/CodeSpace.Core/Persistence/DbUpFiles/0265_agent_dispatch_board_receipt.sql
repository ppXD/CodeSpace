CREATE TABLE agent_dispatch_board_receipt (
    agent_run_id UUID NOT NULL,
    event_seq BIGINT NOT NULL,
    received_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    outcome VARCHAR(64) NOT NULL,
    PRIMARY KEY (agent_run_id, event_seq),
    CONSTRAINT fk_agent_dispatch_board_receipt_dispatch FOREIGN KEY (agent_run_id)
        REFERENCES agent_run_dispatch(agent_run_id) ON DELETE RESTRICT,
    CONSTRAINT ck_agent_dispatch_board_receipt_event_seq CHECK (event_seq > 0),
    CONSTRAINT ck_agent_dispatch_board_receipt_outcome CHECK (btrim(outcome) <> '')
);
