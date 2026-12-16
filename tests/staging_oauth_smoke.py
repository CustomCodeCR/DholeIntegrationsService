"""End-to-end staging only: a disposable synthetic subscription, no real carrier data."""
import hashlib, ipaddress, json, secrets, subprocess, sys, time, urllib.parse, uuid
from urllib.request import Request, build_opener, HTTPRedirectHandler, ProxyHandler
from urllib.error import HTTPError

pg, origin, direct_ip = sys.argv[1:]
assert origin == "https://dhole-api.customcodecr.com"
address = ipaddress.ip_address(direct_ip)
assert address.version == 4 and address.is_private
direct_origin = f"http://{address}:8080"
class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None
opener = build_opener(ProxyHandler({}), NoRedirect())
sid = str(uuid.uuid4())
secret = secrets.token_hex(32)
digest = hashlib.sha256(secret.encode()).hexdigest()
provider = "dhole-staging-smoke"
product = "booking-status"
def sql(statement):
    return subprocess.check_output(["docker","exec","-i",pg,"sh","-ec",
        'psql -U "$POSTGRES_USER" -d dhole_webhooks -At -v ON_ERROR_STOP=1'],
        input=statement,text=True,timeout=20).strip()
def request(path, data, *, form=False, token=None, base=origin):
    headers={"Content-Type":"application/x-www-form-urlencoded" if form else "application/json"}
    if token: headers["Authorization"]="Bearer "+token
    body=urllib.parse.urlencode(data).encode() if form else json.dumps(data).encode()
    try:
        with opener.open(Request(base+path, data=body, headers=headers, method="POST"),timeout=15) as response:
            raw=response.read(65536)
            return response.status, json.loads(raw) if raw else None
    except HTTPError as error:
        safe_codes = {"invalid_client","invalid_request","invalid_target","invalid_scope",
                      "unsupported_grant_type","temporarily_unavailable",
                      "Gateway.Timeout","Gateway.DestinationUnavailable"}
        try:
            data = json.loads(error.read(4096))
            value = (data.get("error") or data.get("code")) if isinstance(data, dict) else None
            safe_code = value if isinstance(value, str) and value in safe_codes else "unclassified"
        except (ValueError, UnicodeError):
            safe_code = "non-json"
        return error.code, {"safeError":safe_code}
def require_token(label, code, result):
    error = result.get("safeError", "none") if isinstance(result, dict) else "none"
    assert code == 200 and isinstance(result, dict) and result.get("token_type") == "Bearer" and isinstance(result.get("access_token"), str), f"{label}: HTTP {code}; OAuth error {error}"
    print(f"PASS {label}: HTTP {code}", flush=True)
    return result["access_token"]

try:
    sql(f"""BEGIN;
    INSERT INTO integrations.subscriptions(id,provider,product,enabled,auth_method)
    VALUES('{sid}','{provider}','{product}',true,'oauth2');
    INSERT INTO integrations.webhook_oauth_credentials(subscription_id,secret_hash)
    VALUES('{sid}',decode('{digest}','hex'));
    COMMIT;""")
    grant={"grant_type":"client_credentials","client_id":sid,"client_secret":secret}
    code,result=request("/api/webhooks/oauth/token",grant,form=True,base=direct_origin)
    require_token("Direct IntegrationsService OAuth", code, result)
    code,result=request("/api/webhooks/oauth/token",grant,form=True)
    token=require_token("Public Gateway OAuth", code, result)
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
