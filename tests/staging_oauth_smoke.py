"""End-to-end staging only: a disposable synthetic subscription, no real carrier data."""
import hashlib, json, secrets, subprocess, sys, time, urllib.parse, uuid
from urllib.request import Request, urlopen
from urllib.error import HTTPError

pg, origin = sys.argv[1:]
assert origin == "https://dhole-api.customcodecr.com"
sid = str(uuid.uuid4())
secret = secrets.token_hex(32)
digest = hashlib.sha256(secret.encode()).hexdigest()
provider = "dhole-staging-smoke"
product = "booking-status"
def sql(statement):
    return subprocess.check_output(["docker","exec","-i",pg,"sh","-ec",
        'psql -U "$POSTGRES_USER" -d dhole_webhooks -At -v ON_ERROR_STOP=1'],
        input=statement,text=True,timeout=20).strip()
def request(path, data, *, form=False, token=None):
    headers={"Content-Type":"application/x-www-form-urlencoded" if form else "application/json"}
    if token: headers["Authorization"]="Bearer "+token
    body=urllib.parse.urlencode(data).encode() if form else json.dumps(data).encode()
    try:
        with urlopen(Request(origin+path, data=body, headers=headers, method="POST"),timeout=15) as response:
            raw=response.read()
            return response.status, json.loads(raw) if raw else None
    except HTTPError as error:
        return error.code, None

try:
    sql(f"""BEGIN;
    INSERT INTO integrations.subscriptions(id,provider,product,enabled,auth_method)
    VALUES('{sid}','{provider}','{product}',true,'oauth2');
    INSERT INTO integrations.webhook_oauth_credentials(subscription_id,secret_hash)
    VALUES('{sid}',decode('{digest}','hex'));
    COMMIT;""")
    grant={"grant_type":"client_credentials","client_id":sid,"client_secret":secret}
    code,result=request("/api/webhooks/oauth/token",grant,form=True)
    assert code==200 and result["token_type"]=="Bearer"
    token=result["access_token"]
    callback=f"/api/webhooks/{provider}/{product}"
    payload={"synthetic":True,"id":sid}
    assert request("/api/webhooks/other-provider/booking-status",payload,token=token)[0]==403
    assert request(callback,payload,token=token)[0]==200
    assert request(callback,payload,token=token)[0]==200
    assert sql(f"SELECT count(*) FROM integrations.webhook_receipts WHERE subscription_id='{sid}';")=="1"
    published=False
    for _ in range(20):
        if sql(f"""SELECT count(*) FROM integrations.outbox o JOIN integrations.webhook_receipts r
            ON o.receipt_id=r.id WHERE r.subscription_id='{sid}' AND o.processed_at IS NOT NULL;""")=="1":
            published=True
            break
        time.sleep(1)
    assert published, "Synthetic delivery was not published to Redis"
    print("PASS staging public OAuth, callback isolation, duplicate prevention and Redis outbox publication")
finally:
    # Retain the synthetic receipt/outbox for audit, but no usable token or subscription.
    sql(f"""BEGIN;
    UPDATE integrations.subscriptions SET enabled=false WHERE id='{sid}';
    DELETE FROM integrations.webhook_oauth_tokens WHERE subscription_id='{sid}';
    DELETE FROM integrations.webhook_oauth_credentials WHERE subscription_id='{sid}';
    COMMIT;""")
