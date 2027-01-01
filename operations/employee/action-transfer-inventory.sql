-- Open restricted transfers for one authorized case and its original approval.
-- The two receiver counts are disjoint subsets of the open transfers.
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
SELECT statement_timestamp() AS as_of, report.*
FROM target t CROSS JOIN LATERAL (
    SELECT count(*) AS open_claimed_transfers,
           count(*) FILTER (WHERE invoked) AS invoked_receivers,
           min(invoked_at) FILTER (WHERE invoked) AS oldest_receiver_invoked_at,
           count(*) FILTER (WHERE returned) AS returned_receivers,
           min(returned_at) FILTER (WHERE returned) AS oldest_receiver_returned_at,
           -- Claims can precede both callback timestamps. Age the entire open set.
           min(claimed_at) AS oldest_claimed_at
    FROM (
        SELECT x."ClaimedAt" AS claimed_at, r."InvokedAt" AS invoked_at, r."FinishedAt" AS returned_at,
               r."State" = 'invoked' AND r."InvokedAt" IS NOT NULL AND r."FinishedAt" IS NULL AS invoked,
               r."State" = 'returned' AND r."FinishedAt" IS NOT NULL AS returned
        FROM public."MemberHandleIntents" h
        JOIN public."MemberBackendIntents" b ON b."Handle" = h."Handle"
        JOIN public."MemberActionStarts" s ON s."SessionId" = b."SessionId"
            AND s."ActivationId" = h."ActivationId" AND s."GrantId" = h."GrantId"
            -- Compare the retained opening version even after withdrawal rotates the live version.
            AND s."ActivationVersion" = h."ActivationVersion"
            AND s."OrganizationId" = t.organization_id AND s."State" = 'started'
        JOIN public."MemberTransferAttempts" x ON x."ActionId" = s."AttemptId"
            AND x."SourceReservationId" = s."ReservationId"
            AND x."Handle" = h."Handle" AND x."SessionId" = s."SessionId"
        -- An outstanding claim can lack a returned publication or a receiver outcome.
        -- Keep it in the total without attributing either stage to a different start.
        LEFT JOIN public."MemberActionOutputs" p ON p."AttemptId" = s."AttemptId"
            AND p."Stage" = 'publication' AND p."ReservationId" = x."PublicationId"
            AND p."ActivationId" = s."ActivationId" AND p."GrantId" = s."GrantId"
            AND p."Digest" = x."ReplyDigest" AND p."State" = 'returned' AND p."FinishedAt" IS NOT NULL
        LEFT JOIN public."MemberActionOutputs" r ON r."AttemptId" = p."AttemptId"
            AND r."Stage" = 'receiver' AND r."ActivationId" = s."ActivationId" AND r."GrantId" = s."GrantId"
            AND r."Digest" = x."ReplyDigest"
        WHERE h."ActivationId" = t.activation_id AND h."GrantId" = t.grant_id
          AND x."ClaimedAt" IS NOT NULL AND x."ActionClaimId" IS NOT NULL
          AND x."FinishedAt" IS NULL AND x."ActionFinishId" IS NULL AND NOT x."Withheld"
    ) matched
) report;

ROLLBACK;
