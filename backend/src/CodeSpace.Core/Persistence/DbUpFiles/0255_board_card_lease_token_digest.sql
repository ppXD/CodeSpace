-- 0255_board_card_lease_token_digest.sql
--
-- A board card lease token is a bearer credential: whoever presents it may heartbeat, release, or deliver the leased
-- card. 0253 stored it in plaintext (board_card_lease.lease_token), readable by anyone with database, replica or backup
-- access. Like invitation/reset tokens and callback waits (0248), keep only its lowercase hex SHA-256 and compare the
-- digest of the presented value.
--
-- The AI Board has not shipped in any release before this script, so there is no previous build still reading
-- lease_token: the column is converted in place rather than expand/contract. Existing rows are digested so leases
-- claimed before this script keep working for the plugin that holds the raw token.
--
-- Idempotent: every step is guarded, so a second run changes nothing.

DO $$
BEGIN
    IF EXISTS (
        SELECT 1 FROM information_schema.columns
        WHERE table_schema = current_schema() AND table_name = 'board_card_lease' AND column_name = 'lease_token'
    ) THEN
        UPDATE board_card_lease
        SET lease_token = encode(sha256(convert_to(lease_token, 'UTF8')), 'hex')
        WHERE lease_token !~ '^[0-9a-f]{64}$';

        ALTER TABLE board_card_lease RENAME COLUMN lease_token TO lease_token_digest;
    END IF;
END $$;

ALTER TABLE board_card_lease ALTER COLUMN lease_token_digest TYPE CHAR(64);

COMMENT ON COLUMN board_card_lease.lease_token_digest IS
    'Lowercase hex SHA-256 of the lease bearer token returned once at claim time. The raw token is never stored.';
