# 0102 — Notifications emails survive restarts and send once

Status: Accepted — implemented
Area: messaging / Notifications worker
Decided: audit 2026-12-03 remediation, work package E9 (audit messaging F9, F10)
Touches: [0022](./0022-named-schema-per-service.md) (named schemas), [0060](./0060-messaging-endpoint-naming.md) (consumer names)

## Context

1. **F9.** `TrackingAssignedConsumer` found the shopper's address in an in-memory map filled by `OrderConfirmedConsumer`, falling
   back to `operations@3commerce.local`. A restart or a second replica between confirmation and shipment (days) sent the tracking
   email to the placeholder. The map also grew without bound and held personal data in memory.
2. **F10.** The worker used the DB-less `AddServiceBus` overload, so a broker redelivery re-sent password-reset, order and dunning emails.

## Decision

1. **Persist the order→email projection** in `notifications.order_emails` (PK `OrderId`, `Email`, `RecordedAt`), written by
   `OrderConfirmedConsumer` in the consumer's transaction. A background service purges rows older than
   `Notifications:OrderEmailRetentionDays` (default 180) every 6 hours — the personal data is kept only as long as a shipment can follow.
   We did not add `Email` to `TrackingAssigned`: the projection is sufficient and keeps the Fulfillment contract unchanged
   (an additive field remains possible later).
2. **No placeholder, ever.** If no email is known for the order, the consumer logs a warning, records a `Failed` delivery
   (`tracking-assigned:{orderId}`, recipient `(unknown)`) visible in Mission Control, and acknowledges the message.
3. **Inbox dedupe.** The worker uses `AddServiceBus<NotificationsDbContext>`; the DbContext registers the MassTransit inbox/outbox
   entities in the `notifications` schema (migration `DurableOrderEmailAndInbox`). A redelivered message (same MessageId, same
   endpoint) is dropped by the inbox, so one email is sent. Consumer names are unchanged and unique (`ConsumerEndpointNameTests` already covers the worker).

## Consequences

- Sending an email is an external effect outside the DB transaction: a send that succeeds and then fails before the inbox commits can
  still repeat. Consumers send as their last step and delivery recording never throws, so the window is only a process crash
  between the provider call and the commit — accepted (at-least-once), not covered by `deliveries` dedupe because several emails legitimately repeat per reference.
- Orders confirmed before this deploy have no projection row until backfilled; their tracking emails become a Failed delivery (visible) rather than a misdirected one. No deployed environment exists, so none are affected.
