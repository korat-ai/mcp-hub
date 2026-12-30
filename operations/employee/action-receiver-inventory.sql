-- Follow-up to action-inventory.sql for a single authorized support case.
-- One result per matched original approval. No row for a mismatched case.
BEGIN READ ONLY;
SET LOCAL lock_timeout = '2s';
SET LOCAL statement_timeout = '30s';
SET LOCAL TIME ZONE 'UTC';
SET LOCAL search_path = pg_catalog, pg_temp;

WITH input AS (
    SELECT :'organization_id'::uuid AS organization_id, :'activation_id'::uuid AS activation_id
), target AS (
    SELECT i.*, a."GrantId" AS grant_id
    FROM input i
    JOIN public."MemberActivations" a ON a."Id" = i.activation_id
    JOIN public."MemberServiceRequests" q ON q."Id" = a."RequestId" AND q."OrganizationId" = i.organization_id
    JOIN public."Grants" g ON g."Id" = a."GrantId" AND g."MemberActivationId" = a."Id"
    WHERE i.organization_id <> '00000000-0000-0000-0000-000000000000'::uuid
      AND i.activation_id <> '00000000-0000-0000-0000-000000000000'::uuid
)
SELECT statement_timestamp() AS as_of, totals.*
FROM target t CROSS JOIN LATERAL (
    SELECT count(*) AS open_invoked_receivers,
           count(p."AttemptId") AS matched_receivers,
           min(r."InvokedAt") FILTER (WHERE p."AttemptId" IS NOT NULL) AS oldest_matched_invoked_at
    FROM public."MemberActionOutputs" r
    -- Retained bindings belong to the original start, even after revocation.
    JOIN public."MemberActionStarts" s ON s."AttemptId" = r."AttemptId"
        AND s."OrganizationId" = t.organization_id
        AND s."ActivationId" = r."ActivationId" AND s."GrantId" = r."GrantId"
    JOIN public."MemberBackendIntents" b ON b."SessionId" = s."SessionId"
    JOIN public."MemberHandleIntents" h ON h."Handle" = b."Handle"
        AND h."ActivationId" = s."ActivationId" AND h."GrantId" = s."GrantId"
        AND h."ActivationVersion" = s."ActivationVersion"
    -- Bind by the original start and reservations. Each start has at most
    -- one restricted transfer and one publication. Keep unmatched receivers.
    LEFT JOIN public."MemberTransferAttempts" x ON x."ActionId" = s."AttemptId"
        AND x."SourceReservationId" = s."ReservationId" AND x."Handle" = h."Handle"
        AND x."SessionId" = s."SessionId" AND x."ReplyDigest" = r."Digest"
        AND x."ClaimedAt" IS NOT NULL AND x."ActionClaimId" IS NOT NULL
        AND x."FinishedAt" IS NULL AND x."ActionFinishId" IS NULL AND NOT x."Withheld"
    LEFT JOIN public."MemberActionOutputs" p ON p."AttemptId" = x."ActionId"
        AND p."Stage" = 'publication' AND p."ReservationId" = x."PublicationId"
        AND p."ActivationId" = s."ActivationId" AND p."GrantId" = s."GrantId"
        AND p."Digest" = x."ReplyDigest" AND p."State" = 'returned' AND p."FinishedAt" IS NOT NULL
    WHERE r."ActivationId" = t.activation_id AND r."GrantId" = t.grant_id
      AND r."Stage" = 'receiver' AND r."State" = 'invoked' AND r."FinishedAt" IS NULL
) totals;

ROLLBACK;
