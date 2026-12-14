ALTER TABLE agent_run_dispatch_event ADD COLUMN requires_delivery BOOLEAN NOT NULL DEFAULT TRUE;

UPDATE agent_run_dispatch_event AS event
SET requires_delivery = FALSE
FROM agent_run_dispatch AS dispatch
WHERE dispatch.agent_run_id = event.agent_run_id AND dispatch.source_kind = 'Trial';

DROP INDEX ix_agent_run_dispatch_event_undelivered;
CREATE INDEX ix_agent_run_dispatch_event_undelivered ON agent_run_dispatch_event (created_at, agent_run_id, event_seq)
    WHERE requires_delivery AND delivered_at IS NULL;

CREATE INDEX ix_agent_run_dispatch_builtin_active ON agent_run_dispatch (created_at, agent_run_id)
    WHERE agent_host_type = 'builtin' AND dispatch_state <> 'Settled';
