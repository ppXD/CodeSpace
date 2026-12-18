-- 0257_decouple_board_dispatch_from_agents.sql
-- Decouples AI Board local-agent lease dispatch from cloud AgentDefinition personas:
-- 1) Drops unused capability labels column from agent_definition.
-- 2) Adds free-form agent_name on board_card_lease (backfilled from agent_definition for historical rows)
--    and drops board_card_lease.agent_definition_id and board_card.assignee_agent_definition_id.

ALTER TABLE agent_definition
    DROP COLUMN IF EXISTS labels_jsonb;

ALTER TABLE board_card_lease
    ADD COLUMN IF NOT EXISTS agent_name VARCHAR(128) NULL;

UPDATE board_card_lease l
SET agent_name = COALESCE(a.name, l.client_instance_id)
FROM agent_definition a
WHERE l.agent_name IS NULL
  AND l.agent_definition_id IS NOT NULL
  AND a.id = l.agent_definition_id;

UPDATE board_card_lease
SET agent_name = client_instance_id
WHERE agent_name IS NULL;

ALTER TABLE board_card_lease
    DROP COLUMN IF EXISTS agent_definition_id;

ALTER TABLE board_card
    DROP COLUMN IF EXISTS assignee_agent_definition_id;
