import base64, hashlib, hmac, json, sys, time
from urllib.request import Request, urlopen
from urllib.error import HTTPError
from pathlib import Path
expected_version = json.loads((Path(__file__).resolve().parents[1] / "version.json").read_text())["version"]
key=b"ci_fixture_webhook_staff_key_32_bytes_only"
def token(scope, use=None):
    def enc(x): return base64.urlsafe_b64encode(json.dumps(x).encode()).rstrip(b"=").decode()
    claims={"iss":"DholeAuthService","aud":"DholeEcosystem","sub":"00000000-0000-4000-8000-000000000001","exp":int(time.time())+120,"scope":scope}
    if use: claims["token_use"]=use
    raw=enc({"alg":"HS256","typ":"JWT"})+"."+enc(claims)
    return raw+"."+base64.urlsafe_b64encode(hmac.new(key,raw.encode(),hashlib.sha256).digest()).rstrip(b"=").decode()
def request(path, bearer=None, method="GET", body=None):
    headers={"Authorization":"Bearer "+bearer} if bearer else {}
    if body is not None: headers["Content-Type"]="application/json"
    req=Request("http://127.0.0.1:"+sys.argv[1]+"/api/integrations/webhooks/"+path,headers=headers,method=method,data=json.dumps(body).encode() if body is not None else None)
    try:
        with urlopen(req,timeout=5) as res: return res.status,json.load(res)
    except HTTPError as exc: return exc.code,None
read_scopes = ["dhole.integrations.webhooks.status.view","dhole.integrations.webhooks.subscriptions.view","dhole.integrations.webhooks.receipts.view","dhole.integrations.carriers.status.view"]
write_scopes = ["dhole.integrations.webhooks.subscriptions.create","dhole.integrations.webhooks.subscriptions.edit","dhole.integrations.webhooks.oauth.credentials.issue","dhole.integrations.webhooks.subscriptions.set-enabled","dhole.integrations.carriers.credentials.edit","dhole.integrations.carriers.endpoints.test"]
for path, scope in zip(("status","subscriptions","receipts"),read_scopes):
    assert request(path)[0]==401
    assert request(path,token("pricing.view"))[0]==403
    assert request(path,token(scope,"webhook_client"))[0]==403
    assert request(path,token("integrations.webhooks.read"))[0]==403
    assert request(path,token("*"))[0]==403
    for other in read_scopes:
        if other != scope: assert request(path,token(other))[0]==403
    code,data=request(path,token(scope))
    assert code==200
    if path=="status": assert data["ingressEnabled"] is False and data["version"]==expected_version
    else: assert isinstance(data["items"],list) and isinstance(data["total"],int)
code,data=request("receipts?page=1&pageSize=1",token(read_scopes[2]))
assert code==200 and data["pageSize"]==1 and len(data["items"])<=1
assert all("rawPayload" not in item and "payloadSha256" not in item for item in data["items"])
print("PASS employee authorization, paginated metadata, disabled public ingress")

draft={"provider":"ci-carrier","product":"tracking","authMethod":"oauth2"}
read=token(" ".join(read_scopes))
manage=token(" ".join(read_scopes+write_scopes))
assert request("subscriptions",None,"POST",draft)[0]==401
assert request("subscriptions",read,"POST",draft)[0]==403
assert request("subscriptions",token("integrations.webhooks.manage"),"POST",draft)[0]==403
assert request("subscriptions",token("integrations.webhooks.read integrations.webhooks.manage"),"POST",draft)[0]==403
assert request("subscriptions",token(" ".join(read_scopes+write_scopes),"webhook_client"),"POST",draft)[0]==403
assert request("subscriptions",token(write_scopes[0]),"POST",draft)[0]==403
assert request("subscriptions",token(read_scopes[1]+" "+write_scopes[1]),"POST",draft)[0]==403
assert request("subscriptions",manage,"POST",dict(draft,authMethod="hmac"))[0]==400
assert request("subscriptions",manage,"POST",dict(draft,provider="../invalid"))[0]==400
code,created=request("subscriptions",token(read_scopes[1]+" "+write_scopes[0]),"POST",dict(draft,enabled=True))
assert code==201 and created["enabled"] is False
path="subscriptions/"+created["id"]
assert request(path,read,"PUT",draft)[0]==403
assert request(path,token(read_scopes[1]+" "+write_scopes[0]),"PUT",draft)[0]==403
code,edited=request(path,token(read_scopes[1]+" "+write_scopes[1]),"PUT",dict(draft,product="booking"))
assert code==200 and edited["product"]=="booking" and edited["enabled"] is False
assert request("subscriptions/00000000-0000-4000-8000-000000000000",manage,"PUT",draft)[0]==404
code,page=request("subscriptions?page=1&pageSize=100",read)
assert code==200 and any(x["id"]==created["id"] and x["product"]=="booking" and not x["enabled"] for x in page["items"])
print("PASS scoped draft creation, edit, validation and disabled state")

carrier='carriers/hapag-lloyd/'
assert request(carrier+'status')[0]==401
assert request(carrier+'status',token('pricing.view'))[0]==403
assert request(carrier+'status',token(read_scopes[1]))[0]==403
code,data=request(carrier+'status',token(read_scopes[3]))
assert code==200 and data['configured'] is False and data['enabled'] is False
assert 'clientId' not in data and 'clientSecret' not in data
probe={'receipt':'DEHAM','delivery':'CRLIO'}
assert request(carrier+'test',read,'POST',probe)[0]==403
assert request(carrier+'test',token(read_scopes[3]+" "+write_scopes[4]),'POST',probe)[0]==403
assert request(carrier+'test',token(read_scopes[3]+" "+write_scopes[5]),'POST',probe)[0]==409
print('PASS carrier status ACL and disabled probe; no live carrier calls')

creds={'clientId':'fixture-carrier-id','clientSecret':'fixture-carrier-secret','expectedRevision':0}
assert request(carrier+'credentials',read,'PUT',creds)[0]==403
assert request(carrier+'credentials',token('integrations.webhooks.manage'),'PUT',creds)[0]==403
assert request(carrier+'credentials',manage,'PUT',dict(creds,clientSecret=''))[0]==400
assert request(carrier+'credentials',token(read_scopes[3]+" "+write_scopes[5]),'PUT',creds)[0]==403
code,saved=request(carrier+'credentials',token(read_scopes[3]+" "+write_scopes[4]),'PUT',creds)
assert code==200 and saved=={'configured':True,'revision':1}
code,status=request(carrier+'status',read)
assert code==200 and status['configured'] and status['keyReady'] and status['credentialsUsable'] and not status['enabled']
assert status['revision']==1 and 'fixture-carrier' not in json.dumps(status)
assert request(carrier+'credentials',manage,'PUT',creds)[0]==409
code,rotated=request(carrier+'credentials',manage,'PUT',dict(creds,clientSecret='fixture-rotated',expectedRevision=1))
assert code==200 and rotated['revision']==2
assert request(carrier+'test',manage,'POST',probe)[0]==409
print('PASS encrypted database credential create/rotate, optimistic revision, scope and safe metadata')

maersk='carriers/maersk/'
other='carriers/future-carrier/'
assert request(maersk+'status',read)[1]['credentialKind']=='consumer-key'
assert request(maersk+'credentials',read,'PUT',creds)[0]==403
mc=dict(creds,clientId='fixture-maersk-id',clientSecret='fixture-maersk-secret',customerCodes=['000123','456'])
assert request(maersk+'credentials',manage,'PUT',dict(mc,customerCodes=['bad code']))[0]==400
assert request(maersk+'credentials',manage,'PUT',dict(mc,customerCodes=['456','456']))[0]==400
assert request(maersk+'credentials',manage,'PUT',mc)[1]['revision']==1
code,ms=request(maersk+'status',read)
assert code==200 and ms['configured'] and ms['credentialsUsable'] and not ms['supportsProbe'] and not ms['enabled']
assert 'fixture-maersk' not in json.dumps(ms) and '000123' not in json.dumps(ms)
assert request(maersk+'test',manage,'POST',probe)[0]==409
assert request(other+'credentials',manage,'PUT',creds)[1]['revision']==1
assert request(other+'status',read)[1]['credentialsUsable']
assert request(carrier+'status',read)[1]['revision']==2
print('PASS generic provider storage, Maersk customer codes, isolated revisions and no unregistered transport')
