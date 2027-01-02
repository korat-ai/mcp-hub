-- Check one pilot scope and one or two recipients. See docs/operations/member-pilot.md.
-- This snapshot neither evaluates access nor changes the registration.
BEGIN READ ONLY;
SET LOCAL lock_timeout = '2s';
SET LOCAL statement_timeout = '30s';
SET LOCAL search_path = pg_catalog, pg_temp;

-- Pair the IDs by position. A missing partner produces a NULL and cannot
-- join. Count against all requested pairs so a partial match cannot pass.
WITH requested AS (
    SELECT * FROM unnest(
        string_to_array(:'publication_id'::text, ',')::uuid[],
        string_to_array(:'recipient_id'::text, ',')::uuid[]
    ) AS pairs(publication_id, recipient_id)
)
SELECT (
    SELECT count(*) BETWEEN 1 AND 2
       AND count(DISTINCT p."RecipientId") = (SELECT count(*) FROM requested)
       AND count(DISTINCT p."BindingId") = 1
    FROM requested r
    JOIN public."OrganizationPublications" p
        ON p."Id" = r.publication_id AND p."RecipientId" = r.recipient_id
    JOIN public."OrganizationSpaceBindings" b ON b."Id" = p."BindingId"
    JOIN public."McpServers" s ON s."SpaceId" = b."SpaceId" AND s."Id" = p."ServerId"
        AND s."PublicationRevision" = p."SourceRevision"
    WHERE p."Approved" IS TRUE AND p."WithdrawnAt" IS NULL AND p."InvalidatedAt" IS NULL
      AND b."DetachedAt" IS NULL AND b."OrganizationId" = :'organization_id'::uuid
      AND b."SpaceId" COLLATE "C" = :'space_id' AND p."ServerId" COLLATE "C" = :'server_id'
      AND p."SourceRevision" = :'source_revision'::uuid
) AND EXISTS (
    SELECT 1
    FROM public."OpenIddictApplications" a
    WHERE a."ClientId" COLLATE "C" = :'client_id'
      AND a."ClientType" = 'public' AND a."ConsentType" = 'explicit'
      AND a."ConcurrencyToken" IS NOT NULL
      -- Minimum for PermitsExchange(offline: false). Refresh is optional.
      AND a."Permissions"::jsonb @> '["ept:authorization", "ept:token", "gt:authorization_code",
                                       "rst:code", "scp:korat:mcp"]'::jsonb
      AND NOT jsonb_path_exists(a."Permissions"::jsonb, '$[*] ? (@.type() != "string")')
      AND (a."Properties" IS NULL OR (jsonb_typeof(a."Properties"::jsonb) = 'object'
           AND NOT jsonb_exists(a."Properties"::jsonb, 'korat:dcr')))
      AND a."RedirectUris"::jsonb @> jsonb_build_array(:'redirect_uri'::text)
) AS setup_matches;

COMMIT;
