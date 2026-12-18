-- 0258_canonical_board_card_labels.sql
-- Canonicalizes existing board_card.labels_jsonb arrays (trimmed, lowercased, truncated to 64 chars,
-- deduplicated, sorted in ordinal order) so PostgreSQL JSONB equality in ux_board_card_source_labels
-- matches BoardCardStateMachine.NormalizeLabels / LabelKey set semantics.
-- Any pre-existing row that would collide with another live card under ux_board_card_source_labels is
-- left untouched with a NOTICE rather than silently deleting tasks or timelines.

DO $$
DECLARE
    rec RECORD;
    canonical JSONB;
BEGIN
    FOR rec IN
        SELECT id, labels_jsonb
        FROM board_card
        WHERE jsonb_typeof(labels_jsonb) = 'array'
          AND jsonb_array_length(labels_jsonb) > 0
    LOOP
        SELECT COALESCE(jsonb_agg(val ORDER BY val COLLATE "C"), '[]'::jsonb)
        INTO canonical
        FROM (
            SELECT DISTINCT left(lower(btrim(elem)), 64) AS val
            FROM jsonb_array_elements_text(rec.labels_jsonb) AS elem
            WHERE btrim(elem) <> ''
        ) s;

        IF canonical IS DISTINCT FROM rec.labels_jsonb THEN
            BEGIN
                UPDATE board_card
                SET labels_jsonb = canonical
                WHERE id = rec.id;
            EXCEPTION WHEN unique_violation THEN
                RAISE NOTICE '0258_canonical_board_card_labels: skipped card % due to pre-existing duplicate label set %', rec.id, canonical;
            END;
        END IF;
    END LOOP;
END $$;
