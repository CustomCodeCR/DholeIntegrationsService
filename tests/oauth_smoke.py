import base64, hashlib, hmac, json, sys, time, urllib.parse
from urllib.request import Request, urlopen
from urllib.error import HTTPError
def token(scope):
    def enc(x): return base64.urlsafe_b64encode(json.dumps(x).encode()).rstrip(b"=").decode()
    raw=enc({"alg":"HS256","typ":"JWT"})+"."+enc({"iss":"DholeAuthService","aud":"DholeEcosystem","sub":"00000000-0000-4000-8000-000000000001","exp":int(time.time())+120,"scope":scope})
    return raw+"."+base64.urlsafe_b64encode(hmac.new(b"ci_fixture_webhook_staff_key_32_bytes_only",raw.encode(),hashlib.sha256).digest()).rstrip(b"=").decode()
base="http://127.0.0.1:"+sys.argv[1]
def call(path, method="GET", data=None, bearer=None, basic=None, form=False):
    headers={}
    if bearer: headers["Authorization"]="Bearer "+bearer
    if basic: headers["Authorization"]="Basic "+base64.b64encode(basic.encode()).decode()
    if data is not None: headers["Content-Type"]="application/x-www-form-urlencoded" if form else "application/json"
    body=None if data is None else urllib.parse.urlencode(data).encode() if form else json.dumps(data).encode()
    try:
        with urlopen(Request(base+path,headers=headers,method=method,data=body),timeout=10) as response:
            raw=response.read()
            return response.status,json.loads(raw) if raw else None
    except HTTPError as e: return e.code,None
root="/api/integrations/webhooks"
sub_read="dhole.integrations.webhooks.subscriptions.view"
create="dhole.integrations.webhooks.subscriptions.create"
issue="dhole.integrations.webhooks.oauth.credentials.issue"
enable="dhole.integrations.webhooks.subscriptions.set-enabled"
staff=token(" ".join([sub_read,create,issue,enable]))
read=token(sub_read)
draft={"provider":"maersk-ci","product":"booking-status","authMethod":"oauth2"}
code,sub=call(root+"/subscriptions","POST",draft,staff)
assert code==201
path=root+"/subscriptions/"+sub["id"]
assert call(path+"/enabled","PUT",{"enabled":True},staff)[0]==409
assert call(path+"/credentials","POST",bearer=read)[0]==403
assert call(path+"/credentials","POST",bearer=token(sub_read+" "+enable))[0]==403
assert call(path+"/credentials","POST",bearer=token(issue))[0]==403
assert call(path+"/credentials","POST",bearer=token("integrations.webhooks.read integrations.webhooks.manage"))[0]==403
code,creds=call(path+"/credentials","POST",bearer=token(sub_read+" "+issue))
assert code==200 and len(creds["clientSecret"])==64
grant={"grant_type":"client_credentials","client_id":creds["clientId"],"client_secret":creds["clientSecret"]}
assert call(creds["tokenPath"],"POST",grant,form=True)[0]==401
assert call(path+"/enabled","PUT",{"enabled":True},token(sub_read+" "+issue))[0]==403
assert call(path+"/enabled","PUT",{"enabled":True},token(sub_read+" "+enable))[0]==200
assert call(creds["tokenPath"],"POST",dict(grant,client_secret="a"*64),form=True)[0]==401
code,t=call(creds["tokenPath"],"POST",grant,form=True)
assert code==200 and t["token_type"]=="Bearer" and t["expires_in"]==300
access=t["access_token"]
assert call(creds["tokenPath"],"POST",{"grant_type":"client_credentials","audience":creds["audience"]},basic=creds["clientId"]+":"+creds["clientSecret"],form=True)[0]==200
assert call(creds["endpointPath"],"POST",{"event":"fixture"})[0]==401
assert call(creds["endpointPath"],"POST",{"event":"fixture"},staff)[0]==401
assert call("/api/webhooks/another-carrier/booking-status","POST",{"event":"fixture"},access)[0]==403
assert call(creds["endpointPath"],"POST",{"event":"fixture"},access)[0]==200
assert call(creds["endpointPath"],"POST",{"event":"fixture"},access)[0]==200
assert call(path+"/credentials","POST",bearer=staff)[0]==409
assert call(path+"/enabled","PUT",{"enabled":False},staff)[0]==200
assert call(creds["endpointPath"],"POST",{"event":"fixture"},access)[0]==401
assert call(path+"/credentials","POST",bearer=staff)[0]==200
assert call(path+"/enabled","PUT",{"enabled":True},staff)[0]==200
assert call(creds["tokenPath"],"POST",grant,form=True)[0]==401
print("PASS OAuth lifecycle, authorization isolation, rotation, revocation and duplicate delivery")
