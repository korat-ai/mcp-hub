-- One authorized organization. See docs/operations/member-action-history-size.md.
BEGIN READ ONLY;
SET LOCAL lock_timeout = '2s';
SET LOCAL statement_timeout = '30s';
SET LOCAL TIME ZONE 'UTC';
SET LOCAL search_path = pg_catalog, pg_temp;

WITH input AS (
    SELECT :'organization_id'::uuid AS organization_id
), target AS (
    SELECT i.organization_id, EXISTS (
        SELECT 1 FROM public."Organizations" org WHERE org."Id" = i.organization_id
    ) AS organization_present
    FROM input i
    WHERE i.organization_id <> '00000000-0000-0000-0000-000000000000'::uuid
), activations AS (
    -- The original request owns the history, even after revocation and replacement.
    SELECT a."Id", a."GrantId", t.organization_id
    FROM target t
    JOIN public."MemberServiceRequests" r ON r."OrganizationId" = t.organization_id
    JOIN public."MemberActivations" a ON a."RequestId" = r."Id"
    JOIN public."Grants" g ON g."Id" = a."GrantId" AND g."MemberActivationId" = a."Id"
), starts AS (
    -- Use the retained opening's version, not today's activation or policy.
    SELECT s."AttemptId", s."ReservationId", s."ActivationId", s."ActivationVersion",
           s."GrantId", s."SessionId", h."Handle", h."ConsumerId",
           pg_column_size(s."AttemptId") + pg_column_size(s."ReservationId")
           + pg_column_size(s."ActivationId") + pg_column_size(s."ActivationVersion")
           + octet_length(s."GrantId") + pg_column_size(s."OrganizationId")
           + pg_column_size(s."PolicyRevision") + octet_length(s."SessionId")
           + pg_column_size(s."ExecutionId") + pg_column_size(s."RequestId")
           + pg_column_size(s."ReservedAt") + coalesce(pg_column_size(s."FinishedAt"), 0)
           + octet_length(s."State") AS start_bytes
    FROM activations a
    JOIN public."MemberHandleIntents" h ON h."ActivationId" = a."Id" AND h."GrantId" = a."GrantId"
    JOIN public."MemberBackendIntents" b ON b."Handle" = h."Handle"
    JOIN public."MemberActionStarts" s ON s."SessionId" = b."SessionId"
        AND s."OrganizationId" = a.organization_id AND s."ActivationId" = a."Id"
        AND s."GrantId" = a."GrantId" AND s."ActivationVersion" = h."ActivationVersion"
), start_totals AS (
    -- A start without outputs still costs space. Never repeat it for each stage.
    SELECT count(*) AS starts, coalesce(sum(start_bytes), 0) AS start_bytes
    FROM starts
), stage_totals AS (
    -- One transfer at most per publication and one write per (handle, reservation).
    -- Use scalar sizes, not pg_column_size(row) which includes layout-dependent overhead.
    SELECT count(*) AS outputs,
           coalesce(sum(pg_column_size(o."AttemptId") + octet_length(o."Stage")
               + pg_column_size(o."ReservationId") + pg_column_size(o."ActivationId")
               + octet_length(o."GrantId") + octet_length(o."Digest") + pg_column_size(o."ReservedAt")
               + coalesce(pg_column_size(o."InvokedAt"), 0) + coalesce(pg_column_size(o."FinishedAt"), 0)
               + octet_length(o."State")), 0) AS output_bytes,
           count(t."AttemptId") AS transfers,
           coalesce(sum(pg_column_size(t."AttemptId") + octet_length(t."Handle")
               + pg_column_size(t."ReceiverId") + octet_length(t."SessionId")
               + pg_column_size(t."ReservedAt") + coalesce(pg_column_size(t."ClaimedAt"), 0)
               + coalesce(pg_column_size(t."FinishedAt"), 0) + pg_column_size(t."Withheld")
               + pg_column_size(t."ActionId") + pg_column_size(t."SourceReservationId")
               + pg_column_size(t."PublicationId") + octet_length(t."ReplyDigest")
               + coalesce(pg_column_size(t."ActionClaimId"), 0)
               + coalesce(pg_column_size(t."ActionFinishId"), 0)), 0) AS transfer_bytes,
           count(w."AttemptId") AS http_writes,
           coalesce(sum(octet_length(w."Handle") + pg_column_size(w."AttemptId")
               + pg_column_size(w."ActivationId") + pg_column_size(w."ActivationVersion")
               + octet_length(w."GrantId") + octet_length(w."ConsumerId") + octet_length(w."Stamp")
               + pg_column_size(w."ReservedAt") + coalesce(pg_column_size(w."ConfirmedAt"), 0)), 0) AS http_write_bytes
    FROM starts s
    JOIN public."MemberActionOutputs" o ON o."AttemptId" = s."AttemptId"
        AND o."ActivationId" = s."ActivationId" AND o."GrantId" = s."GrantId"
    LEFT JOIN public."MemberTransferAttempts" t ON o."Stage" = 'publication'
        AND t."ActionId" = s."AttemptId" AND t."SourceReservationId" = s."ReservationId"
        AND t."PublicationId" = o."ReservationId" AND t."Handle" = s."Handle"
        AND t."SessionId" = s."SessionId" AND t."ReplyDigest" = o."Digest"
    LEFT JOIN public."MemberResponseWrites" w ON o."Stage" = 'http'
        AND w."Handle" = s."Handle" AND w."AttemptId" = o."ReservationId"
        AND w."ActivationId" = s."ActivationId" AND w."ActivationVersion" = s."ActivationVersion"
        AND w."GrantId" = s."GrantId" AND w."ConsumerId" = s."ConsumerId"
        AND w."ReservedAt" = o."ReservedAt"
)
SELECT statement_timestamp() AS as_of, t.organization_present, s.starts, s.start_bytes,
       o.outputs, o.output_bytes, o.transfers, o.transfer_bytes, o.http_writes, o.http_write_bytes
FROM target t CROSS JOIN start_totals s CROSS JOIN stage_totals o
WHERE t.organization_present OR EXISTS (SELECT 1 FROM activations);

ROLLBACK;
