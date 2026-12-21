-- Install once, separately from application migrations. No default budgets.
-- Provision pools out of band. Keep their identity and window length stable.
-- The coordinator needs access to the ledger, never to change budget columns.
CREATE SCHEMA workload_capacity;

CREATE TABLE workload_capacity.pools (
    organization uuid NOT NULL,
    traffic integer NOT NULL CHECK (traffic IN (1, 2)),
    version bigint NOT NULL CHECK (version > 0),
    window_ms bigint NOT NULL CHECK (window_ms > 0),
    lease_ms bigint NOT NULL CHECK (lease_ms > 0),
    total_concurrent integer NOT NULL CHECK (total_concurrent > 0),
    total_requests integer NOT NULL CHECK (total_requests > 0),
    total_bytes bigint NOT NULL CHECK (total_bytes > 0),
    workload_concurrent integer NOT NULL CHECK (workload_concurrent > 0),
    workload_requests integer NOT NULL CHECK (workload_requests > 0),
    workload_bytes bigint NOT NULL CHECK (workload_bytes > 0),
    customer_concurrent integer NOT NULL CHECK (customer_concurrent > 0),
    customer_requests integer NOT NULL CHECK (customer_requests > 0),
    customer_bytes bigint NOT NULL CHECK (customer_bytes > 0),
    observed_ms bigint NOT NULL DEFAULT 0,
    PRIMARY KEY (organization, traffic)
);

CREATE FUNCTION workload_capacity.check_revision() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF (NEW.organization, NEW.traffic, NEW.window_ms) <> (OLD.organization, OLD.traffic, OLD.window_ms)
        OR NEW.version <= OLD.version THEN
        RAISE EXCEPTION 'Capacity policy requires a stable pool and a newer version';
    END IF;
    RETURN NEW;
END $$;

CREATE TRIGGER check_revision BEFORE UPDATE OF organization, traffic, window_ms, version, lease_ms,
    total_concurrent, total_requests, total_bytes, workload_concurrent, workload_requests, workload_bytes,
    customer_concurrent, customer_requests, customer_bytes ON workload_capacity.pools
    FOR EACH ROW EXECUTE FUNCTION workload_capacity.check_revision();

CREATE TABLE workload_capacity.permits (
    organization uuid NOT NULL,
    traffic integer NOT NULL,
    attempt uuid NOT NULL,
    permit uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    worker uuid NOT NULL,
    workload uuid NOT NULL,
    customer uuid,
    version bigint NOT NULL,
    bytes bigint NOT NULL CHECK (bytes >= 0),
    deadline_ms bigint NOT NULL,
    window_end_ms bigint NOT NULL,
    expires_ms bigint NOT NULL,
    started boolean NOT NULL DEFAULT false,
    finished boolean NOT NULL DEFAULT false,
    FOREIGN KEY (organization, traffic) REFERENCES workload_capacity.pools,
    UNIQUE (organization, traffic, attempt),
    CHECK ((traffic = 2) = (customer IS NOT NULL))
);

CREATE INDEX permits_window ON workload_capacity.permits (organization, traffic, window_end_ms);
CREATE INDEX permits_active ON workload_capacity.permits (organization, traffic, worker) WHERE NOT finished;
CREATE INDEX permits_cleanup ON workload_capacity.permits
    (organization, traffic, (greatest(window_end_ms, deadline_ms, CASE WHEN finished THEN 0 ELSE expires_ms END)))
    WHERE finished OR NOT started;

CREATE TABLE workload_capacity.stopped_workers (
    organization uuid NOT NULL,
    traffic integer NOT NULL,
    worker uuid NOT NULL,
    PRIMARY KEY (organization, traffic, worker),
    FOREIGN KEY (organization, traffic) REFERENCES workload_capacity.pools
);

-- Every transition takes the same lock before inspecting the ledger. Under READ COMMITTED
-- these volatile functions see fresh snapshots after locking. Never resurrect an expired
-- reservation on wall-clock rollback. Only cleanup may wait briefly behind another writer.
CREATE FUNCTION workload_capacity.lock_pool(org uuid, class integer, cleanup boolean)
RETURNS workload_capacity.pools LANGUAGE plpgsql SET lock_timeout = '250ms' AS $$
DECLARE
    p workload_capacity.pools;
BEGIN
    IF cleanup THEN
        PERFORM 1 FROM workload_capacity.pools WHERE organization = org AND traffic = class FOR UPDATE;
    ELSE
        PERFORM 1 FROM workload_capacity.pools WHERE organization = org AND traffic = class FOR UPDATE NOWAIT;
    END IF;
    IF NOT FOUND THEN RETURN NULL; END IF;
    UPDATE workload_capacity.pools
    SET observed_ms = greatest(observed_ms, floor(extract(epoch FROM clock_timestamp()) * 1000)::bigint)
    WHERE organization = org AND traffic = class RETURNING * INTO p;
    RETURN p;
END $$;

CREATE FUNCTION workload_capacity.reserve(org uuid, class integer, owner_id uuid, attempt_id uuid,
    workload_id uuid, customer_id uuid, cost bigint, deadline bigint, revision bigint)
RETURNS TABLE (decision text, token uuid, expires bigint) LANGUAGE plpgsql AS $$
DECLARE
    p workload_capacity.pools := workload_capacity.lock_pool(org, class, false);
    t bigint := p.observed_ms;
    window_end bigint;
    fits boolean;
BEGIN
    IF p.version IS DISTINCT FROM revision THEN
        decision := 'Unavailable';
    ELSIF deadline <= t OR deadline > t + 30000
        OR EXISTS (SELECT FROM workload_capacity.stopped_workers
                   WHERE organization = org AND traffic = class AND worker = owner_id)
        OR EXISTS (SELECT FROM workload_capacity.permits
                   WHERE organization = org AND traffic = class AND attempt = attempt_id) THEN
        decision := 'Denied';
    ELSE
        -- Keep spent charges through the fixed window, tombstones through the RPC deadline,
        -- and executing slots without a time limit. Bound work after a quiet period.
        DELETE FROM workload_capacity.permits WHERE permit IN (
            SELECT permit FROM workload_capacity.permits
            WHERE organization = org AND traffic = class AND (finished OR NOT started)
                AND greatest(window_end_ms, deadline_ms, CASE WHEN finished THEN 0 ELSE expires_ms END) <= t
            LIMIT 64
        );

        WITH usage AS (
            SELECT window_end_ms, bytes, workload = workload_id AS same_workload,
                   customer = customer_id AS same_customer, window_end_ms > t AS charged,
                   NOT finished AND (started OR expires_ms > t) AS active
            FROM workload_capacity.permits
            WHERE organization = org AND traffic = class
                AND (window_end_ms > t OR (NOT finished AND (started OR expires_ms > t)))
        )
        SELECT coalesce(max(window_end_ms) FILTER (WHERE charged), t + p.window_ms),
            count(*) FILTER (WHERE active) < p.total_concurrent
            AND count(*) FILTER (WHERE charged) < p.total_requests
            AND coalesce(sum(bytes) FILTER (WHERE charged), 0) + cost <= p.total_bytes
            AND count(*) FILTER (WHERE same_workload AND active) < p.workload_concurrent
            AND count(*) FILTER (WHERE same_workload AND charged) < p.workload_requests
            AND coalesce(sum(bytes) FILTER (WHERE same_workload AND charged), 0) + cost <= p.workload_bytes
            AND (class = 1 OR (
                count(*) FILTER (WHERE same_customer AND active) < p.customer_concurrent
                AND count(*) FILTER (WHERE same_customer AND charged) < p.customer_requests
                AND coalesce(sum(bytes) FILTER (WHERE same_customer AND charged), 0) + cost <= p.customer_bytes))
        INTO window_end, fits FROM usage;

        IF fits THEN
            INSERT INTO workload_capacity.permits
                (organization, traffic, worker, attempt, workload, customer, version, bytes,
                 deadline_ms, window_end_ms, expires_ms)
            VALUES (org, class, owner_id, attempt_id, workload_id, customer_id, revision, cost,
                    deadline, window_end, t + p.lease_ms)
            RETURNING permit, expires_ms INTO token, expires;
            decision := 'Admitted';
        ELSE
            decision := 'Overloaded';
        END IF;
    END IF;
    RETURN NEXT;
END $$;

CREATE FUNCTION workload_capacity.start_permit(org uuid, class integer, owner_id uuid, token uuid)
RETURNS boolean LANGUAGE plpgsql AS $$
DECLARE
    p workload_capacity.pools := workload_capacity.lock_pool(org, class, false);
BEGIN
    UPDATE workload_capacity.permits SET started = true
    WHERE organization = org AND traffic = class AND worker = owner_id AND permit = token
        AND NOT started AND NOT finished AND version = p.version AND expires_ms > p.observed_ms;
    RETURN FOUND;
END $$;

CREATE FUNCTION workload_capacity.finish_permit(org uuid, class integer, owner_id uuid, token uuid)
RETURNS boolean LANGUAGE plpgsql AS $$
DECLARE
    p workload_capacity.pools := workload_capacity.lock_pool(org, class, true);
    deliver boolean;
BEGIN
    UPDATE workload_capacity.permits SET finished = true
    WHERE organization = org AND traffic = class AND worker = owner_id AND permit = token AND NOT finished
    RETURNING started AND version = p.version AND expires_ms > p.observed_ms INTO deliver;
    RETURN coalesce(deliver, false);
END $$;

CREATE FUNCTION workload_capacity.fence_stopped_worker(org uuid, class integer, owner_id uuid)
RETURNS boolean LANGUAGE plpgsql AS $$
DECLARE
    p workload_capacity.pools := workload_capacity.lock_pool(org, class, true);
BEGIN
    IF p.version IS NULL THEN RETURN false; END IF;
    INSERT INTO workload_capacity.stopped_workers VALUES (org, class, owner_id) ON CONFLICT DO NOTHING;
    UPDATE workload_capacity.permits SET finished = true
    WHERE organization = org AND traffic = class AND worker = owner_id AND NOT finished;
    RETURN true;
END $$;
