-- Isolated CI database only. All fixture data is rolled back.
BEGIN;
DO $$
DECLARE
    s uuid := '00000000-0000-0000-0000-000000000001';
    r uuid := '00000000-0000-0000-0000-000000000002';
    r2 uuid := '00000000-0000-0000-0000-000000000003';
    k text := 'id:' || repeat('a',64);
    h text := repeat('b',64);
    result text;
BEGIN
    INSERT INTO integrations.subscriptions(id,provider,product,auth_method,enabled)
    VALUES(s,'synthetic','booking-status','oauth2',true);
    result := integrations.accept_receipt(r,s,k,h,convert_to('{}','UTF8'),now());
    IF result <> 'accepted' THEN RAISE EXCEPTION 'expected accepted'; END IF;
    result := integrations.accept_receipt(r2,s,k,h,convert_to('{}','UTF8'),now());
    IF result <> 'duplicate' THEN RAISE EXCEPTION 'expected duplicate'; END IF;
    result := integrations.accept_receipt(r2,s,k,repeat('c',64),convert_to('{"changed":true}','UTF8'),now());
    IF result <> 'conflict' THEN RAISE EXCEPTION 'expected conflict'; END IF;
    IF (SELECT count(*) FROM integrations.webhook_receipts WHERE subscription_id=s) <> 1
        OR (SELECT count(*) FROM integrations.outbox WHERE receipt_id=r) <> 1
        THEN RAISE EXCEPTION 'receipt/outbox cardinality'; END IF;
    UPDATE integrations.subscriptions SET enabled=false WHERE id=s;
    BEGIN
        PERFORM integrations.accept_receipt(r2,s,k,h,convert_to('{}','UTF8'),now());
        RAISE EXCEPTION 'disabled subscription accepted';
    EXCEPTION WHEN insufficient_privilege THEN NULL;
    END;
END;
$$;
ROLLBACK;
