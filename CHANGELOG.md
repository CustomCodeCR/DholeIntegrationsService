## [1.0.5] - 2026-12-15

- Align component and native build metadata with coordinated Dhole 7.9.5 recovery; preserve existing application behavior and require CI/staging before production promotion.

## [1.0.4] - 2026-12-14

- Report actual webhook outbox cycle readiness with bounded local evidence, including failures and idle cycles. Reuse existing native health checks. CI/staging pending.

## [1.0.3] - 2026-12-13

- Align HTTP/1 and HTTP/2 request header limits with the bounded 128 KiB granular JWT budget used by Gateway and Auth. Retain all existing authorization, realtime and request body limits. CI/staging pending.

## [1.0.2] - 2026-12-13 (reconciliation candidate)

- Reconcile master 0.4.0 foundation with candidate OAuth, carrier credentials and granular staff authorization; retain disabled production ingress, isolated staging smoke tests, migrations and outbox. Master changes are represented or superseded by the reviewed candidate. CI and coordinated staging pending.

## [1.0.1] - 2026-12-12 (partial candidate; not deployable)

- Update isolated runtime JWT smoke fixtures for all ten action scopes; assert independent read, mutation prerequisites, wrong-scope, legacy, wildcard and provider-token denials.

## [1.0.0] - 2026-12-12 (partial candidate; not deployable)

- Separate ten staff webhook, subscription, OAuth and carrier endpoints into exact scopes. Preserve existing read prerequisites, provider OAuth, encrypted credentials, idempotent receipt and outbox behavior. Coordinate Auth grants and UI; reconcile master-only changes before promotion.

## [0.6.1] - 2026-12-07

- Add direct and public OAuth staging checks with sanitized HTTP diagnostics, no redirects and no raw secret logging. Preserve callback, deduplication and Redis checks. Avoid parsing empty readiness responses.

## [0.6.0] - 2026-12-07

- Add explicit allowlisted Commercial Schedules vessel-by-port probe, backward-compatible route probe, HTTP diagnostics and safe response metadata. Retain staging-only, quotas, scopes and no raw provider payload.

## [0.5.1] - 2026-12-07

- Enable OAuth ingress only in the develop staging deployment, preserve production disabled, and verify public token exchange, scoped delivery, duplicate protection and Redis publication using a disposable synthetic subscription.

# Changelog

## [0.5.0] - 2026-12-07
- Candidate: inbound OAuth client credentials, hashed secrets and access tokens, scoped delivery, rotation and revocation. Existing deployment remains disabled pending coordinated validation.

## [0.4.0] - 2026-12-07 (candidate)

- Generalize encrypted credential store and staff API to validated provider slugs, preserving Hapag-Lloyd compatibility. Maersk Consumer Key/Secret and optional encrypted customer codes; unregistered providers can store credentials but cannot initiate outbound calls. One active pair per provider/environment.

- Prepare deployment-time independent key volume initialization with non-overwriting restore guard, key fingerprint validation against existing ciphertext, and no carrier `.env` configuration.

- Replace carrier environment credentials with PostgreSQL AES-256-GCM encrypted pairs, separate mounted key, staff-only write endpoint, revision conflict protection and audit. No carrier secrets in environment variables.

- Add a staff-only Hapag-Lloyd staging connectivity probe with environment-held credentials, fixed outbound host, no redirect, bounded response and PostgreSQL rolling Tryout quota reservation. No production activation or scheduled polling.

- Add contract-derived Commercial Schedules 1.0.2 request factories for point-to-point routes and vessel schedules by port, cursor-only pagination, UN/LOCODE/date validation and synthetic tests. No live connection.

- Prepare a restricted Hapag-Lloyd Track and Trace v2 request adapter with explicit credential headers, single-reference queries and encoded pagination cursor. No network registration, no public ingress, no live carrier validation or operational updates. Official product contract and connectivity remain required.

## [0.3.0] - 2026-12-06

- Add staff-scoped creation and editing of disabled OAuth subscription drafts, with immutable receipt history and validation. Public ingress and credential issuance remain disabled pending coordinated release.

## [0.2.0] - 2026-12-06

- Add staff JWT protected webhook console metadata endpoints with server pagination and outbox processing state. No payload exposure or public ingress activation.

## [0.1.5] - 2026-12-06

- PATCH: recognize standalone Docker container names and DNSNames alongside Compose aliases; retain unique dependency identity, persistence and network isolation guards.

## [0.1.4] - 2026-12-06

- PATCH: deploy the exact CI-verified API and worker to the target environment, provision only dhole_webhooks and verify Gateway readiness. Production ingress remains disabled; no synthetic fixtures run in production.

## [0.1.3] - 2026-12-06

- PATCH: report actual assembly version and explicit health status on readiness and liveness; preserve PostgreSQL readiness and disabled webhook ingress. Verify the structured readiness contract in CI and staging through Gateway.

## [0.1.2] - 2026-12-06

- PATCH: isolated staging deployment for disabled-ingress foundation, canonical database name and exact image/runtime validation. No production activation.

## [0.1.1] - 2026-12-06

- PATCH: synchronize assembly version after Docker candidate changes; add isolated container runtime, disabled ingress and Redis publication verification. No production or staging deployment.

## [0.1.0] - 2026-12-05

- Initial layered .NET 10 service; CQRS receipt, PostgreSQL transactional receipt/outbox/inbox, disabled-by-default OAuth ingress, Redis Streams worker and CI. Maersk contract, Auth issuance, Gateway, SignalR, administration and Operations integration pending. No deployment.
