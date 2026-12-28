-- One restricted support case. See docs/operations/member-action-recovery.md for usage.
BEGIN READ ONLY;
SET LOCAL lock_timeout = '2s';
SET LOCAL statement_timeout = '30s';
SET LOCAL TIME ZONE 'UTC';
SET LOCAL search_path = pg_catalog, pg_temp;

WITH input AS (
    SELECT :'organization_id'::uuid AS organization_id, :'activation_id'::uuid AS activation_id,
           statement_timestamp() AS as_of
), target AS (
    -- Match the original decision even after a version change or a replacement approval.
    SELECT i.*, a."GrantId" AS grant_id,
           (a."RevokedAt" IS NOT NULL OR g."RevokedAt" IS NOT NULL OR g."Status" = 'Revoked'
            OR a."ExpiresAt" <= i.as_of OR a."PathExpiresAt" <= i.as_of) AS ended
    FROM input i
    JOIN public."MemberActivations" a ON a."Id" = i.activation_id
    JOIN public."MemberServiceRequests" r ON r."Id" = a."RequestId" AND r."OrganizationId" = i.organization_id
    JOIN public."Grants" g ON g."Id" = a."GrantId" AND g."MemberActivationId" = a."Id"
    WHERE i.organization_id <> '00000000-0000-0000-0000-000000000000'::uuid
      AND i.activation_id <> '00000000-0000-0000-0000-000000000000'::uuid
), starts AS (
    -- Follow retained handle and session indexes, never a live session or the current policy.
    SELECT s."AttemptId", s."ActivationId", s."ActivationVersion", s."GrantId", s."State",
           s."ReservedAt", s."FinishedAt", h."Handle"
    FROM target t
    JOIN public."MemberHandleIntents" h ON h."ActivationId" = t.activation_id AND h."GrantId" = t.grant_id
    JOIN public."MemberBackendIntents" b ON b."Handle" = h."Handle"
    JOIN public."MemberActionStarts" s ON s."SessionId" = b."SessionId"
        AND s."ActivationId" = t.activation_id AND s."GrantId" = t.grant_id
        AND s."OrganizationId" = t.organization_id AND s."ActivationVersion" = h."ActivationVersion"
), start_totals AS (
    SELECT count(*) AS starts,
           count(*) FILTER (WHERE "FinishedAt" IS NULL) AS pending_starts,
           count(*) FILTER (WHERE "State" = 'uncertain') AS uncertain_starts,
           min("ReservedAt") FILTER (WHERE "FinishedAt" IS NULL) AS oldest_pending_start_at,
           count(*) FILTER (WHERE "State" = 'started') AS started_starts,
           count(*) FILTER (WHERE "State" = 'skipped') AS skipped_starts
    FROM starts
), stage_groups AS (
    -- Several stages may share a start. Only the original handle and write reservation
    -- can confirm an HTTP return. The same write UUID can exist on a different handle.
    SELECT o."Stage" AS stage, o."State" AS state, count(*) AS entries,
           min(o."ReservedAt") FILTER (WHERE o."FinishedAt" IS NULL) AS oldest_open,
           count(w."ConfirmedAt") AS confirmed,
           min(o."ReservedAt") FILTER (WHERE o."Stage" = 'http' AND w."ConfirmedAt" IS NULL)
               AS oldest_unconfirmed
    FROM starts s
    JOIN public."MemberActionOutputs" o ON o."AttemptId" = s."AttemptId"
        AND o."ActivationId" = s."ActivationId" AND o."GrantId" = s."GrantId"
    LEFT JOIN public."MemberResponseWrites" w ON o."Stage" = 'http' AND o."State" = 'returned'
        AND w."Handle" = s."Handle" AND w."AttemptId" = o."ReservationId"
        AND w."ActivationId" = s."ActivationId" AND w."GrantId" = s."GrantId"
        AND w."ActivationVersion" = s."ActivationVersion" AND w."ReservedAt" = o."ReservedAt"
    GROUP BY o."Stage", o."State"
), output_totals AS (
    SELECT coalesce(sum(entries), 0)::bigint AS outputs,
           coalesce(sum(entries) FILTER (WHERE state = 'pending'), 0)::bigint AS pending_outputs,
           coalesce(sum(entries) FILTER (WHERE state = 'invoked'), 0)::bigint AS invoked_outputs,
           coalesce(sum(entries) FILTER (WHERE state = 'uncertain'), 0)::bigint AS uncertain_outputs,
           coalesce(sum(entries) FILTER (WHERE oldest_open IS NOT NULL AND stage = 'local'), 0)::bigint AS open_local,
           coalesce(sum(entries) FILTER (WHERE oldest_open IS NOT NULL AND stage = 'publication'), 0)::bigint AS open_publication,
           coalesce(sum(entries) FILTER (WHERE oldest_open IS NOT NULL AND stage = 'receiver'), 0)::bigint AS open_receiver,
           coalesce(sum(entries) FILTER (WHERE oldest_open IS NOT NULL AND stage = 'http'), 0)::bigint AS open_http,
           min(oldest_open) AS oldest_open_output_at,
           coalesce(sum(entries - confirmed) FILTER (WHERE stage = 'http' AND state = 'returned'), 0)::bigint
               AS http_returned_unconfirmed,
           coalesce(sum(confirmed), 0)::bigint AS http_confirmed,
           coalesce(sum(entries) FILTER (WHERE state = 'returned'), 0)::bigint AS returned_outputs,
           coalesce(sum(entries) FILTER (WHERE state = 'skipped'), 0)::bigint AS skipped_outputs,
           coalesce(jsonb_agg(jsonb_build_object(
               'stage', stage, 'state', state, 'entries', entries, 'oldest_reserved_at', oldest_open)
               ORDER BY stage, state) FILTER (WHERE oldest_open IS NOT NULL), '[]'::jsonb) AS open_stages,
           coalesce(sum(entries - confirmed) FILTER (WHERE stage = 'http'), 0)::bigint AS http_unconfirmed,
           min(oldest_unconfirmed) AS oldest_unconfirmed_http_at,
           coalesce(sum(entries) FILTER (WHERE stage = 'http' AND state = 'skipped'), 0)::bigint AS http_skipped
    FROM stage_groups
)
SELECT t.as_of, t.grant_id::text, t.ended,
       s.starts, s.pending_starts, s.uncertain_starts, s.oldest_pending_start_at,
       o.outputs, o.pending_outputs, o.invoked_outputs, o.uncertain_outputs,
       o.open_local, o.open_publication, o.open_receiver, o.open_http, o.oldest_open_output_at,
       o.http_returned_unconfirmed, o.http_confirmed,
       (s.pending_starts > 0 OR o.pending_outputs > 0) AS edit_held,
       (s.pending_starts > 0 OR o.oldest_open_output_at IS NOT NULL) AS removal_held,
       s.started_starts, s.skipped_starts, o.returned_outputs, o.skipped_outputs, o.open_stages,
       o.http_unconfirmed, o.oldest_unconfirmed_http_at, o.http_skipped
FROM target t CROSS JOIN start_totals s CROSS JOIN output_totals o;

ROLLBACK;
