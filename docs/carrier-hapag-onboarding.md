# Carrier onboarding candidate — Hapag-Lloyd and Ocean Booking webhooks

Observed in supplied portal screenshots on 2026-12-07: Hapag-Lloyd Commercial Schedule v3 and Track and Trace v2 approved on Tryout; Offers v4 manual approval pending. This is a historical observation, not a runtime connectivity status. Official catalogue: https://www.hapag-lloyd.com/en/services-information/data-solutions/api-portal.html. Obtain subscribed OpenAPI files from https://api-portal.hlag.com/ (authenticated JavaScript portal). The Track and Trace request shape is provisional, based on publicly available generated v2.2 client documentation (https://github.com/Cellpap/hapag-lloyd_client); verify exact endpoints, auth headers, cursor, response and plan limits with the actual product contract before sending credentials.

## Separate directions
- Outbound Hapag-Lloyd: use environment-bound secret storage and dedicated restricted HTTP transport (no redirects; redact credential headers; explicit timeout, cancellation, bounded response, rate-limit handling). Never send secrets to browser, logs, arbitrary URLs, or webhook settings. Request factory is not wired to runtime.
- Inbound Ocean Booking Status Webhook (Maersk product documented at https://developer.maersk.com/): carrier requests a DHOLE-issued machine token or uses carrier-specific HMAC. Do not reuse Hapag API credentials, employee tokens, or external API secrets for inbound authentication. Existing receipt/outbox transaction and Redis stream are retained, ingress remains disabled.
- Staging and production use independent credentials, subscriptions, database instances named dhole_webhooks, and endpoint origins. No secret copying across environments.

## Release gates
1. Obtain official product specs and actual Tryout entitlements; confirm reference filters, pagination, rate limits and correct endpoints. Complete Commercial Schedule adapter after contract review. Offers remains blocked until approved.
2. Implement credential storage/rotation and outbound transport; staff read/manage ACL, DH UI, connection test with a known authorized shipment and sanitized results.
3. For inbound, implement isolated OAuth client credentials issuance, scoped subscription identity, expiry/revocation, gateway exact routes, provider acknowledgment and delivery identity. HMAC requires exact signature/replay contract. Verify real provider connectivity.
4. Normalize events with carrier and booking/BL/container identities, durable outbox/inbox, dedupe, authorized Operations matching and SignalR refresh/reconnect. Do not automatically change a shipment on ambiguous matching.
5. CI, version/manifest checks, staging real-provider test, browser/ACL and recovery tests, then same validated release promotion. No activation from this candidate.
