#!/usr/bin/env bash
set -euo pipefail
umask 077
[[ "$GITHUB_REPOSITORY" == CustomCodeCR/DholeIntegrationsService ]]
case "$GITHUB_REF" in
  refs/heads/develop) env_file=/opt/dhole/.env.staging; network=dhole-staging; project=dhole-staging-integrations; origin=https://dhole-api.customcodecr.com; environment=Staging ;;
  refs/heads/master) env_file=/opt/dhole/.env; network=dhole; project=dhole-integrations; origin=https://api.logisticacastrofallas.com; environment=Production ;;
  *) exit 2 ;;
esac
test -r "$env_file"
export DHOLE_INTEGRATIONS_NETWORK="$network" DHOLE_INTEGRATIONS_ENVIRONMENT="$environment"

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
        assert key not in values, 'Duplicate environment setting'
        values[key]=val.strip().strip('"').strip("'")
assert values.get('INTEGRATIONS_DB')=='dhole_webhooks'
assert values.get('INTEGRATIONS_WEBHOOKS_ENABLED','').lower()=='false'
assert values.get('POSTGRES_HOST','postgres')=='postgres'
assert values.get('POSTGRES_PORT','5432')=='5432'
assert values.get('DHOLE_NETWORK',target)==target
assert values.get('REDIS_CONNECTION_STRING','redis:6379')=='redis:6379'
network=json.loads(docker('network','inspect',target))[0]
for service,mount in [('postgres','/var/lib/postgresql/data'),('redis','/data')]:
    ids=(docker('ps','-q','--filter','label=com.docker.compose.project=dhole-staging-infra','--filter','label=com.docker.compose.service='+service) if target=='dhole-staging' else docker('ps','-q','--filter','name=^/'+service+'
    assert len(ids)==1, 'Missing isolated environment '+service
    data=json.loads(docker('inspect',ids[0]))[0]
    nets=data['NetworkSettings']['Networks']
    assert target in nets and ('dhole' if target=='dhole-staging' else 'dhole-staging') not in nets
    assert service in (nets[target].get('Aliases') or [])
    vols=[x for x in data['Mounts'] if x['Destination']==mount]
    assert len(vols)==1 and vols[0]['Type'] in ('volume','bind')
    if target=='dhole-staging': assert vols[0]['Type']=='volume' and vols[0]['Name']=='dhole-staging-infra_dhole-staging-'+service
    else: assert 'staging' not in (vols[0].get('Name','')+' '+vols[0].get('Source','')).lower()
    for cid in (network.get('Containers') or {}):
        if cid==data['Id']: continue
        other=json.loads(docker('inspect',cid))[0]
        assert service not in (other['NetworkSettings']['Networks'].get(target,{}).get('Aliases') or [])
print('PASS: environment isolation and canonical database name')
PY
if [[ "$network" == dhole-staging ]]; then
  pg="$(docker ps -q --filter label=com.docker.compose.project=dhole-staging-infra --filter label=com.docker.compose.service=postgres)"
  redis="$(docker ps -q --filter label=com.docker.compose.project=dhole-staging-infra --filter label=com.docker.compose.service=redis)"
else
  pg="$(docker ps -q --filter 'name=^/postgres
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
"${compose[@]}" up -d --no-deps --pull never integrations-api integrations-workers
api="$("${compose[@]}" ps -q integrations-api)"
worker="$("${compose[@]}" ps -q integrations-workers)"
test -n "$api" && test -n "$worker"
ready=false
for i in $(seq 1 30); do
  addr="$(docker inspect -f "{{(index .NetworkSettings.Networks \"$network\").IPAddress}}" "$api")"
  if [[ -n "$addr" ]] && curl -fsS --max-time 3 "http://$addr:8080/ready" | python3 -c 'import json,sys; d=json.load(sys.stdin); assert d["service"]=="DholeIntegrationsService" and d["status"]=="Healthy" and d["version"]=="0.1.4" and d["webhookIngressEnabled"] is False' && curl -fsS --max-time 3 "http://$addr:8080/health" | python3 -c 'import json,sys; assert json.load(sys.stdin)["webhookIngressEnabled"] is False'; then ready=true; break; fi
  sleep 2
done
test "$ready" = true
test "$(curl -s -o /dev/null -w '%{http_code}' -X POST -H 'Content-Type: application/json' -d '{}' "http://$addr:8080/api/webhooks/maersk/booking-status")" = 404
test "$(docker inspect -f '{{.State.Running}}' "$worker")" = true
test "$(docker inspect -f '{{.RestartCount}}' "$worker")" = 0
for pair in "integrations-api:$api" "integrations-workers:$worker"; do
  name="${pair%%:*}"; cid="${pair#*:}"
  test "$(docker inspect -f '{{.Image}}' "$cid")" = "$(docker image inspect -f '{{.Id}}' "dhole/$name:$DHOLE_IMAGE_TAG")"
done
# Verify the actual Gateway monitoring contract, not just the container.
curl -fsS --retry 3 --max-time 10 "$origin/api/health/integrations" | python3 -c 'import json,sys; d=json.load(sys.stdin); assert d["service"]=="DholeIntegrationsService" and d["status"]=="Healthy" and d["version"]=="0.1.4" and d["webhookIngressEnabled"] is False'
echo 'PASS: exact environment API and worker running, canonical schema ready, Gateway health JSON verified, ingress disabled.'
)).splitlines()
    assert len(ids)==1, 'Missing isolated staging '+service
    data=json.loads(docker('inspect',ids[0]))[0]
    nets=data['NetworkSettings']['Networks']
    assert set(nets)=={'dhole-staging'}
    assert service in (nets['dhole-staging'].get('Aliases') or [])
    vols=[x for x in data['Mounts'] if x['Destination']==mount]
    assert len(vols)==1 and vols[0]['Type']=='volume' and vols[0]['Name']=='dhole-staging-infra_dhole-staging-'+service
    for cid in (network.get('Containers') or {}):
        if cid==data['Id']: continue
        other=json.loads(docker('inspect',cid))[0]
        assert service not in (other['NetworkSettings']['Networks'].get('dhole-staging',{}).get('Aliases') or [])
print('PASS: staging isolation and canonical database name')
PY
pg="$(docker ps -q --filter label=com.docker.compose.project=dhole-staging-infra --filter label=com.docker.compose.service=postgres)"
redis="$(docker ps -q --filter label=com.docker.compose.project=dhole-staging-infra --filter label=com.docker.compose.service=redis)"
docker exec "$redis" redis-cli --raw INFO persistence | tr -d '\r' | grep -qx 'aof_enabled:1'
# Only provision the dedicated staging database, never another database or cluster.
exists="$(printf "%s\n" "SELECT 1 FROM pg_database WHERE datname = 'dhole_webhooks';" | docker exec -i "$pg" sh -ec 'psql -U "$POSTGRES_USER" -d postgres -At -v ON_ERROR_STOP=1')"
if [[ "$exists" != 1 ]]; then docker exec "$pg" sh -ec 'createdb -U "$POSTGRES_USER" dhole_webhooks'; fi
docker exec -i "$pg" sh -ec 'psql -U "$POSTGRES_USER" -d dhole_webhooks -v ON_ERROR_STOP=1 -q -1' < sql/001_initial.sql
# Verify expected schema and fixture transaction (rolls back).
docker exec -i "$pg" sh -ec 'psql -U "$POSTGRES_USER" -d dhole_webhooks -v ON_ERROR_STOP=1 -q' < tests/receipt.sql
(cd image-bundle && sha256sum -c SHA256SUMS)
docker load -i image-bundle/images.tar.gz >/dev/null
export DHOLE_IMAGE_TAG="staging-${GITHUB_SHA:0:12}"
# No environment credential output; no other services affected.
compose=(docker compose --env-file /opt/dhole/.env.staging -f deploy/docker-compose.staging.yml -p dhole-staging-integrations)
"${compose[@]}" config --quiet
"${compose[@]}" up -d --no-deps --pull never integrations-api integrations-workers
api="$("${compose[@]}" ps -q integrations-api)"
worker="$("${compose[@]}" ps -q integrations-workers)"
test -n "$api" && test -n "$worker"
ready=false
for i in $(seq 1 30); do
  addr="$(docker inspect -f '{{(index .NetworkSettings.Networks "dhole-staging").IPAddress}}' "$api")"
  if [[ -n "$addr" ]] && curl -fsS --max-time 3 "http://$addr:8080/ready" | python3 -c 'import json,sys; d=json.load(sys.stdin); assert d["service"]=="DholeIntegrationsService" and d["status"]=="Healthy" and d["version"]=="0.1.4" and d["webhookIngressEnabled"] is False' && curl -fsS --max-time 3 "http://$addr:8080/health" | python3 -c 'import json,sys; assert json.load(sys.stdin)["webhookIngressEnabled"] is False'; then ready=true; break; fi
  sleep 2
done
test "$ready" = true
test "$(curl -s -o /dev/null -w '%{http_code}' -X POST -H 'Content-Type: application/json' -d '{}' "http://$addr:8080/api/webhooks/maersk/booking-status")" = 404
test "$(docker inspect -f '{{.State.Running}}' "$worker")" = true
test "$(docker inspect -f '{{.RestartCount}}' "$worker")" = 0
for pair in "integrations-api:$api" "integrations-workers:$worker"; do
  name="${pair%%:*}"; cid="${pair#*:}"
  test "$(docker inspect -f '{{.Image}}' "$cid")" = "$(docker image inspect -f '{{.Id}}' "dhole/$name:$DHOLE_IMAGE_TAG")"
done
# Verify the actual Gateway monitoring contract, not just the container.
curl -fsS --retry 3 --max-time 10 https://dhole-api.customcodecr.com/api/health/integrations | python3 -c 'import json,sys; d=json.load(sys.stdin); assert d["service"]=="DholeIntegrationsService" and d["status"]=="Healthy" and d["version"]=="0.1.4" and d["webhookIngressEnabled"] is False'
echo 'PASS: exact staging API and worker running, canonical schema ready, Gateway health JSON verified, ingress disabled.'
)"
  redis="$(docker ps -q --filter 'name=^/redis
docker exec "$redis" redis-cli --raw INFO persistence | tr -d '\r' | grep -qx 'aof_enabled:1'
# Only provision the dedicated staging database, never another database or cluster.
exists="$(printf "%s\n" "SELECT 1 FROM pg_database WHERE datname = 'dhole_webhooks';" | docker exec -i "$pg" sh -ec 'psql -U "$POSTGRES_USER" -d postgres -At -v ON_ERROR_STOP=1')"
if [[ "$exists" != 1 ]]; then docker exec "$pg" sh -ec 'createdb -U "$POSTGRES_USER" dhole_webhooks'; fi
docker exec -i "$pg" sh -ec 'psql -U "$POSTGRES_USER" -d dhole_webhooks -v ON_ERROR_STOP=1 -q -1' < sql/001_initial.sql
# Verify expected schema and fixture transaction (rolls back).
docker exec -i "$pg" sh -ec 'psql -U "$POSTGRES_USER" -d dhole_webhooks -v ON_ERROR_STOP=1 -q' < tests/receipt.sql
(cd image-bundle && sha256sum -c SHA256SUMS)
docker load -i image-bundle/images.tar.gz >/dev/null
export DHOLE_IMAGE_TAG="staging-${GITHUB_SHA:0:12}"
# No environment credential output; no other services affected.
compose=(docker compose --env-file /opt/dhole/.env.staging -f deploy/docker-compose.staging.yml -p dhole-staging-integrations)
"${compose[@]}" config --quiet
"${compose[@]}" up -d --no-deps --pull never integrations-api integrations-workers
api="$("${compose[@]}" ps -q integrations-api)"
worker="$("${compose[@]}" ps -q integrations-workers)"
test -n "$api" && test -n "$worker"
ready=false
for i in $(seq 1 30); do
  addr="$(docker inspect -f '{{(index .NetworkSettings.Networks "dhole-staging").IPAddress}}' "$api")"
  if [[ -n "$addr" ]] && curl -fsS --max-time 3 "http://$addr:8080/ready" | python3 -c 'import json,sys; d=json.load(sys.stdin); assert d["service"]=="DholeIntegrationsService" and d["status"]=="Healthy" and d["version"]=="0.1.4" and d["webhookIngressEnabled"] is False' && curl -fsS --max-time 3 "http://$addr:8080/health" | python3 -c 'import json,sys; assert json.load(sys.stdin)["webhookIngressEnabled"] is False'; then ready=true; break; fi
  sleep 2
done
test "$ready" = true
test "$(curl -s -o /dev/null -w '%{http_code}' -X POST -H 'Content-Type: application/json' -d '{}' "http://$addr:8080/api/webhooks/maersk/booking-status")" = 404
test "$(docker inspect -f '{{.State.Running}}' "$worker")" = true
test "$(docker inspect -f '{{.RestartCount}}' "$worker")" = 0
for pair in "integrations-api:$api" "integrations-workers:$worker"; do
  name="${pair%%:*}"; cid="${pair#*:}"
  test "$(docker inspect -f '{{.Image}}' "$cid")" = "$(docker image inspect -f '{{.Id}}' "dhole/$name:$DHOLE_IMAGE_TAG")"
done
# Verify the actual Gateway monitoring contract, not just the container.
curl -fsS --retry 3 --max-time 10 https://dhole-api.customcodecr.com/api/health/integrations | python3 -c 'import json,sys; d=json.load(sys.stdin); assert d["service"]=="DholeIntegrationsService" and d["status"]=="Healthy" and d["version"]=="0.1.4" and d["webhookIngressEnabled"] is False'
echo 'PASS: exact staging API and worker running, canonical schema ready, Gateway health JSON verified, ingress disabled.'
)).splitlines()
    assert len(ids)==1, 'Missing isolated staging '+service
    data=json.loads(docker('inspect',ids[0]))[0]
    nets=data['NetworkSettings']['Networks']
    assert set(nets)=={'dhole-staging'}
    assert service in (nets['dhole-staging'].get('Aliases') or [])
    vols=[x for x in data['Mounts'] if x['Destination']==mount]
    assert len(vols)==1 and vols[0]['Type']=='volume' and vols[0]['Name']=='dhole-staging-infra_dhole-staging-'+service
    for cid in (network.get('Containers') or {}):
        if cid==data['Id']: continue
        other=json.loads(docker('inspect',cid))[0]
        assert service not in (other['NetworkSettings']['Networks'].get('dhole-staging',{}).get('Aliases') or [])
print('PASS: staging isolation and canonical database name')
PY
pg="$(docker ps -q --filter label=com.docker.compose.project=dhole-staging-infra --filter label=com.docker.compose.service=postgres)"
redis="$(docker ps -q --filter label=com.docker.compose.project=dhole-staging-infra --filter label=com.docker.compose.service=redis)"
docker exec "$redis" redis-cli --raw INFO persistence | tr -d '\r' | grep -qx 'aof_enabled:1'
# Only provision the dedicated staging database, never another database or cluster.
exists="$(printf "%s\n" "SELECT 1 FROM pg_database WHERE datname = 'dhole_webhooks';" | docker exec -i "$pg" sh -ec 'psql -U "$POSTGRES_USER" -d postgres -At -v ON_ERROR_STOP=1')"
if [[ "$exists" != 1 ]]; then docker exec "$pg" sh -ec 'createdb -U "$POSTGRES_USER" dhole_webhooks'; fi
docker exec -i "$pg" sh -ec 'psql -U "$POSTGRES_USER" -d dhole_webhooks -v ON_ERROR_STOP=1 -q -1' < sql/001_initial.sql
# Verify expected schema and fixture transaction (rolls back).
docker exec -i "$pg" sh -ec 'psql -U "$POSTGRES_USER" -d dhole_webhooks -v ON_ERROR_STOP=1 -q' < tests/receipt.sql
(cd image-bundle && sha256sum -c SHA256SUMS)
docker load -i image-bundle/images.tar.gz >/dev/null
export DHOLE_IMAGE_TAG="staging-${GITHUB_SHA:0:12}"
# No environment credential output; no other services affected.
compose=(docker compose --env-file /opt/dhole/.env.staging -f deploy/docker-compose.staging.yml -p dhole-staging-integrations)
"${compose[@]}" config --quiet
"${compose[@]}" up -d --no-deps --pull never integrations-api integrations-workers
api="$("${compose[@]}" ps -q integrations-api)"
worker="$("${compose[@]}" ps -q integrations-workers)"
test -n "$api" && test -n "$worker"
ready=false
for i in $(seq 1 30); do
  addr="$(docker inspect -f '{{(index .NetworkSettings.Networks "dhole-staging").IPAddress}}' "$api")"
  if [[ -n "$addr" ]] && curl -fsS --max-time 3 "http://$addr:8080/ready" | python3 -c 'import json,sys; d=json.load(sys.stdin); assert d["service"]=="DholeIntegrationsService" and d["status"]=="Healthy" and d["version"]=="0.1.4" and d["webhookIngressEnabled"] is False' && curl -fsS --max-time 3 "http://$addr:8080/health" | python3 -c 'import json,sys; assert json.load(sys.stdin)["webhookIngressEnabled"] is False'; then ready=true; break; fi
  sleep 2
done
test "$ready" = true
test "$(curl -s -o /dev/null -w '%{http_code}' -X POST -H 'Content-Type: application/json' -d '{}' "http://$addr:8080/api/webhooks/maersk/booking-status")" = 404
test "$(docker inspect -f '{{.State.Running}}' "$worker")" = true
test "$(docker inspect -f '{{.RestartCount}}' "$worker")" = 0
for pair in "integrations-api:$api" "integrations-workers:$worker"; do
  name="${pair%%:*}"; cid="${pair#*:}"
  test "$(docker inspect -f '{{.Image}}' "$cid")" = "$(docker image inspect -f '{{.Id}}' "dhole/$name:$DHOLE_IMAGE_TAG")"
done
# Verify the actual Gateway monitoring contract, not just the container.
curl -fsS --retry 3 --max-time 10 https://dhole-api.customcodecr.com/api/health/integrations | python3 -c 'import json,sys; d=json.load(sys.stdin); assert d["service"]=="DholeIntegrationsService" and d["status"]=="Healthy" and d["version"]=="0.1.4" and d["webhookIngressEnabled"] is False'
echo 'PASS: exact staging API and worker running, canonical schema ready, Gateway health JSON verified, ingress disabled.'
)"
fi
test -n "$pg" && test -n "$redis"

docker exec "$redis" redis-cli --raw INFO persistence | tr -d '\r' | grep -qx 'aof_enabled:1'
# Only provision the dedicated staging database, never another database or cluster.
exists="$(printf "%s\n" "SELECT 1 FROM pg_database WHERE datname = 'dhole_webhooks';" | docker exec -i "$pg" sh -ec 'psql -U "$POSTGRES_USER" -d postgres -At -v ON_ERROR_STOP=1')"
if [[ "$exists" != 1 ]]; then docker exec "$pg" sh -ec 'createdb -U "$POSTGRES_USER" dhole_webhooks'; fi
docker exec -i "$pg" sh -ec 'psql -U "$POSTGRES_USER" -d dhole_webhooks -v ON_ERROR_STOP=1 -q -1' < sql/001_initial.sql
# Verify expected schema and fixture transaction (rolls back).
docker exec -i "$pg" sh -ec 'psql -U "$POSTGRES_USER" -d dhole_webhooks -v ON_ERROR_STOP=1 -q' < tests/receipt.sql
(cd image-bundle && sha256sum -c SHA256SUMS)
docker load -i image-bundle/images.tar.gz >/dev/null
export DHOLE_IMAGE_TAG="staging-${GITHUB_SHA:0:12}"
# No environment credential output; no other services affected.
compose=(docker compose --env-file /opt/dhole/.env.staging -f deploy/docker-compose.staging.yml -p dhole-staging-integrations)
"${compose[@]}" config --quiet
"${compose[@]}" up -d --no-deps --pull never integrations-api integrations-workers
api="$("${compose[@]}" ps -q integrations-api)"
worker="$("${compose[@]}" ps -q integrations-workers)"
test -n "$api" && test -n "$worker"
ready=false
for i in $(seq 1 30); do
  addr="$(docker inspect -f '{{(index .NetworkSettings.Networks "dhole-staging").IPAddress}}' "$api")"
  if [[ -n "$addr" ]] && curl -fsS --max-time 3 "http://$addr:8080/ready" | python3 -c 'import json,sys; d=json.load(sys.stdin); assert d["service"]=="DholeIntegrationsService" and d["status"]=="Healthy" and d["version"]=="0.1.4" and d["webhookIngressEnabled"] is False' && curl -fsS --max-time 3 "http://$addr:8080/health" | python3 -c 'import json,sys; assert json.load(sys.stdin)["webhookIngressEnabled"] is False'; then ready=true; break; fi
  sleep 2
done
test "$ready" = true
test "$(curl -s -o /dev/null -w '%{http_code}' -X POST -H 'Content-Type: application/json' -d '{}' "http://$addr:8080/api/webhooks/maersk/booking-status")" = 404
test "$(docker inspect -f '{{.State.Running}}' "$worker")" = true
test "$(docker inspect -f '{{.RestartCount}}' "$worker")" = 0
for pair in "integrations-api:$api" "integrations-workers:$worker"; do
  name="${pair%%:*}"; cid="${pair#*:}"
  test "$(docker inspect -f '{{.Image}}' "$cid")" = "$(docker image inspect -f '{{.Id}}' "dhole/$name:$DHOLE_IMAGE_TAG")"
done
# Verify the actual Gateway monitoring contract, not just the container.
curl -fsS --retry 3 --max-time 10 https://dhole-api.customcodecr.com/api/health/integrations | python3 -c 'import json,sys; d=json.load(sys.stdin); assert d["service"]=="DholeIntegrationsService" and d["status"]=="Healthy" and d["version"]=="0.1.4" and d["webhookIngressEnabled"] is False'
echo 'PASS: exact staging API and worker running, canonical schema ready, Gateway health JSON verified, ingress disabled.'
)).splitlines()
    assert len(ids)==1, 'Missing isolated staging '+service
    data=json.loads(docker('inspect',ids[0]))[0]
    nets=data['NetworkSettings']['Networks']
    assert set(nets)=={'dhole-staging'}
    assert service in (nets['dhole-staging'].get('Aliases') or [])
    vols=[x for x in data['Mounts'] if x['Destination']==mount]
    assert len(vols)==1 and vols[0]['Type']=='volume' and vols[0]['Name']=='dhole-staging-infra_dhole-staging-'+service
    for cid in (network.get('Containers') or {}):
        if cid==data['Id']: continue
        other=json.loads(docker('inspect',cid))[0]
        assert service not in (other['NetworkSettings']['Networks'].get('dhole-staging',{}).get('Aliases') or [])
print('PASS: staging isolation and canonical database name')
PY
pg="$(docker ps -q --filter label=com.docker.compose.project=dhole-staging-infra --filter label=com.docker.compose.service=postgres)"
redis="$(docker ps -q --filter label=com.docker.compose.project=dhole-staging-infra --filter label=com.docker.compose.service=redis)"
docker exec "$redis" redis-cli --raw INFO persistence | tr -d '\r' | grep -qx 'aof_enabled:1'
# Only provision the dedicated staging database, never another database or cluster.
exists="$(printf "%s\n" "SELECT 1 FROM pg_database WHERE datname = 'dhole_webhooks';" | docker exec -i "$pg" sh -ec 'psql -U "$POSTGRES_USER" -d postgres -At -v ON_ERROR_STOP=1')"
if [[ "$exists" != 1 ]]; then docker exec "$pg" sh -ec 'createdb -U "$POSTGRES_USER" dhole_webhooks'; fi
docker exec -i "$pg" sh -ec 'psql -U "$POSTGRES_USER" -d dhole_webhooks -v ON_ERROR_STOP=1 -q -1' < sql/001_initial.sql
# Verify expected schema and fixture transaction (rolls back).
docker exec -i "$pg" sh -ec 'psql -U "$POSTGRES_USER" -d dhole_webhooks -v ON_ERROR_STOP=1 -q' < tests/receipt.sql
(cd image-bundle && sha256sum -c SHA256SUMS)
docker load -i image-bundle/images.tar.gz >/dev/null
export DHOLE_IMAGE_TAG="staging-${GITHUB_SHA:0:12}"
# No environment credential output; no other services affected.
compose=(docker compose --env-file /opt/dhole/.env.staging -f deploy/docker-compose.staging.yml -p dhole-staging-integrations)
"${compose[@]}" config --quiet
"${compose[@]}" up -d --no-deps --pull never integrations-api integrations-workers
api="$("${compose[@]}" ps -q integrations-api)"
worker="$("${compose[@]}" ps -q integrations-workers)"
test -n "$api" && test -n "$worker"
ready=false
for i in $(seq 1 30); do
  addr="$(docker inspect -f '{{(index .NetworkSettings.Networks "dhole-staging").IPAddress}}' "$api")"
  if [[ -n "$addr" ]] && curl -fsS --max-time 3 "http://$addr:8080/ready" | python3 -c 'import json,sys; d=json.load(sys.stdin); assert d["service"]=="DholeIntegrationsService" and d["status"]=="Healthy" and d["version"]=="0.1.4" and d["webhookIngressEnabled"] is False' && curl -fsS --max-time 3 "http://$addr:8080/health" | python3 -c 'import json,sys; assert json.load(sys.stdin)["webhookIngressEnabled"] is False'; then ready=true; break; fi
  sleep 2
done
test "$ready" = true
test "$(curl -s -o /dev/null -w '%{http_code}' -X POST -H 'Content-Type: application/json' -d '{}' "http://$addr:8080/api/webhooks/maersk/booking-status")" = 404
test "$(docker inspect -f '{{.State.Running}}' "$worker")" = true
test "$(docker inspect -f '{{.RestartCount}}' "$worker")" = 0
for pair in "integrations-api:$api" "integrations-workers:$worker"; do
  name="${pair%%:*}"; cid="${pair#*:}"
  test "$(docker inspect -f '{{.Image}}' "$cid")" = "$(docker image inspect -f '{{.Id}}' "dhole/$name:$DHOLE_IMAGE_TAG")"
done
# Verify the actual Gateway monitoring contract, not just the container.
curl -fsS --retry 3 --max-time 10 https://dhole-api.customcodecr.com/api/health/integrations | python3 -c 'import json,sys; d=json.load(sys.stdin); assert d["service"]=="DholeIntegrationsService" and d["status"]=="Healthy" and d["version"]=="0.1.4" and d["webhookIngressEnabled"] is False'
echo 'PASS: exact staging API and worker running, canonical schema ready, Gateway health JSON verified, ingress disabled.'
