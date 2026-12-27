#!/usr/bin/env bash
# Seeds the last few Mission Control tiles that a normal happy-path run leaves at 0, so an operator can
# SEE every monitor work. Two kinds:
#   • Real gateway flows (portable, no docker): a Cancelled order, and a stuck Refund-pending RMA.
#   • Read-model demo rows via psql (needs the dev Postgres container): a Past-due subscription, the
#     three dropship states (Open/Tracking/Failed), and a Failed notification delivery — states the
#     offline mock fakes never produce on their own. All guards are idempotent (safe to re-run).
# Usage: scripts/seed-monitor-demo.sh   (env: GATEWAY, PG_CONTAINER, TENANT_ID)
set -uo pipefail
GATEWAY="${GATEWAY:-http://localhost:8080}"
PG_CONTAINER="${PG_CONTAINER:-3commerce-postgres}"
TENANT_ID="${TENANT_ID:-00000000-0000-0000-0000-000000000001}"
JAR="$(mktemp)"; trap 'rm -f "$JAR"' EXIT

say() { printf '  %-32s %s\n' "$1" "$2"; }
jget() { python3 -c "import sys,json; d=json.load(sys.stdin); print($1)" 2>/dev/null; }

echo "== monitor demo seed =="

# ---- admin session (also satisfies the customer policy for cart/checkout) ----
code=$(curl -s -c "$JAR" -X POST "$GATEWAY/api/identity/login" -H 'content-type: application/json' \
  -d '{"email":"admin@3commerce.local","password":"dev-admin-password-1"}' -o /dev/null -w '%{http_code}')
[[ "$code" == 2* ]] || { echo "admin login failed ($code) — is the stack up?"; exit 1; }

# NOTE: a Cancelled order is seeded via psql below — Ordering only materializes an Order row at
# confirmation, and the admin cancel refuses a Confirmed (paid) order (it must be refunded), so there is no
# gateway path that yields OrderStatus.Cancelled for the demo. Every id the psql rows write is UUIDv7.

# ---- Stuck Refund-pending: open an auto-approved RMA on an already-Refunded order. The refund
#          exceeds the remaining balance (0), so ExecuteRefundConsumer rejects it and never emits
#          RefundCompleted — the RMA legitimately parks in RefundPending (a real dunning/stuck case). ----
refunded=$(curl -s -b "$JAR" "$GATEWAY/api/ordering/admin/orders" | jget "next((o['id'] for o in d if o['status']=='Refunded'), '')")
if [[ -n "$refunded" ]]; then
  st=$(curl -s -b "$JAR" -X POST "$GATEWAY/api/support/admin/rmas" -H 'content-type: application/json' \
    -H "Idempotency-Key: refundpending-demo-$refunded" \
    -d "{\"orderId\":\"$refunded\",\"reason\":\"demo — refund exceeds remaining\",\"autoApprove\":true}" | jget "d.get('state','')")
  say "refund-pending RMA on" "$refunded ($st)"
else
  say "refund-pending RMA" "skipped (no Refunded order yet)"
fi

# ---- psql demo rows (needs the dev Postgres container) ----
if ! command -v docker >/dev/null 2>&1 || ! docker ps --format '{{.Names}}' | grep -qx "$PG_CONTAINER"; then
  echo "  (psql demo rows skipped — container '$PG_CONTAINER' not reachable)"
  echo "== monitor demo seed done (flows only) =="; exit 0
fi
psql() { docker exec -i "$PG_CONTAINER" psql -U postgres -d "$1" -v ON_ERROR_STOP=1 -qtA -c "$2"; }

# (1) Cancelled order: copy one Confirmed order — the WHOLE row and its lines — into a fresh Cancelled order,
#     since no gateway flow can cancel a materialized order: Ordering only writes an Order row at confirmation,
#     and the admin cancel (POST /admin/orders/{id}/cancel) refuses a paid one (it must be refunded instead).
#     Copying every column (SELECT *) keeps the row consistent with the order it came from: TaxInclusive and the
#     tax facts travel with the money columns, so gross = net + shipping (+ tax only when exclusive) still holds,
#     and the lines still sum to net and tax. Ids are UUIDv7 (Postgres 18's uuidv7()), like every id the
#     services write. The demo row is new: Status Cancelled, a demo email, no user, no payment intent, never
#     refunded/disputed, and the next order number of ITS store.
#     A demo row written before audit E18 (a UUIDv4 id, no lines, tax-exclusive by default) is replaced.
psql ordering_db "DELETE FROM ordering.\"Orders\" o
  WHERE o.\"Email\"='cancel-demo@example.com' AND o.\"Status\"=4
    AND NOT EXISTS (SELECT 1 FROM ordering.\"OrderLines\" l WHERE l.\"OrderId\"=o.\"Id\");
CREATE TEMP TABLE demo_order AS
  SELECT o.*, o.\"Id\" AS src_id FROM ordering.\"Orders\" o
  WHERE o.\"Status\"=3 AND NOT EXISTS (SELECT 1 FROM ordering.\"Orders\" WHERE \"Status\"=4)
    AND EXISTS (SELECT 1 FROM ordering.\"OrderLines\" l WHERE l.\"OrderId\"=o.\"Id\")
  ORDER BY o.\"CreatedAt\" LIMIT 1;
UPDATE demo_order d SET \"Id\"=uuidv7(), \"UserId\"=NULL, \"Email\"='cancel-demo@example.com', \"Status\"=4,
  \"PaymentIntentId\"=NULL, \"PaymentInstrumentSummary\"=NULL, \"PartiallyRefunded\"=false, \"Disputed\"=false,
  \"CreatedAt\"=now(),
  \"PublicOrderNumber\"=(SELECT COALESCE(MAX(o.\"PublicOrderNumber\"),0)+1 FROM ordering.\"Orders\" o
                       WHERE o.\"StorefrontId\" IS NOT DISTINCT FROM d.\"StorefrontId\");
CREATE TEMP TABLE demo_lines AS
  SELECT l.* FROM ordering.\"OrderLines\" l JOIN demo_order d ON l.\"OrderId\"=d.src_id;
UPDATE demo_lines SET \"Id\"=uuidv7(), \"OrderId\"=(SELECT \"Id\" FROM demo_order);
ALTER TABLE demo_order DROP COLUMN src_id;
INSERT INTO ordering.\"Orders\" SELECT * FROM demo_order;
INSERT INTO ordering.\"OrderLines\" SELECT * FROM demo_lines;" >/dev/null && say "cancelled order" "ok"

# The demo row must read like a real order (audit E18): a UUIDv7 id, at least one line, the gross identity,
# and lines that sum to the order's net and tax. A violation fails the seed rather than leaving a row that
# contradicts the money invariants on the admin order screens.
bad=$(psql ordering_db "SELECT count(*) FROM ordering.\"Orders\" o
  LEFT JOIN (SELECT \"OrderId\", count(*) n, sum(\"UnitPriceMinor\"*\"Quantity\"-\"DiscountMinor\") net, sum(\"TaxMinor\") tax
             FROM ordering.\"OrderLines\" GROUP BY 1) l ON l.\"OrderId\"=o.\"Id\"
  WHERE o.\"Email\"='cancel-demo@example.com' AND (uuid_extract_version(o.\"Id\") <> 7 OR l.n IS NULL
    OR o.\"GrossMinor\" <> o.\"NetMinor\" + o.\"ShippingMinor\" + CASE WHEN o.\"TaxInclusive\" THEN 0 ELSE o.\"TaxMinor\" END
    OR o.\"NetMinor\" <> l.net OR o.\"TaxMinor\" <> l.tax + o.\"ShippingTaxMinor\");")
if [[ "$bad" != "0" ]]; then
  echo "  cancelled demo order violates the order identities ($bad row(s)) — refusing"; exit 1
fi

# The copy above assigned a PublicOrderNumber out of band without advancing the per-storefront
# OrderNumberSequence, so that store's sequence now trails its max order number — the next real checkout
# would reserve a duplicate and 23505-fault on IX_Orders_StorefrontId_PublicOrderNumber, so the order
# never confirms. Resync every sequence to just past its store's max so live checkouts keep flowing.
psql ordering_db "UPDATE ordering.\"OrderNumberSequences\" seq
  SET \"NextNumber\" = sub.maxnum + 1
  FROM (SELECT \"StorefrontId\", MAX(\"PublicOrderNumber\") AS maxnum FROM ordering.\"Orders\" GROUP BY \"StorefrontId\") sub
  WHERE seq.\"StorefrontId\" = sub.\"StorefrontId\" AND seq.\"NextNumber\" <= sub.maxnum;" >/dev/null \
  && say "order-number sequences resynced" "ok"

# (3) Past-due subscription: the mock rail never declines, so flip one Active subscription to PastDue.
psql payments_db "UPDATE payments.\"Subscriptions\" SET \"Status\"='PastDue', \"UpdatedAt\"=now()
  WHERE \"Id\"=(SELECT \"Id\" FROM payments.\"Subscriptions\" WHERE \"Status\"='Active' ORDER BY \"CreatedAt\" LIMIT 1)
    AND NOT EXISTS (SELECT 1 FROM payments.\"Subscriptions\" WHERE \"Status\"='PastDue');" >/dev/null && say "past-due subscription" "ok"

# (4) Dropship trio (Open=Accepted / TrackingReceived / Failed) — the fake supplier provider only ever
#     yields TrackingReceived, so seed one of each under the default tenant.
psql fulfillment_db "INSERT INTO fulfillment.\"SupplierOrders\"
  (\"Id\",\"TenantId\",\"OrderId\",\"SupplierId\",\"Status\",\"ExternalReference\",\"TrackingNumber\",\"Carrier\",\"FailureReason\",\"CreatedAt\",\"UpdatedAt\")
  SELECT uuidv7(), '$TENANT_ID', uuidv7(), uuidv7(), s.status,
         s.ext::text, s.trk::text, s.car::text, s.fail::text, now(), now()
  FROM (VALUES
    ('Accepted','EXT-DEMO-ACC', NULL, NULL, NULL),
    ('TrackingReceived','EXT-DEMO-TRK','FDSDEMO000TRACK','FakeDropshipCarrier', NULL),
    ('Failed', NULL, NULL, NULL, 'Supplier rejected the order (demo).')
  ) AS s(status,ext,trk,car,fail)
  WHERE NOT EXISTS (SELECT 1 FROM fulfillment.\"SupplierOrders\" WHERE \"TenantId\"='$TENANT_ID');" >/dev/null && say "dropship trio" "ok"

# (5) Failed notification delivery (Status 2 = Failed) — the dev sender always succeeds.
psql notifications_db "INSERT INTO notifications.deliveries
  (\"Id\",\"Channel\",\"Recipient\",\"Subject\",\"Status\",\"Error\",\"OccurredAt\")
  SELECT uuidv7(),'email','o***@demo.invalid','Order receipt (demo bounce)',2,'SMTP 550: mailbox unavailable (demo)',now()
  WHERE NOT EXISTS (SELECT 1 FROM notifications.deliveries WHERE \"Status\"=2);" >/dev/null && say "failed notification" "ok"

echo "== monitor demo seed done =="
