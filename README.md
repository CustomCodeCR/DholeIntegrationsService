# DholeIntegrationsService

Initial candidate v0.1.0. Structure modeled on DholeConfigService/develop: Api, Application (CustomCodeFramework CQRS/validation), Contracts, Domain, Infrastructure, Persistence, Workers; .NET 10 and CustomCodeFramework 0.2.0. PostgreSQL uses an explicit transactional SQL function and Npgsql repository rather than EF migrations for atomic receipt/outbox and SKIP LOCKED publication. SQL migration is operator-applied in the isolated integrations database; no startup DDL or deployment is enabled.

## Candidate functions
- Generic JWT-authenticated ingress, disabled by default; dedicated issuer/audience/key and subscription/product claims; no employee token reuse. Auth issuance/rotation and gateway routes not implemented.
- Raw JSON size/depth validation; exact payload fingerprint dedupe. Provider event ID adapters must be validated against real product contracts. HMAC primitive is not a provider-specific endpoint.
- PostgreSQL receipt and outbox committed atomically, separate worker uses CustomCodeFramework Redis Streams publisher with stable event_id, row-level locking, bounded retry and dead-letter marking. Consumer inbox schema present; no production consumer, no SignalR route.
- Synthetic unit tests and PostgreSQL concurrent duplicate integration test. CI uses GitHub-hosted isolated PostgreSQL, no deploy workflow.
- Credentials are never committed. Use configuration secrets at runtime; Webhooks:Enabled defaults to false.

## Remaining gates
Official Maersk schema/authentication/acknowledgment and connectivity test; OAuth issuance in Auth; admin API, scopes, DH UI; provider adapters; durable consumer inbox and Operations matching; SignalR ACL/reconnect; infrastructure registry, environment isolation, replay handling, retention, audit and staging verification. No merge to master before coordinated staging validation. GitHub branch protection needs repository administration.

## Branch policy
develop = staging, master = production. Intermediate branch development only. No production deployment without explicit approval.

## GitHub Packages prerequisite
The initial CI version check passed but NuGet restore returned HTTP 403 for CustomCodeFramework packages. Grant this repository read access under each CustomCodeFramework package's Settings > Manage Actions access (or inherit the existing organization package access policy). The workflow intentionally uses repository GITHUB_TOKEN with packages: read, never a hardcoded PAT. Do not bypass package access or switch to unrelated dependencies. Configure required checks on develop/master: Dhole semantic version gate, postgres-schema, build-test. The connector cannot change package access or branch protection. The isolated postgres-schema job runs independently of package restore.

## Container candidate
The multi-stage Dockerfile has separate `api` and `workers` targets. BuildKit secret `nuget_credentials` holds the standard NuGet environment credential string; do not commit the credential or pass it as a Docker build ARG. CI builds both images locally only (no registry push or server deployment). The opt-in Compose overlay is in DholeSystem's coordinated candidate. It uses a dedicated dhole_webhooks database, not the Gateway's existing dhole_integrations database. Apply sql/001_initial.sql with an authorized migration role in the correct environment before starting the candidate. Keep Webhooks:Enabled false until official OAuth issuance and connectivity are verified.
