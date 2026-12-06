import base64, hashlib, hmac, json, sys, time
from urllib.request import Request, urlopen
from urllib.error import HTTPError
key=b"ci_fixture_webhook_staff_key_32_bytes_only"
def token(scope, use=None):
    def enc(x): return base64.urlsafe_b64encode(json.dumps(x).encode()).rstrip(b"=").decode()
    claims={"iss":"DholeAuthService","aud":"DholeEcosystem","sub":"00000000-0000-4000-8000-000000000001","exp":int(time.time())+120,"scope":scope}
    if use: claims["token_use"]=use
    raw=enc({"alg":"HS256","typ":"JWT"})+"."+enc(claims)
    return raw+"."+base64.urlsafe_b64encode(hmac.new(key,raw.encode(),hashlib.sha256).digest()).rstrip(b"=").decode()
def request(path, bearer=None):
    req=Request("http://127.0.0.1:"+sys.argv[1]+"/api/integrations/webhooks/"+path,headers={"Authorization":"Bearer "+bearer} if bearer else {})
    try:
        with urlopen(req,timeout=5) as res: return res.status,json.load(res)
    except HTTPError as exc: return exc.code,None
for path in ("status","subscriptions","receipts"):
    assert request(path)[0]==401
    assert request(path,token("pricing.view"))[0]==403
    assert request(path,token("integrations.webhooks.read","webhook_client"))[0]==403
    code,data=request(path,token("integrations.webhooks.read"))
    assert code==200
    if path=="status": assert data["ingressEnabled"] is False and data["version"]=="0.2.0"
    else: assert isinstance(data["items"],list) and isinstance(data["total"],int)
code,data=request("receipts?page=1&pageSize=1",token("integrations.webhooks.read"))
assert code==200 and data["pageSize"]==1 and len(data["items"])<=1
assert all("rawPayload" not in item and "payloadSha256" not in item for item in data["items"])
print("PASS employee authorization, paginated metadata, disabled public ingress")
