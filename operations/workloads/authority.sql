-- Install once. The trusted policy publisher writes these tables. Gateways only need SELECT.
CREATE SCHEMA workload_authority;

CREATE TABLE workload_authority.policies (
    organization uuid PRIMARY KEY,
    revision bigint NOT NULL CHECK (revision > 0)
);

-- A row not seen at the current organization revision is retired. Retain its highest
-- generation even when subsequent snapshots omit its identifier.
CREATE TABLE workload_authority.entries (
    organization uuid NOT NULL REFERENCES workload_authority.policies,
    kind text NOT NULL CHECK (kind IN ('registration', 'grant')),
    id text COLLATE "C" NOT NULL,
    generation bigint NOT NULL CHECK (generation > 0),
    last_seen bigint NOT NULL CHECK (last_seen > 0),
    identity jsonb NOT NULL,
    PRIMARY KEY (organization, kind, id)
);
