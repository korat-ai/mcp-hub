-- Remote frames for one original HTTP service request. No document, caller or session identifiers.
-- Use a new psql session with ON_ERROR_STOP. NULL counts mean insufficient opening history.
BEGIN READ ONLY;
SET LOCAL lock_timeout = '2s';
SET LOCAL statement_timeout = '30s';
SET LOCAL TIME ZONE 'UTC';
SET LOCAL search_path = pg_catalog, pg_temp;

WITH target AS (
    -- Keep the original grant after withdrawal. A new approval has its own request.
    SELECT a."Id" AS activation_id, g."Id" AS grant_id, g."AgentClientId" AS consumer_id,
           q."SpaceId", q."ServerId", q."ExecutionBinding", q."DefinitionDigest",
           a."IssuedAt", least(a."ExpiresAt", a."PathExpiresAt") AS valid_until,
           o."ActivationVersion" AS original_version
    FROM public."MemberServiceRequests" q
    JOIN public."MemberActivations" a ON a."RequestId" = q."Id" AND a."AccountId" = q."EmployeeId"
    JOIN public."Grants" g ON g."MemberActivationId" = a."Id" AND g."Id" = a."GrantId"
        AND g."SpaceId" = q."SpaceId" AND g."McpServerId" = q."ServerId"
        AND g."ApprovedDefinitionDigest" = q."DefinitionDigest"
    -- A retired activation changes version, but the issuance counter keeps the original.
    LEFT JOIN public."MemberOpeningCoverages" o ON o."ActivationId" = a."Id" AND o."GrantId" = g."Id"
        AND (a."RevokedAt" IS NULL) = (a."Version" = o."ActivationVersion")
        AND o."HandleCount" = (SELECT count(*) FROM public."MemberHandleIntents" i WHERE i."ActivationId" = a."Id")
    WHERE q."Mode" = 'anonymousHttp'
      AND q."OrganizationId" = :'organization_id'::uuid AND q."Id" = :'request_id'::uuid
      AND q."OrganizationId" <> '00000000-0000-0000-0000-000000000000'::uuid
      AND q."Id" <> '00000000-0000-0000-0000-000000000000'::uuid
), frames AS MATERIALIZED (
    SELECT h."Handle", c."AttemptCount",
           s."Handle" IS NOT NULL AND t.original_version IS NOT NULL
               AND h."ActivationVersion" = t.original_version
               AND h."CreatedAt" >= t."IssuedAt" AND h."CreatedAt" < t.valid_until AS registered,
           x."AttemptId", b."SessionId" IS NOT NULL AS linked,
           CASE
             -- Older pilot databases predate the ActionId column. All their frames are ordinary.
             -- On newer schemas, include restricted transfers in the coverage check only.
             WHEN x."AttemptId" IS NULL OR to_jsonb(x)->>'ActionId' IS NOT NULL THEN NULL
             -- A reserved backend alone is insufficient. Retain sealed and ended sessions.
             WHEN proof."SessionId" IS NULL THEN 'unknown'
             WHEN x."FinishedAt" IS NULL AND x."ClaimedAt" IS NULL THEN 'reserved'
             WHEN x."FinishedAt" IS NULL THEN 'claimed'
             WHEN x."ClaimedAt" IS NULL THEN 'sender'
             WHEN x."Withheld" THEN 'receiver'
             ELSE 'returned'
           END AS outcome
    FROM target t
    JOIN public."MemberHandleIntents" h ON h."ActivationId" = t.activation_id AND h."GrantId" = t.grant_id
    LEFT JOIN public."MemberConsumerRegistrations" r ON r."Handle" = h."Handle"
        AND r."ConsumerId" = h."ConsumerId" AND r."ConsumerId" = t.consumer_id
    LEFT JOIN public."MemberReceiverStops" s ON s."Handle" = h."Handle" AND s."ReceiverId" = r."ReceiverId"
    LEFT JOIN public."MemberTransferCoverages" c ON c."Handle" = h."Handle" AND c."ReceiverId" = r."ReceiverId"
    LEFT JOIN public."MemberTransferAttempts" x ON x."Handle" = h."Handle"
    LEFT JOIN public."MemberBackendIntents" b ON b."Handle" = h."Handle" AND b."SessionId" = x."SessionId"
        AND x."ReceiverId" = r."ReceiverId" AND s."StartedAt" IS NOT NULL
    LEFT JOIN public."Sessions" admitted ON admitted."Id" = b."SessionId"
        AND b."ExecutionBinding" = t."ExecutionBinding" AND b."DefinitionDigest" = t."DefinitionDigest"
        AND b."CreatedAt" >= h."CreatedAt" AND b."CreatedAt" < t.valid_until
        AND b."Transport" = 'http_cloud' AND b."PublisherNodeId" = ''
        AND admitted."PublisherNodeId" = b."PublisherNodeId" AND admitted."GrantId" = h."GrantId"
        AND admitted."SpaceId" = t."SpaceId" AND admitted."McpServerId" = t."ServerId"
        AND admitted."AgentClientId" = h."ConsumerId" AND admitted."ClientNodeId" = 'cagg-sentinel'
        AND admitted."AgentConnectionId" = 'cagg-' || h."Handle"
    LEFT JOIN public."MemberSessionReceipts" proof ON proof."SessionId" = admitted."Id"
), per_opening AS (
    -- Keep openings without attempts. A missing counter is different from a recorded zero.
    SELECT registered AND "AttemptCount" IS NOT NULL AND "AttemptCount" = count("AttemptId")
               AND "AttemptCount" = count(*) FILTER (WHERE linked)
               AND count(*) FILTER (WHERE outcome = 'unknown') = 0 AS covered,
           count(*) FILTER (WHERE outcome = 'reserved') AS reserved,
           count(*) FILTER (WHERE outcome = 'claimed') AS claimed,
           count(*) FILTER (WHERE outcome = 'sender') AS sender,
           count(*) FILTER (WHERE outcome = 'receiver') AS receiver,
           count(*) FILTER (WHERE outcome = 'returned') AS returned
    FROM frames
    GROUP BY "Handle", registered, "AttemptCount"
)
SELECT statement_timestamp() AS as_of,
       count(*) AS openings,
       count(*) FILTER (WHERE NOT covered) AS incomplete_openings,
       CASE WHEN bool_and(covered) THEN sum(reserved)::bigint END AS reserved_unclaimed,
       CASE WHEN bool_and(covered) THEN sum(claimed)::bigint END AS claimed_unfinished,
       CASE WHEN bool_and(covered) THEN sum(sender)::bigint END AS sender_stopped,
       CASE WHEN bool_and(covered) THEN sum(receiver)::bigint END AS receiver_withheld,
       CASE WHEN bool_and(covered) THEN sum(returned)::bigint END AS writer_returned
FROM per_opening
HAVING EXISTS (SELECT 1 FROM target);

ROLLBACK;
