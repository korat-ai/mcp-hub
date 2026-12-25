-- Invoke with psql -X -v ON_ERROR_STOP=1 -v organization_id=<UUID> -f observation-inventory.sql.
BEGIN READ ONLY;
SET LOCAL lock_timeout = '2s';
SET LOCAL statement_timeout = '30s';
SET LOCAL search_path = pg_catalog, pg_temp;

WITH input AS (
    SELECT :'organization_id'::uuid AS organization_id, statement_timestamp() AS as_of
), target AS NOT MATERIALIZED (
    SELECT i.*, EXISTS (
        SELECT 1 FROM public."Organizations" o WHERE o."Id" = i.organization_id
    ) AS organization_present
    FROM input i
    WHERE i.organization_id <> '00000000-0000-0000-0000-000000000000'::uuid
), activations AS (
    -- The original request owns the activation. Confirm its grant origin in both directions.
    SELECT a."Id", a."GrantId",
           (a."RevokedAt" IS NOT NULL OR g."RevokedAt" IS NOT NULL OR g."Status" = 'Revoked'
            OR a."ExpiresAt" <= t.as_of OR a."PathExpiresAt" <= t.as_of) AS ended
    FROM target t
    JOIN public."MemberServiceRequests" r ON r."OrganizationId" = t.organization_id
    JOIN public."MemberActivations" a ON a."RequestId" = r."Id"
    JOIN public."Grants" g ON g."Id" = a."GrantId" AND g."MemberActivationId" = a."Id"
), observations AS (
    -- ActivationId is the primary key. Look up at most one observation per selected
    -- activation so a hash join need not buffer every organization's payloads.
    SELECT a.ended, lengths.*
    FROM target t
    CROSS JOIN activations a
    CROSS JOIN LATERAL (
        SELECT o."OrganizationId" IS DISTINCT FROM t.organization_id AS scope_mismatch,
               CASE WHEN o."OrganizationId" = t.organization_id THEN octet_length(o."Snapshot") END AS current_length,
               CASE WHEN o."OrganizationId" = t.organization_id THEN octet_length(o."Previous") END AS previous_length,
               CASE WHEN o."OrganizationId" = t.organization_id AND isfinite(o."SnapshotCapturedAt")
                         AND o."SnapshotCapturedAt" <= t.as_of THEN o."SnapshotCapturedAt" END AS current_capture_at,
               CASE WHEN o."OrganizationId" = t.organization_id AND isfinite(o."PreviousCapturedAt")
                         AND o."PreviousCapturedAt" <= t.as_of THEN o."PreviousCapturedAt" END AS previous_capture_at
        FROM public."MemberToolObservations" o
        WHERE o."ActivationId" = a."Id" AND o."GrantId" = a."GrantId"
        LIMIT 1
    ) lengths
), observation_totals AS (
    SELECT count(*) FILTER (WHERE scope_mismatch) AS scope_mismatches,
           count(*) FILTER (WHERE NOT scope_mismatch) AS observation_rows,
           count(current_length) AS current_count,
           coalesce(sum(current_length), 0) AS current_bytes,
           count(previous_length) AS previous_count,
           coalesce(sum(previous_length), 0) AS previous_bytes,
           count(*) FILTER (WHERE ended AND NOT scope_mismatch) AS ended_rows,
           count(current_length) FILTER (WHERE ended) AS ended_current_count,
           coalesce(sum(current_length) FILTER (WHERE ended), 0) AS ended_current_bytes,
           count(previous_length) FILTER (WHERE ended) AS ended_previous_count,
           coalesce(sum(previous_length) FILTER (WHERE ended), 0) AS ended_previous_bytes,
           min(current_capture_at) FILTER (WHERE current_length IS NOT NULL) AS oldest_current_capture_at,
           count(current_length) FILTER (WHERE current_capture_at IS NULL) AS undated_current_count,
           coalesce(sum(current_length) FILTER (WHERE current_capture_at IS NULL), 0) AS undated_current_bytes,
           min(previous_capture_at) FILTER (WHERE previous_length IS NOT NULL) AS oldest_previous_capture_at,
           count(previous_length) FILTER (WHERE previous_capture_at IS NULL) AS undated_previous_count,
           coalesce(sum(previous_length) FILTER (WHERE previous_capture_at IS NULL), 0) AS undated_previous_bytes
    FROM observations
), receipts AS (
    -- History is durable even if the backend never had a live session or observation.
    -- Estimate logical field bytes: text octets and the fixed widths of boolean,
    -- integer and UUID values. Null values contribute zero. Whole-row datum size
    -- depends on how PostgreSQL packs the row and can vary with the query plan.
    SELECT r."SessionId", octet_length(r."SessionId") + pg_column_size(r."Sealed")
           + coalesce(pg_column_size(r."HttpExecutionCount"), 0) AS metadata_bytes
    FROM activations a
    JOIN public."MemberHandleIntents" h ON h."ActivationId" = a."Id" AND h."GrantId" = a."GrantId"
    JOIN public."MemberBackendIntents" b ON b."Handle" = h."Handle"
    JOIN public."MemberSessionReceipts" r ON r."SessionId" = b."SessionId"
), receipt_totals AS (
    SELECT count(*) AS session_receipts, coalesce(sum(metadata_bytes), 0) AS session_receipt_bytes
    FROM receipts
), read_head_totals AS (
    -- Each metadata table contributes its own row count and logical field bytes.
    -- Joining markers and gaps together would multiply the marker and receipt sizes.
    SELECT count(*) AS read_heads,
           coalesce(sum(pg_column_size(h."ActivationId") + octet_length(h."GrantId")
                        + pg_column_size(h."Revision")), 0) AS read_head_bytes
    FROM activations a
    JOIN public."MemberToolReadHeads" h ON h."ActivationId" = a."Id" AND h."GrantId" = a."GrantId"
), stream_totals AS (
    SELECT count(*) AS stream_markers,
           coalesce(sum(octet_length(s."SessionId") + pg_column_size(s."StreamId")
                        + pg_column_size(s."Connected")), 0) AS stream_marker_bytes
    FROM receipts r
    JOIN public."MemberToolStreams" s ON s."SessionId" = r."SessionId"
), gap_totals AS (
    SELECT count(*) AS stream_gaps,
           coalesce(sum(octet_length(g."SessionId") + pg_column_size(g."StreamId")), 0) AS stream_gap_bytes
    FROM receipts r
    JOIN public."MemberToolStreamGaps" g ON g."SessionId" = r."SessionId"
)
SELECT t.as_of, t.organization_present, o.scope_mismatches, o.observation_rows,
       o.current_count, o.current_bytes, o.previous_count, o.previous_bytes, o.ended_rows,
       o.ended_current_count, o.ended_current_bytes, o.ended_previous_count, o.ended_previous_bytes,
       h.read_heads, s.stream_markers, g.stream_gaps,
       o.oldest_current_capture_at, o.undated_current_count, o.undated_current_bytes,
       o.oldest_previous_capture_at, o.undated_previous_count, o.undated_previous_bytes,
       r.session_receipts, r.session_receipt_bytes, h.read_head_bytes, s.stream_marker_bytes, g.stream_gap_bytes
FROM target t
CROSS JOIN observation_totals o
CROSS JOIN receipt_totals r
CROSS JOIN read_head_totals h
CROSS JOIN stream_totals s
CROSS JOIN gap_totals g
-- The organization record may have been removed while its activation history survives.
WHERE t.organization_present OR EXISTS (SELECT 1 FROM activations);

COMMIT;
