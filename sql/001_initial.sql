-- Candidate schema. Apply only in the isolated integration service database.
CREATE SCHEMA IF NOT EXISTS integrations;
CREATE TABLE IF NOT EXISTS integrations.subscriptions (
    id uuid PRIMARY KEY,
    provider text NOT NULL CHECK (length(provider) BETWEEN 1 AND 100),
    product text NOT NULL CHECK (length(product) BETWEEN 1 AND 100),
    enabled boolean NOT NULL DEFAULT false,
    auth_method text NOT NULL CHECK (auth_method IN ('oauth2','hmac','api_key')),
    created_at timestamptz NOT NULL DEFAULT now()
);
CREATE TABLE IF NOT EXISTS integrations.webhook_receipts (
    id uuid PRIMARY KEY,
    subscription_id uuid NOT NULL REFERENCES integrations.subscriptions(id),
    delivery_key text NOT NULL CHECK (delivery_key ~ '^(body|id):[a-f0-9]{64}$'),
    payload_sha256 text NOT NULL CHECK (payload_sha256 ~ '^[a-f0-9]{64}$'),
    raw_payload bytea NOT NULL CHECK (octet_length(raw_payload) BETWEEN 1 AND 1048576),
    received_at timestamptz NOT NULL DEFAULT now(),
    UNIQUE (subscription_id, delivery_key)
);
CREATE TABLE IF NOT EXISTS integrations.outbox (
    event_id uuid PRIMARY KEY,
    receipt_id uuid NOT NULL UNIQUE REFERENCES integrations.webhook_receipts(id),
    event_type text NOT NULL DEFAULT 'integrations.webhook.received.v1',
    created_at timestamptz NOT NULL DEFAULT now(),
    attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
    next_attempt_at timestamptz NOT NULL DEFAULT now(),
    processed_at timestamptz,
    dead_lettered_at timestamptz
);
CREATE INDEX IF NOT EXISTS integrations_outbox_pending
ON integrations.outbox(next_attempt_at, event_id)
WHERE processed_at IS NULL AND dead_lettered_at IS NULL;
CREATE TABLE IF NOT EXISTS integrations.inbox (
    consumer text NOT NULL,
    event_id uuid NOT NULL,
    processed_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (consumer, event_id)
);

-- Invoke in READ COMMITTED, commit before HTTP acknowledgment. No public
-- execution grant; application role and migration owner must be distinct.
CREATE OR REPLACE FUNCTION integrations.accept_receipt(
    p_receipt_id uuid, p_subscription_id uuid, p_delivery_key text,
    p_payload_sha256 text, p_raw_payload bytea, p_received_at timestamptz
) RETURNS text LANGUAGE plpgsql SECURITY INVOKER AS $$
DECLARE v_id uuid; v_hash text;
BEGIN
    PERFORM 1 FROM integrations.subscriptions
    WHERE id = p_subscription_id AND enabled FOR SHARE;
    IF NOT FOUND THEN RAISE EXCEPTION 'Subscription unavailable' USING ERRCODE = '42501'; END IF;
    INSERT INTO integrations.webhook_receipts
        (id, subscription_id, delivery_key, payload_sha256, raw_payload, received_at)
    VALUES (p_receipt_id, p_subscription_id, p_delivery_key, p_payload_sha256, p_raw_payload, p_received_at)
    ON CONFLICT (subscription_id, delivery_key) DO NOTHING RETURNING id INTO v_id;
    IF v_id IS NOT NULL THEN
        INSERT INTO integrations.outbox(event_id, receipt_id) VALUES (v_id, v_id);
        RETURN 'accepted';
    END IF;
    SELECT payload_sha256 INTO STRICT v_hash FROM integrations.webhook_receipts
    WHERE subscription_id = p_subscription_id AND delivery_key = p_delivery_key;
    IF v_hash = p_payload_sha256 THEN RETURN 'duplicate'; END IF;
    RETURN 'conflict';
END;
$$;
REVOKE ALL ON FUNCTION integrations.accept_receipt(uuid,uuid,text,text,bytea,timestamptz) FROM PUBLIC;

-- Rolling Tryout quota reservation; per isolated environment; no credential data.
CREATE TABLE IF NOT EXISTS integrations.hapag_schedule_quota (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    reserved_at timestamptz NOT NULL
);
CREATE INDEX IF NOT EXISTS hapag_schedule_quota_time ON integrations.hapag_schedule_quota(reserved_at);

-- Outbound credentials: versioned authenticated encryption, no plaintext columns.
CREATE TABLE IF NOT EXISTS integrations.carrier_credentials (
    provider text PRIMARY KEY CHECK (length(provider) BETWEEN 1 AND 100),
    revision bigint NOT NULL CHECK (revision > 0),
    encrypted_credentials bytea NOT NULL CHECK (octet_length(encrypted_credentials) BETWEEN 30 AND 32768),
    key_id text NOT NULL CHECK (key_id ~ '^[A-F0-9]{64}$'),
    updated_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
CREATE TABLE IF NOT EXISTS integrations.carrier_credential_audit (
    provider text NOT NULL, revision bigint NOT NULL, actor text NOT NULL CHECK (length(actor) BETWEEN 1 AND 200),
    changed_at timestamptz NOT NULL DEFAULT clock_timestamp(), PRIMARY KEY(provider, revision)
);

CREATE TABLE IF NOT EXISTS integrations.webhook_oauth_credentials (
    subscription_id uuid PRIMARY KEY REFERENCES integrations.subscriptions(id),
    secret_hash bytea NOT NULL CHECK (octet_length(secret_hash)=32),
    rotated_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
CREATE TABLE IF NOT EXISTS integrations.webhook_oauth_tokens (
    token_hash bytea PRIMARY KEY CHECK (octet_length(token_hash)=32),
    subscription_id uuid NOT NULL REFERENCES integrations.webhook_oauth_credentials(subscription_id),
    expires_at timestamptz NOT NULL
);
CREATE INDEX IF NOT EXISTS webhook_oauth_tokens_subscription_expiry ON integrations.webhook_oauth_tokens(subscription_id,expires_at);
