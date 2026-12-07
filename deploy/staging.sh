#!/usr/bin/env bash
set -euo pipefail
umask 077
version="$(python3 -c 'import json; print(json.load(open("version.json"))["version"])')"
[[ "$GITHUB_REPOSITORY" == CustomCodeCR/DholeIntegrationsService ]]
case "$GITHUB_REF" in
  refs/heads/develop) env_file=/opt/dhole/.env.staging; network=dhole-staging; project=dhole-staging-integrations; origin=https://dhole-api.customcodecr.com; environment=Staging; ingress=true ;;
  refs/heads/master) env_file=/opt/dhole/.env; network=dhole; project=dhole-integrations; origin=https://api.logisticacastrofallas.com; environment=Production; ingress=false ;;
  *) exit 2 ;;
esac
test -r "$env_file"
export DHOLE_INTEGRATIONS_NETWORK="$network" DHOLE_INTEGRATIONS_ENVIRONMENT="$environment" DHOLE_WEBHOOK_INGRESS_ENABLED="$ingress"
# Hold exclusive infrastructure lease for the bounded, synchronous operation.
mkdir -p "$HOME/.local/state/dhole-deploy-locks"
exec 9>"$HOME/.local/state/dhole-deploy-locks/host-infrastructure.lock"
flock -x -w 120 9
# Verify isolation before any database or Docker mutation. No secret output.
python3 - "$env_file" "$network" <<'PY'
import json, subprocess, sys
source, target = sys.argv[1:]
from pathlib import Path
def docker(*args):
    return subprocess.check_output(['docker',*args],text=True,timeout=15).strip()
values={}
for line in Path(source).read_text().splitlines():
    key,sep,val=line.partition('=')
    if sep and key in {'INTEGRATIONS_DB','INTEGRATIONS_WEBHOOKS_ENABLED','POSTGRES_HOST','POSTGRES_PORT','DHOLE_NETWORK','REDIS_CONNECTION_STRING'}:
        assert key not in values, 'Duplicate staging setting'
        values[key]=val.strip().strip('"').strip("'")
assert values.get('INTEGRATIONS_DB')=='dhole_webhooks'
# Staging ingress is selected by the authenticated branch deployment, not by
# provider secrets in .env. Preserve the production fail-closed guard.
if target=='dhole':
    assert values.get('INTEGRATIONS_WEBHOOKS_ENABLED','').lower()=='false'
else:
    assert values.get('INTEGRATIONS_WEBHOOKS_ENABLED','false').lower() in ('false','true')
assert values.get('POSTGRES_HOST','postgres')=='postgres'
assert values.get('POSTGRES_PORT','5432')=='5432'
assert values.get('DHOLE_NETWORK',target)==target
assert values.get('REDIS_CONNECTION_STRING','redis:6379')=='redis:6379'
network=json.loads(docker('network','inspect',target))[0]
def names(data):
    endpoint=data['NetworkSettings']['Networks'].get(target,{})
    return set(endpoint.get('Aliases') or []) | set(endpoint.get('DNSNames') or []) | {data.get('Name','').lstrip('/')}
for service,mount in [('postgres','/var/lib/postgresql/data'),('redis','/data')]:
    ids=(docker('ps','-q','--filter','label=com.docker.compose.project=dhole-staging-infra','--filter','label=com.docker.compose.service='+service) if target=='dhole-staging' else docker('ps','-q','--filter','name=^/'+service+'$')).splitlines()
    assert len(ids)==1, 'Missing isolated staging '+service
    data=json.loads(docker('inspect',ids[0]))[0]
    nets=data['NetworkSettings']['Networks']
    assert target in nets and ('dhole' if target=='dhole-staging' else 'dhole-staging') not in nets, 'Dependency network isolation failed: '+service
    assert service in names(data), 'Expected container DNS identity missing: '+service
    vols=[x for x in data['Mounts'] if x['Destination']==mount]
    assert len(vols)==1 and vols[0]['Type'] in ('volume','bind'), 'Expected persistent dependency mount missing: '+service
    if target=='dhole-staging': assert vols[0]['Type']=='volume' and vols[0]['Name']=='dhole-staging-infra_dhole-staging-'+service
    else: assert 'staging' not in (vols[0].get('Name','')+' '+vols[0].get('Source','')).lower()
    for cid in (network.get('Containers') or {}):
        if cid==data['Id']: continue
        other=json.loads(docker('inspect',cid))[0]
        assert service not in names(other), 'Duplicate dependency DNS identity: '+service
print('PASS: environment isolation and canonical database name')
PY
if [[ "$network" == dhole-staging ]]; then
  pg="$(docker ps -q --filter label=com.docker.compose.project=dhole-staging-infra --filter label=com.docker.compose.service=postgres)"
  redis="$(docker ps -q --filter label=com.docker.compose.project=dhole-staging-infra --filter label=com.docker.compose.service=redis)"
else
  pg="$(docker ps -q --filter 'name=^/postgres$')"
  redis="$(docker ps -q --filter 'name=^/redis$')"
fi
test -n "$pg" && test -n "$redis"
docker exec "$redis" redis-cli --raw INFO persistence | tr -d '\r' | grep -qx 'aof_enabled:1'
# Only provision the dedicated staging database, never another database or cluster.
exists="$(printf "%s\n" "SELECT 1 FROM pg_database WHERE datname = 'dhole_webhooks';" | docker exec -i "$pg" sh -ec 'psql -U "$POSTGRES_USER" -d postgres -At -v ON_ERROR_STOP=1')"
if [[ "$exists" != 1 ]]; then docker exec "$pg" sh -ec 'createdb -U "$POSTGRES_USER" dhole_webhooks'; fi
docker exec -i "$pg" sh -ec 'psql -U "$POSTGRES_USER" -d dhole_webhooks -v ON_ERROR_STOP=1 -q -1' < sql/001_initial.sql
# Verify expected schema and fixture transaction (rolls back).
if [[ "$network" == dhole-staging ]]; then
  docker exec -i "$pg" sh -ec 'psql -U "$POSTGRES_USER" -d dhole_webhooks -v ON_ERROR_STOP=1 -q' < tests/receipt.sql
fi
(cd image-bundle && sha256sum -c SHA256SUMS)
docker load -i image-bundle/images.tar.gz >/dev/null
export DHOLE_IMAGE_TAG="release-${GITHUB_SHA:0:12}"
# No environment credential output; no other services affected.
compose=(docker compose --env-file "$env_file" -f deploy/docker-compose.staging.yml -p "$project")
"${compose[@]}" config --quiet
# Initialize the separate Compose key volume exactly once, under the host lease.
# Never replace a missing key when ciphertext already exists; a restore needs its original key.
key_volume="$project"_carrier-keys
existing_credentials="$(printf '%s\n' 'SELECT count(*) FROM integrations.carrier_credentials;' | docker exec -i "$pg" sh -ec 'psql -U "$POSTGRES_USER" -d dhole_webhooks -At -v ON_ERROR_STOP=1')"
[[ "$existing_credentials" =~ ^[0-9]+$ ]]
if ! docker volume inspect "$key_volume" >/dev/null 2>&1; then
  [[ "$existing_credentials" == 0 ]] || { echo 'Credential key volume missing; restore original key before deployment.' >&2; exit 1; }
  docker volume create --label "com.docker.compose.project=$project" --label com.docker.compose.volume=carrier-keys "$key_volume" >/dev/null
fi
[[ "$(docker volume inspect -f '{{index .Labels "com.docker.compose.project"}}' "$key_volume")" == "$project" ]]
[[ "$(docker volume inspect -f '{{index .Labels "com.docker.compose.volume"}}' "$key_volume")" == carrier-keys ]]
docker run --rm --network none --user 0 --entrypoint sh \
  -v "$key_volume:/keys" "dhole/integrations-api:$DHOLE_IMAGE_TAG" -ec '
    uid="$(id -u app)"; gid="$(id -g app)"
    umask 077
    if [ ! -e /keys/master.key ]; then
      [ "$1" = 0 ] || { echo "Credential master key missing; restore original key." >&2; exit 1; }
      [ ! -L /keys/master.key ]
      tmp="$(mktemp /keys/.key.XXXXXX)"
      trap "rm -f \"$tmp\"" EXIT
      head -c 32 /dev/urandom > "$tmp"
      [ "$(wc -c < "$tmp")" = 32 ]
      chown "$uid:$gid" "$tmp"; chmod 400 "$tmp"
      mv -n "$tmp" /keys/master.key
    fi
    [ -f /keys/master.key ] && [ ! -L /keys/master.key ]
    [ "$(wc -c < /keys/master.key)" = 32 ]
    [ "$(stat -c %u /keys/master.key)" = "$uid" ]
    [ "$(stat -c %a /keys/master.key)" = 400 ]
  ' sh "$existing_credentials"
# Verify the mounted key matches all existing records without printing the fingerprint.
if [[ "$existing_credentials" != 0 ]]; then
  key_id="$(docker run --rm --network none --entrypoint sh -v "$key_volume:/keys:ro" "dhole/integrations-api:$DHOLE_IMAGE_TAG" -ec 'sha256sum /keys/master.key | cut -d " " -f1 | tr a-f A-F')"
  [[ "$key_id" =~ ^[A-F0-9]{64}$ ]]
  matches="$(printf "SELECT count(*) FROM integrations.carrier_credentials WHERE key_id = '%s';\n" "$key_id" | docker exec -i "$pg" sh -ec 'psql -U "$POSTGRES_USER" -d dhole_webhooks -At -v ON_ERROR_STOP=1')"
  [[ "$matches" == "$existing_credentials" ]] || { echo 'Credential key mismatch; restore original key before deployment.' >&2; exit 1; }
  unset key_id
fi
"${compose[@]}" up -d --no-deps --pull never integrations-api integrations-workers
api="$("${compose[@]}" ps -q integrations-api)"
worker="$("${compose[@]}" ps -q integrations-workers)"
test -n "$api" && test -n "$worker"
ready=false
for i in $(seq 1 30); do
  addr="$(docker inspect -f "{{(index .NetworkSettings.Networks \"$network\").IPAddress}}" "$api")"
  if [[ -n "$addr" ]] && readiness="$(curl -fsS --max-time 3 "http://$addr:8080/ready" 2>/dev/null)" && printf '%s' "$readiness" | python3 -c 'import json,sys; d=json.load(sys.stdin); assert d["service"]=="DholeIntegrationsService" and d["status"]=="Healthy" and d["version"]==sys.argv[2] and d["webhookIngressEnabled"] == (sys.argv[1]=="true")' "$ingress" "$version" && curl -fsS --max-time 3 "http://$addr:8080/health" | python3 -c 'import json,sys; assert json.load(sys.stdin)["webhookIngressEnabled"] == (sys.argv[1]=="true")' "$ingress"; then ready=true; break; fi
  sleep 2
done
test "$ready" = true
if [[ "$ingress" == true ]]; then
  test "$(curl -sS --max-time 10 -o /dev/null -w '%{http_code}' -X POST -H 'Content-Type: application/json' -d '{}' "http://$addr:8080/api/webhooks/maersk/booking-status")" = 401
  test "$(curl -sS --max-time 10 -o /dev/null -w '%{http_code}' -X POST -H 'Content-Type: application/x-www-form-urlencoded' -d 'grant_type=client_credentials&client_id=00000000-0000-4000-8000-000000000000&client_secret=invalid' "http://$addr:8080/api/webhooks/oauth/token")" = 401
else
  test "$(curl -s -o /dev/null -w '%{http_code}' -X POST -H 'Content-Type: application/json' -d '{}' "http://$addr:8080/api/webhooks/maersk/booking-status")" = 404
fi
test "$(docker inspect -f '{{.State.Running}}' "$worker")" = true
test "$(docker inspect -f '{{.RestartCount}}' "$worker")" = 0
for pair in "integrations-api:$api" "integrations-workers:$worker"; do
  name="${pair%%:*}"; cid="${pair#*:}"
  test "$(docker inspect -f '{{.Image}}' "$cid")" = "$(docker image inspect -f '{{.Id}}' "dhole/$name:$DHOLE_IMAGE_TAG")"
done
# Verify the actual Gateway monitoring contract, not just the container.
curl -fsS --retry 3 --max-time 10 "$origin/api/health/integrations" | python3 -c 'import json,sys; d=json.load(sys.stdin); assert d["service"]=="DholeIntegrationsService" and d["status"]=="Healthy" and d["version"]==sys.argv[2] and d["webhookIngressEnabled"] == (sys.argv[1]=="true")' "$ingress" "$version"
if [[ "$ingress" == true ]]; then
  # Fail unless the public Gateway actually routes both endpoints to the isolated service.
  test "$(curl -sS --max-time 15 -o /dev/null -w '%{http_code}' -X POST -H 'Content-Type: application/json' -d '{}' "$origin/api/webhooks/maersk/booking-status")" = 401
  test "$(curl -sS --max-time 15 -o /dev/null -w '%{http_code}' -X POST -H 'Content-Type: application/x-www-form-urlencoded' -d 'grant_type=client_credentials&client_id=00000000-0000-4000-8000-000000000000&client_secret=invalid' "$origin/api/webhooks/oauth/token")" = 401
  python3 tests/staging_oauth_smoke.py "$pg" "$origin" "$addr"
fi
echo "PASS: isolated API and worker, canonical schema, Gateway readiness and ingress=$ingress."
