# ADR-0097: Processing fees from the balance transaction, delivered-order refunds, dropship idempotency

Status: Accepted (audit E4, money F24 / F22 / F16)

## Context
- Stripe's `payment_intent.succeeded` carries no fee (it is on the charge's balance transaction), so the sale was booked with fee 0 and `cash.*.stripe` was overstated on every live sale.
- `OrderStatusConsumer` applied `RefundCompleted` only to Confirmed orders, so RMA refunds (mostly post-delivery) never showed on a Delivered order.
- Dropship forwarding called the supplier inside the consumer transaction before commit; a later failure rolled back the SupplierOrder row and the redelivery re-submitted.

## Decisions
1. New optional seam `IProcessingFeeProvider` (Payments.Domain). Stripe implements it by reading the intent with `latest_charge.balance_transaction` expanded. `PaymentEventProcessor` calls it for a `PaymentSucceeded` carrying fee 0 only once the signer is admitted (ADR-0092) and the success will really be applied; a provider that is not configured (keyless dev/test) books no fee; the existing `Ledger.Sale` then books Dr `expense.{provider}_fees` / Cr cash in the SAME balanced entry (idempotent via the webhook inbox + sale reference). A missing balance transaction or API error throws, the webhook answers 5xx and the provider redelivers; the sale is never booked fee-less. Mock providers keep their deterministic fee (`FakePaymentProvider.FakeFee`).
2. Fee-refund policy: fees are NOT returned on refunds (Stripe keeps them), so refund entries never touch fee accounts. Chargeback fees stay on their own account (existing pattern).
3. `RefundCompleted` applies to Confirmed and Delivered orders (there is no Shipped status). Full refund: Refunded; partial: PartiallyRefunded badge. Idempotent: other statuses are untouched.
4. `SupplierOrderService.ForwardAsync` commits the Requested (Pending) row on its own DbContext first, then submits with `SupplierOrderRequest.IdempotencyKey = {orderId}:{supplierId}` and records the result. A redelivery resumes the row. Providers must dedupe on the key; the Fake provider does.
