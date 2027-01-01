-- Check one proposed pilot scope and recipient before activation. See docs/operations/member-pilot.md.
-- This snapshot neither evaluates access nor changes the registration.
BEGIN READ ONLY;
SET LOCAL lock_timeout = '2s';
SET LOCAL statement_timeout = '30s';
SET LOCAL search_path = pg_catalog, pg_temp;

SELECT EXISTS (
    SELECT 1
    FROM public."OrganizationPublications" p
    JOIN public."OrganizationSpaceBindings" b ON b."Id" = p."BindingId"
    JOIN public."McpServers" s ON s."SpaceId" = b."SpaceId" AND s."Id" = p."ServerId"
        AND s."PublicationRevision" = p."SourceRevision"
    WHERE p."Id" = :'publication_id'::uuid AND p."RecipientId" = :'recipient_id'::uuid
      AND p."Approved" IS TRUE AND p."WithdrawnAt" IS NULL AND p."InvalidatedAt" IS NULL
      AND b."DetachedAt" IS NULL AND b."OrganizationId" = :'organization_id'::uuid
      AND b."SpaceId" COLLATE "C" = :'space_id' AND p."ServerId" COLLATE "C" = :'server_id'
      AND p."SourceRevision" = :'source_revision'::uuid
) AND EXISTS (
    SELECT 1
    FROM public."OpenIddictApplications" a
    WHERE a."ClientId" COLLATE "C" = :'client_id'
      AND a."ClientType" = 'public' AND a."ConsentType" = 'explicit'
      AND a."ConcurrencyToken" IS NOT NULL
      AND (a."Properties" IS NULL OR (jsonb_typeof(a."Properties"::jsonb) = 'object'
           AND NOT jsonb_exists(a."Properties"::jsonb, 'korat:dcr')))
      AND a."RedirectUris"::jsonb @> jsonb_build_array(:'redirect_uri'::text)
) AS setup_matches;

COMMIT;
