"""One-off staging-only diagnostic. No provider credentials or production access."""
import hashlib, ipaddress, json, secrets, subprocess, urllib.parse, uuid
from urllib.request import Request, build_opener, ProxyHandler, HTTPRedirectHandler
from urllib.error import HTTPError, URLError

def docker(*args):
    return subprocess.check_output(["docker", *args], text=True, timeout=15).strip()

def isolated(project, service):
    ids = docker("ps", "-q", "--filter", f"label=com.docker.compose.project={project}",
                 "--filter", f"label=com.docker.compose.service={service}").splitlines()
    assert len(ids) == 1, f"Cannot prove staging service identity: {service}"
    networks = json.loads(docker("inspect", "-f", "{{json .NetworkSettings.Networks}}", ids[0]))
    assert "dhole-staging" in networks and "dhole" not in networks
    return ids[0], networks["dhole-staging"]["IPAddress"]

pg, _ = isolated("dhole-staging-infra", "postgres")
api, ip = isolated("dhole-staging-integrations", "integrations-api")
gateway, _ = isolated("dhole-staging", "api-gateway")
assert "127.0.0.1:18080" in docker("port", gateway, "8080/tcp")
assert ipaddress.ip_address(ip).is_private
class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None
opener = build_opener(ProxyHandler({}), NoRedirect())
sid = str(uuid.uuid4())
secret = secrets.token_hex(32)
digest = hashlib.sha256(secret.encode()).hexdigest()
def sql(statement):
    return subprocess.check_output(["docker","exec","-i",pg,"sh","-ec",
        'psql -U "$POSTGRES_USER" -d dhole_webhooks -At -v ON_ERROR_STOP=1'],
        input=statement,text=True,timeout=20).strip()

def probe(label, base, grant):
    body = urllib.parse.urlencode(grant).encode()
    request = Request(base + "/api/webhooks/oauth/token", data=body,
        headers={"Content-Type":"application/x-www-form-urlencoded","Accept":"application/json"},
        method="POST")
    try:
        with opener.open(request, timeout=15) as resp:
            code, headers, raw = resp.status, resp.headers, resp.read(65536)
    except HTTPError as e:
        code, headers, raw = e.code, e.headers, e.read(65536)
    except (URLError, TimeoutError):
        print(label, "transport failure", flush=True)
        return None
    try:
        data = json.loads(raw)
        kind = "oauth-token" if isinstance(data, dict) and data.get("token_type") == "Bearer" else "json"
        safe = data.get("error") if isinstance(data,dict) else None
        if safe not in ("invalid_client","invalid_request","unsupported_grant_type","invalid_scope","invalid_target","temporarily_unavailable"): safe = None
    except (ValueError, UnicodeError):
        kind, safe = "non-json", None
    # Only print allowlisted metadata. Never response bodies, cookies, credentials or tokens.
    server = headers.get("Server", "").lower()
    server_kind = next((name for name in ("cloudflare","traefik","nginx","kestrel","apache") if name in server), "other")
    ray = headers.get("CF-Ray","")
    ray = ray if len(ray) <= 40 and all(c.isalnum() or c == "-" for c in ray) else ""
    content_type = headers.get("Content-Type","").lower()
    content_kind = "json" if "json" in content_type else "html" if "html" in content_type else "other"
    print(json.dumps({"hop":label,"status":code,"response":kind,"oauthError":safe,"server":server_kind,
        "content":content_kind,"cfRay":ray,"cfMitigated":headers.get("cf-mitigated")=="challenge"}),flush=True)
    return code

try:
    sql(f"""BEGIN;
    INSERT INTO integrations.subscriptions(id,provider,product,enabled,auth_method)
    VALUES('{sid}','dhole-staging-edge-diagnostic','booking-status',true,'oauth2');
    INSERT INTO integrations.webhook_oauth_credentials(subscription_id,secret_hash)
    VALUES('{sid}',decode('{digest}','hex'));
    COMMIT;""")
    grant={"grant_type":"client_credentials","client_id":sid,"client_secret":secret}
    bases=[("service",f"http://{ip}:8080"),("local-gateway","http://127.0.0.1:18080"),("public-edge","https://dhole-api.customcodecr.com")]
    statuses=[probe(label,base,grant) for label,base in bases]
    invalid=dict(grant,client_secret="0"*64)
    for label,base in bases:
        probe(label+"-invalid",base,invalid)
    assert statuses == [200,200,200], "One or more OAuth hops failed; see sanitized evidence above"
finally:
    sql(f"""BEGIN;
    UPDATE integrations.subscriptions SET enabled=false WHERE id='{sid}';
    DELETE FROM integrations.webhook_oauth_tokens WHERE subscription_id='{sid}';
    DELETE FROM integrations.webhook_oauth_credentials WHERE subscription_id='{sid}';
    COMMIT;""")
