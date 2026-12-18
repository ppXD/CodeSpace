-- 0253_ai_board_core.sql
-- AI Board: team-scoped BoardGroups (independent of Projects) -> Boards (tabs) -> Cards (fixed 4 columns)
-- + server-managed Leases + append-only Card Events (timeline).

CREATE TABLE board_group (
    id                 UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    team_id            UUID NOT NULL REFERENCES team(id),
    slug               VARCHAR(64) NOT NULL,
    name               VARCHAR(128) NOT NULL,
    description        TEXT NULL,
    sort_order         INTEGER NOT NULL DEFAULT 0,
    created_date       TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    created_by         UUID NOT NULL,
    last_modified_date TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    last_modified_by   UUID NOT NULL,
    deleted_date       TIMESTAMPTZ NULL
);

CREATE UNIQUE INDEX ux_board_group_team_slug
    ON board_group (team_id, slug)
    WHERE deleted_date IS NULL;

CREATE INDEX idx_board_group_team_order
    ON board_group (team_id, sort_order, created_date)
    WHERE deleted_date IS NULL;

CREATE TABLE board (
    id                        UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    team_id                   UUID NOT NULL REFERENCES team(id),
    group_id                  UUID NOT NULL REFERENCES board_group(id),
    slug                      VARCHAR(64) NOT NULL,
    name                      VARCHAR(128) NOT NULL,
    description               TEXT NULL,
    default_completion_policy VARCHAR(32) NOT NULL DEFAULT 'ExternalConfirm'
                              CHECK (default_completion_policy IN ('OnDelivery', 'ExternalConfirm')),
    default_lease_ttl_seconds INTEGER NOT NULL DEFAULT 1800
                              CHECK (default_lease_ttl_seconds BETWEEN 60 AND 86400),
    next_card_number          INTEGER NOT NULL DEFAULT 1,
    sort_order                INTEGER NOT NULL DEFAULT 0,
    created_date              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    created_by                UUID NOT NULL,
    last_modified_date        TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    last_modified_by          UUID NOT NULL,
    deleted_date              TIMESTAMPTZ NULL
);

CREATE UNIQUE INDEX ux_board_group_slug
    ON board (group_id, slug)
    WHERE deleted_date IS NULL;

CREATE INDEX idx_board_team_group_order
    ON board (team_id, group_id, sort_order, created_date)
    WHERE deleted_date IS NULL;

CREATE TABLE board_card (
    id                           UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    team_id                      UUID NOT NULL REFERENCES team(id),
    board_id                     UUID NOT NULL REFERENCES board(id),
    card_number                  INTEGER NOT NULL,
    title                        VARCHAR(256) NOT NULL,
    description_md               TEXT NOT NULL DEFAULT '',
    status                       VARCHAR(32) NOT NULL DEFAULT 'PendingDispatch'
                                 CHECK (status IN ('PendingDispatch', 'InProgress', 'PendingReview', 'Done')),
    completion_policy            VARCHAR(32) NOT NULL DEFAULT 'ExternalConfirm'
                                 CHECK (completion_policy IN ('OnDelivery', 'ExternalConfirm')),
    labels_jsonb                 JSONB NOT NULL DEFAULT '[]'::jsonb,
    source_type                  VARCHAR(64) NULL,
    source_id                    VARCHAR(256) NULL,
    source_url                   TEXT NULL,
    split_batch_id               UUID NULL,
    repository_id                UUID NULL REFERENCES repository(id),
    pr_url                       TEXT NULL,
    delivery_summary             TEXT NULL,
    assignee_user_id             UUID NULL,
    assignee_agent_definition_id UUID NULL,
    active_lease_id              UUID NULL,
    delivered_at                 TIMESTAMPTZ NULL,
    completed_at                 TIMESTAMPTZ NULL,
    archived_at                  TIMESTAMPTZ NULL,
    created_date                 TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    created_by                   UUID NOT NULL,
    last_modified_date           TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    last_modified_by             UUID NOT NULL,
    deleted_date                 TIMESTAMPTZ NULL
);

CREATE UNIQUE INDEX ux_board_card_number
    ON board_card (board_id, card_number);

CREATE INDEX idx_board_card_dispatch
    ON board_card (team_id, status, created_date)
    WHERE archived_at IS NULL AND deleted_date IS NULL;

CREATE INDEX idx_board_card_board_status
    ON board_card (board_id, status, created_date)
    WHERE deleted_date IS NULL;

CREATE INDEX idx_board_card_labels_gin
    ON board_card USING GIN (labels_jsonb jsonb_path_ops);

CREATE INDEX idx_board_card_source
    ON board_card (team_id, board_id, source_id)
    WHERE source_id IS NOT NULL AND deleted_date IS NULL;

CREATE INDEX idx_board_card_pr_url
    ON board_card (team_id, pr_url)
    WHERE pr_url IS NOT NULL AND deleted_date IS NULL;

CREATE TABLE board_card_lease (
    id                  UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    team_id             UUID NOT NULL REFERENCES team(id),
    card_id             UUID NOT NULL REFERENCES board_card(id),
    agent_definition_id UUID NOT NULL,
    owner_user_id       UUID NOT NULL,
    client_instance_id  VARCHAR(128) NOT NULL,
    lease_token         VARCHAR(128) NOT NULL,
    status              VARCHAR(32) NOT NULL DEFAULT 'Active'
                        CHECK (status IN ('Active', 'Delivered', 'Released', 'Revoked', 'Expired')),
    leased_at           TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    heartbeat_at        TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    expires_at          TIMESTAMPTZ NOT NULL,
    closed_at           TIMESTAMPTZ NULL,
    close_reason        TEXT NULL
);

CREATE UNIQUE INDEX ux_board_card_single_active_lease
    ON board_card_lease (card_id)
    WHERE status = 'Active';

CREATE INDEX idx_board_card_lease_expiry
    ON board_card_lease (expires_at)
    WHERE status = 'Active';

CREATE INDEX idx_board_card_lease_card
    ON board_card_lease (card_id, leased_at DESC);

CREATE TABLE board_card_event (
    id                  UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    team_id             UUID NOT NULL REFERENCES team(id),
    card_id             UUID NOT NULL REFERENCES board_card(id),
    sequence            BIGINT GENERATED ALWAYS AS IDENTITY,
    event_type          VARCHAR(48) NOT NULL,
    actor_type          VARCHAR(24) NOT NULL
                        CHECK (actor_type IN ('User', 'Agent', 'Workflow', 'System')),
    actor_id            UUID NULL,
    actor_name_snapshot VARCHAR(128) NULL,
    body_md             TEXT NULL,
    payload_jsonb       JSONB NOT NULL DEFAULT '{}'::jsonb,
    created_date        TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX idx_board_card_event_card_seq
    ON board_card_event (card_id, sequence ASC);

CREATE INDEX idx_board_card_event_team_seq
    ON board_card_event (team_id, sequence ASC);
